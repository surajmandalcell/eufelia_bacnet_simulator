using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.FieldNode.Behaviors;
using Eufelia.FieldNode.Protocol;
using Eufelia.FieldNode.Simulation;

namespace Eufelia.FieldNode.Templates;

internal sealed class CompiledSite
{
    private const int ConstrainedBehaviorNodes = 65_536;
    private readonly bool _constrained;
    private int _behaviorNodes;
    public SiteTemplate Template { get; }
    public bool Custom { get; private set; }
    public Controller[] Controllers { get; }
    public int TrendCapacity { get; }
    public Dictionary<uint, Station> Stations { get; } = [];
    public Dictionary<(ushort?, byte), Controller> Routes { get; } = [];
    public int ParallelWorkers => Controllers.Length >= 64 ? Environment.ProcessorCount : 1;
    private readonly Station[] _stations;
    private readonly Sample[] _samples;
    private readonly Action<int> _scan;
    private double _elapsed, _dt;
    private DateTime _now;

    internal static bool IsConstrained(long? heapBytes = null) =>
        (heapBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) <= (128L << 20);

    public CompiledSite(SiteTemplate template, Options options, bool custom) : this(template, options, custom, IsConstrained()) { }

    internal CompiledSite(SiteTemplate template, Options options, bool custom, bool constrained)
    {
        _constrained = constrained;
        Template = template;
        Custom = custom;
        Validate(template);
        var samples = new Dictionary<string, Sample>();
        Controllers = new Controller[template.Devices.Length];
        _stations = new Station[Controllers.Length];
        for (int i = 0; i < Controllers.Length; i++)
        {
            var d = template.Devices[i];
            var path = $"devices[{i}]";
            try
            {
                Profiles.Profile profile = d.ProfileId is uint native ? VendorCatalog.Resolve(native) :
                    new("custom", d.Id, d.Vendor, d.VendorName, d.Model, d.Firmware, _ => _ => { });
                if (profile.Vendor != d.Vendor) throw new ArgumentException("vendor does not match profileId");
                var node = Controllers[i] = new(profile with { Manufacturer = d.VendorName, Model = d.Model, Firmware = d.Firmware },
                    d.Id, d.Name, d.Network, d.Mac, options, d);
                if (node.Device.ObjectCount != d.Points.Length) throw new ArgumentException("profile points missing");
                Routes.Add((d.Network, d.Mac), node);
                var station = _stations[i] = new(node, d, new(d.Name, samples), template.Seed);
                Stations.Add(d.Id, station);
                foreach (var p in d.Points)
                {
                    var point = node.Device.FindByName(p.Key)!;
                    if (point.Id != new ObjectId(p.ObjectType, p.Instance!.Value) ||
                        point.Minimum > point.Maximum ||
                        p.Commandable is bool command && command != (point.Access == ObjectAccess.Commandable))
                        throw new ArgumentException($"profile object mismatch for {p.Key}");
                    if (d.ProfileId != null && point.Id.Type == ObjectType.AnalogOutput &&
                        (point.Minimum > 0 || point.Maximum < 100))
                        throw new ArgumentException($"{p.Key}: native actuator limits must permit 0 to 100 percent");
                    samples.Add(d.Name + "." + p.Key, new(point));
                }
            }
            catch (ArgumentException e) { throw new ArgumentException($"{path}: {e.Message}", e); }
        }
        TrendCapacity = constrained ? RollingTrendLog.SiteCapacity(Controllers) : RollingTrendLog.DefaultCapacity;
        _samples = [.. samples.Values];
        for (int i = 0; i < _stations.Length; i++)
        {
            var station = _stations[i];
            for (int j = 0; j < station.Definition.Points.Length; j++)
            {
                var p = station.Definition.Points[j];
                if (p.Behavior == null) continue;
                try { Install(station, p.Key, p.Behavior); }
                catch (ArgumentException ex) { throw new ArgumentException($"devices[{i}].points[{j}].behavior: {ex.Message}", ex); }
            }
        }
        _scan = i => _stations[i].Scan(_now, _elapsed, _dt);
    }

    private void Install(Station station, string key, BehaviorSpec behavior, bool constrained = false)
    {
        int limit = _constrained || constrained ? ConstrainedBehaviorNodes : int.MaxValue;
        _behaviorNodes += station.Install(key, behavior, limit - _behaviorNodes);
    }

