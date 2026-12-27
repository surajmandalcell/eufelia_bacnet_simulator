using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.FieldNode.Protocol;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode;

internal sealed class Controller
{
    private readonly Action<string> _step;
    private readonly Dictionary<ObjectType, uint> _instances = [];
    private readonly Dictionary<ObjectId, Dictionary<PropertyId, Func<BacnetValue>>> _properties = [];
    private readonly HashSet<BacnetObject> _externalDefaults = [];
    private readonly Dictionary<string, PointTemplate>? _definitions;
    private long _seconds;

    public Profiles.Profile Profile { get; }
    public BacnetDevice Device { get; }
    public ushort? Network { get; }
    public byte Mac { get; }
    public DateTime Now { get; set; }
    /// <summary>The fault this controller shows now. Change it with <see cref="FieldServer.SetFault"/>.</summary>
    public string Fault { get; set; } = "none";
    public double Outside => 31 + 3 * Math.Sin(_seconds / 180.0);
    public HashSet<BacnetObject> Scripted { get; } = [];
    public double Bias { get; private set; }

    public Controller(Profiles.Profile profile, uint id, string name, ushort? network, byte mac, Options options,
        DeviceTemplate? definition = null)
    {
        (Profile, Network, Mac) = (profile, network, mac);
        Now = options.Start ?? DateTime.Now;
        Device = new(id, name)
        {
            Description = $"Simulated {profile.Model} for training", Location = definition?.Location ?? "Eufelia simulated lab",
            Model = profile.Model, MaxApdu = options.MaxApdu, SendsSegments = true
        };
        _definitions = definition?.Points.ToDictionary(p => p.Key);
        _step = profile.Configure(this);
        if (definition != null)
        {
            foreach (var p in definition.Points)
            {
                if (Device.FindByName(p.Key) != null) continue;
                var command = p.Commandable ?? p.ObjectType is ObjectType.AnalogOutput or ObjectType.BinaryOutput
                    or ObjectType.AnalogValue or ObjectType.BinaryValue or ObjectType.MultiStateOutput or ObjectType.MultiStateValue;
                var states = p.ObjectType.IsMultiState();
                Device.Add(new BacnetObject(p.ObjectType, p.Instance!.Value, p.Key,
                    command ? ObjectAccess.Commandable : ObjectAccess.ReadOnly, p.Initial)
                {
                    Units = p.Units, Description = $"Simulated {p.Key}", CovIncrement = states ? 0 : p.CovIncrement,
                    Minimum = states ? 1 : p.Minimum ?? double.NegativeInfinity,
                    Maximum = states ? p.States : p.Maximum ?? double.PositiveInfinity
                });
            }
        }
        _properties[Device.Id] = new()
        {
            [PropertyId.VendorName] = () => BacnetValue.Text(profile.Manufacturer),
            [PropertyId.VendorIdentifier] = () => BacnetValue.Unsigned(profile.Vendor),
            [PropertyId.FirmwareRevision] = () => BacnetValue.Text(profile.Firmware)
        };
        if (profile.Vendor == 8)
        {
            _properties[Device.Id][PropertyId.MaxMaster] = () => BacnetValue.Unsigned(options.MaxMaster);
            _properties[Device.Id][PropertyId.MaxInfoFrames] = () => BacnetValue.Unsigned(4);
        }
        if (profile.Vendor == 7)
            _properties[Device.Id][(PropertyId)5100] = () => BacnetValue.Text($"SIM-PXC-{id:D7}");
        if (profile.Vendor == 5)
            foreach (var input in Device.Objects.Where(o => o.Id.Type == ObjectType.AnalogInput))
                _properties[input.Id] = new()
                {
                    [(PropertyId)512] = () => BacnetValue.Enum(input.InAlarm ? 1u : 0u),
                    [(PropertyId)913] = () => BacnetValue.Bool(false),
                    [(PropertyId)1433] = () => BacnetValue.Real(input.PresentValue),
                    [(PropertyId)2390] = () => BacnetValue.Text(input.Name),
                    [(PropertyId)3645] = () => BacnetValue.Unsigned(input.Id.Instance)
                };
        if (definition == null) Tick(options.Fault);
    }

    public void Tick(string fault)
    {
        Now = Now.AddSeconds(1);
        Scan(fault);
    }

    public void Scan(string fault)
    {
        _seconds++;
        Bias = fault == "sensor-drift" ? Math.Min(6, Bias + .03) : 0;
        _step(fault);
    }

    public void Coils(BacnetObject cooling, BacnetObject heating, double demand, string fault)
    {
        Drive(cooling, fault == "fighting-coils" ? 85 : Math.Clamp(demand, 0, 100));
        Drive(heating, fault == "fighting-coils" ? 65 : Math.Clamp(-demand, 0, 100));
    }

