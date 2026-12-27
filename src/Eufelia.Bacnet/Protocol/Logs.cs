namespace Eufelia.Core.Protocol;

/// <summary>One line of a trend log. A line holds a value, or a note such as "log was turned off".</summary>
public sealed record LogRecord(DateTime? Time, BacnetValue Value, string? Note = null)
{
    internal void Encode(BacnetWriter w)
    {
        w.Open(0).DateTime(Time ?? default).Close(0).Open(1);
        switch (Value.Tag)
        {
            case BacnetTag.Boolean: w.Context(1, (bool)Value.Value!); break;
            case BacnetTag.Enumerated: w.Context(3, (uint)Value.Value!); break;
            case BacnetTag.Unsigned: w.Context(4, (uint)Value.Value!); break;
            case BacnetTag.Null: w.ContextBytes(7, []); break;
            default:
                Span<byte> real = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(real, (float)(Value.AsDouble() ?? 0));
                w.ContextBytes(2, real);
                break;
        }
        w.Close(1);
    }

    internal static LogRecord Decode(BacnetReader r)
    {
        r.Open(0);
        var time = r.DateTime();
        r.Close(0);
        r.Open(1);
        var (value, note) = Datum(r);
        r.Close(1);
        if (r.NextIsContext(2)) r.ContextBits(2);
        return new(time, value, note);
    }

    private static (BacnetValue, string?) Datum(BacnetReader r)
    {
        var tag = r.Peek();
        switch (tag.Number)
        {
            case 0: return (BacnetValue.Null, r.ContextBits(0) switch { [true, ..] => "The log is turned off", [_, true, ..] => "The log was cleared", [_, _, true, ..] => "The recording was interrupted", _ => "The log is turned on" });
            case 1: return (BacnetValue.Bool(r.ContextBool(1)), null);
            case 2: return (r.ContextBytes(2) is { Length: 4 } b ? new(BacnetTag.Real, System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(b)) : throw new BacnetDecodeException("Real must be 4 bytes"), null);
            case 3: return (BacnetValue.Enum(r.ContextUnsigned(3)), null);
            case 4: return (BacnetValue.Unsigned(r.ContextUnsigned(4)), null);
            case 5:
                var raw = r.ContextBytes(5);
                if (raw.Length is 0 or > 4) throw new BacnetDecodeException("Unsupported integer length");
                var signed = (int)(sbyte)raw[0];
                foreach (var x in raw.AsSpan(1)) signed = (signed << 8) | x;
                return (new(BacnetTag.Signed, signed), null);
            case 6: return (BacnetValue.Bits(r.ContextBits(6)), null);
            case 7: r.ContextBytes(7); return (BacnetValue.Null, null);
            case 8:
                r.Open(8);
                var error = r.ValuesUntilClose(8);
                return (BacnetValue.Null, error is [{ Value: uint c }, { Value: uint code }] ? $"Could not be read: {(ErrorClass)c}, {(ErrorCode)code}" : "Could not be read");
            case 9: r.ContextBytes(9); return (BacnetValue.Null, "The clock of the device was changed");
            default:
                r.Open(10);
                return (r.ValuesUntilClose(10) is [var any, ..] ? any : BacnetValue.Null, null);
        }
    }
}

/// <summary>ReadRange by position: records from <see cref="First"/> on, where 1 is the oldest record.</summary>
public sealed record ReadRangeRequest(ObjectId Object, PropertyId Property, uint First, int Count)
{
    public byte[] Encode() => new BacnetWriter().Context(0, Object).Context(1, (uint)Property).Open(3).Value(BacnetValue.Unsigned(First)).Value(new(BacnetTag.Signed, Count)).Close(3).ToArray();

    /// <summary>A request without a range asks for everything, which is the same as "from the first record on".</summary>
    public static ReadRangeRequest Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var id = r.ContextObjectId(0);
        var property = (PropertyId)r.ContextUnsigned(1);
        if (r.NextIsContext(2)) r.ContextUnsigned(2);
        if (r.AtEnd) return new(id, property, 1, int.MaxValue);
        // Position (3) and sequence number (6) mean the same here, because the virtual logs number their records from 1.
        var tag = r.NextIsOpening(3) ? (byte)3 : (byte)6;
        r.Open(tag);
        if (r.Value().Value is not uint first || r.Value().Value is not int count) throw new BacnetErrorException(RejectReason.InvalidParameterDataType);
        r.Close(tag);
        return new(id, property, first, count);
    }
}

/// <param name="More">Records after the last one exist, but did not fit.</param>
public sealed record ReadRangeAnswer(ObjectId Object, PropertyId Property, bool First, bool Last, bool More, IReadOnlyList<LogRecord> Records)
{
    public byte[] Encode()
    {
        var w = new BacnetWriter().Context(0, Object).Context(1, (uint)Property).ContextBits(3, First, Last, More).Context(4, (uint)Records.Count).Open(5);
        foreach (var record in Records) record.Encode(w);
        return w.Close(5).ToArray();
    }

