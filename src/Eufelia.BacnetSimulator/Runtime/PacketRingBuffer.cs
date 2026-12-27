using System.Globalization;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.FieldNode.Runtime;

internal sealed record Packet(long Seq, DateTime Utc, bool Sent, string RemoteIp, int RemotePort,
    uint? DeviceId, string Service, string Summary, int Bytes);

/// <summary>Up to 80 datagrams from the last minute, lifetime totals and one minute of rates. Safe from any thread.</summary>
/// <param name="deviceAt">Finds the simulated device at a network number and MAC. No network means the local device.</param>
internal sealed class PacketRingBuffer(TimeProvider clock, Func<ushort?, byte[], uint?> deviceAt)
{
    public const int Capacity = 80, Seconds = 60;
    private const int MaxSummary = 120;
    private static readonly TimeSpan Retention = TimeSpan.FromSeconds(Seconds);
    private readonly record struct Entry(Packet? Packet, long RecordedAt);

    /// <summary>Rates run from the oldest second to the current one. Packets run from the newest to the oldest.</summary>
    internal sealed record View(long Rx, long Tx, int[] RxRate, int[] TxRate, Packet[] Packets);

    private readonly Lock _gate = new();
    private readonly Entry[] _packets = new Entry[Capacity];
    private readonly int[] _rxRate = new int[Seconds], _txRate = new int[Seconds];
    // Monotonic, because a Pi has no battery clock and jumps when NTP answers.
    private readonly long _start = clock.GetTimestamp();
    private long _rx, _tx, _second;
    private int _packetCount;

