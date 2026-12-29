using System.Text.Json;
using Eufelia.Core.Protocol;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode.Offline;

internal static class SynthesizeCommand
{
    private const string Usage = "offline synthesize --input HISTORY " +
        "(--review PRIVATE.json | --out SITE.json [--map PRIVATE.json] [--report REPORT.json] " +
        "[--noise shared|per-point] [--seed INTEGER])";

    private sealed record Mapping(string Point, int Group, bool Ambiguous, string Basis, bool Occupancy);
    private sealed record Profile(double[] Level, bool[] Available, bool Binary, double Noise);

    public static int Run(string[] args) => LearningCli.Execute(args, Usage,
        ["--input", "--out", "--review", "--map", "--report", "--noise", "--seed"], options =>
        {
            var grid = HistoryGrid.Load(options["--input"]);
            if (options.TryGetValue("--review", out var review))
            {
                if (options.Count != 2) throw new ArgumentException(Usage);
                LearningCli.Write(review, Infer(grid));
                return;
            }
            var mapping = options.TryGetValue("--map", out var file) ? ReadMap(grid, file) : Infer(grid);
            string mode = options.GetValueOrDefault("--noise", "per-point");
            if (mode is not ("shared" or "per-point")) throw new ArgumentException(Usage);
            int? seed = options.TryGetValue("--seed", out var raw) ? int.Parse(raw) : null;
            if (mode == "per-point") seed ??= 1;
            var profiles = grid.Channels.Select(c => Fit(grid, c)).ToArray();
            var site = Generate(grid, mapping, profiles, mode, seed);
            var simulator = new CompiledSite(site, new Options(), true);
            var report = SyntheticComparison.Compare(grid, simulator, profiles.Select(p => p.Level).ToArray(), mode, seed);
            var output = options["--out"];
            var reportFile = options.GetValueOrDefault("--report", output + ".report.json");
            if (File.Exists(reportFile) || string.Equals(Path.GetFullPath(output), Path.GetFullPath(reportFile),
                StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a new report path distinct from the template.");
            LearningCli.Write(output, site);
            LearningCli.Write(reportFile, report);
        });

    private static Mapping[] ReadMap(HistoryGrid grid, string path)
    {
        if (new FileInfo(path).Length > 1_048_576) throw new ArgumentException("Mapping exceeds 1 MiB.");
        var map = TemplateJson.Parse<Mapping[]>(File.ReadAllText(path));
        if (map.Length != grid.Channels.Length || map.Any(m => m is null || m.Group is < 1 or > 128))
            throw new ArgumentException("Supply one mapping per point with group numbers from 1 to 128.");
        var rows = map.ToDictionary(m => m.Point);
        return grid.Channels.Select(c => rows.GetValueOrDefault(c.Point)
            ?? throw new ArgumentException("The mapping does not match the input points.")).ToArray();
    }

    private static Mapping[] Infer(HistoryGrid grid)
    {
        var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<Mapping>();
        int next = 0;
        foreach (var channel in grid.Channels)
        {
            string name = channel.Point;
            int cut = name.LastIndexOfAny(['.', ':', '/', '\\', ' ', '_']);
            bool occupancy = name.Contains("occup", StringComparison.OrdinalIgnoreCase);
            if (cut > 0)
            {
                string prefix = name[..cut];
                if (!groups.TryGetValue(prefix, out int group)) groups[prefix] = group = ++next;
                result.Add(new(name, group, false, "shared prefix", occupancy));
                continue;
            }
            double best = .8;
            int match = 0;
            for (int j = 0; j < result.Count; j++)
            {
                var pair = Correlation.Pair(channel.Values, grid.Channels[j].Values, grid.Test);
                if (pair.Count < 48 || pair.R is not double r || Math.Abs(r) <= best) continue;
                match = result[j].Group;
                best = Math.Abs(r);
            }
            result.Add(new(name, match == 0 ? ++next : match, true,
                match == 0 ? "no clear match" : "correlated readings", occupancy));
        }
        return result.ToArray();
    }

    private static Profile Fit(HistoryGrid grid, HistoryGrid.Channel channel)
    {
        var model = new HistoryModel(channel, grid.Test);
        var level = new double[168];
        var missing = new double[168];
        for (int slot = 0; slot < 168; slot++)
        {
            var time = grid.At(slot);
            int index = (int)time.DayOfWeek * 24 + time.Hour;
            int count = 0, gaps = 0;
            double total = 0;
            for (int i = slot; i < grid.Test; i += 168)
            {
                total += model.Normal(i);
                if (channel.Values[i] is null) gaps++;
                count++;
            }
            level[index] = Math.Clamp(total / count, -float.MaxValue, float.MaxValue);
            missing[index] = (double)gaps / count;
        }
        var available = Enumerable.Repeat(true, 168).ToArray();
        int gapHours = (int)Math.Round(missing.Sum());
        foreach (int i in Enumerable.Range(0, 168).OrderByDescending(i => missing[i]).Take(gapHours))
            available[i] = false;
        return new(level, available, model.Binary, model.Noise);
    }

    private static SiteTemplate Generate(HistoryGrid grid, Mapping[] mapping, Profile[] profiles, string mode, int? seed)
    {
        var devices = new List<DeviceTemplate>();
        foreach (var group in Enumerable.Range(0, mapping.Length).GroupBy(i => mapping[i].Group))
        {
            int id = devices.Count + 1;
            var points = new List<PointTemplate>();
            var sources = group.Where(j => mapping[j].Occupancy).ToArray();
            if (sources.Length == 0) sources = group.ToArray();
            var activity = new double[168];
            foreach (int j in sources)
            {
                var p = profiles[j];
                double lo = p.Level.Min(), range = p.Level.Max() - lo;
                for (int h = 0; h < activity.Length; h++)
                    activity[h] += p.Binary ? p.Level[h] : range > 0 ? (p.Level[h] - lo) / range : 0;
            }
            var occupied = activity.Select(v => v >= .5 * sources.Length).ToArray();
            points.Add(Flag("Occupied", occupied));
            foreach (int j in group)
            {
                var p = profiles[j];
                string key = $"P{j + 1:D3}";
                if (p.Binary) points.Add(Flag(key, p.Level.Select(v => v >= .5).ToArray()));
                else
                {
                    var behavior = Schedule(h => p.Noise == 0 ? Constant(p.Level[h]) : new BehaviorSpec
                    {
                        Kind = "diurnal", Min = p.Level[h], Max = p.Level[h], NoiseAmp = Math.Sqrt(3) * p.Noise,
                        // A site seed lets the compiler mix in the point ID. Shared mode
                        // instead varies just the controller and hour, as in the original export.
                        Seed = mode == "shared" && seed is int shared
                            ? (int)(SiteRandom.Sample(shared, (uint)id, 0, h) * int.MaxValue)
                            : 1000 * id + h
                    });
                    points.Add(new(key, Units: Unit(grid.Channels[j].UnitBefore(grid.Test)), Initial: p.Level[0], Behavior: behavior));
                }
                points.Add(Flag(key + "_available", p.Available));
            }
            devices.Add(new((uint)id, $"Equipment{id:D3}", points.ToArray(),
                Network: id == 1 ? null : (ushort)1, Mac: (byte)(id - 1)));
        }
        return new("synthetic", "Synthetic building", devices.ToArray(), "Simulated hourly schedules in UTC.",
            Seed: mode == "per-point" ? seed : null);
    }

    private static Units Unit(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "c" or "°c" or "degc" => Units.DegreesCelsius,
        "kw" => Units.Kilowatts, "kwh" => Units.KilowattHours, "%" => Units.Percent,
        "%rh" => Units.PercentRelativeHumidity, "pa" => Units.Pascals, "hz" => Units.Hertz,
        "l/s" => Units.LitersPerSecond, "m3/h" => Units.CubicMetersPerHour,
        _ => Enum.TryParse<Units>(raw, true, out var unit) && Enum.IsDefined(unit) ? unit : Units.NoUnits
    };

    private static BehaviorSpec Constant(double value) => new() { Kind = "constant", Value = value };

    private static PointTemplate Flag(string key, bool[] values) =>
        new(key, ObjectType.BinaryInput, Initial: values[0] ? 1 : 0,
            Behavior: Schedule(h => Constant(values[h] ? 1 : 0)));

    // Nested days stay below the simulator's 128-rule limit even for 168 different hourly values.
    private static BehaviorSpec Schedule(Func<int, BehaviorSpec> hour)
    {
        var days = new List<ScheduleRule>();
        for (int day = 0; day < 7; day++)
        {
            var rules = new List<ScheduleRule>();
            var fallback = hour(day * 24);
            for (int h = 1; h < 24; h++)
            {
                var state = hour(day * 24 + h);
                if (state != fallback)
                    rules.Add(new("Scheduled", [day], $"{h:D2}:00", $"{h + 1:D2}:00", state));
            }
            var behavior = rules.Count == 0 ? fallback :
                new BehaviorSpec { Kind = "schedule", Rules = rules.ToArray(), Fallback = fallback };
            days.Add(new("Scheduled", [day], "00:00", "24:00", behavior));
        }
        if (days.All(d => d.Behavior == days[0].Behavior)) return days[0].Behavior;
        return new() { Kind = "schedule", Rules = days.ToArray(), Fallback = Constant(0) };
    }
}