    public static ReadRangeAnswer Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var id = r.ContextObjectId(0);
        var property = (PropertyId)r.ContextUnsigned(1);
        if (r.NextIsContext(2)) r.ContextUnsigned(2);
        var flags = r.ContextBits(3);
        r.ContextUnsigned(4);
        r.Open(5);
        var records = new List<LogRecord>();
        while (!r.NextIsClosing(5)) records.Add(LogRecord.Decode(r));
        r.Close(5);
        return new(id, property, flags is [true, ..], flags is [_, true, ..], flags is [_, _, true, ..], records);
    }
}

/// <summary>An object that is not in its normal state, or whose last change nobody has acknowledged.</summary>
/// <param name="Acknowledged">For the changes to off-normal, to fault and to normal.</param>
/// <param name="Times">When those three changes happened. Null when the device does not say.</param>
public sealed record EventSummary(ObjectId Object, EventState State, IReadOnlyList<bool> Acknowledged, IReadOnlyList<DateTime?> Times, IReadOnlyList<uint> Priorities)
{
    public bool NeedsAcknowledgement => Acknowledged.Any(a => !a);
}

/// <summary>GetEventInformation, and the older GetAlarmSummary.</summary>
public static class EventInformation
{
    public static byte[] EncodeRequest(ObjectId? after) => after is { } id ? new BacnetWriter().Context(0, id).ToArray() : [];
    public static ObjectId? DecodeRequest(byte[] payload) { var r = new BacnetReader(payload); return r.NextIsContext(0) ? r.ContextObjectId(0) : null; }

    public static byte[] Encode(IEnumerable<EventSummary> events, bool more)
    {
        var w = new BacnetWriter().Open(0);
        foreach (var e in events)
        {
            w.Context(0, e.Object).Context(1, (uint)e.State).ContextBits(2, [.. e.Acknowledged]).Open(3);
            foreach (var t in e.Times)
            {
                if (t is { } at) w.Open(2).DateTime(at).Close(2);
                else w.Context(1, 0u); // sequence number 0: this change never happened
            }
            w.Close(3).Context(4, 0u).ContextBits(5, true, true, true).Open(6);
            foreach (var p in e.Priorities) w.Value(BacnetValue.Unsigned(p));
            w.Close(6);
        }
        return w.Close(0).Context(1, more).ToArray();
    }

    public static (List<EventSummary> Events, bool More) Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var list = new List<EventSummary>();
        r.Open(0);
        while (!r.NextIsClosing(0))
        {
            var id = r.ContextObjectId(0);
            var state = (EventState)r.ContextUnsigned(1);
            var acked = r.ContextBits(2);
            r.Open(3);
            var times = new List<DateTime?>();
            while (!r.NextIsClosing(3)) times.Add(TimeStamp(r));
            r.Close(3);
            r.ContextUnsigned(4);
            r.ContextBits(5);
            r.Open(6);
            var priorities = r.ValuesUntilClose(6).Select(v => v.Value as uint? ?? 0).ToList();
            list.Add(new(id, state, acked, times, priorities));
        }
        r.Close(0);
        return (list, r.ContextBool(1));
    }

    private static DateTime? TimeStamp(BacnetReader r)
    {
        if (r.NextIsContext(0)) { r.ContextBytes(0); return null; }
        if (r.NextIsContext(1)) { r.ContextUnsigned(1); return null; }
        r.Open(2);
        var t = r.DateTime();
        r.Close(2);
        return t;
    }

    public static byte[] EncodeAlarms(IEnumerable<EventSummary> events)
    {
        var w = new BacnetWriter();
        foreach (var e in events) w.Value(BacnetValue.Object(e.Object)).Value(BacnetValue.Enum((uint)e.State)).Value(BacnetValue.Bits([.. e.Acknowledged]));
        return w.ToArray();
    }

    public static List<EventSummary> DecodeAlarms(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var list = new List<EventSummary>();
        while (!r.AtEnd)
            list.Add(r.Value().Value is ObjectId id && r.Value().Value is uint state && r.Value().Value is bool[] acked ? new(id, (EventState)state, acked, [], []) : throw new BacnetDecodeException("Bad alarm summary"));
        return list;
    }
}

/// <summary>Tells the device that a person has seen the alarm.</summary>
public sealed record AcknowledgeAlarmRequest(ObjectId Object, EventState State, DateTime? EventTime, string By, DateTime Now)
{
    public byte[] Encode()
    {
        var w = new BacnetWriter().Context(0, 1u).Context(1, Object).Context(2, (uint)State).Open(3);
        if (EventTime is { } t) w.Open(2).DateTime(t).Close(2);
        else w.Context(1, 0u);
        return w.Close(3).Context(4, By).Open(5).Open(2).DateTime(Now).Close(2).Close(5).ToArray();
    }

    public static (ObjectId Object, EventState State) Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        r.ContextUnsigned(0);
        return (r.ContextObjectId(1), (EventState)r.ContextUnsigned(2));
    }
}
