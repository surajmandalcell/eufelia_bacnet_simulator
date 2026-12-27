using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.FieldNode.Protocol;

/// <summary>One transmit window per routed peer and invoke ID. Call under the server's controller lock.</summary>
internal sealed class SegmentationAndApduGuard(int maxApdu, bool canSegment, TimeProvider clock)
{
    private const int MaxPending = 128;
    private readonly Dictionary<(BacnetAddress Peer, byte Invoke), Transfer> _pending = [];
    public long MalformedCount { get; private set; }
    public void Reset() => _pending.Clear();

    private sealed class Transfer(Apdu answer, int chunk, long started)
    {
        public long Started { get; } = started;
        public long Sent { get; private set; }
        public int Attempts { get; private set; }
        public byte Sequence { get; private set; }
        public bool Last => (Sequence + 1) * chunk >= answer.Payload.Length;

        public Apdu Send(long now, bool advance = false)
        {
            if (advance) { Sequence++; Attempts = 0; }
            Attempts++;
            Sent = now;
            var offset = Sequence * chunk;
            return answer with
            {
                Segmented = true, Sequence = Sequence, Window = 1, MoreFollows = !Last,
                Payload = answer.Payload[offset..Math.Min(offset + chunk, answer.Payload.Length)]
            };
        }
    }

    public List<(BacnetAddress Peer, Apdu Packet)> RetryDue()
    {
        List<(BacnetAddress, Apdu)> result = [];
        var now = clock.GetTimestamp();
        foreach (var (key, transfer) in _pending)
        {
            if (clock.GetElapsedTime(transfer.Sent, now).TotalSeconds < 1) continue;
            if (Expired(transfer, now) || transfer.Attempts >= 4) _pending.Remove(key);
            else result.Add((key.Peer, transfer.Send(now)));
        }
        return result;
    }

    private bool Expired(Transfer transfer, long now) => clock.GetElapsedTime(transfer.Started, now).TotalMinutes >= 2;

    private static Apdu Abort(byte id, AbortReason reason) =>
        new() { Type = PduType.Abort, FromServer = true, InvokeId = id, Reason = (byte)reason };

    private Apdu? Malformed(byte? id, RejectReason reason = RejectReason.InvalidTag)
    {
        MalformedCount++;
        return id is byte invoke ? new() { Type = PduType.Reject, InvokeId = invoke, Reason = (byte)reason } : null;
    }

    public Apdu? Handle(byte[] data, BacnetAddress peer, Func<Apdu, Apdu?> dispatch)
    {
        byte? id = data.Length >= 3 && data[0] < 16 ? data[2] : null;
        if (data.Length > maxApdu)
        {
            MalformedCount++;
            return id.HasValue ? Abort(id.Value, AbortReason.BufferOverflow) : null;
        }
        try
        {
            var packet = Apdu.Decode(data);
            var key = (peer, packet.InvokeId);
            if (packet.Type == PduType.Abort && !packet.FromServer)
            {
                _pending.Remove(key);
                return null;
            }
            if (packet.Type == PduType.SegmentAck)
            {
                if (packet.FromServer) return null;
                if (data.Length != 4 || packet.Window is 0 or > 127 || data[0] > 0x42) return Malformed(null);
                if (!_pending.TryGetValue(key, out var transfer)) return null;
                var now = clock.GetTimestamp();
                if (Expired(transfer, now)) { _pending.Remove(key); return null; }
                // Negative acknowledgements identify the last good segment, including 255 before zero.
                if ((data[0] & 2) != 0)
                    return (byte)(packet.Sequence + 1) == transfer.Sequence && transfer.Attempts < 4
                        ? transfer.Send(now) : null;
                if (transfer.Sequence != packet.Sequence) return null;
                if (!transfer.Last) return transfer.Send(now, advance: true);
                _pending.Remove(key);
                return null;
            }
            if (packet.Type == PduType.UnconfirmedRequest)
                return data[0] == 0x10 ? dispatch(packet) : Malformed(null);
            if (packet.Type != PduType.ConfirmedRequest) return null;
            if (packet.Segmented) return Abort(packet.InvokeId, AbortReason.SegmentationNotSupported);
            if ((data[0] & 5) != 0 || (data[1] & 0x80) != 0 || (data[1] & 15) > 5)
                return Malformed(id, RejectReason.ParameterOutOfRange);

            _pending.Remove(key);
            var response = dispatch(packet);
            var room = Math.Min(maxApdu, packet.MaxResponse);
            if (response is not { Type: PduType.ComplexAck } || response.Payload.Length + 3 <= room) return response;
            if (!canSegment || !packet.AcceptsSegments) return Abort(packet.InvokeId, AbortReason.SegmentationNotSupported);
            int code = data[1] >> 4, limit = code is 0 or 7 ? 256 : 1 << code;
            int chunk = room - 5;
            if (response.Payload.Length > limit * chunk || _pending.Count >= MaxPending)
                return Abort(packet.InvokeId, AbortReason.BufferOverflow);
            var start = clock.GetTimestamp();
            return (_pending[key] = new(response, chunk, start)).Send(start);
        }
        catch (BacnetErrorException error)
        {
            if (id is not byte invoke) return Malformed(null);
            if (error.Abort is { } abort) return Abort(invoke, abort);
            if (error.Reject is { } reject) return Malformed(id, reject);
            return new() { Type = PduType.Error, InvokeId = invoke, Service = data[3],
                Payload = Apdu.ErrorPayload(error.Class, error.Code) };
        }
        catch (Exception error) when (error is BacnetDecodeException or ArgumentException or OverflowException)
        {
            return Malformed(id);
        }
    }
}
