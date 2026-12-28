using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode.Offline;

internal sealed record ScenarioInputs(DateOnly Start, string Zone = "UTC", int Seed = 1,
    int Devices = 4, int StepSeconds = 60, string Weather = "normal", string Occupancy = "office",
    string Fault = "none", int? Damper = null, int? Valve = null, bool Fan = true)
{
    public TimeZoneInfo Validate()
    {
        if (Start.Year is < 1900 or > 2154) throw new ArgumentException("Start year must be 1900–2154.");
        if (Devices is < 1 or > 48) throw new ArgumentException("Use 1–48 zone devices.");
        if (StepSeconds is not (1 or 5 or 10 or 15 or 30 or 60))
            throw new ArgumentException("Use a step of 1, 5, 10, 15, 30 or 60 seconds.");
        if (Weather is not ("normal" or "hot" or "cold")) throw new ArgumentException("Weather must be normal, hot or cold.");
        if (Occupancy is not ("office" or "empty" or "full")) throw new ArgumentException("Occupancy must be office, empty or full.");
        if (Fault is not ("none" or "bias" or "stuck" or "random")) throw new ArgumentException("Fault must be none, bias, stuck or random.");
        if (Damper is < 0 or > 100 || Valve is < 0 or > 100) throw new ArgumentException("Damper and valve must be 0–100 percent.");
        // Invariant globalization can disable automatic IANA to Windows conversion.
        var id = OperatingSystem.IsWindows() ? Zone switch
        {
            "America/New_York" => "Eastern Standard Time",
            "Europe/London" => "GMT Standard Time",
            "Asia/Kolkata" => "India Standard Time",
            _ => Zone
        } : Zone;
        return TimeZoneInfo.FindSystemTimeZoneById(id);
    }
}

internal enum SensorFault { None, Bias, Stuck }

internal readonly record struct ZoneSample(uint Device, int People, SensorFault Fault, double SensorC,
    double DamperPercent, double CoolingPercent, double HeatingPercent, double AirflowLps,
    double MixedC, double SupplyC, double RoomC, double RoomNetKw, double CoilKw, double FanKw,
    bool OccupancyChanged, bool FaultChanged)
{
    public static ZoneSample Initial(uint device) => new(device, 0, SensorFault.None, 23, 0, 0, 0, 0,
        23, 23, 23, 0, 0, 0, false, false);
}

internal sealed class ScenarioModel
{
    public const double MassKjPerK = 1800;
    public const double Cop = 3;
    public ScenarioInputs Inputs { get; }
    public TimeZoneInfo Zone { get; }
    public DateTimeOffset Origin { get; }
    public DateTimeOffset Next { get; private set; }
    public DateTimeOffset Local { get; private set; }
    public double OutdoorC { get; private set; }
    public double PlantKw { get; private set; }
    public double ElectricKw { get; private set; }
    public CompiledSite Site { get; }
    public SimClock Clock { get; } = new();
    public ReadOnlySpan<ZoneSample> Samples => _samples;
    private readonly ZoneSample[] _samples;
    private readonly ZonePoints[] _points;
    private readonly BacnetObject _schedule, _outdoor, _plant, _electric;
    private readonly ParallelOptions _parallel;
    private readonly Action<int> _step;
    private double _sun;
    private long _minute;

    public ScenarioModel(ScenarioInputs inputs, int workers = 1)
    {
        Inputs = inputs;
        Zone = inputs.Validate();
        Origin = Next = Midnight(inputs.Start);
        if (workers is < 1 or > 64) throw new ArgumentException("Use 1–64 workers.");
        _parallel = new() { MaxDegreeOfParallelism = workers };
        _step = StepZone;
        _samples = Enumerable.Range(1, inputs.Devices).Select(i => ZoneSample.Initial((uint)i)).ToArray();
        var devices = _samples.Select(z => ZonePoints.Template(z.Device)).Prepend(PlantTemplate()).ToArray();
        Site = new(new("scenario", "Offline building", devices, Seed: inputs.Seed),
            new Options { Start = inputs.Start.ToDateTime(default) }, true);
        _points = Site.Controllers.Skip(1).Select(c => new ZonePoints(c)).ToArray();
        var plant = Site.Controllers[0].Device;
        _schedule = plant.FindByName("Scheduled")!;
        _outdoor = plant.FindByName("Outdoor")!;
        _plant = plant.FindByName("ThermalDemand")!;
        _electric = plant.FindByName("ElectricDemand")!;
        Reset();
    }