    public void Change(uint id, string key, BehaviorSpec behavior, SimClock clock, bool constrained = false)
    {
        if (!Stations.TryGetValue(id, out var station)) throw new ArgumentException("deviceId: unknown device");
        Install(station, key, behavior, constrained);
        Custom = true;
        Scan(clock, 0);
    }

    public void Scan(SimClock clock, double dt)
    {
        foreach (var sample in _samples) sample.Capture();
        (_now, _elapsed, _dt) = (clock.Now, clock.Elapsed, dt);
        if (Controllers.Length >= 64) Parallel.For(0, Controllers.Length, _scan);
        else for (int i = 0; i < Controllers.Length; i++) _scan(i);
        clock.ActiveSchedulePhase = "Continuous";
        foreach (var station in _stations)
            if (station.ActivePhase != "Continuous") { clock.ActiveSchedulePhase = station.ActivePhase; break; }
    }

    private static void Validate(SiteTemplate site)
    {
        static bool Invalid(string? s) => string.IsNullOrWhiteSpace(s) || s.Length > 128 || s.Any(char.IsControl);
        if (Invalid(site.Id) || Invalid(site.Name)) throw new ArgumentException("id and name: provide 1–128 characters");
        if (site.Devices.Length is < 1 or > 4096) throw new ArgumentException("devices: provide 1–4096 controllers");
        HashSet<ushort> networks = [];
        foreach (var n in site.Networks ?? [])
            if (n == null || n.Number is 0 or 65535 || !networks.Add(n.Number) || Invalid(n.Name))
                throw new ArgumentException("networks: provide a name and unique number 1–65534");
        HashSet<uint> ids = [];
        HashSet<string> names = [];
        HashSet<(ushort?, byte)> addresses = [];
        int total = 0;
        for (var i = 0; i < site.Devices.Length; i++)
        {
            var d = site.Devices[i];
            var path = $"devices[{i}]";
            if (d == null) throw new ArgumentException($"{path}: expected device");
            if (d.Id >= ObjectId.MaxInstance || !ids.Add(d.Id)) throw new ArgumentException($"{path}.id: use a unique ID 0–4194302");
            if (Invalid(d.Name) || d.Name.Contains('.') || !names.Add(d.Name)) throw new ArgumentException($"{path}.name: use a unique name without dots");
            if (Invalid(d.Location) || Invalid(d.Model) || Invalid(d.VendorName) || Invalid(d.Firmware))
                throw new ArgumentException($"{path}: provide location, model, vendorName and firmware");
            if (d.SystemGroup is not ("Plant" or "Airside" or "Zones" or "Metering" or "Routing"))
                throw new ArgumentException($"{path}.systemGroup: unknown group");
            if (d.Network is 0 or 65535 || d.Network is ushort net && networks.Count > 0 && !networks.Contains(net))
                throw new ArgumentException($"{path}.network: use a declared network 1–65534");
            if (d.Network == null && d.Mac != 0 || !addresses.Add((d.Network, d.Mac)))
                throw new ArgumentException($"{path}.mac: use unique network/MAC pairs and only one local device with MAC 0");
            if (d.Points.Length is < 1 or > 1024 || (total += d.Points.Length) > 65536)
                throw new ArgumentException($"{path}.points: use 1–1024 points per device and at most 65536 per site");
            Dictionary<ObjectType, uint> counters = [];
            HashSet<ObjectId> objects = [];
            HashSet<string> keys = [];
            for (var j = 0; j < d.Points.Length; j++)
            {
                var p = d.Points[j];
                var key = $"{path}.points[{j}]";
                if (p == null || Invalid(p.Key) || !keys.Add(p.Key)) throw new ArgumentException($"{key}.key: provide unique point name");
                if (p.ObjectType is not (ObjectType.AnalogInput or ObjectType.AnalogOutput or ObjectType.AnalogValue
                    or ObjectType.BinaryInput or ObjectType.BinaryOutput or ObjectType.BinaryValue) && !p.ObjectType.IsMultiState())
                    throw new ArgumentException($"{key}.objectType: expected analog, binary or multi-state input, output or value");
                States(p, key);
                var instance = p.Instance ?? counters.GetValueOrDefault(p.ObjectType) + 1;
                counters[p.ObjectType] = Math.Max(instance, counters.GetValueOrDefault(p.ObjectType));
                if (instance >= ObjectId.MaxInstance || !objects.Add(new(p.ObjectType, instance)))
                    throw new ArgumentException($"{key}.instance: duplicate or out of range");
                if (p.Instance == null) d.Points[j] = p with { Instance = instance };
                if (!float.IsFinite(p.CovIncrement) || p.CovIncrement < 0) throw new ArgumentException($"{key}.covIncrement: use a nonnegative REAL");
                if (Math.Abs(p.Initial) > float.MaxValue || Math.Abs(p.Minimum ?? 0) > float.MaxValue ||
                    Math.Abs(p.Maximum ?? 0) > float.MaxValue || p.Minimum > p.Initial || p.Maximum < p.Initial ||
                    p.ObjectType is ObjectType.BinaryInput or ObjectType.BinaryOutput or ObjectType.BinaryValue && p.Initial is not (0 or 1))
                    throw new ArgumentException($"{key}.initial: outside point range");
            }
        }
    }

