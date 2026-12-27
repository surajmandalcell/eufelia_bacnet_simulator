using System.Net;
using System.Net.Sockets;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.FieldNode.Protocol;

/// <summary>Optional IPv4 Annex J handler. Invoke once per raw datagram on the lab listener's receive loop.</summary>
public sealed class LabBbmdNode(IPEndPoint local, TransportOptions options, TimeProvider clock)
{
    private const int Capacity = 128, GraceSeconds = 30;
    private sealed record Entry(ushort Ttl, long Registered);
    private readonly Dictionary<IPEndPoint, Entry> _foreign = [];

    // A DHCP change replaces the advertised address and subnet without losing registrations.
    internal void UpdateNetwork(IPEndPoint endpoint, IReadOnlyList<IPEndPoint> targets)
    {
        local = endpoint;
        options = options with { BroadcastTargets = targets };
    }

    /// <summary>Strip the standalone flag before Options.Parse and set TransportOptions.EnableBbmd.</summary>
    public static bool ExtractOption(ref string[] args)
    {
        int count = args.Count(a => a == "--bbmd");
        if (count > 1) throw new ArgumentException("Duplicate option --bbmd.");
        if (count == 1) args = args.Where(a => a != "--bbmd").ToArray();
        return count == 1;
    }

    private int Remaining(Entry entry) =>
        entry.Ttl + GraceSeconds - (int)clock.GetElapsedTime(entry.Registered).TotalSeconds;

    public void Expire()
    {
        foreach (var (endpoint, entry) in _foreign)
            if (Remaining(entry) <= 0) _foreign.Remove(endpoint);
    }

    /// <summary>Return true when consumed. Deliver accepted broadcasts locally and send only to configured targets.</summary>
    public bool Handle(byte[] packet, IPEndPoint from, Action<byte[], IPEndPoint> send, Action<NpduEvent> deliver)
    {
        if (!options.EnableBbmd) return false;
        Bvlc frame;
        try { frame = Bvlc.Decode(packet); }
        catch (BacnetDecodeException) { return true; }
        if (frame.Function == BvlcFunction.OriginalUnicastNpdu) return false;

        Expire();
        void Result(ushort code) => send(Bvlc.ResultFrame(code), from);
        var reader = new BacnetReader(frame.Body);
        var table = new BacnetWriter();
        switch (frame.Function)
        {
            case BvlcFunction.RegisterForeignDevice:
                if (reader.Remaining != 2) { Result(0x30); break; }
                var ttl = reader.U16();
                if (ttl == 0) _foreign.Remove(from);
                else if (_foreign.Count >= Capacity && !_foreign.ContainsKey(from)) { Result(0x30); break; }
                else _foreign[new(from.Address, from.Port)] = new(ttl, clock.GetTimestamp());
                Result(0);
                break;
            case BvlcFunction.ReadForeignDeviceTable:
                if (!reader.AtEnd) { Result(0x40); break; }
                foreach (var (endpoint, entry) in _foreign)
                    table.Bytes(Bvlc.EncodeEndPoint(endpoint)).U16(entry.Ttl)
                        .U16((ushort)Math.Clamp(Remaining(entry), 0, ushort.MaxValue));
                send(new Bvlc(BvlcFunction.ReadForeignDeviceTableAck, table.ToArray()).Encode(), from);
                break;
            case BvlcFunction.ReadBroadcastDistributionTable:
                if (!reader.AtEnd) { Result(0x20); break; }
                foreach (var endpoint in options.BbmdPeers.Prepend(local).Distinct())
                    table.Bytes(Bvlc.EncodeEndPoint(endpoint)).U32(uint.MaxValue);
                send(new Bvlc(BvlcFunction.ReadBroadcastDistributionTableAck, table.ToArray()).Encode(), from);
                break;
            case BvlcFunction.WriteBroadcastDistributionTable:
                Result(0x10);
                break;
            case BvlcFunction.DeleteForeignDeviceTableEntry:
                Result(reader.Remaining == 6 && Bvlc.ReadEndPoint(reader).Equals(from) && _foreign.Remove(from)
                    ? (ushort)0 : (ushort)0x50);
                break;
            case BvlcFunction.DistributeBroadcastToNetwork:
                if (!_foreign.ContainsKey(from) || !Distribute(frame, from, send, deliver)) Result(0x60);
                break;
            case BvlcFunction.OriginalBroadcastNpdu:
                Distribute(frame, from, send, deliver);
                break;
            case BvlcFunction.ForwardedNpdu:
                if (options.BbmdPeers.Contains(from)) Distribute(frame, from, send, deliver);
                break;
            default: return false;
        }
        return true;
    }