    private static DeviceTemplate PlantTemplate() => new(0, "Plant",
    [
        new("Scheduled", ObjectType.BinaryInput, Behavior: new()
        {
            Kind = "schedule",
            Rules = [new("Occupied", [1,2,3,4,5], "08:00", "18:00", new() { Kind = "constant", Value = 1 })],
            Fallback = new() { Kind = "constant", Value = 0 }
        }),
        new("Outdoor", Units: Units.DegreesCelsius),
        new("ThermalDemand", Units: Units.Kilowatts),
        new("ElectricDemand", Units: Units.Kilowatts)
    ], SystemGroup: "Plant");

    private sealed class ZonePoints(Controller controller)
    {
        private readonly BacnetObject _room = controller.Device.FindByName("Room")!;
        private readonly BacnetObject _sensor = controller.Device.FindByName("Sensor")!;
        private readonly BacnetObject _air = controller.Device.FindByName("Airflow")!;
        private readonly BacnetObject _supply = controller.Device.FindByName("Supply")!;
        private readonly BacnetObject _people = controller.Device.FindByName("People")!;
        private readonly BacnetObject _damper = controller.Device.FindByName("Damper")!;
        private readonly BacnetObject _cool = controller.Device.FindByName("Cooling")!;
        private readonly BacnetObject _heat = controller.Device.FindByName("Heating")!;
        public static DeviceTemplate Template(uint id) => new(id, $"Zone{id}",
        [
            new("Room", Units: Units.DegreesCelsius, Initial: 23),
            new("Sensor", Units: Units.DegreesCelsius, Initial: 23),
            new("Airflow", Units: Units.LitersPerSecond),
            new("Supply", Units: Units.DegreesCelsius, Initial: 23),
            new("People"), new("Damper", Units: Units.Percent),
            new("Cooling", Units: Units.Percent), new("Heating", Units: Units.Percent)
        ], 4000, (byte)id);

        public void Publish(in ZoneSample z)
        {
            controller.Publish(_room, z.RoomC);
            controller.Publish(_sensor, z.SensorC);
            controller.Publish(_air, z.AirflowLps);
            controller.Publish(_supply, z.SupplyC);
            controller.Publish(_people, z.People);
            controller.Publish(_damper, z.DamperPercent);
            controller.Publish(_cool, z.CoolingPercent);
            controller.Publish(_heat, z.HeatingPercent);
        }
    }

    public DateTimeOffset Midnight(DateOnly date)
    {
        var local = date.ToDateTime(default);
        if (Zone.IsInvalidTime(local) || Zone.IsAmbiguousTime(local))
            throw new ArgumentException($"Choose an unambiguous midnight for {date:yyyy-MM-dd}.");
        return TimeZoneInfo.ConvertTimeToUtc(local, Zone);
    }

    public bool Step()
    {
        if (Clock.SpeedMultiplier == 0) return false;
        var dt = Inputs.StepSeconds;
        Local = TimeZoneInfo.ConvertTime(Next, Zone);
        Clock.SetBatchTime(Local.DateTime, (Next - Origin).TotalSeconds);
        Site.Scan(Clock, dt);
        _minute = Next.ToUnixTimeSeconds() / 60;
        var hour = Local.TimeOfDay.TotalHours;
        var length = DateTime.IsLeapYear(Local.Year) ? 366 : 365;
        var season = Math.Cos(Math.Tau * (Local.DayOfYear - 201 + hour / 24) / length);
        _sun = Math.Max(0, Math.Sin(Math.PI * (hour - 6) / 12));
        OutdoorC = 14 + 13 * season + 5 * Math.Cos(Math.Tau * (hour - 15) / 24)
            + (Inputs.Weather switch { "hot" => 7, "cold" => -7, _ => 0 });
        if (_parallel.MaxDegreeOfParallelism == 1)
            for (int i = 0; i < _samples.Length; i++) StepZone(i);
        else Parallel.For(0, _samples.Length, _parallel, _step);

        // No worker writes shared totals or emits events. Reduce in ascending device order.
        double fan = 0;
        PlantKw = 0;
        for (int i = 0; i < _samples.Length; i++)
        {
            ref readonly var z = ref _samples[i];
            _points[i].Publish(z);
            PlantKw += Math.Abs(z.CoilKw);
            fan += z.FanKw;
        }
        ElectricKw = PlantKw / Cop + fan;
        var plant = Site.Controllers[0];
        plant.Publish(_outdoor, OutdoorC);
        plant.Publish(_plant, PlantKw);
        plant.Publish(_electric, ElectricKw);
        Next = Next.AddSeconds(dt);
        return true;
    }

