using Eufelia.Core.Protocol;

namespace Eufelia.Core.Device;

/// <summary>Determines whether a point accepts direct or prioritized writes.</summary>
public enum ObjectAccess
{
    /// <summary>Present value cannot be written, for example a sensor.</summary>
    ReadOnly,
    /// <summary>Present value is written directly.</summary>
    Writable,
    /// <summary>Present value comes from the 16-level priority array.</summary>
    Commandable,
}

/// <summary>An analog or binary object. Values are held as double; binary objects use 0 and 1.</summary>
public sealed class BacnetObject
{
    /// <summary>Priority level used by the simulated controller logic. Operators override it with 1 to 15.</summary>
    public const int ControllerPriority = 16;

    private readonly Lock _gate = new();
    private readonly double?[]? _priorities;
    private double _value;
    private double _relinquishDefault;
    private volatile float _covIncrement = 0.1f;
    private volatile bool _inAlarm, _fault, _outOfService, _overridden;
    // The three changes that a person can acknowledge: to off-normal, to fault, and back to normal.
    private readonly bool[] _acknowledged = [true, true, true];
    private readonly DateTime?[] _changedAt = new DateTime?[3];

    public ObjectId Id { get; }
    public string Name { get; }
    public string Description { get; init; } = "";
    public Units Units { get; init; } = Units.NoUnits;
    public ObjectAccess Access { get; }
    public double Minimum { get; init; } = double.NegativeInfinity;
    public double Maximum { get; init; } = double.PositiveInfinity;
    public string ActiveText { get; init; } = "Active";
    public string InactiveText { get; init; } = "Inactive";
    public float CovIncrement { get => _covIncrement; init => _covIncrement = value; }

    public bool IsBinary => Id.Type is ObjectType.BinaryInput or ObjectType.BinaryOutput or ObjectType.BinaryValue;

    /// <summary>Raised after the present value or the status flags change, outside the object lock.</summary>
    public event Action<BacnetObject>? Changed;

    public BacnetObject(ObjectType type, uint instance, string name, ObjectAccess access = ObjectAccess.ReadOnly, double initial = 0)
    {
        Id = new(type, instance);
        Name = name;
        Access = access;
        if (access == ObjectAccess.Commandable) _priorities = new double?[16];
        _value = _relinquishDefault = initial;
    }

    public double PresentValue => Volatile.Read(ref _value);

    /// <summary>Highest-priority operator command (levels 1 to 15), or null when the controller is in charge.</summary>
    public double? OperatorCommand
    {
        get { lock (_gate) return FirstCommand(); }
    }

    public double?[] PrioritySnapshot() { lock (_gate) return _priorities is null ? new double?[16] : [.. _priorities]; }

    public bool InAlarm => _inAlarm;

    private EventState State => _fault ? EventState.Fault : _inAlarm ? EventState.OffNormal : EventState.Normal;

    /// <summary>The alarm of this object, or null when it is normal and everything was acknowledged.</summary>
    public EventSummary? Event()
    {
        lock (_gate) return State == EventState.Normal && _acknowledged.All(a => a) ? null : new(Id, State, [.. _acknowledged], [.. _changedAt], [3, 3, 7]);
    }

    public void Acknowledge(EventState state)
    {
        lock (_gate) _acknowledged[state switch { EventState.Normal => 2, EventState.Fault => 1, _ => 0 }] = true;
    }

    private double? FirstCommand()
    {
        if (_priorities is not null)
            for (var i = 0; i < ControllerPriority - 1; i++)
                if (_priorities[i].HasValue) return _priorities[i];
        return null;
    }

    // Publish the effective value on writes. High-frequency readers never scan the priority array.
    private void PublishCommand()
    {
        var command = FirstCommand();
        _overridden = command.HasValue;
        Volatile.Write(ref _value, command ?? _priorities![ControllerPriority - 1] ?? _relinquishDefault);
    }

    /// <summary>Value written by the device's own logic, not by the network.</summary>
    public void Update(double value)
    {
        if (!double.IsFinite(value)) return;
        lock (_gate)
        {
            if (_outOfService) return;
            var before = _value;
            if (_priorities is not null)
            {
                _priorities[ControllerPriority - 1] = value;
                if (_overridden) return;
            }
            Volatile.Write(ref _value, value);
            if (value == before) return;
        }
        Changed?.Invoke(this);
    }

    /// <param name="at">Clock of the device. Empty means the clock of this computer.</param>
    public void SetStatus(bool inAlarm, bool fault = false, DateTime? at = null)
    {
        lock (_gate)
        {
            if (_inAlarm == inAlarm && _fault == fault) return;
            (_inAlarm, _fault) = (inAlarm, fault);
            var change = fault ? 1 : inAlarm ? 0 : 2;
            (_acknowledged[change], _changedAt[change]) = (false, at ?? DateTime.Now);
        }
        Changed?.Invoke(this);
    }

