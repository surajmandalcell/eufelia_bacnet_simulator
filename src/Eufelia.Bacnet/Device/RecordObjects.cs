using Eufelia.Core.Protocol;

namespace Eufelia.Core.Device;

/// <summary>An object of a virtual device that is not a plain point, such as a schedule or a trend log.</summary>
public abstract class RecordObject(ObjectType type, uint instance, string name)
{
    public ObjectId Id { get; } = new(type, instance);
    public string Name { get; } = name;
    public string Description { get; init; } = "";

    protected abstract IReadOnlyList<PropertyId> OwnProperties { get; }

    public IReadOnlyList<PropertyId> PropertyList() => [PropertyId.ObjectIdentifier, PropertyId.ObjectName, PropertyId.ObjectType, PropertyId.Description, .. OwnProperties];

    public List<BacnetValue> Read(PropertyId property, uint? index)
    {
        if (!PropertyList().Contains(property)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.UnknownProperty);
        var all = property switch
        {
            PropertyId.ObjectIdentifier => [BacnetValue.Object(Id)],
            PropertyId.ObjectName => [BacnetValue.Text(Name)],
            PropertyId.ObjectType => [BacnetValue.Enum((uint)Id.Type)],
            PropertyId.Description => [BacnetValue.Text(Description)],
            _ => ReadOwn(property),
        };
        if (index is not { } i) return all;
        if (property is not (PropertyId.WeeklySchedule or PropertyId.ExceptionSchedule)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        return i == 0 ? [BacnetValue.Unsigned((uint)all.Count)] : i <= all.Count ? [all[(int)i - 1]] : throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidArrayIndex);
    }

    protected abstract List<BacnetValue> ReadOwn(PropertyId property);

    public virtual void Write(WritePropertyRequest request) => throw new BacnetErrorException(ErrorClass.Property, PropertyList().Contains(request.Property) ? ErrorCode.WriteAccessDenied : ErrorCode.UnknownProperty);

    protected static BacnetValue NoFlags => BacnetValue.Bits(false, false, false, false);
}

/// <summary>A list of days, such as holidays. It is active on each of them.</summary>
public sealed class CalendarObject(uint instance, string name, Func<DateTime> clock) : RecordObject(ObjectType.Calendar, instance, name)
{
    private const int MaxEntries = 500;
    private volatile IReadOnlyList<CalendarRule> _entries = [];

    public IReadOnlyList<CalendarRule> Entries { get => _entries; init => _entries = value; }
    public bool IsActive(DateTime t) => _entries.Any(e => e.Matches(t));

    protected override IReadOnlyList<PropertyId> OwnProperties { get; } = [PropertyId.PresentValue, PropertyId.DateList];

    protected override List<BacnetValue> ReadOwn(PropertyId property) => property == PropertyId.DateList ? CalendarRule.ToValues(_entries) : [BacnetValue.Bool(IsActive(clock()))];

    public override void Write(WritePropertyRequest request)
    {
        if (request.Property != PropertyId.DateList) { base.Write(request); return; }
        var entries = CalendarRule.FromValues(request.Values);
        if (entries.Count > MaxEntries) throw new BacnetErrorException(ErrorClass.Resources, ErrorCode.NoSpaceToWriteProperty);
        _entries = entries;
    }
}

/// <summary>Weekly hours with exceptions. The value of a moment comes from the most important exception of that day, then from the week, then from the default.</summary>
public sealed class ScheduleObject(uint instance, string name, Func<DateTime> clock, Func<ObjectId, CalendarObject?> calendars) : RecordObject(ObjectType.Schedule, instance, name)
{
    private const int MaxTimes = 100, MaxExceptions = 200;

    private volatile IReadOnlyList<IReadOnlyList<ScheduleTime>> _week = [.. Enumerable.Range(0, 7).Select(_ => Array.Empty<ScheduleTime>())];
    private volatile IReadOnlyList<ScheduleException> _exceptions = [];
    private volatile DateSpan _period = DateSpan.Always;
    private volatile object _default = BacnetValue.Null;