    // The controller normally drives priority 16. An explicit network command
    // at that same level owns it until relinquished.
    public void Drive(BacnetObject point, double value)
    {
        if (!Scripted.Contains(point)) Publish(point, value);
    }

    public void Publish(BacnetObject point, double value)
    {
        if (point.Id.Type.IsMultiState()) value = Math.Round(value, MidpointRounding.AwayFromZero);
        if (!_externalDefaults.Contains(point) && double.IsFinite(value) && Math.Abs(value) <= float.MaxValue)
            point.Update(point.IsBinary ? value >= .5 ? 1 : 0 : Math.Clamp(value, point.Minimum, point.Maximum));
    }

    /// <summary>A controller has a Fault.* input for every fault its equipment can show. All of them can show a network fault.</summary>
    public bool Supports(string fault) => fault == "none" || FaultScenarios.OnWire(fault) || Device.FindByName("Fault." + fault) != null;

    private string[]? StateText(BacnetObject point) => _definitions?.GetValueOrDefault(point.Name)?.StateText;

    /// <summary>True while a network write owns priority 16 of this point.</summary>
    public bool HoldsDefault(BacnetObject point) => _externalDefaults.Contains(point);

    public void Write(WritePropertyRequest request)
    {
        if (request.Index != null) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        var point = Device.Find(request.Object);
        if (point == null)
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.WriteAccessDenied);
        if (point.Id.Type.IsMultiState()) request = MultiState.Decode(point, StateText(point), request);
        point.Write(request);
        if (request.Property == PropertyId.PresentValue && request.Priority is 16 or null && point.Access == ObjectAccess.Commandable)
        {
            if (request.Values[0].IsNull) _externalDefaults.Remove(point);
            else _externalDefaults.Add(point);
        }
    }

    public BacnetObject Input(string name, double value, Units units = Units.DegreesCelsius) =>
        Add(ObjectType.AnalogInput, name, value, units, false);
    public BacnetObject Output(string name) => Add(ObjectType.AnalogOutput, name, 0, Units.Percent, true, 0, 100);
    public BacnetObject Setpoint(string name, double value, Units units = Units.DegreesCelsius) =>
        Add(ObjectType.AnalogValue, name, value, units, true, 0, units == Units.LitersPerSecond ? 350 : 40);
    public BacnetObject Binary(string name, bool command = false) =>
        Add(command ? ObjectType.BinaryValue : ObjectType.BinaryInput, name, command ? 1 : 0, Units.NoUnits, command, 0, 1);

    private BacnetObject Add(ObjectType type, string name, double value, Units units, bool command,
        double min = double.NegativeInfinity, double max = double.PositiveInfinity)
    {
        var number = _instances[type] = _instances.GetValueOrDefault(type) + 1;
        var spec = _definitions?.GetValueOrDefault(name);
        if (spec != null)
        {
            value = spec.Initial;
            units = spec.Units;
            min = spec.Minimum ?? min;
            max = spec.Maximum ?? max;
        }
        return Device.Add(new BacnetObject(type, number, name, command ? ObjectAccess.Commandable : ObjectAccess.ReadOnly, value)
        {
            Description = $"Simulated {name}", Units = units, Minimum = min, Maximum = max,
            CovIncrement = spec?.CovIncrement ?? (units == Units.DegreesCelsius ? .01f : .1f)
        });
    }

    public List<BacnetValue> Read(ObjectId id, PropertyId property, uint? index)
    {
        if (id.Type.IsMultiState() && Device.Find(id) is { } point) return MultiState.Read(point, StateText(point), property, index);
        if (!_properties.TryGetValue(id, out var extras) || !extras.TryGetValue(property, out var read))
            return Device.Read(id, property, index);
        if (index != null) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        return [read()];
    }

    public ReadResult ReadMany(ReadSpec spec)
    {
        if (spec.Object.Type.IsMultiState() && Device.Find(spec.Object) is { } point)
            return MultiState.ReadMany(point, StateText(point), spec);
        var result = Device.ReadMany(spec);
        if (!_properties.TryGetValue(result.Object, out var extras)) return result;
        var properties = result.Properties;
        if (spec.Properties.Any(p => p.Property is PropertyId.All or PropertyId.Optional))
            foreach (var key in extras.Keys)
                if ((key is PropertyId.MaxMaster or PropertyId.MaxInfoFrames || (uint)key >= 512) && !properties.Any(p => p.Property == key))
                    properties.Add(new(key, null, null, null));
        for (int i = 0; i < properties.Count; i++)
        {
            var p = properties[i];
            if (extras.TryGetValue(p.Property, out var read))
                properties[i] = p.Index == null ? new(p.Property, null, [read()], null)
                    : new(p.Property, p.Index, null, (ErrorClass.Property, ErrorCode.PropertyIsNotAnArray));
        }
        return result;
    }
}
