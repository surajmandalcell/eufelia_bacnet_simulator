using System.Net;

namespace Eufelia.Core.Protocol;

/// <summary>BACnet virtual link layer frame for BACnet/IP (ASHRAE 135 Annex J).</summary>
public sealed record Bvlc(BvlcFunction Function, byte[] Body)
{
    public const byte Type = 0x81;

    public static Bvlc Decode(ReadOnlyMemory<byte> frame)
    {
        if (frame.Length < 4) throw new BacnetDecodeException($"BVLC header needs 4 bytes, frame has {frame.Length}");
        var s = frame.Span;
        if (s[0] != Type) throw new BacnetDecodeException($"Not BACnet/IP: first byte is 0x{s[0]:X2}, expected 0x81");
        var length = (s[2] << 8) | s[3];
        if (length != frame.Length) throw new BacnetDecodeException($"BVLC length says {length}, frame has {frame.Length} bytes");
        return new((BvlcFunction)s[1], s[4..].ToArray());
    }

    public byte[] Encode() => new BacnetWriter().Byte(Type).Byte((byte)Function).U16((ushort)(Body.Length + 4)).Bytes(Body).ToArray();

    public static byte[] EncodeEndPoint(IPEndPoint ep)
        => new BacnetWriter().Bytes(ep.Address.MapToIPv4().GetAddressBytes()).U16((ushort)ep.Port).ToArray();

    public static IPEndPoint ReadEndPoint(BacnetReader r)
    {
        var address = new IPAddress(r.Take(4));
        return new(address, r.U16());
    }

    public static byte[] Forwarded(IPEndPoint origin, byte[] npdu) => new Bvlc(BvlcFunction.ForwardedNpdu, [.. EncodeEndPoint(origin), .. npdu]).Encode();

    public static byte[] ResultFrame(ushort code) => new Bvlc(BvlcFunction.Result, [(byte)(code >> 8), (byte)code]).Encode();
}

/// <summary>Network layer frame (clause 6). <see cref="Payload"/> is the APDU, or the body of a network message.</summary>
public sealed record Npdu
{
    public const ushort GlobalBroadcast = 0xFFFF;

    public ushort? DestinationNetwork { get; init; }
    public byte[] DestinationMac { get; init; } = [];
    public ushort? SourceNetwork { get; init; }
    public byte[] SourceMac { get; init; } = [];
    public byte HopCount { get; init; } = 255;
    public bool ExpectingReply { get; init; }
    public byte Priority { get; init; }
    public NetworkMessage? Message { get; init; }
    public byte[] Payload { get; init; } = [];

    public static Npdu Decode(ReadOnlyMemory<byte> data)
    {
        var r = new BacnetReader(data);
        var version = r.Byte();
        if (version != 1) throw new BacnetDecodeException($"NPDU version {version}, expected 1");
        var control = r.Byte();
        ushort? dnet = null, snet = null;
        byte[] dadr = [], sadr = [];
        byte hops = 255;
        if ((control & 0x20) != 0) { dnet = r.U16(); dadr = r.Take(r.Byte()).ToArray(); }
        if ((control & 0x08) != 0)
        {
            snet = r.U16();
            sadr = r.Take(r.Byte()).ToArray();
            if (sadr.Length == 0) throw new BacnetDecodeException("NPDU source address is empty");
        }
        if (dnet is not null) hops = r.Byte();
        NetworkMessage? message = (control & 0x80) != 0 ? (NetworkMessage)r.Byte() : null;
        return new()
        {
            DestinationNetwork = dnet, DestinationMac = dadr, SourceNetwork = snet, SourceMac = sadr, HopCount = hops,
            ExpectingReply = (control & 0x04) != 0, Priority = (byte)(control & 3), Message = message, Payload = r.Rest(),
        };
    }

    public byte[] Encode()
    {
        var control = (Message is null ? 0 : 0x80) | (DestinationNetwork is null ? 0 : 0x20) | (SourceNetwork is null ? 0 : 0x08)
                      | (ExpectingReply ? 0x04 : 0) | (Priority & 3);
        var w = new BacnetWriter().Byte(1).Byte((byte)control);
        if (DestinationNetwork is { } dnet) w.U16(dnet).Byte((byte)DestinationMac.Length).Bytes(DestinationMac);
        if (SourceNetwork is { } snet) w.U16(snet).Byte((byte)SourceMac.Length).Bytes(SourceMac);
        if (DestinationNetwork is not null) w.Byte(HopCount);
        if (Message is { } message) w.Byte((byte)message);
        return w.Bytes(Payload).ToArray();
    }
}

/// <summary>Application layer frame (clause 20.1). Only answers are sent in segments.</summary>
public sealed record Apdu
{
    public const int MaxLength = 1476;
    private const byte MaxResponse1476 = 5, AnyNumberOfSegments = 0x70;