    private static void States(PointTemplate p, string key)
    {
        if (!p.ObjectType.IsMultiState())
        {
            if (p.NumberOfStates != null || p.StateText != null)
                throw new ArgumentException($"{key}.numberOfStates: only multi-state points have states");
            return;
        }
        if (p.States is < 1 or > 256) throw new ArgumentException($"{key}.numberOfStates: give 1-256 states, or name them in stateText");
        if (p.StateText is { } text && (text.Length != p.States || text.Any(s => s == null || s.Length > 128 || s.Any(char.IsControl))))
            throw new ArgumentException($"{key}.stateText: give one text of up to 128 characters for each of the {p.States} states");
        if (p.Minimum != null || p.Maximum != null || p.Units != Units.NoUnits)
            throw new ArgumentException($"{key}: a multi-state point has no units, minimum or maximum");
        if (p.Initial < 1 || p.Initial > p.States || p.Initial != Math.Floor(p.Initial))
            throw new ArgumentException($"{key}.initial: states count from 1, so give a whole number from 1 to {p.States}");
    }

    internal sealed class Station(Controller node, DeviceTemplate definition, BehaviorContext context, int? siteSeed = null)
    {
        public Controller Node => node;
        public DeviceTemplate Definition => definition;
        public string ActivePhase => context.Phase;
        private readonly Dictionary<string, int> _index = definition.Points.Select((p, i) => (p.Key, i)).ToDictionary(e => e.Key, e => e.i);
        private readonly Dictionary<BacnetObject, (BehaviorCompiler Compiler, Func<double> Run)> _programs = [];

        public PointTemplate Template(string key) => definition.Points[_index[key]];
        public BehaviorSpec? Behavior(string key) => Template(key).Behavior;
        public string Summary(BacnetObject p) => Behavior(p.Name) switch
        {
            { Kind: "schedule" } => "Schedule: " + _programs[p].Compiler.Phase,
            { Kind: "pid" } spec => "PID -> " + spec.PvRef,
            { Kind: "thermalZone" } => "Thermal zone",
            { Kind: "randomWalk" } => "Random walk",
            { } spec => char.ToUpperInvariant(spec.Kind[0]) + spec.Kind[1..],
            _ => definition.ProfileId != null ? "Controller logic" : "Manual"
        };

        public int Install(string key, BehaviorSpec spec, int freeNodes)
        {
            if (!_index.TryGetValue(key, out int i)) throw new ArgumentException("pointKey: unknown point");
            var point = node.Device.FindByName(key)!;
            // Reuse the old program's allowance, but keep it installed and charged until compilation succeeds.
            int previous = _programs.TryGetValue(point, out var old) ? old.Compiler.NodeCount : 0;
            var compiler = new BehaviorCompiler(context, point, freeNodes + previous, siteSeed, definition.Id);
            var executable = compiler.Compile(spec);
            _programs[point] = (compiler, executable);
            node.Scripted.Add(point);
            definition.Points[i] = definition.Points[i] with { Behavior = spec };
            return compiler.NodeCount - previous;
        }

        public void Scan(DateTime now, double elapsed, double dt)
        {
            node.Now = context.Now = now;
            context.T = elapsed;
            context.Dt = dt;
            context.Phase = "Continuous";
            context.Occupied = now.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday && now.Hour is >= 8 and < 18;
            if (dt > 0 && definition.ProfileId != null) node.Scan(node.Fault);
            foreach (var (point, program) in _programs)
            {
                node.Publish(point, program.Run());
                if (program.Compiler.Phase is { } phase && context.Phase == "Continuous")
                {
                    context.Phase = phase;
                    context.Occupied = phase == "Occupied";
                }
            }
        }
    }
}
