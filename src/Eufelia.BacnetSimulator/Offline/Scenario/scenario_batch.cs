using System.Text.Json;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode.Offline;

internal sealed record ScenarioTotals
{
    public long Steps { get; set; }
    public double Hours { get; set; }
    public double ElectricKwh { get; set; }
    public double ThermalKwh { get; set; }
    public double PeakKw { get; set; }
    public double PersonHours { get; set; }
    public double FaultDeviceHours { get; set; }
    public long Events { get; set; }
    public double MinimumRoomC { get; set; }
    public double MaximumRoomC { get; set; }
    public double MeanOutdoorC { get; set; }

    public void Add(ScenarioModel model)
    {
        var hours = model.Inputs.StepSeconds / 3600.0;
        if (Steps == 0) MinimumRoomC = MaximumRoomC = model.Samples[0].RoomC;
        Steps++;
        Hours = Steps * (long)model.Inputs.StepSeconds / 3600.0;
        ElectricKwh += model.ElectricKw * hours;
        ThermalKwh += model.PlantKw * hours;
        PeakKw = Math.Max(PeakKw, model.ElectricKw);
        MeanOutdoorC += (model.OutdoorC - MeanOutdoorC) / Steps;
        foreach (ref readonly var z in model.Samples)
        {
            PersonHours += z.People * hours;
            if (z.Fault != SensorFault.None) FaultDeviceHours += hours;
            if (z.FaultChanged) Events++;
            if (z.OccupancyChanged) Events++;
            MinimumRoomC = Math.Min(MinimumRoomC, z.RoomC);
            MaximumRoomC = Math.Max(MaximumRoomC, z.RoomC);
        }
    }
}

internal sealed record YearCheckpoint(int Version, ScenarioInputs Inputs, DateTimeOffset NextUtc,
    ZoneSample[] Devices, ScenarioTotals Total, ScenarioTotals[] Months);

internal sealed class ScenarioBatch
{
    public ScenarioModel Model { get; }
    public ScenarioTotals Total { get; }
    public ScenarioTotals[] Months { get; }
    private bool _ownsCheckpoint;

    public ScenarioBatch(ScenarioInputs inputs, int workers, YearCheckpoint? saved = null)
    {
        Model = new(inputs, workers);
        Total = saved == null ? new() : saved.Total with { };
        Months = saved == null ? Enumerable.Range(1, 12).Select(_ => new ScenarioTotals()).ToArray()
            : saved.Months.Select(m => m with { }).ToArray();
        if (saved != null)
        {
            Model.Restore(saved.NextUtc, saved.Devices);
            _ownsCheckpoint = true;
        }
    }

    public void RunTo(DateTimeOffset end, Action<ScenarioModel>? trace = null, string? checkpoint = null)
    {
        var interval = end - Model.Next;
        if (interval < TimeSpan.Zero || interval.Ticks % TimeSpan.FromSeconds(Model.Inputs.StepSeconds).Ticks != 0)
            throw new ArgumentException("End must be on a step boundary at or after the next sample.");
        while (Model.Next < end && Model.Step())
        {
            Total.Add(Model);
            Months[Model.Local.Month - 1].Add(Model);
            trace?.Invoke(Model);
            if (checkpoint != null && (Model.Next == end ||
                TimeZoneInfo.ConvertTime(Model.Next, Model.Zone).Month != Model.Local.Month))
                Save(checkpoint);
        }
    }

    private void Save(string path)
    {
        var state = new YearCheckpoint(1, Model.Inputs, Model.Next, Model.Samples.ToArray(), Total, Months);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, state, TemplateJson.Options);
                file.Flush(true);
            }
            File.Move(temp, path, _ownsCheckpoint);
            _ownsCheckpoint = true;
        }
        finally { File.Delete(temp); }
    }

    public static YearCheckpoint Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 128 * 1024) throw new ArgumentException("Year checkpoint exceeds 128 KiB.");
        var saved = JsonSerializer.Deserialize<YearCheckpoint>(file, TemplateJson.Options)
            ?? throw new ArgumentException("Missing year checkpoint.");
        var inputs = saved.Inputs;
        var zone = inputs.Validate();
        var start = inputs.Start.ToDateTime(default);
        var origin = TimeZoneInfo.ConvertTimeToUtc(start, zone);
        if (saved.Version != 1 || start.DayOfYear != 1 || saved.Months.Length != 12 ||
            saved.Devices.Length != inputs.Devices || saved.NextUtc.Offset != TimeSpan.Zero ||
            saved.NextUtc < origin || saved.NextUtc > TimeZoneInfo.ConvertTimeToUtc(start.AddYears(1), zone) ||
            saved.Total.Steps is < 0 or > 32000000 ||
            origin.AddSeconds(saved.Total.Steps * inputs.StepSeconds) != saved.NextUtc ||
            saved.Months.Any(m => m == null || m.Steps < 0 || m.Steps > saved.Total.Steps) ||
            saved.Months.Sum(m => m.Steps) != saved.Total.Steps)
            throw new ArgumentException("Invalid year checkpoint calendar, device count or version.");
        for (int i = 0; i < saved.Devices.Length; i++)
        {
            var z = saved.Devices[i];
            if (z.Device != i + 1 || z.RoomC is < -100 or > 100 || z.SensorC is < -100 or > 100 ||
                z.People is < 0 or > 8 || !Enum.IsDefined(z.Fault) || z.DamperPercent is < 0 or > 100 ||
                z.CoolingPercent is < 0 or > 100 || z.HeatingPercent is < 0 or > 100 ||
                z.CoolingPercent * z.HeatingPercent != 0)
                throw new ArgumentException($"Invalid checkpoint state for device {i + 1}.");
        }
        return saved;
    }
}