    /// <summary>Writes or, with null, relinquishes one priority level.</summary>
    public void Command(double? value, int priority)
    {
        if (Access != ObjectAccess.Commandable) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.WriteAccessDenied);
        if (value is { } v) CheckRange(v);
        lock (_gate)
        {
            var before = _value;
            var overridden = _overridden;
            _priorities![priority - 1] = value;
            PublishCommand();
            if (_value == before && overridden == _overridden) return;
        }
        Changed?.Invoke(this);
    }

    private void CheckRange(double v)
    {
        if (!double.IsFinite(v) || v < Minimum || v > Maximum || (IsBinary && v is not (0 or 1)))
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ValueOutOfRange);
    }

    private BacnetValue Encode(double v) => IsBinary ? BacnetValue.Enum((uint)v) : BacnetValue.Real(v);

    public BacnetValue StatusFlags() => BacnetValue.Bits(_inAlarm, _fault, _overridden, _outOfService);

    internal (double Value, byte Flags) CovState()
    {
        lock (_gate)
            return (_value, (byte)((_inAlarm ? 1 : 0) | (_fault ? 2 : 0) | (_overridden ? 4 : 0) | (_outOfService ? 8 : 0)));
    }

    public IReadOnlyList<PropertyId> PropertyList()
    {
        var list = new List<PropertyId>
        {
            PropertyId.ObjectIdentifier, PropertyId.ObjectName, PropertyId.ObjectType, PropertyId.PresentValue,
            PropertyId.Description, PropertyId.StatusFlags, PropertyId.EventState, PropertyId.Reliability, PropertyId.OutOfService,
        };
        if (IsBinary) list.AddRange([PropertyId.ActiveText, PropertyId.InactiveText]);
        else list.AddRange([PropertyId.Units, PropertyId.CovIncrement]);
        if (IsBinary && Id.Type != ObjectType.BinaryValue) list.Add(PropertyId.Polarity);
        if (!IsBinary && double.IsFinite(Minimum)) list.Add(PropertyId.MinPresValue);
        if (!IsBinary && double.IsFinite(Maximum)) list.Add(PropertyId.MaxPresValue);
        if (Access == ObjectAccess.Commandable) list.AddRange([PropertyId.PriorityArray, PropertyId.RelinquishDefault]);
        return list;
    }

    public List<BacnetValue> Read(PropertyId property, uint? index)
    {
        if (property == PropertyId.PresentValue && index is null) return [Encode(PresentValue)];
        if (property == PropertyId.StatusFlags && index is null) return [StatusFlags()];
        if (!PropertyList().Contains(property)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.UnknownProperty);
        if (property == PropertyId.PriorityArray) return ReadPriorities(index);
        if (index is not null) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        return
        [
            property switch
            {
                PropertyId.ObjectIdentifier => BacnetValue.Object(Id),
                PropertyId.ObjectName => BacnetValue.Text(Name),
                PropertyId.ObjectType => BacnetValue.Enum((uint)Id.Type),
                PropertyId.PresentValue => Encode(PresentValue),
                PropertyId.Description => BacnetValue.Text(Description),
                PropertyId.StatusFlags => StatusFlags(),
                PropertyId.EventState => BacnetValue.Enum((uint)State),
                PropertyId.Reliability => BacnetValue.Enum(_fault ? 7u : 0u),
                PropertyId.OutOfService => BacnetValue.Bool(_outOfService),
                PropertyId.ActiveText => BacnetValue.Text(ActiveText),
                PropertyId.InactiveText => BacnetValue.Text(InactiveText),
                PropertyId.Polarity => BacnetValue.Enum(0),
                PropertyId.Units => BacnetValue.Enum((uint)Units),
                PropertyId.CovIncrement => BacnetValue.Real(_covIncrement),
                PropertyId.MinPresValue => BacnetValue.Real(Minimum),
                PropertyId.MaxPresValue => BacnetValue.Real(Maximum),
                PropertyId.RelinquishDefault => Encode(Volatile.Read(ref _relinquishDefault)),
                _ => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.UnknownProperty),
            },
        ];
    }

    private List<BacnetValue> ReadPriorities(uint? index)
    {
        var all = PrioritySnapshot().Select(p => p is { } v ? Encode(v) : BacnetValue.Null).ToList();
        return index switch
        {
            null => all,
            0 => [BacnetValue.Unsigned(16)],
            <= 16 => [all[(int)index - 1]],
            _ => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidArrayIndex),
        };
    }

    public void Write(WritePropertyRequest request)
    {
        if (request.Values.Count != 1) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidDataType);
        var value = request.Values[0];
        switch (request.Property)
        {
            case PropertyId.PresentValue when Access == ObjectAccess.Commandable:
                Command(value.IsNull ? null : Number(value), request.Priority ?? ControllerPriority);
                break;
            case PropertyId.PresentValue when Access == ObjectAccess.Writable || _outOfService:
                var number = Number(value);
                CheckRange(number);
                lock (_gate) Volatile.Write(ref _value, number);
                Changed?.Invoke(this);
                break;
            case PropertyId.OutOfService when value.Value is bool flag:
                lock (_gate) _outOfService = flag;
                Changed?.Invoke(this);
                break;
            case PropertyId.CovIncrement when !IsBinary && value.Value is float inc:
                if (!(inc >= 0)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ValueOutOfRange);
                _covIncrement = inc;
                break;
            case PropertyId.RelinquishDefault when Access == ObjectAccess.Commandable:
                var fallback = Number(value);
                CheckRange(fallback);
                lock (_gate)
                {
                    Volatile.Write(ref _relinquishDefault, fallback);
                    PublishCommand();
                }
                Changed?.Invoke(this);
                break;
            default:
                throw new BacnetErrorException(ErrorClass.Property,
                    PropertyList().Contains(request.Property) ? ErrorCode.WriteAccessDenied : ErrorCode.UnknownProperty);
        }
    }

    private double Number(BacnetValue value)
    {
        var ok = IsBinary ? value.Tag is BacnetTag.Enumerated : value.Tag is BacnetTag.Real or BacnetTag.Double;
        return ok ? value.AsDouble()!.Value : throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidDataType);
    }
}