    private bool Distribute(Bvlc frame, IPEndPoint from, Action<byte[], IPEndPoint> send, Action<NpduEvent> deliver)
    {
        bool forwarded = frame.Function == BvlcFunction.ForwardedNpdu;
        bool localBroadcast = frame.Function == BvlcFunction.OriginalBroadcastNpdu;
        var reader = new BacnetReader(frame.Body);
        IPEndPoint origin;
        Npdu npdu;
        byte[] body;
        try
        {
            origin = forwarded ? Bvlc.ReadEndPoint(reader) : from;
            body = reader.Rest();
            npdu = Npdu.Decode(body);
            if (npdu.ExpectingReply || npdu.Payload.Length > Apdu.MaxLength ||
                npdu.SourceNetwork is 0 or Npdu.GlobalBroadcast) return false;
            if (npdu.Message == null)
            {
                var apdu = Apdu.Decode(npdu.Payload);
                if (apdu.Type != PduType.UnconfirmedRequest || npdu.Payload[0] != 0x10) return false;
                if (!ValidBroadcast(apdu)) return false;
            }
        }
        catch (BacnetDecodeException) { return false; }

        try { deliver(new(npdu, origin, true)); }
        catch (SocketException) { /* A local reply failed. Forward the other copies. */ }
        var destinations = _foreign.Keys.ToHashSet();
        if (!forwarded) destinations.UnionWith(options.BbmdPeers);
        if (!localBroadcast) destinations.UnionWith(options.BroadcastTargets);
        destinations.ExceptWith([local, origin, from]);
        var bytes = Bvlc.Forwarded(origin, body);
        foreach (var destination in destinations)
        {
            try { send(bytes, destination); }
            catch (SocketException) { /* Only this destination missed the broadcast. */ }
        }
        return true;
    }

    private static bool ValidBroadcast(Apdu apdu)
    {
        var data = new BacnetReader(apdu.Payload);
        switch ((UnconfirmedService)apdu.Service)
        {
            case UnconfirmedService.WhoIs:
            case UnconfirmedService.WhoHas:
                if (data.NextIsContext(0))
                {
                    uint low = data.ContextUnsigned(0), high = data.ContextUnsigned(1);
                    if (low > high || high > ObjectId.MaxInstance) return false;
                }
                if (apdu.Service == (byte)UnconfirmedService.WhoHas)
                {
                    if (data.NextIsContext(2)) data.ContextObjectId(2);
                    else if (data.ContextText(3).Length == 0) return false;
                }
                break;
            case UnconfirmedService.IAm:
                if (data.Value().Value is not ObjectId { Type: ObjectType.Device } ||
                    data.Value() is not { Tag: BacnetTag.Unsigned, Value: >= 50u } ||
                    data.Value() is not { Tag: BacnetTag.Enumerated, Value: <= 3u } ||
                    data.Value() is not { Tag: BacnetTag.Unsigned, Value: <= 65535u }) return false;
                break;
            case UnconfirmedService.IHave:
                if (data.Value().Value is not ObjectId { Type: ObjectType.Device } ||
                    data.Value().Value is not ObjectId || data.Value().Value is not string { Length: > 0 }) return false;
                break;
            case UnconfirmedService.TimeSynchronization:
            case UnconfirmedService.UtcTimeSynchronization:
                RollingTrendLog.ReadDateTime(data);
                break;
            case UnconfirmedService.UnconfirmedCovNotification:
                CovNotification.Decode(apdu.Payload);
                return true;
            default:
                // Other vendors' unconfirmed services can carry proprietary data.
                return !data.AtEnd;
        }
        return data.AtEnd;
    }
}