    public IReadOnlyList<IReadOnlyList<ScheduleTime>> Week { get => _week; init => _week = value; }
    public IReadOnlyList<ScheduleException> Exceptions { get => _exceptions; init => _exceptions = value; }
    public BacnetValue Default { get => (BacnetValue)_default; init => _default = value; }
    public IReadOnlyList<PropertyTarget> Targets { get; init; } = [];
    /// <summary>Some controllers refuse a change of the controlled objects. This one can do the same.</summary>
    public bool TargetsAreFixed { get; init; } = true;

    protected override IReadOnlyList<PropertyId> OwnProperties { get; } =
        [PropertyId.PresentValue, PropertyId.EffectivePeriod, PropertyId.WeeklySchedule, PropertyId.ExceptionSchedule, PropertyId.ScheduleDefault, PropertyId.ListOfObjectPropertyReferences,
         PropertyId.PriorityForWriting, PropertyId.StatusFlags, PropertyId.Reliability, PropertyId.OutOfService];

    public BacnetValue ValueAt(DateTime t) => Evaluate(_week, _exceptions, Default, _period, c => calendars(c)?.IsActive(t) == true, t).Value;

    /// <summary>The value of one moment, and the rule that decides it: "exception", "week", "period" or "default".</summary>
    public static (BacnetValue Value, string Rule, ScheduleException? Exception) Evaluate(IReadOnlyList<IReadOnlyList<ScheduleTime>> week, IReadOnlyList<ScheduleException> exceptions, BacnetValue fallback, DateSpan period, Func<ObjectId, bool> calendarIsActive, DateTime t)
    {
        if (!period.Contains(t)) return (fallback, "period", null);
        foreach (var e in exceptions.Where(e => e.Calendar is { } c ? calendarIsActive(c) : e.Entry!.Matches(t)).OrderBy(e => e.Priority))
            if (Last(e.Times, t) is { IsNull: false } special) return (special, "exception", e);
        var day = BacnetDate.IsoWeekday(t) - 1;
        return day < week.Count && Last(week[day], t) is { IsNull: false } value ? (value, "week", null) : (fallback, "default", null);
    }

    private static BacnetValue? Last(IReadOnlyList<ScheduleTime> times, DateTime t)
    {
        BacnetValue? last = null;
        foreach (var x in times.OrderBy(x => x.Time)) if (x.Time <= t.TimeOfDay) last = x.Value;
        return last;
    }

    protected override List<BacnetValue> ReadOwn(PropertyId property) => property switch
    {
        PropertyId.PresentValue => [ValueAt(clock())],
        PropertyId.EffectivePeriod => [new(BacnetTag.Date, _period.Start.Encode()), new(BacnetTag.Date, _period.End.Encode())],
        PropertyId.WeeklySchedule => WeeklySchedule.ToValues(_week),
        PropertyId.ExceptionSchedule => ScheduleException.ToValues(_exceptions),
        PropertyId.ScheduleDefault => [Default],
        PropertyId.ListOfObjectPropertyReferences => [.. Targets.SelectMany(t => t.ToValues())],
        PropertyId.PriorityForWriting => [BacnetValue.Unsigned(16)],
        PropertyId.StatusFlags => [NoFlags],
        PropertyId.Reliability => [BacnetValue.Enum(0)],
        _ => [BacnetValue.Bool(false)],
    };

    public override void Write(WritePropertyRequest request)
    {
        switch (request.Property)
        {
            case PropertyId.WeeklySchedule when request.Index is { } i:
                if (i is < 1 or > 7) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidArrayIndex);
                var one = Checked(WeeklySchedule.FromValues(request.Values));
                if (one.Count != 1) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidDataType);
                _week = [.. _week.Select((day, n) => n == i - 1 ? one[0] : day)];
                break;
            case PropertyId.WeeklySchedule:
                var week = Checked(WeeklySchedule.FromValues(request.Values));
                if (week.Count != 7) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidDataType);
                _week = week;
                break;
            case PropertyId.ExceptionSchedule when request.Index is null:
                var events = ScheduleException.FromValues(request.Values);
                if (events.Count > MaxExceptions || events.Any(e => e.Times.Count > MaxTimes)) throw new BacnetErrorException(ErrorClass.Resources, ErrorCode.NoSpaceToWriteProperty);
                if (events.Any(e => e.Priority is < 1 or > 16)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ValueOutOfRange);
                _exceptions = events;
                break;
            case PropertyId.ScheduleDefault when request.Values.Count == 1: _default = request.Values[0]; break;
            case PropertyId.EffectivePeriod when request.Values is [{ Tag: BacnetTag.Date, Value: byte[] from }, { Tag: BacnetTag.Date, Value: byte[] to }]:
                _period = new(BacnetDate.Decode(from), BacnetDate.Decode(to));
                break;
            default: base.Write(request); break;
        }
    }

    private static List<IReadOnlyList<ScheduleTime>> Checked(List<IReadOnlyList<ScheduleTime>> week)
        => week.Any(d => d.Count > MaxTimes) ? throw new BacnetErrorException(ErrorClass.Resources, ErrorCode.NoSpaceToWriteProperty) : week;
}

