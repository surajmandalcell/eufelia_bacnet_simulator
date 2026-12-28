using System.Text.Json;

namespace Eufelia.FieldNode.Offline;

internal sealed record HistoryGrid(DateTimeOffset Start, int Hours, HistoryGrid.Channel[] Channels)
{
    internal sealed record Channel(string Point, string Unit, double?[] Values,
        int? FirstNonBinaryHour = null, int FirstUnitHour = 0)
    {
        public string UnitBefore(int end) => FirstUnitHour < end ? Unit : "";
    }
    public int Window => Math.Max(168, Hours / 5 / 168 * 168);
    public int Validation => Hours - 2 * Window;
    public int Test => Hours - Window;
    public DateTimeOffset At(int index) => Start.AddHours(index);

    // Enforce input limits before sorting, including rows later replaced by corrections.
    static IEnumerable<HistorySample> LimitedSamples(string file)
    {
        var points = new HashSet<string>(StringComparer.Ordinal);
        long first = long.MaxValue, last = 0;
        int rows = 0;
        foreach (var s in HistoryImport.Read(file))
        {
            long hour = s.Time.UtcTicks / TimeSpan.TicksPerHour;
            first = Math.Min(first, hour);
            last = Math.Max(last, hour);
            points.Add(s.Point);
            if (++rows > 10_000_000 || points.Count > 128 || last - first >= 43830 ||
                (last - first + 1) * points.Count > 2_000_000)
                throw new ArgumentException("Select at most 128 points, 43830 hours, 2 million point-hours and 10 million readings.");
            yield return s;
        }
    }

    static Channel Aggregate(HistoryIndex index, HistoryIndex.Series point, DateTimeOffset start, int hours)
    {
        var values = new double?[hours];
        int firstNonBinary = hours, firstUnit = hours;
        string unit = "";
        int bucket = -1, count = 0;
        double sum = 0;
        for (int i = 0; i < point.Count; i++)
        {
            var s = index.Read(point, i);
            if (s.Value is not double v || !double.IsFinite(v)) continue;
            if (Math.Abs(v) > float.MaxValue) throw new ArgumentException("Reading exceeds BACnet REAL range.");
            int hour = (int)((s.Time - start).Ticks / TimeSpan.TicksPerHour);
            // A binary signal can have a fractional hourly mean. Record its raw type before averaging.
            if (v is not (0 or 1)) firstNonBinary = Math.Min(firstNonBinary, hour);
            if (!string.IsNullOrWhiteSpace(s.Unit))
            {
                if (unit != "" && unit != s.Unit)
                    throw new ArgumentException("Convert each point to a single unit before learning.");
                unit = s.Unit;
                firstUnit = Math.Min(firstUnit, hour);
            }
            if (hour != bucket)
            {
                if (count > 0) values[bucket] = sum / count;
                bucket = hour;
                sum = 0;
                count = 0;
            }
            sum += v;
            count++;
        }
        if (count > 0) values[bucket] = sum / count;
        return new(point.Name, unit, values, firstNonBinary, firstUnit);
    }

    public static HistoryGrid Load(string file)
    {
        using var index = new HistoryIndex(LimitedSamples(file));
        var start = index.Start.AddTicks(-(index.Start.UtcTicks % TimeSpan.TicksPerHour));
        int hours = (int)((index.End - start).Ticks / TimeSpan.TicksPerHour) + 1;
        if (hours < 28 * 24) throw new ArgumentException("Provide at least 28 days of hourly history.");
        if (start.Year < 1900 || start.AddHours(hours - 1).Year > 2154)
            throw new ArgumentException("Use simulator dates from 1900 to 2154.");
        var channels = index.Points.OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => Aggregate(index, p, start, hours)).ToArray();
        var grid = new HistoryGrid(start, hours, channels);
        foreach (var channel in channels)
        {
            var x = channel.Values;
            if (x[..grid.Validation].Count(v => v.HasValue) < 168 ||
                x[grid.Validation..grid.Test].Count(v => v.HasValue) < 24 ||
                x[grid.Test..].Count(v => v.HasValue) < 24)
                throw new ArgumentException($"Point {channel.Point} needs 168 valid training hours and 24 each in validation and test.");
        }
        return grid;
    }
}

internal static class LearningCli
{
    public static int Execute(string[] args, string usage, string[] keys, Action<Dictionary<string, string>> run)
    {
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>();
            for (int i = 0; i < args.Length; i += 2)
                if (!keys.Contains(args[i]) || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    || !options.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException(usage);
            if (!options.ContainsKey("--input") || !(options.ContainsKey("--out") || options.ContainsKey("--review")))
                throw new ArgumentException(usage);
            run(options);
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException or System.Xml.XmlException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    public static void Write(string file, object value)
    {
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(stream, value, Templates.TemplateJson.Options);
    }
}

internal struct Correlation
{
    private double _x, _y, _xx, _xy, _yy;
    public int Count { get; private set; }

    public void Add(double? x, double? y)
    {
        if (x is not double a || y is not double b) return;
        Count++;
        double dx = a - _x, dy = b - _y;
        _x += dx / Count;
        _y += dy / Count;
        _xx += dx * (a - _x);
        _xy += dx * (b - _y);
        _yy += dy * (b - _y);
    }

    public double? R => _xx > 0 && _yy > 0 ? Math.Clamp(_xy / Math.Sqrt(_xx * _yy), -1, 1) : null;
    public double Slope => _xx > 0 ? _xy / _xx : 0;

    public static Correlation Pair(double?[] x, double?[] y, int length, int lag = 0)
    {
        var result = new Correlation();
        for (int i = lag; i < length; i++) result.Add(x[i - lag], y[i]);
        return result;
    }
}
