using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode.Offline;

internal static class ScenarioCommand
{
    public static int Run(string[] args) => ScenarioCli.Run(args, false);
}

internal static class YearCommand
{
    public static int Run(string[] args) => ScenarioCli.Run(args, true);
}

internal static class ScenarioCli
{
    private const string Usage = """
        offline scenario [--start yyyy-MM-dd] [--hours 24] [--trace new.jsonl]
        offline year [--year 2024] [--checkpoint new.json] [--through-month 12]
        offline year --resume saved.json [--workers 1] [--through-month 12]
        Both commands accept --zone UTC --seed 1 --devices 4 --workers 1 --step-seconds 60
          --weather normal|hot|cold --occupancy office|empty|full --fault none|bias|stuck|random
          --damper 0..100 --valve 0..100 --fan on|off
        Scenario compares the selected inputs with normal office operation. See scenario.md.
        """;

    public static int Run(string[] args, bool year)
    {
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); return 0; }
        try
        {
            Dictionary<string, string> flags = [];
            for (int i = 0; i < args.Length; i += 2)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 == args.Length ||
                    string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !flags.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException($"Expected a unique option and value near {args[i]}.");
            }
            string? Take(string key) => flags.Remove(key, out var value) ? value : null;
            int? Number(string key) => Take(key) is not string value ? null :
                int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n :
                throw new ArgumentException($"Expected an integer for {key}.");
            var workers = Number("--workers") ?? 1;
            var resume = year ? Take("--resume") : null;
            var saved = resume == null ? null : ScenarioBatch.Read(resume);
            var checkpoint = resume ?? (year ? Take("--checkpoint") : null);
            if (resume == null && checkpoint != null && File.Exists(checkpoint))
                throw new ArgumentException("Checkpoint exists. Use --resume or choose a new file.");
            var month = year ? Number("--through-month") ?? 12 : 12;
            if (month is < 1 or > 12) throw new ArgumentException("Use a month from 1 to 12.");
            var hours = year ? 0 : Number("--hours") ?? 24;
            if (!year && hours is < 1 or > 8784) throw new ArgumentException("Use 1–8784 hours.");
            var trace = year ? null : Take("--trace");
            var inputs = saved?.Inputs ?? new ScenarioInputs(
                year ? new DateOnly(Number("--year") ?? 2024, 1, 1) :
                    DateOnly.ParseExact(Take("--start") ?? "2024-07-15", "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Take("--zone") ?? "UTC", Number("--seed") ?? 1, Number("--devices") ?? 4,
                Number("--step-seconds") ?? 60, Take("--weather") ?? (year ? "normal" : "hot"),
                Take("--occupancy") ?? "office", Take("--fault") ?? "none", Number("--damper"), Number("--valve"),
                Take("--fan") switch { null or "on" => true, "off" => false, _ => throw new ArgumentException("Use --fan on or off.") });
            if (flags.Count > 0) throw new ArgumentException($"Unknown or incompatible option {flags.Keys.First()}.");
            if (year) RunYear(inputs, workers, month, saved, checkpoint);
            else Compare(inputs, workers, hours, trace);
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or UnauthorizedAccessException
            or JsonException or TimeZoneNotFoundException or InvalidTimeZoneException or NotSupportedException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static void Compare(ScenarioInputs inputs, int workers, int hours, string? trace)
    {
        var baseline = new ScenarioBatch(inputs with
        {
            Weather = "normal", Occupancy = "office", Fault = "none", Damper = null, Valve = null, Fan = true
        }, workers);
        var alternate = new ScenarioBatch(inputs, workers);
        var end = baseline.Model.Origin.AddHours(hours);
        if (TimeZoneInfo.ConvertTime(end.AddSeconds(-inputs.StepSeconds), baseline.Model.Zone).Year > 2154)
            throw new ArgumentException("Keep all scenario samples within BACnet years 1900–2154.");
        using var writer = trace == null ? null : new StreamWriter(new FileStream(trace, FileMode.CreateNew, FileAccess.Write));
        void Record(string run, ScenarioModel m) => writer!.WriteLine(JsonSerializer.Serialize(new
        {
            run, m.Local, m.OutdoorC, m.PlantKw, m.ElectricKw, devices = m.Samples.ToArray()
        }, TemplateJson.Options));
        baseline.RunTo(end, writer == null ? null : m => Record("baseline", m));
        alternate.RunTo(end, writer == null ? null : m => Record("alternate", m));
        Print(new
        {
            kind = "counterfactual", inputs, hours, baseline = baseline.Total, alternate = alternate.Total,
            deltaElectricKwh = alternate.Total.ElectricKwh - baseline.Total.ElectricKwh,
            deltaPersonHours = alternate.Total.PersonHours - baseline.Total.PersonHours
        });
    }

    private static void RunYear(ScenarioInputs inputs, int workers, int month, YearCheckpoint? saved, string? checkpoint)
    {
        var timer = Stopwatch.StartNew();
        var batch = new ScenarioBatch(inputs, workers, saved);
        var end = batch.Model.Midnight(inputs.Start.AddMonths(month));
        batch.RunTo(end, checkpoint: checkpoint);
        timer.Stop();
        using var process = Process.GetCurrentProcess();
        Print(new
        {
            kind = "simulated-year", inputs, throughMonth = month, nextUtc = end, batch.Total, batch.Months,
            elapsedMs = timer.Elapsed.TotalMilliseconds, peakWorkingSetBytes = process.PeakWorkingSet64,
            managedBytes = GC.GetTotalMemory(false), stepsThisRun = batch.Total.Steps - (saved?.Total.Steps ?? 0)
        });
    }

    private static void Print(object result) => Console.WriteLine(JsonSerializer.Serialize(result, TemplateJson.Pretty));
}
