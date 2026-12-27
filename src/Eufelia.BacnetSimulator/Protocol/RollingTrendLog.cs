using Eufelia.Core.Device;
using Eufelia.Core.Protocol;

namespace Eufelia.FieldNode.Protocol;

/// <summary>Sample on the controller's one-second tick. Clock corrections never extend retention.</summary>
internal sealed class RollingTrendLog(uint instance, BacnetObject point, int capacity, TimeProvider clock)
    : RecordObject(ObjectType.TrendLog, instance, $"Simulated {point.Name} trend")
{
    internal const int DefaultCapacity = 3600;

    internal static BacnetObject? DefaultSource(BacnetDevice device) =>
        device.Records.Any(r => r.Id.Type == ObjectType.TrendLog) ? null :
            device.Objects.FirstOrDefault(p => p.Id.Type == ObjectType.AnalogInput);

    internal static int SiteCapacity(Controller[] controllers)
    {
        // Allow 16 MiB for retained samples. On 64-bit runtimes a LogRecord (~56 bytes)
        // retains a boxed value (~24) and a timestamp/reference queue entry (16, up to
        // twice that during growth). Native logs can also retain a separate read snapshot.
        const int bytesPerSample = 128;
        long remaining = (16 << 20) / bytesPerSample;
        int rolling = 0;
        foreach (var controller in controllers)
        {
            var device = controller.Device;
            foreach (var log in device.Records.OfType<TrendLogObject>())
                remaining -= 2L * log.BufferSize;
            if (DefaultSource(device) != null) rolling++;
        }
        if (remaining < rolling) throw new Templates.TemplateLimitException();
        return rolling == 0 ? DefaultCapacity : Math.Min(DefaultCapacity, (int)(remaining / rolling));
    }

    private readonly Queue<(long At, LogRecord Record)> _samples = [];
    private uint _total;
    protected override IReadOnlyList<PropertyId> OwnProperties { get; } =
        [PropertyId.LogEnable, PropertyId.LogDeviceObjectProperty, PropertyId.LogInterval, PropertyId.StopWhenFull,
         PropertyId.BufferSize, PropertyId.LogBuffer, PropertyId.RecordCount, PropertyId.TotalRecordCount,
         PropertyId.LoggingType, PropertyId.EventState, PropertyId.StatusFlags];

    private void Prune()
    {
        while (_samples.TryPeek(out var oldest) && clock.GetElapsedTime(oldest.At).TotalDays >= 1)
            _samples.Dequeue();
    }

    public void Sample(DateTime local)
    {
        Prune();
        if (_samples.Count >= capacity) _samples.Dequeue();
        _samples.Enqueue((clock.GetTimestamp(), new(local, point.Read(PropertyId.PresentValue, null)[0])));
        _total++;
    }

    protected override List<BacnetValue> ReadOwn(PropertyId property)
    {
        Prune();
        return property switch
        {
            PropertyId.LogBuffer => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ReadAccessDenied),
            PropertyId.LogEnable => [BacnetValue.Bool(true)],
            PropertyId.LogDeviceObjectProperty => [.. new PropertyTarget(point.Id, PropertyId.PresentValue).ToValues()],
            PropertyId.LogInterval => [BacnetValue.Unsigned(100)],
            PropertyId.StopWhenFull => [BacnetValue.Bool(false)],
            PropertyId.BufferSize => [BacnetValue.Unsigned((uint)capacity)],
            PropertyId.RecordCount => [BacnetValue.Unsigned((uint)_samples.Count)],
            PropertyId.TotalRecordCount => [BacnetValue.Unsigned(_total)],
            PropertyId.StatusFlags => [NoFlags],
            _ => [BacnetValue.Enum(0)]
        };
    }

    public static byte[] ReadRange(BacnetDevice device, BacnetReader reader, int room)
    {
        var id = reader.ContextObjectId(0);
        var property = (PropertyId)reader.ContextUnsigned(1);
        if (reader.NextIsContext(2)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        if (device.NameOf(id) == null && id != device.Id)
            throw new BacnetErrorException(ErrorClass.Object, ErrorCode.UnknownObject);
        if (property != PropertyId.LogBuffer || id.Type != ObjectType.TrendLog)
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.UnknownProperty);

        byte tag = 0;
        uint reference = 1;
        int count = int.MaxValue;
        DateTime time = default;
        if (!reader.AtEnd)
        {
            tag = reader.Peek().Number;
            reader.Open(tag);
            if (tag == 7) time = ReadDateTime(reader);
            else if (tag is 3 or 6 && reader.Value() is { Tag: BacnetTag.Unsigned, Value: uint n }) reference = n;
            else throw new BacnetDecodeException("Expected position, sequence number or time");
            if (reader.Value() is not { Tag: BacnetTag.Signed, Value: int signed })
                throw new BacnetDecodeException("Expected signed record count");
            count = signed;
            reader.Close(tag);
            if (!reader.AtEnd) throw new BacnetErrorException(RejectReason.TooManyArguments);
            if (count == 0 || tag == 3 && reference == 0)
                throw new BacnetErrorException(RejectReason.ParameterOutOfRange);
        }

        var (records, firstSequence) = Snapshot(device.Record(id));
        long index = tag switch
        {
            6 => unchecked((int)(reference - firstSequence)),
            7 when count < 0 => records.FindLastIndex(r => r.Time < time),
            7 => records.TakeWhile(r => r.Time <= time).Count(),
            _ => reference - 1L
        };
        // Clip the requested interval before paging. A backward page ends at the reference.
        int start = (int)Math.Clamp(count < 0 ? index + count + 1 : index, 0, records.Count);
        int end = (int)Math.Clamp(count < 0 ? index + 1 : index + count, 0, records.Count);
        var fits = Math.Max(1, (room - 26) / 20);
        bool more = end - start > fits;
        if (more && count < 0) start = end - fits;
        else if (more) end = start + fits;
        var part = records.GetRange(start, end - start);
        var encoded = new ReadRangeAnswer(id, property, part.Count > 0 && start == 0,
            part.Count > 0 && end == records.Count, more, part).Encode();
        return tag is 6 or 7 && part.Count > 0
            ? new BacnetWriter().Bytes(encoded).Context(6, firstSequence + (uint)start).ToArray() : encoded;
    }

    private static (List<LogRecord>, uint) Snapshot(RecordObject? record)
    {
        if (record is RollingTrendLog rolling)
        {
            rolling.Prune();
            return (rolling._samples.Select(s => s.Record).ToList(), rolling._total - (uint)rolling._samples.Count + 1);
        }
        if (record is not TrendLogObject log)
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ReadAccessDenied);

        // Core's provider-backed logs use sequence numbers starting at one and pages of at most 1000.
        List<LogRecord> records = [];
        while (records.Count < log.BufferSize)
        {
            var page = log.ReadRange(new(log.Id, PropertyId.LogBuffer, (uint)records.Count + 1, 1000), 27000);
            records.AddRange(page.Records);
            if (page.Last || page.Records.Count == 0) break;
        }
        return (records, 1);
    }

    internal static DateTime ReadDateTime(BacnetReader reader)
    {
        if (reader.Value() is not { Tag: BacnetTag.Date, Value: byte[] date } ||
            BacnetDate.Decode(date).Exact is not { } day ||
            reader.Value() is not { Tag: BacnetTag.Time, Value: byte[] time } || time.Contains(byte.MaxValue))
            throw new BacnetDecodeException("Expected a concrete BACnet date and time");
        return day.ToDateTime(TimeOnly.FromTimeSpan(BacnetTime.Decode(time)));
    }
}