    private void StepZone(int index)
    {
        var old = _samples[index];
        var id = old.Device;
        double Draw(uint channel, long tick) => SiteRandom.Sample(Inputs.Seed, id, channel, tick);
        var people = Inputs.Occupancy switch
        {
            "full" => 8,
            "office" when _schedule.PresentValue == 1 => 2 + (int)(7 * Draw(1, _minute / 30)),
            _ => 0
        };
        var fault = Inputs.Fault switch
        {
            "bias" => SensorFault.Bias,
            "stuck" => SensorFault.Stuck,
            "random" => Draw(2, _minute / 60) switch
            {
                < .04 => SensorFault.Bias, < .08 => SensorFault.Stuck, _ => SensorFault.None
            },
            _ => SensorFault.None
        };
        var sensor = fault == SensorFault.Stuck ? old.SensorC :
            old.RoomC + .2 * (Draw(3, _minute) - .5) + (fault == SensorFault.Bias ? 4 : 0);
        var dt = Inputs.StepSeconds;
        var occupied = people > 0;
        var demand = Math.Clamp((sensor - (occupied ? 23 : 27)) * 35, 0, 100)
            - Math.Clamp(((occupied ? 21 : 16) - sensor) * 35, 0, 100);
        var valveTarget = Inputs.Valve ?? demand;
        var damperTarget = Inputs.Damper ?? Math.Max(occupied ? 20 : 0, Math.Abs(valveTarget));
        var damper = double.Lerp(old.DamperPercent, damperTarget, 1 - Math.Exp(-dt / 90.0));
        var flow = Inputs.Fan && damper >= .1 ? 3.5 * damper : 0;
        // A single signed stroke prevents simultaneous cooling and heating. Airflow proves the fan.
        var valve = flow == 0 ? 0 : double.Lerp(old.CoolingPercent - old.HeatingPercent, valveTarget,
            1 - Math.Exp(-dt / 120.0));
        var cooling = Math.Max(0, valve);
        var heating = Math.Max(0, -valve);
        var mixed = double.Lerp(old.RoomC, OutdoorC, .2);
        var supply = mixed - .01 * cooling * Math.Max(0, mixed - 11)
            + .01 * heating * Math.Max(0, 37 - mixed);
        var coil = .0012 * flow * (supply - mixed);
        var net = .12 * (OutdoorC - old.RoomC) + .2 + .1 * people + .5 * _sun
            + .0012 * flow * (supply - old.RoomC);
        var room = old.RoomC + net * dt / MassKjPerK;
        var fraction = flow / 350;
        var fan = .35 * fraction * fraction * fraction;
        _samples[index] = new(id, people, fault, sensor, damper, cooling, heating, flow, mixed, supply,
            room, net, coil, fan, people != old.People, fault != old.Fault);
    }

    public void Seek(long step)
    {
        if (step < 0 || step > 366L * 86400 / Inputs.StepSeconds) throw new ArgumentOutOfRangeException(nameof(step));
        var paused = Clock.SpeedMultiplier == 0;
        Clock.Apply(new(Paused: false));
        Reset();
        for (long i = 0; i < step; i++) Step();
        if (paused) Clock.Apply(new(Paused: true));
    }

    public void Reset()
    {
        Next = Origin;
        OutdoorC = PlantKw = ElectricKw = 0;
        Local = TimeZoneInfo.ConvertTime(Origin, Zone);
        Clock.SetBatchTime(Local.DateTime, 0);
        Site.Scan(Clock, 0);
        Site.Controllers[0].Publish(_outdoor, 0);
        Site.Controllers[0].Publish(_plant, 0);
        Site.Controllers[0].Publish(_electric, 0);
        for (int i = 0; i < _samples.Length; i++)
        {
            _samples[i] = ZoneSample.Initial((uint)i + 1);
            _points[i].Publish(_samples[i]);
        }
    }

    internal void Restore(DateTimeOffset next, ZoneSample[] samples)
    {
        Next = next;
        samples.CopyTo(_samples, 0);
    }
}
