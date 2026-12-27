using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using static Eufelia.Core.Protocol.ObjectType;
using static Eufelia.Core.Protocol.Units;

namespace Eufelia.FieldNode.Templates;

internal static class Presets
{
    public const string Lab = "lab-10-vendors", Office = "office-3floor-50", Campus = "campus-250";
    public static readonly string[] Ids = [Lab, Office, Campus];

    public static SiteTemplate Get(string id, Options options) => id switch
    {
        Lab => Laboratory(options),
        Office => Scale(50),
        Campus => Scale(250),
        _ when id.StartsWith("scale:", StringComparison.Ordinal) && int.TryParse(id.AsSpan(6), out var size) => Scale(size),
        _ => throw new ArgumentException("presetId: unknown preset")
    };

    private static BehaviorSpec Constant(double value) => new() { Kind = "constant", Value = value };
    private static BehaviorSpec Formula(string formula) => new() { Kind = "expression", Formula = formula };
    private static BehaviorSpec Occupancy(int index)
    {
        var from = new TimeOnly(7, 0).AddMinutes(index % 13 * 7);
        var to = new TimeOnly(18, 0).AddMinutes(index % 11 * 5);
        return new()
        {
            Kind = "schedule",
            Rules =
            [
                new("Morning Warmup", [1,2,3,4,5], from.AddHours(-1).ToString("HH:mm"), from.ToString("HH:mm"), Constant(0)),
                new("Occupied", [1,2,3,4,5], from.ToString("HH:mm"), to.ToString("HH:mm"), Constant(1))
            ],
            Fallback = Constant(0)
        };
    }

    private static SiteTemplate Laboratory(Options options)
    {
        var devices = VendorCatalog.Create(options).Where(c => c.Network != 3001 || c.Mac <= options.MaxMaster)
            .Select(c => Native(c)).ToArray();
        return new(Lab, "Commissioning lab", devices, "Eight vendors, a plant router and two MS/TP stations.",
            [new(3000, "Controllers"), new(3001, "MS/TP")]);
    }

    private static DeviceTemplate Native(Controller c)
    {
        var d = c.Device;
        var (location, group, index) = c.Profile.Id switch
        {
            7001 => ("Roof", "Airside", 0), 8001 => ("Plant room", "Routing", 0),
            4231 => ("Chilled water return", "Plant", 0),
            5101 => ("101 East", "Zones", 0), 2401 => ("102 Southeast", "Zones", 1),
            3641 => ("103 North", "Zones", 6), 1701 => ("104 South", "Zones", 2),
            1001 => ("105 Southwest", "Zones", 3), 8002 => ("201 West", "Zones", 4),
            _ => ("202 Northwest", "Zones", 5)
        };
        var points = d.Objects.Select(p => new PointTemplate(p.Name, p.Id.Type, p.Id.Instance, p.Units,
            p.Access == ObjectAccess.Commandable ? p.Read(PropertyId.RelinquishDefault, null)[0].AsDouble()!.Value : p.PresentValue,
            p.Access == ObjectAccess.Commandable, double.IsFinite(p.Minimum) ? p.Minimum : null,
            double.IsFinite(p.Maximum) ? p.Maximum : null, p.CovIncrement,
            p.Id.Type == BinaryValue ? Occupancy(index) : null)).ToArray();
        return new(d.Instance, d.Name, points, c.Network, c.Mac, location, group, c.Profile.Vendor,
            c.Profile.Manufacturer, d.Model, c.Profile.Firmware, c.Profile.Id);
    }

    public static SiteTemplate Scale(int count)
    {
        if (count is < 50 or > 4096) throw new ArgumentException("scale: choose 50–4096 devices");
        List<DeviceTemplate> devices = [];
        List<NetworkTemplate> networks = [];
        for (int building = 0; devices.Count < count; building++)
        {
            var number = (ushort)(4000 + building);
            var buildingName = $"Building {building + 1}";
            networks.Add(new(number, buildingName));
            var stem = $"B{building + 1:D2}_";
            var available = Math.Min(50, count - devices.Count);
            for (int i = 0; i < available; i++)
            {
                var id = 10000u + (uint)devices.Count;
                var local = devices.Count == 0;
                var (key, group, location, points) = i switch
                {
                    0 => ("Router", "Routing", "Telecom", Router()),
                    1 => ("Weather", "Airside", "Roof", Weather(building)),
                    2 => ("Chiller", "Plant", "Basement", Plant()),
                    3 or 4 => ($"AHU{i - 2}", "Airside", "Mechanical", AirHandler(i)),
                    5 or 6 or 7 => (i == 5 ? "Electric" : i == 6 ? "Gas" : "ChilledWater", "Metering", "Utility", Meter(i)),
                    _ => ($"{(i % 7 == 0 ? "FCU" : "VAV")}{(i - 8) / 14 + 1}{(i - 8) % 14 + 1:D2}",
                        "Zones", $"Floor {(i - 8) / 14 + 1} · {Aspect(i)}", Zone(stem, i, devices.Count))
                };
                devices.Add(new(id, stem + key, points, local ? null : number, local ? (byte)0 : (byte)(i + 1),
                    $"{buildingName} / {location}", group, Model: key));
            }
        }
        var office = count == 50;
        return new(office ? Office : count == 250 ? Campus : $"scale:{count}",
            office ? "Three-floor office" : $"Campus · {count} controllers", devices.ToArray(),
            "Simulated central plants, air handlers, terminal zones, weather and utility meters.", networks.ToArray());
    }

