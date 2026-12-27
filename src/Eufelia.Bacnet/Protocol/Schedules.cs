using System.Globalization;

namespace Eufelia.Core.Protocol;

/// <summary>A BACnet date. An empty part means "any". Month 13 means odd months and 14 even months. Day 32 means the last day.</summary>
public readonly record struct BacnetDate(int? Year, int? Month, int? Day, int? Weekday = null)
{
    private const byte Any = 255;

    public static BacnetDate From(DateTime t) => new(t.Year, t.Month, t.Day, IsoWeekday(t));
    /// <summary>Monday is 1 and Sunday is 7.</summary>
    public static int IsoWeekday(DateTime t) => t.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)t.DayOfWeek;

    public static BacnetDate Decode(ReadOnlySpan<byte> b)
    {
        if (b.Length != 4) throw new BacnetDecodeException("A date must have 4 bytes");
        return new(b[0] == Any ? null : 1900 + b[0], b[1] == Any ? null : b[1], b[2] == Any ? null : b[2], b[3] == Any ? null : b[3]);
    }

    public byte[] Encode() => [Year is { } y ? (byte)Math.Clamp(y - 1900, 0, 254) : Any, (byte)(Month ?? Any), (byte)(Day ?? Any), (byte)(Weekday ?? Any)];

    public bool Matches(DateTime t) => (Year is null || Year == t.Year) && MonthMatches(Month, t) && DayMatches(Day, t) && (Weekday is null || Weekday == IsoWeekday(t));

    internal static bool MonthMatches(int? month, DateTime t) => month switch { null => true, 13 => t.Month % 2 == 1, 14 => t.Month % 2 == 0, _ => month == t.Month };
    private static bool DayMatches(int? day, DateTime t) => day switch { null => true, 32 => t.Day == DateTime.DaysInMonth(t.Year, t.Month), 33 => t.Day % 2 == 1, 34 => t.Day % 2 == 0, _ => day == t.Day };

    /// <summary>A real calendar day, or null when a part is open.</summary>
    public DateOnly? Exact => Year is { } y && Month is >= 1 and <= 12 and var m && Day is { } d && d >= 1 && d <= DateTime.DaysInMonth(y, m) ? new DateOnly(y, m, d) : null;

    /// <summary>"2026-12-25", or with a star for each open part: "*-12-25".</summary>
    public override string ToString() => $"{(Year is { } y ? y.ToString("0000", CultureInfo.InvariantCulture) : "*")}-{(Month is { } m ? m.ToString("00", CultureInfo.InvariantCulture) : "*")}-{(Day is { } d ? d.ToString("00", CultureInfo.InvariantCulture) : "*")}";

    public static bool TryParse(string? text, out BacnetDate date)
    {
        date = default;
        if (text?.Split('-') is not [var y, var m, var d]) return false;
        if (!Part(y, 1900, 2154, out var year) || !Part(m, 1, 14, out var month) || !Part(d, 1, 34, out var day)) return false;
        if (year is not null && month is <= 12 && day is <= 31 && day > DateTime.DaysInMonth(year.Value, month.Value)) return false;
        date = new(year, month, day);
        return true;
    }

    private static bool Part(string text, int low, int high, out int? value)
    {
        value = null;
        if (text == "*") return true;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < low || n > high) return false;
        value = n;
        return true;
    }
}

/// <summary>Converts BACnet time fields to and from time of day.</summary>
public static class BacnetTime
{
    /// <summary>Open parts count as zero, because a schedule compares clock times.</summary>
    public static TimeSpan Decode(ReadOnlySpan<byte> b)
    {
        if (b.Length != 4) throw new BacnetDecodeException("A time must have 4 bytes");
        static int Part(byte v, int max) => v == 255 ? 0 : v <= max ? v : throw new BacnetDecodeException("Invalid time");
        return new TimeSpan(0, Part(b[0], 23), Part(b[1], 59), Part(b[2], 59), Part(b[3], 99) * 10);
    }

    public static byte[] Encode(TimeSpan t) => [(byte)t.Hours, (byte)t.Minutes, (byte)t.Seconds, (byte)(t.Milliseconds / 10)];
}