/// <summary>Recorded values of one point. The records come from the store, oldest first.</summary>
public sealed class TrendLogObject(uint instance, string name, PropertyTarget target, TimeSpan interval, Func<IReadOnlyList<LogRecord>> records) : RecordObject(ObjectType.TrendLog, instance, name)
{
    private const int MaxRecordsPerAnswer = 1000;
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(5);
    private readonly Lock _gate = new();
    private (IReadOnlyList<LogRecord> Records, DateTime Utc) _kept = ([], DateTime.MinValue);

    public uint BufferSize { get; init; } = 10_000;

    protected override IReadOnlyList<PropertyId> OwnProperties { get; } =
        [PropertyId.LogEnable, PropertyId.LogDeviceObjectProperty, PropertyId.LogInterval, PropertyId.StopWhenFull, PropertyId.BufferSize, PropertyId.LogBuffer, PropertyId.RecordCount, PropertyId.TotalRecordCount,
         PropertyId.LoggingType, PropertyId.EventState, PropertyId.StatusFlags];

    /// <summary>One look at the records serves the many requests of one download.</summary>
    private IReadOnlyList<LogRecord> Records()
    {
        lock (_gate)
        {
            if (DateTime.UtcNow - _kept.Utc > KeepFor) _kept = (records(), DateTime.UtcNow);
            return _kept.Records;
        }
    }

    protected override List<BacnetValue> ReadOwn(PropertyId property) => property switch
    {
        PropertyId.LogBuffer => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ReadAccessDenied), // only through ReadRange
        PropertyId.LogEnable => [BacnetValue.Bool(true)],
        PropertyId.LogDeviceObjectProperty => [.. target.ToValues()],
        PropertyId.LogInterval => [BacnetValue.Unsigned((uint)(interval.TotalSeconds * 100))],
        PropertyId.StopWhenFull => [BacnetValue.Bool(false)],
        PropertyId.BufferSize => [BacnetValue.Unsigned(BufferSize)],
        PropertyId.RecordCount or PropertyId.TotalRecordCount => [BacnetValue.Unsigned((uint)Records().Count)],
        PropertyId.StatusFlags => [NoFlags],
        _ => [BacnetValue.Enum(0)],
    };

    /// <summary>A negative count asks for records before and up to the first position.</summary>
    public ReadRangeAnswer ReadRange(ReadRangeRequest request, int maxBytes)
    {
        const int bytesPerRecord = 26, header = 40;
        if (request.Property != PropertyId.LogBuffer) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        var all = Records();
        var wanted = Math.Min(Math.Abs((long)request.Count), MaxRecordsPerAnswer);
        long start = request.Count >= 0 ? request.First : request.First - wanted + 1, end = request.Count >= 0 ? request.First + wanted - 1 : request.First;
        (start, end) = (Math.Max(1, start), Math.Min(all.Count, end));
        var fits = Math.Max(1, (maxBytes - header) / bytesPerRecord);
        var more = end - start + 1 > fits;
        if (more) end = start + fits - 1;
        var part = start > end ? [] : all.Skip((int)start - 1).Take((int)(end - start + 1)).ToList();
        return new(Id, request.Property, part.Count > 0 && start == 1, part.Count > 0 && end == all.Count, more, part);
    }
}