    private static string Aspect(int i) => (i % 4) switch { 0 => "East", 1 => "South", 2 => "West", _ => "North" };
    private static PointTemplate Input(string key, Units units, BehaviorSpec behavior, double initial = 0) =>
        new(key, Units: units, Behavior: behavior, Initial: initial);
    private static PointTemplate Output(string key, string pv, string sp) =>
        new(key, AnalogOutput, Units: Percent, Minimum: 0, Maximum: 100, Behavior: new()
        { Kind = "pid", PvRef = pv, SpRef = sp, Kp = 16, Ki = .05, Kd = .2 });
    private static PointTemplate Setpoint(string key, double value) =>
        new(key, AnalogValue, Units: DegreesCelsius, Initial: value, Minimum: 4, Maximum: 40, Behavior: Constant(value));
    private static BehaviorSpec Daily(double min, double max, double peak) =>
        new() { Kind = "diurnal", Min = min, Max = max, PeakHour = peak };

    private static PointTemplate[] Router() =>
    [
        Input("Uptime", NoUnits, Formula("t")), new("Online", BinaryInput, Behavior: Constant(1))
    ];
    private static PointTemplate[] Weather(int building) =>
    [
        Input("Outdoor", DegreesCelsius, Daily(14 + building % 3, 31 + building % 5, 15), 22),
        Input("Humidity", PercentRelativeHumidity, Daily(38, 78, 5)),
        Input("Irradiance", WattsPerSquareMeter, Daily(0, 750, 12)),
        Input("Wind", NoUnits, new() { Kind = "randomWalk", Base = 3, Step = .1, Min = 0, Max = 15, Seed = building })
    ];
    private static PointTemplate[] Plant() =>
    [
        Input("SupplyTemp", DegreesCelsius, Formula("local(\"SupplyTemp\") + (13 - .09*local(\"Capacity\") - local(\"SupplyTemp\")) / 45"), 10),
        Setpoint("SupplySP", 7), Output("Capacity", "SupplyTemp", "SupplySP"),
        Input("ReturnTemp", DegreesCelsius, Daily(10, 15, 14)),
        Input("Power", Kilowatts, Formula("local(\"Capacity\") * 1.8"))
    ];
    private static PointTemplate[] AirHandler(int index) =>
    [
        Input("Supply", DegreesCelsius, Formula("local(\"Supply\") + (22 - .14*local(\"Valve\") - local(\"Supply\")) / 20"), 15),
        Setpoint("SupplySP", 12 + index * .5), Output("Valve", "Supply", "SupplySP"),
        new("Occupied", BinaryValue, Behavior: Occupancy(index)),
        Input("Pressure", Pascals, Formula("80 + 170 * local(\"Occupied\")"))
    ];
    private static PointTemplate[] Meter(int index) =>
    [
        Input("Demand", index == 6 ? CubicMetersPerHour : Kilowatts, Daily(index, index * 18, 8 + index)),
        Input("Total", index == 6 ? CubicMeters : KilowattHours, Formula("local(\"Total\") + dt * local(\"Demand\") / 3600"))
    ];
    private static PointTemplate[] Zone(string stem, int i, int profile)
    {
        var target = 22 + (i - 8) * .045 + profile / 50 * .001;
        var fanCoil = i % 7 == 0;
        var actuator = fanCoil ? "FanSpeed" : "Damper";
        return
        [
            new("Occupied", BinaryValue, Behavior: Occupancy(profile)),
            Input("ZoneTemp", DegreesCelsius, new()
            {
                Kind = "thermalZone", OutdoorRef = stem + "Weather.Outdoor", SupplyRef = "Supply",
                DamperRef = actuator, OccupancyRef = "Occupied", SolarGainKw = .15 + .12 * (i % 4),
                ThermalMass = 800 + profile % 42 * 15, ZoneOffsetC = .05 * (profile % 17), BaseLoadKw = .25 + .01 * (i % 8)
            }, 24 + profile * .001),
            Setpoint("CoolingSP", target), Setpoint("HeatingSP", target - 3),
            Output(actuator, "ZoneTemp", "CoolingSP"),
            Input("Supply", DegreesCelsius, Formula(fanCoil
                ? $"ref(\"{stem}Chiller.SupplyTemp\") + 6 + .12*local(\"Reheat\")"
                : $"ref(\"{stem}AHU{1 + i % 2}.Supply\") + .1*local(\"Reheat\")"), 15),
            new("Reheat", AnalogOutput, Units: Percent, Behavior: Formula("clamp((local(\"HeatingSP\") - local(\"ZoneTemp\"))*25,0,100)")),
            Input("Airflow", LitersPerSecond, Formula($"3.5*local(\"{actuator}\")")),
            Input("Humidity", PercentRelativeHumidity, Daily(40, 60, 6 + i % 4)),
            Input("CO2", (Units)96, Formula("420 + 60000 * local(\"Occupied\") / max(80,local(\"Airflow\"))")),
            Input("Load", Kilowatts, Formula(".0012*local(\"Airflow\")*(local(\"ZoneTemp\")-local(\"Supply\"))")),
            Input("WindowGain", WattsPerSquareMeter, Daily(0, 240 + i, 9 + i % 4 * 2)),
            Input("People", NoUnits, Formula($"local(\"Occupied\") * {3 + profile % 16}")),
            new("HighTemp", BinaryInput, Behavior: Formula("local(\"ZoneTemp\") > 28"))
        ];
    }
}