/// <summary>Start and end dates of a calendar interval.</summary>
public sealed record DateSpan(BacnetDate Start, BacnetDate End)
{
    public static readonly DateSpan Always = new(new(null, null, null), new(null, null, null));

    public bool Contains(DateTime t)
    {
        var day = DateOnly.FromDateTime(t);
        return (Start.Exact is not { } s || day >= s) && (End.Exact is not { } e || day <= e);
    }
}

/// <summary>One rule of a calendar: a date, a range of dates, or a pattern such as "every second Monday". Exactly one part is set.</summary>
public sealed record CalendarRule
{
    public BacnetDate? Date { get; init; }
    public DateSpan? Range { get; init; }
    /// <summary>Month 1 to 14, week of the month 1 to 6 (6 is the last 7 days), and weekday 1 to 7. 255 means any.</summary>
    public (byte Month, byte Week, byte Weekday)? Pattern { get; init; }

    public bool Matches(DateTime t)
    {
        if (Date is { } d) return d.Matches(t);
        if (Range is { } r) return r.Contains(t);
        if (Pattern is not { } p) return false;
        var last = DateTime.DaysInMonth(t.Year, t.Month);
        return BacnetDate.MonthMatches(p.Month == 255 ? null : p.Month, t) && (p.Weekday == 255 || p.Weekday == BacnetDate.IsoWeekday(t))
            && p.Week switch { 255 => true, 6 => t.Day > last - 7, >= 1 and <= 5 => (t.Day - 1) / 7 + 1 == p.Week, _ => false };
    }

    internal void Encode(BacnetWriter w)
    {
        if (Date is { } d) w.ContextBytes(0, d.Encode());
        else if (Range is { } r) w.Open(1).Date(r.Start).Date(r.End).Close(1);
        else if (Pattern is { } p) w.ContextBytes(2, [p.Month, p.Week, p.Weekday]);
    }

    internal static CalendarRule Decode(BacnetReader r)
    {
        if (r.NextIsContext(0)) return new() { Date = BacnetDate.Decode(r.ContextBytes(0)) };
        if (r.NextIsOpening(1))
        {
            r.Open(1);
            var span = r.DateSpan();
            r.Close(1);
            return new() { Range = span };
        }
        return r.ContextBytes(2) is [var month, var week, var day] ? new() { Pattern = (month, week, day) } : throw new BacnetDecodeException("A week pattern must have 3 bytes");
    }

    public static List<BacnetValue> ToValues(IEnumerable<CalendarRule> entries) => [.. entries.Select(e => { var w = new BacnetWriter(); e.Encode(w); return new BacnetValue(BacnetTag.Raw, w.ToArray()); })];

    public static List<CalendarRule> FromValues(IEnumerable<BacnetValue> values)
    {
        var r = Structured.Reader(values);
        var list = new List<CalendarRule>();
        while (!r.AtEnd) list.Add(Decode(r));
        return list;
    }

    public override string ToString() => Date is { } d ? d.ToString() : Range is { } r ? $"{r.Start} to {r.End}" : Pattern is { } p ? $"month {p.Month}, week {p.Week}, weekday {p.Weekday}" : "";
}

/// <summary>From this time of day, the schedule has this value. Null passes control to the next rule.</summary>
public readonly record struct ScheduleTime(TimeSpan Time, BacnetValue Value);

/// <summary>An exception from the weekly hours. It names its own days, or points to a calendar object.</summary>
public sealed record ScheduleException(CalendarRule? Entry, ObjectId? Calendar, IReadOnlyList<ScheduleTime> Times, uint Priority)
{
    public static List<BacnetValue> ToValues(IEnumerable<ScheduleException> events) => [.. events.Select(e =>
    {
        var w = new BacnetWriter();
        if (e.Calendar is { } c) w.Context(1, c);
        else { w.Open(0); e.Entry!.Encode(w); w.Close(0); }
        w.Open(2);
        Structured.Times(w, e.Times);
        w.Close(2).Context(3, e.Priority);
        return new BacnetValue(BacnetTag.Raw, w.ToArray());
    })];

