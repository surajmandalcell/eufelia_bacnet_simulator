using System.Globalization;
using Eufelia.Core.Device;
using Eufelia.FieldNode.Protocol;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode.Behaviors;

internal sealed class Sample(BacnetObject point)
{
    public readonly BacnetObject Point = point;
    public double Value = point.PresentValue;
    public void Capture() => Value = Point.PresentValue;
}

internal sealed class BehaviorContext(string device, Dictionary<string, Sample> samples)
{
    public DateTime Now;
    public double T, Dt;
    public string Phase = "Continuous";
    public bool Occupied;
    public Func<double> Read(string? key, bool local = false)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("missing point reference");
        if (!samples.TryGetValue(device + "." + key, out var point) &&
            (local || !samples.TryGetValue(key, out point))) throw new ArgumentException($"unknown point '{key}'");
        return () => point.Value;
    }
}

internal sealed class BehaviorCompiler(BehaviorContext context, BacnetObject point, int nodeLimit,
    int? siteSeed = null, uint deviceId = 0)
{
    public string? Phase { get; private set; }
    public int NodeCount { get; private set; }

    private void ChargeNode()
    {
        if (++NodeCount > nodeLimit) throw new TemplateLimitException();
    }

    public Func<double> Compile(BehaviorSpec spec)
    {
        ChargeNode();
        static double Need(double? value, string key) =>
            value is double v && double.IsFinite(v) ? v : throw new ArgumentException($"provide finite {key}");
        static double Positive(double? value, string key) =>
            Need(value, key) > 0 ? value!.Value : throw new ArgumentException($"{key} must be positive");
        foreach (var value in new[] { spec.PhaseSeconds, spec.NoiseAmp, spec.PeakHour, spec.Ki, spec.Kd, spec.OutMin,
                     spec.OutMax, spec.SolarGainKw, spec.BaseLoadKw, spec.ZoneOffsetC })
            if (value.HasValue) Need(value, "parameters");

        switch (spec.Kind)
        {
            case "constant":
                var constant = Need(spec.Value, "value");
                if (constant < point.Minimum || constant > point.Maximum || Math.Abs(constant) > float.MaxValue ||
                    point.IsBinary && constant is not (0 or 1) ||
                    point.Id.Type.IsMultiState() && !point.IsState(constant)) throw new ArgumentException("value outside point range");
                return () => constant;
            case "sine":
                var center = Need(spec.Base, "base");
                var amplitude = Need(spec.Amplitude, "amplitude");
                var period = Positive(spec.PeriodSeconds, "periodSeconds");
                return () => center + amplitude * Math.Sin(Math.Tau * ((context.T + (spec.PhaseSeconds ?? 0)) / period));
            case "diurnal":
            case "randomWalk":
                var min = Need(spec.Min, "min");
                var max = Need(spec.Max, "max");
                if (min > max) throw new ArgumentException("min exceeds max");
                // Mix once during compilation, including nested schedules. Export keeps the original seed.
                int seed = spec.Seed ?? 1;
                if (siteSeed is int site)
                {
                    uint channel = ((uint)point.Id.Type << 22) | point.Id.Instance;
                    seed = (int)(SiteRandom.Sample(site, deviceId, channel, seed) * int.MaxValue);
                }
                var rng = new Random(seed);
                if (spec.Kind == "diurnal")
                {
                    if (spec.PeakHour is < 0 or >= 24 || spec.NoiseAmp < 0) throw new ArgumentException("invalid peakHour or noiseAmp");
                    return () => (min + max) / 2 + (max - min) / 2 *
                        Math.Cos(Math.Tau * (context.Now.TimeOfDay.TotalHours - (spec.PeakHour ?? 15)) / 24)
                        + (spec.NoiseAmp ?? 0) * (2 * rng.NextDouble() - 1);
                }
                double walk = Need(spec.Base, "base"), step = Need(spec.Step, "step");
                if (step < 0 || walk < min || walk > max) throw new ArgumentException("use nonnegative step and base within range");
                return () => context.Dt == 0 ? walk : walk = Math.Clamp(walk + (2 * rng.NextDouble() - 1) * step, min, max);
            case "ramp":
                var start = Need(spec.Start, "start");
                var end = Need(spec.End, "end");
                var duration = Positive(spec.DurationSeconds, "durationSeconds");
                return () => double.Lerp(start, end, spec.Loop == true ? context.T % duration / duration :
                    Math.Min(1, context.T / duration));
            case "pid":
                var pv = context.Read(spec.PvRef);
                var sp = context.Read(spec.SpRef);
                var kp = Need(spec.Kp, "kp");
                double lo = spec.OutMin ?? 0, hi = spec.OutMax ?? 100, integral = 0;
                if (hi <= lo) throw new ArgumentException("outMax must exceed outMin");
                double? previous = null;
                return () =>
                {
                    double error = (pv() - sp()) * (spec.ReverseActing == true ? -1 : 1);
                    var derivative = context.Dt > 0 ? (error - (previous ?? error)) / context.Dt : 0;
                    previous = error;
                    var delta = error * (spec.Ki ?? 0) * context.Dt;
                    var output = kp * error + integral + (spec.Kd ?? 0) * derivative;
                    if (point.OperatorCommand == null && !(output >= hi && delta > 0 || output <= lo && delta < 0))
                        integral = Math.Clamp(integral + delta, lo - hi, hi - lo);
                    return Math.Clamp(kp * error + integral + (spec.Kd ?? 0) * derivative, lo, hi);
                };
            case "thermalZone":
                var outside = context.Read(spec.OutdoorRef);
                var supply = context.Read(spec.SupplyRef);
                var damper = context.Read(spec.DamperRef);
                var occupancy = context.Read(spec.OccupancyRef);
                var mass = Positive(spec.ThermalMass ?? 1200, "thermalMass");
                return () =>
                {
                    var room = point.PresentValue;
                    var sunlight = Math.Max(0, Math.Sin(Math.PI * (context.Now.TimeOfDay.TotalHours - 6) / 12));
                    var flow = .004 * Math.Clamp(damper(), 0, 100);
                    var load = (spec.BaseLoadKw ?? .3) + .6 * occupancy() + (spec.SolarGainKw ?? .5) * sunlight;
                    var equilibrium = (.12 * (outside() + (spec.ZoneOffsetC ?? 0)) + flow * supply() + load) / (.12 + flow);
                    return double.Lerp(room, equilibrium, 1 - Math.Exp(-context.Dt * (.12 + flow) / mass));
                };
            case "expression":
                return new Formula(spec.Formula ?? spec.Expression ?? "", context, ChargeNode).Compile();
            case "schedule":
                if (spec.Rules is not { Length: > 0 and <= 128 } || spec.Fallback == null)
                    throw new ArgumentException("provide 1–128 rules and fallback");
                var rules = spec.Rules.Select((rule, index) =>
                {
                    try
                    {
                        if (rule == null || string.IsNullOrWhiteSpace(rule.Name) || rule.Days.Length == 0 ||
                            rule.Days.Any(d => d is < 0 or > 7)) throw new ArgumentException("provide name and days 0–6");
                        var from = Minutes(rule.From);
                        var to = rule.To == "24:00" ? 1440 : Minutes(rule.To);
                        if (from == to) throw new ArgumentException("empty time window");
                        var mask = rule.Days.Aggregate(0, (bits, day) => bits | 1 << (day % 7));
                        return (rule.Name, mask, from, to, run: Compile(rule.Behavior));
                    }
                    catch (ArgumentException e) { throw new ArgumentException($"rules[{index}]: {e.Message}"); }
                }).ToArray();
                var fallback = Compile(spec.Fallback);
                return () =>
                {
                    var minute = context.Now.Hour * 60 + context.Now.Minute;
                    var today = (int)context.Now.DayOfWeek;
                    foreach (var rule in rules)
                    {
                        bool wraps = rule.to < rule.from;
                        var day = wraps && minute < rule.to ? (today + 6) % 7 : today;
                        if ((rule.mask & 1 << day) == 0 || !(wraps ? minute >= rule.from || minute < rule.to :
                            minute >= rule.from && minute < rule.to)) continue;
                        Phase = rule.Name;
                        return rule.run();
                    }
                    Phase = today is 0 or 6 ? "Weekend" : "Night Setback";
                    return fallback();
                };
            default: throw new ArgumentException($"unknown behavior kind '{spec.Kind}'");
        }
    }

    private static int Minutes(string text) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.Hour * 60 + time.Minute : throw new ArgumentException("use HH:mm");
}
