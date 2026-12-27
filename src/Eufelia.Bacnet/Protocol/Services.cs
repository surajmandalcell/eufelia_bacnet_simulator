namespace Eufelia.Core.Protocol;

/// <summary>Advertises a device instance, APDU limit, segmentation and vendor.</summary>
public sealed record IAm(uint Instance, uint MaxApdu, uint Segmentation, uint VendorId)
{
    public byte[] Encode() => new BacnetWriter()
        .Value(BacnetValue.Object(new(ObjectType.Device, Instance))).Value(BacnetValue.Unsigned(MaxApdu))
        .Value(BacnetValue.Enum(Segmentation)).Value(BacnetValue.Unsigned(VendorId)).ToArray();

    public static IAm Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        if (r.Value().Value is not ObjectId { Type: ObjectType.Device } id) throw new BacnetDecodeException("I-Am without a device identifier");
        return new(id.Instance, Number(r), Number(r), Number(r));
    }

    private static uint Number(BacnetReader r) => r.Value().Value is uint v ? v : throw new BacnetDecodeException("I-Am field is not a number");
}

/// <summary>Requests announcements within optional inclusive device instance limits.</summary>
public sealed record WhoIs(uint? Low, uint? High)
{
    public bool Matches(uint instance) => Low is null || (instance >= Low && instance <= High);

    public byte[] Encode() => Low is { } low && High is { } high ? new BacnetWriter().Context(0, low).Context(1, high).ToArray() : [];

    public static WhoIs Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        return r.AtEnd ? new(null, null) : new(r.ContextUnsigned(0), r.ContextUnsigned(1));
    }
}

/// <summary>Requests one property or indexed element.</summary>
public sealed record ReadPropertyRequest(ObjectId Object, PropertyId Property, uint? Index = null)
{
    public byte[] Encode()
    {
        var w = new BacnetWriter().Context(0, Object).Context(1, (uint)Property);
        if (Index is { } i) w.Context(2, i);
        return w.ToArray();
    }

    public static ReadPropertyRequest Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        return new(r.ContextObjectId(0), (PropertyId)r.ContextUnsigned(1), r.NextIsContext(2) ? r.ContextUnsigned(2) : null);
    }

    public byte[] EncodeAck(IEnumerable<BacnetValue> values)
    {
        var w = new BacnetWriter().Context(0, Object).Context(1, (uint)Property);
        if (Index is { } i) w.Context(2, i);
        return w.Open(3).Values(values).Close(3).ToArray();
    }

    public static List<BacnetValue> DecodeAck(byte[] payload)
    {
        var r = new BacnetReader(payload);
        r.ContextObjectId(0);
        r.ContextUnsigned(1);
        if (r.NextIsContext(2)) r.ContextUnsigned(2);
        r.Open(3);
        return r.ValuesUntilClose(3);
    }
}

/// <summary>A property identifier and optional array index.</summary>
public sealed record PropertyReference(PropertyId Property, uint? Index = null);

/// <summary>Groups property references for one object in a multiple read.</summary>
public sealed record ReadSpec(ObjectId Object, IReadOnlyList<PropertyReference> Properties);

/// <summary>One property of a ReadPropertyMultiple answer. Exactly one of Values and Error is set.</summary>
public sealed record PropertyResult(PropertyId Property, uint? Index, List<BacnetValue>? Values, (ErrorClass Class, ErrorCode Code)? Error);

/// <summary>Groups values and property errors for one object.</summary>
public sealed record ReadResult(ObjectId Object, List<PropertyResult> Properties)
{
    public BacnetValue? First(PropertyId id) => Properties.Find(p => p.Property == id)?.Values is [var v, ..] ? v : null;
}

/// <summary>Encodes and decodes grouped property reads and results.</summary>
public static class ReadPropertyMultiple
{
    public static byte[] Encode(IEnumerable<ReadSpec> specs)
    {
        var w = new BacnetWriter();
        foreach (var spec in specs)
        {
            w.Context(0, spec.Object).Open(1);
            foreach (var p in spec.Properties)
            {
                w.Context(0, (uint)p.Property);
                if (p.Index is { } i) w.Context(1, i);
            }
            w.Close(1);
        }
        return w.ToArray();
    }