    public PduType Type { get; init; }
    public byte InvokeId { get; init; }
    public byte Service { get; init; }
    public byte Reason { get; init; }
    public bool Segmented { get; init; }
    public bool MoreFollows { get; init; }
    public bool FromServer { get; init; }
    public byte Sequence { get; init; }
    /// <summary>Segments that may be sent before the next acknowledgement.</summary>
    public byte Window { get; init; } = 1;
    /// <summary>The requester can put an answer together from several segments.</summary>
    public bool AcceptsSegments { get; init; }
    /// <summary>Largest response the requester accepts, in bytes.</summary>
    public int MaxResponse { get; init; } = MaxLength;
    public byte[] Payload { get; init; } = [];

    private static readonly int[] MaxResponseSizes = [50, 128, 206, 480, 1024, 1476];

    public static Apdu Confirmed(byte invokeId, ConfirmedService service, byte[] payload)
        => new() { Type = PduType.ConfirmedRequest, InvokeId = invokeId, Service = (byte)service, Payload = payload, AcceptsSegments = true };

    public static Apdu Unconfirmed(UnconfirmedService service, byte[] payload)
        => new() { Type = PduType.UnconfirmedRequest, Service = (byte)service, Payload = payload };

    public static Apdu Decode(ReadOnlyMemory<byte> data)
    {
        var r = new BacnetReader(data);
        var lead = r.Byte();
        var type = (PduType)(lead >> 4);
        var segmented = (lead & 8) != 0;
        var more = (lead & 4) != 0;
        switch (type)
        {
            case PduType.ConfirmedRequest:
            {
                var limits = r.Byte() & 0x0F;
                var invoke = r.Byte();
                byte seq = 0;
                if (segmented) { seq = r.Byte(); r.Byte(); }
                return new()
                {
                    Type = type, Segmented = segmented, MoreFollows = more, InvokeId = invoke, Sequence = seq, AcceptsSegments = (lead & 2) != 0,
                    MaxResponse = limits < MaxResponseSizes.Length ? MaxResponseSizes[limits] : MaxLength,
                    Service = r.Byte(), Payload = r.Rest(),
                };
            }
            case PduType.UnconfirmedRequest: return new() { Type = type, Service = r.Byte(), Payload = r.Rest() };
            case PduType.SimpleAck: return new() { Type = type, InvokeId = r.Byte(), Service = r.Byte() };
            case PduType.ComplexAck:
            {
                var invoke = r.Byte();
                byte seq = 0;
                byte window = 1;
                if (segmented) (seq, window) = (r.Byte(), r.Byte());
                return new() { Type = type, Segmented = segmented, MoreFollows = more, InvokeId = invoke, Sequence = seq, Window = window, Service = r.Byte(), Payload = r.Rest() };
            }
            case PduType.SegmentAck: return new() { Type = type, FromServer = (lead & 1) != 0, InvokeId = r.Byte(), Sequence = r.Byte(), Window = r.AtEnd ? (byte)1 : r.Byte() };
            case PduType.Error: return new() { Type = type, InvokeId = r.Byte(), Service = r.Byte(), Payload = r.Rest() };
            case PduType.Reject:
            case PduType.Abort: return new() { Type = type, FromServer = (lead & 1) != 0, InvokeId = r.Byte(), Reason = r.Byte() };
            default: throw new BacnetDecodeException($"Unknown APDU type {(byte)type}");
        }
    }

    /// <summary>The longest header: a segmented answer has 5 bytes before its data.</summary>
    internal const int MaxHeader = 5;

    /// <summary>Writes everything before the data, and returns the number of bytes.</summary>
    internal int WriteHeader(Span<byte> to)
    {
        if (Segmented && Type != PduType.ComplexAck) throw new NotSupportedException("Only answers are sent in segments");
        var flags = (Segmented ? 8 : 0) | (Segmented && MoreFollows ? 4 : 0) | (Type == PduType.ConfirmedRequest && AcceptsSegments ? 2 : 0) | (Type is PduType.Abort or PduType.SegmentAck && FromServer ? 1 : 0);
        var n = 0;
        to[n++] = (byte)(((byte)Type << 4) | flags);
        if (Type == PduType.ConfirmedRequest) to[n++] = AcceptsSegments ? (byte)(AnyNumberOfSegments | MaxResponse1476) : MaxResponse1476;
        if (Type != PduType.UnconfirmedRequest) to[n++] = InvokeId;
        if (Segmented || Type == PduType.SegmentAck) (to[n++], to[n++]) = (Sequence, Window);
        switch (Type)
        {
            case PduType.ConfirmedRequest or PduType.UnconfirmedRequest or PduType.SimpleAck or PduType.ComplexAck or PduType.Error: to[n++] = Service; break;
            case PduType.Reject or PduType.Abort: to[n++] = Reason; break;
            case PduType.SegmentAck: break;
            default: throw new NotSupportedException($"Cannot encode {Type}");
        }
        return n;
    }

    public byte[] Encode()
    {
        Span<byte> header = stackalloc byte[MaxHeader];
        return [.. header[..WriteHeader(header)], .. Payload];
    }

    public static byte[] ErrorPayload(ErrorClass errorClass, ErrorCode code)
        => new BacnetWriter().Value(BacnetValue.Enum((uint)errorClass)).Value(BacnetValue.Enum((uint)code)).ToArray();
}