    public void Record(FrameEvent frame, bool sent)
    {
        var remote = sent ? frame.Destination : frame.Source;
        var (device, service, summary) = Describe(frame.Data, sent);
        if (summary.Length > MaxSummary) summary = summary[..MaxSummary] + "…";
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            Advance(now);
            if (sent) { _tx++; _txRate[_second % Seconds]++; }
            else { _rx++; _rxRate[_second % Seconds]++; }
            var seq = _rx + _tx;
            _packets[seq % Capacity] = new(new(seq, frame.Utc, sent, remote.Address.ToString(), remote.Port,
                device, service, summary, frame.Data.Length), now);
            if (_packetCount < Capacity) _packetCount++;
        }
    }

    // The host sampler calls this once a second even without HTTP clients or incoming packets.
    public (long Rx, long Tx) Totals()
    {
        lock (_gate)
        {
            Advance(clock.GetTimestamp());
            return (_rx, _tx);
        }
    }

    public View Read()
    {
        lock (_gate)
        {
            Advance(clock.GetTimestamp());
            var total = _rx + _tx;
            int[] Ordered(int[] rate) => [.. Enumerable.Range(1, Seconds).Select(i => rate[(_second + i) % Seconds])];
            return new(_rx, _tx, Ordered(_rxRate), Ordered(_txRate),
                [.. Enumerable.Range(0, _packetCount).Select(i => _packets[(total - i) % Capacity].Packet!)]);
        }
    }

    private void Advance(long timestamp)
    {
        var now = (long)clock.GetElapsedTime(_start, timestamp).TotalSeconds;
        for (var s = Math.Max(_second + 1, now - Seconds + 1); s <= now; s++) _rxRate[s % Seconds] = _txRate[s % Seconds] = 0;
        _second = now;
        while (_packetCount > 0)
        {
            var oldest = (_rx + _tx - _packetCount + 1) % Capacity;
            if (clock.GetElapsedTime(_packets[oldest].RecordedAt, timestamp) < Retention) break;
            _packets[oldest] = default;
            _packetCount--;
        }
    }

    // Runs in the UDP receive loop on hostile input, so a bad frame becomes a row and never an exception.
    private (uint? Device, string Service, string Summary) Describe(byte[] data, bool sent)
    {
        try
        {
            var frame = Bvlc.Decode(data);
            var body = new BacnetReader(frame.Body);
            var forwarded = frame.Function == BvlcFunction.ForwardedNpdu;
            if (forwarded) Bvlc.ReadEndPoint(body);
            else if (frame.Function is not (BvlcFunction.OriginalUnicastNpdu or BvlcFunction.OriginalBroadcastNpdu
                or BvlcFunction.DistributeBroadcastToNetwork))
                return (null, frame.Function.ToString(), "BACnet/IP link control");

            var npdu = Npdu.Decode(body.Rest());
            if (npdu.Message is { } message) return (null, message.ToString(), "Network layer message");
            var apdu = Apdu.Decode(npdu.Payload);
            var unconfirmed = apdu.Type == PduType.UnconfirmedRequest;
            var device = sent
                ? forwarded ? null : deviceAt(npdu.SourceNetwork, npdu.SourceMac)
                : unconfirmed && npdu.DestinationMac.Length == 0 ? null : deviceAt(npdu.DestinationNetwork, npdu.DestinationMac);
            var service = apdu.Type is PduType.SegmentAck or PduType.Reject or PduType.Abort ? apdu.Type.ToString()
                : unconfirmed ? ((UnconfirmedService)apdu.Service).ToString() : ((ConfirmedService)apdu.Service).ToString();
            try
            {
                if (unconfirmed && apdu.Service == (byte)UnconfirmedService.IAm)
                {
                    var iam = IAm.Decode(apdu.Payload);
                    return (iam.Instance, service, $"Device {iam.Instance}, vendor {iam.VendorId}");
                }
                return (device, service, Summary(apdu));
            }
            catch (Exception e) when (Undecodable(e)) { return (device, service, e.Message); }
        }
        catch (Exception e) when (Undecodable(e)) { return (null, "Malformed", e.Message); }
    }

    private static bool Undecodable(Exception e) =>
        e is BacnetDecodeException or BacnetErrorException or ArgumentException or OverflowException;

    private static string Summary(Apdu apdu)
    {
        if (apdu.Segmented) return $"Segment {apdu.Sequence}, {(apdu.MoreFollows ? "more follow" : "last")}";
        var reader = new BacnetReader(apdu.Payload);
        switch (apdu.Type)
        {
            case PduType.SimpleAck: return "Acknowledged";
            case PduType.SegmentAck: return $"Segment {apdu.Sequence} received";
            case PduType.Reject: return $"{(RejectReason)apdu.Reason}";
            case PduType.Abort: return $"{(AbortReason)apdu.Reason}";
            case PduType.Error:
                return reader.Value().Value is uint kind && reader.Value().Value is uint code
                    ? $"Error {(ErrorClass)kind} {(ErrorCode)code}" : "Error";
            case PduType.UnconfirmedRequest:
                switch ((UnconfirmedService)apdu.Service)
                {
                    case UnconfirmedService.WhoIs:
                        var who = WhoIs.Decode(apdu.Payload);
                        return who.Low == null ? "All devices" : $"Devices {who.Low} to {who.High}";
                    case UnconfirmedService.UnconfirmedCovNotification: return Cov(apdu);
                    default: return "Unconfirmed request";
                }
        }

        var answer = apdu.Type == PduType.ComplexAck;
        switch ((ConfirmedService)apdu.Service)
        {
            case ConfirmedService.ReadProperty:
                var read = ReadPropertyRequest.Decode(apdu.Payload);
                return $"{read.Object} {read.Property}" + (answer ? " = " + Text(ReadPropertyRequest.DecodeAck(apdu.Payload)) : "");
            case ConfirmedService.ReadPropertyMultiple when !answer:
                var specs = ReadPropertyMultiple.Decode(apdu.Payload);
                return $"{specs.Count} objects, first {specs[0].Object}";
            case ConfirmedService.WriteProperty when !answer:
                var write = WritePropertyRequest.Decode(apdu.Payload);
                return $"{write.Object} {write.Property} = {Text(write.Values)}, priority {write.Priority ?? 16}";
            case ConfirmedService.SubscribeCov when !answer:
                var cov = SubscribeCovRequest.Decode(apdu.Payload);
                return $"{(cov.IsCancellation ? "Cancel " : "")}{cov.Object}";
            case ConfirmedService.ConfirmedCovNotification when !answer: return Cov(apdu);
            default: return answer ? "Answer" : "Request";
        }
    }

    private static string Text(IReadOnlyList<BacnetValue> values) => values.Count == 1 ? values[0].ToString() : $"{values.Count} values";

    private static string Cov(Apdu apdu)
    {
        var cov = CovNotification.Decode(apdu.Payload);
        return $"Device {cov.Device} {cov.Object} = {cov.PresentValue}";
    }
}

/// <summary>Board readings. A value the system does not offer is null.</summary>
internal sealed record HardwareTelemetry(double? CpuTempC, double? Load1m, long? TotalRamBytes, long? AvailRamBytes)
{
    public static HardwareTelemetry Read(string root = "/")
    {
        var memory = Text(root, "proc/meminfo")?.Split('\n');
        long? total = Kilobytes(memory, "MemTotal:"), available = Kilobytes(memory, "MemAvailable:");
        if (total == null)
        {
            // Windows and macOS. The load is only known after the first collection.
            var gc = GC.GetGCMemoryInfo();
            total = gc.TotalAvailableMemoryBytes;
            available = gc.MemoryLoadBytes > 0 ? Math.Max(0, gc.TotalAvailableMemoryBytes - gc.MemoryLoadBytes) : null;
        }
        return new(Number(Text(root, "sys/class/thermal/thermal_zone0/temp")) / 1000,
            Number(Text(root, "proc/loadavg")?.Split(' ')[0]), total, available);
    }

    private static string? Text(string root, string path)
    {
        try { return File.ReadAllText(Path.Combine(root, path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;

    private static long? Kilobytes(string[]? lines, string key) =>
        lines?.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?[key.Length..].Trim().Split(' ')[0] is { } text &&
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n * 1024 : null;
}