    public static List<ReadSpec> Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var specs = new List<ReadSpec>();
        while (!r.AtEnd)
        {
            var id = r.ContextObjectId(0);
            r.Open(1);
            var properties = new List<PropertyReference>();
            while (!r.NextIsClosing(1)) properties.Add(new((PropertyId)r.ContextUnsigned(0), r.NextIsContext(1) ? r.ContextUnsigned(1) : null));
            r.Close(1);
            specs.Add(new(id, properties));
        }
        return specs.Count > 0 ? specs : throw new BacnetErrorException(RejectReason.MissingRequiredParameter);
    }

    public static byte[] EncodeAck(IEnumerable<ReadResult> results)
    {
        var w = new BacnetWriter();
        foreach (var result in results)
        {
            w.Context(0, result.Object).Open(1);
            foreach (var p in result.Properties)
            {
                w.Context(2, (uint)p.Property);
                if (p.Index is { } i) w.Context(3, i);
                if (p.Values is not null) w.Open(4).Values(p.Values).Close(4);
                else w.Open(5).Bytes(Apdu.ErrorPayload(p.Error!.Value.Class, p.Error.Value.Code)).Close(5);
            }
            w.Close(1);
        }
        return w.ToArray();
    }

    public static List<ReadResult> DecodeAck(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var results = new List<ReadResult>();
        while (!r.AtEnd)
        {
            var id = r.ContextObjectId(0);
            r.Open(1);
            var properties = new List<PropertyResult>();
            while (!r.NextIsClosing(1))
            {
                var property = (PropertyId)r.ContextUnsigned(2);
                uint? index = r.NextIsContext(3) ? r.ContextUnsigned(3) : null;
                if (r.NextIsOpening(4))
                {
                    r.Open(4);
                    properties.Add(new(property, index, r.ValuesUntilClose(4), null));
                }
                else
                {
                    r.Open(5);
                    var e = r.ValuesUntilClose(5);
                    if (e is not [{ Value: uint c }, { Value: uint code }]) throw new BacnetDecodeException("Bad error in ReadPropertyMultiple answer");
                    properties.Add(new(property, index, null, ((ErrorClass)c, (ErrorCode)code)));
                }
            }
            r.Close(1);
            results.Add(new(id, properties));
        }
        return results;
    }
}

/// <summary>Writes values at an optional command priority.</summary>
public sealed record WritePropertyRequest(ObjectId Object, PropertyId Property, IReadOnlyList<BacnetValue> Values, byte? Priority = null, uint? Index = null)
{
    public byte[] Encode()
    {
        var w = new BacnetWriter().Context(0, Object).Context(1, (uint)Property);
        if (Index is { } i) w.Context(2, i);
        w.Open(3).Values(Values).Close(3);
        if (Priority is { } p) w.Context(4, (uint)p);
        return w.ToArray();
    }

    public static WritePropertyRequest Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var id = r.ContextObjectId(0);
        var property = (PropertyId)r.ContextUnsigned(1);
        uint? index = r.NextIsContext(2) ? r.ContextUnsigned(2) : null;
        r.Open(3);
        var values = r.ValuesUntilClose(3);
        byte? priority = null;
        if (r.NextIsContext(4))
        {
            var p = r.ContextUnsigned(4);
            if (p is < 1 or > 16) throw new BacnetErrorException(RejectReason.ParameterOutOfRange);
            priority = (byte)p;
        }
        return new(id, property, values, priority, index);
    }
}

/// <summary>SubscribeCOV. A request without Confirmed and Lifetime cancels the subscription.</summary>
public sealed record SubscribeCovRequest(uint ProcessId, ObjectId Object, bool? Confirmed, uint? Lifetime)
{
    public bool IsCancellation => Confirmed is null && Lifetime is null;

    public byte[] Encode()
    {
        var w = new BacnetWriter().Context(0, ProcessId).Context(1, Object);
        if (Confirmed is { } c) w.Context(2, c);
        if (Lifetime is { } l) w.Context(3, l);
        return w.ToArray();
    }

    public static SubscribeCovRequest Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        return new(r.ContextUnsigned(0), r.ContextObjectId(1), r.NextIsContext(2) ? r.ContextBool(2) : null, r.NextIsContext(3) ? r.ContextUnsigned(3) : null);
    }
}

/// <summary>Reports changed values and the remaining subscription lifetime.</summary>
public sealed record CovNotification(uint ProcessId, uint Device, ObjectId Object, uint TimeRemaining, IReadOnlyList<(PropertyId Property, List<BacnetValue> Values)> Values)
{
    public BacnetValue? PresentValue => Find(PropertyId.PresentValue);
    /// <summary>First status flag: the monitored object is in alarm.</summary>
    public bool InAlarm => Find(PropertyId.StatusFlags)?.Value is bool[] { Length: > 0 } flags && flags[0];

    private BacnetValue? Find(PropertyId id)
    {
        foreach (var (property, values) in Values) if (property == id && values.Count > 0) return values[0];
        return null;
    }

    public byte[] Encode()
    {
        var w = new BacnetWriter().Context(0, ProcessId).Context(1, new ObjectId(ObjectType.Device, Device)).Context(2, Object).Context(3, TimeRemaining).Open(4);
        foreach (var (property, values) in Values) w.Context(0, (uint)property).Open(2).Values(values).Close(2);
        return w.Close(4).ToArray();
    }

    public static CovNotification Decode(byte[] payload)
    {
        var r = new BacnetReader(payload);
        var process = r.ContextUnsigned(0);
        var device = r.ContextObjectId(1).Instance;
        var id = r.ContextObjectId(2);
        var remaining = r.ContextUnsigned(3);
        r.Open(4);
        var values = new List<(PropertyId, List<BacnetValue>)>();
        while (!r.NextIsClosing(4))
        {
            var property = (PropertyId)r.ContextUnsigned(0);
            if (r.NextIsContext(1)) r.ContextUnsigned(1);
            r.Open(2);
            values.Add((property, r.ValuesUntilClose(2)));
            if (r.NextIsContext(3)) r.ContextUnsigned(3);
        }
        r.Close(4);
        return new(process, device, id, remaining, values);
    }
}