    public static List<ScheduleException> FromValues(IEnumerable<BacnetValue> values)
    {
        var r = Structured.Reader(values);
        var list = new List<ScheduleException>();
        while (!r.AtEnd)
        {
            CalendarRule? entry = null;
            ObjectId? calendar = null;
            if (r.NextIsContext(1)) calendar = r.ContextObjectId(1);
            else { r.Open(0); entry = CalendarRule.Decode(r); r.Close(0); }
            r.Open(2);
            var times = Structured.TimesUntilClose(r, 2);
            list.Add(new(entry, calendar, times, r.ContextUnsigned(3)));
        }
        return list;
    }
}

/// <summary>A property of an object, here or in another device.</summary>
public sealed record PropertyTarget(ObjectId Object, PropertyId Property, uint? Index = null, uint? Device = null)
{
    public BacnetValue[] ToValues()
    {
        var w = new BacnetWriter().Context(0, Object).Context(1, (uint)Property);
        if (Index is { } i) w.Context(2, i);
        if (Device is { } d) w.Context(3, new ObjectId(ObjectType.Device, d));
        return [new(BacnetTag.Raw, w.ToArray())];
    }

    public static List<PropertyTarget> FromValues(IEnumerable<BacnetValue> values)
    {
        var r = Structured.Reader(values);
        var list = new List<PropertyTarget>();
        while (!r.AtEnd)
            list.Add(new(r.ContextObjectId(0), (PropertyId)r.ContextUnsigned(1), r.NextIsContext(2) ? r.ContextUnsigned(2) : null, r.NextIsContext(3) ? r.ContextObjectId(3).Instance : null));
        return list;
    }

    public override string ToString() => $"{(Device is { } d ? $"device {d} " : "")}{Object} {Property}";
}

/// <summary>Weekly hours: seven lists, Monday first.</summary>
public static class WeeklySchedule
{
    public static List<BacnetValue> ToValues(IReadOnlyList<IReadOnlyList<ScheduleTime>> week) => [.. week.Select(day =>
    {
        var w = new BacnetWriter().Open(0);
        Structured.Times(w, day);
        return new BacnetValue(BacnetTag.Raw, w.Close(0).ToArray());
    })];

    public static List<IReadOnlyList<ScheduleTime>> FromValues(IEnumerable<BacnetValue> values)
    {
        var r = Structured.Reader(values);
        var week = new List<IReadOnlyList<ScheduleTime>>();
        while (!r.AtEnd) { r.Open(0); week.Add(Structured.TimesUntilClose(r, 0)); }
        return week;
    }
}

internal static class Structured
{
    /// <summary>A reader over values that arrived as separate raw pieces.</summary>
    public static BacnetReader Reader(IEnumerable<BacnetValue> values) => new(new BacnetWriter().Values(values).ToArray());

    public static BacnetWriter Date(this BacnetWriter w, BacnetDate d) => w.Value(new(BacnetTag.Date, d.Encode()));
    public static BacnetWriter Time(this BacnetWriter w, TimeSpan t) => w.Value(new(BacnetTag.Time, BacnetTime.Encode(t)));

    public static BacnetDate Date(this BacnetReader r) => r.Value() is { Tag: BacnetTag.Date, Value: byte[] b } ? BacnetDate.Decode(b) : throw new BacnetDecodeException("Expected a date");
    public static TimeSpan Time(this BacnetReader r) => r.Value() is { Tag: BacnetTag.Time, Value: byte[] b } ? BacnetTime.Decode(b) : throw new BacnetDecodeException("Expected a time");
    public static DateSpan DateSpan(this BacnetReader r) => new(r.Date(), r.Date());

    /// <summary>A moment, or null when a part of the date is open.</summary>
    public static DateTime? DateTime(this BacnetReader r) => (r.Date().Exact, r.Time()) is ({ } day, var time) ? day.ToDateTime(TimeOnly.FromTimeSpan(time)) : null;
    public static BacnetWriter DateTime(this BacnetWriter w, DateTime t) => w.Date(BacnetDate.From(t)).Time(t.TimeOfDay);

    public static void Times(BacnetWriter w, IEnumerable<ScheduleTime> times) { foreach (var t in times) w.Time(t.Time).Value(t.Value); }

    public static List<ScheduleTime> TimesUntilClose(BacnetReader r, byte tag)
    {
        var list = new List<ScheduleTime>();
        while (!r.NextIsClosing(tag)) list.Add(new(r.Time(), r.Value()));
        r.Close(tag);
        return list;
    }
}
