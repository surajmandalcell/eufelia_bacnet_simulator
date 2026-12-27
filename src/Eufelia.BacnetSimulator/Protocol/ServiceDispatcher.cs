using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.FieldNode.Protocol;

/// <summary>One instance per controller. Pass the addressed APDU before decoding, under the FieldServer lock.</summary>
public sealed class ServiceDispatcher
{
    private const ErrorCode PasswordFailure = (ErrorCode)26, InvalidTimestamp = (ErrorCode)14, InvalidEventState = (ErrorCode)73;
    private readonly BacnetDevice _device;
    private readonly Controller? _controller;
    private readonly TimeProvider _clock;
    private readonly SegmentationAndApduGuard _guard;
    private readonly List<RollingTrendLog> _trends = [];
    private TimeSpan _offset;
    private long _changed;
    private TimeSpan _duration;
    private enum Mode { Enable, Disable, DisableInitiation }
    private Mode _mode;

    public ServiceDispatcher(BacnetDevice device, TimeProvider clock)
    {
        _device = device;
        _clock = clock;
        _guard = new(device.MaxApdu, device.SendsSegments, clock);
    }

    internal ServiceDispatcher(Controller controller) : this(controller, RollingTrendLog.DefaultCapacity) { }

    internal ServiceDispatcher(Controller controller, int trendCapacity) : this(controller.Device, TimeProvider.System)
    {
        _controller = controller;
        if (RollingTrendLog.DefaultSource(_device) is { } point)
            AddTrend(1, point.Id, trendCapacity);
    }

    public Action<BacnetAddress, SubscribeCovRequest>? Subscribe { get; set; }
    public long MalformedCount => _guard.MalformedCount;
    private const PropertyId UtcOffset = (PropertyId)119;
    public DateTime LocalTime => _controller != null ? _controller.Now + _offset :
        TimeZoneInfo.ConvertTime(_clock.GetUtcNow() + _offset, _clock.LocalTimeZone).DateTime;
    public DateTime? LastRestart { get; private set; }
    public bool WarmStart { get; private set; }
    public bool CanInitiate => Communication == Mode.Enable;

    private Mode Communication
    {
        get
        {
            if (_duration > TimeSpan.Zero && _clock.GetElapsedTime(_changed) >= _duration)
                _mode = Mode.Enable;
            return _mode;
        }
    }

    public void AddTrend(uint instance, ObjectId target, int capacity)
    {
        if (capacity is < 1 or > 86400) throw new ArgumentOutOfRangeException(nameof(capacity));
        var point = _device.Find(target) ?? throw new ArgumentException("Unknown trend source", nameof(target));
        _trends.Add(_device.Add(new RollingTrendLog(instance, point, capacity, _clock)
            { Description = $"Simulated samples of {point.Name}" }));
    }

    /// <summary>Call once per second after controller logic. Send each returned retry to its original peer.</summary>
    public List<(BacnetAddress Peer, Apdu Packet)> Tick()
    {
        var now = LocalTime;
        foreach (var log in _trends) log.Sample(now);
        return _guard.RetryDue();
    }

    public Apdu? Handle(byte[] apdu, BacnetAddress peer)
    {
        if (Communication == Mode.Disable && apdu is not
            [< 16, _, _, (byte)ConfirmedService.DeviceCommunicationControl or (byte)ConfirmedService.ReinitializeDevice, ..])
            return null;
        return _guard.Handle(apdu, peer, request => Dispatch(request, peer));
    }

    private Apdu? Dispatch(Apdu request, BacnetAddress peer)
    {
        var reader = new BacnetReader(request.Payload);
        if (request.Type == PduType.UnconfirmedRequest)
            return Unconfirmed((UnconfirmedService)request.Service, reader);

        var reply = new Apdu { Type = PduType.SimpleAck, InvokeId = request.InvokeId, Service = request.Service };
        var room = Math.Min(request.MaxResponse, _device.MaxApdu);
        byte[] payload;
        switch ((ConfirmedService)request.Service)
        {
            case ConfirmedService.ReadProperty:
                var read = new ReadPropertyRequest(Resolve(reader.ContextObjectId(0)), (PropertyId)reader.ContextUnsigned(1),
                    reader.NextIsContext(2) ? reader.ContextUnsigned(2) : null);
                End(reader);
                payload = read.EncodeAck(Read(read.Object, read.Property, read.Index));
                break;
            case ConfirmedService.ReadPropertyMultiple:
                var specs = ReadPropertyMultiple.Decode(request.Payload);
                if (specs.Any(s => s.Properties.Count == 0)) throw new BacnetErrorException(RejectReason.MissingRequiredParameter);
                if (specs.Sum(s => s.Properties.Count(p => p.Property is PropertyId.All or PropertyId.Required
                    or PropertyId.Optional or PropertyId.ObjectList)) > 32)
                    throw new BacnetErrorException(AbortReason.BufferOverflow);
                payload = ReadPropertyMultiple.EncodeAck(specs.Select(ReadMany));
                break;
            case ConfirmedService.WriteProperty:
                var write = DecodeWrite(reader, Resolve(reader.ContextObjectId(0)), 1);
                End(reader);
                Write(write);
                return reply;
            case ConfirmedService.WritePropertyMultiple:
                return WriteMultiple(reader, reply);
            case ConfirmedService.SubscribeCov when Subscribe != null:
                Subscribe(peer, SubscribeCovRequest.Decode(request.Payload));
                return reply;
            case ConfirmedService.DeviceCommunicationControl:
                Control(reader);
                return reply;
            case ConfirmedService.ReinitializeDevice:
                Restart(reader);
                return reply;
            case ConfirmedService.ReadRange:
                payload = RollingTrendLog.ReadRange(_device, reader, room);
                break;
            case ConfirmedService.GetEventInformation:
                ObjectId? after = reader.AtEnd ? null : reader.ContextObjectId(0);
                End(reader);
                var events = Events().Where(e => after == null || e.Object.Encoded > after.Value.Encoded)
                    .OrderBy(e => e.Object.Encoded).ToList();
                int page = Math.Max(1, (room - 8) / 80);
                payload = EventInformation.Encode(events.Take(page), events.Count > page);
                break;
            case ConfirmedService.GetAlarmSummary:
                End(reader);
                payload = EventInformation.EncodeAlarms(Events().Where(e => e.State != EventState.Normal));
                break;
            case ConfirmedService.AcknowledgeAlarm:
                Acknowledge(reader);
                return reply;
            default: throw new BacnetErrorException(RejectReason.UnrecognizedService);
        }
        return reply with { Type = PduType.ComplexAck, Payload = payload };
    }

    private static void End(BacnetReader reader)
    {
        if (!reader.AtEnd) throw new BacnetErrorException(RejectReason.TooManyArguments);
    }

    private ObjectId Resolve(ObjectId id) =>
        id is { Type: ObjectType.Device, Instance: ObjectId.MaxInstance } ? _device.Id : id;

    private static bool DeviceOverride(PropertyId property) => property is PropertyId.LocalDate or PropertyId.LocalTime
        or UtcOffset or PropertyId.ProtocolServicesSupported or PropertyId.ProtocolObjectTypesSupported;

    private List<BacnetValue> Read(ObjectId id, PropertyId property, uint? index)
    {
        if (id != _device.Id || !DeviceOverride(property))
            return _controller?.Read(id, property, index) ?? _device.Read(id, property, index);
        if (index.HasValue) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        if (property == PropertyId.LocalDate) return [new(BacnetTag.Date, BacnetDate.From(LocalTime).Encode())];
        if (property == PropertyId.LocalTime) return [new(BacnetTag.Time, BacnetTime.Encode(LocalTime.TimeOfDay))];
        if (property == UtcOffset) return [new(BacnetTag.Signed, -(int)_clock.LocalTimeZone.BaseUtcOffset.TotalMinutes)];
        if (property == PropertyId.ProtocolObjectTypesSupported)
        {
            var types = new bool[57];
            foreach (var obj in _device.ObjectIds.Append(id))
                if ((int)obj.Type < types.Length) types[(int)obj.Type] = true;
            return [BacnetValue.Bits(types)];
        }
        var services = new bool[40];
        // ServicesSupported assigns distinct bit positions to services added after Who-Is.
        foreach (var bit in new[] { 0, 3, 12, 14, 15, 16, 17, 20, 32, 33, 34, 35, 36, 39 }) services[bit] = true;
        services[5] = Subscribe != null;
        return [BacnetValue.Bits(services)];
    }

    private ReadResult ReadMany(ReadSpec spec)
    {
        var result = _controller?.ReadMany(spec) ?? _device.ReadMany(spec);
        if (result.Object != _device.Id) return result;
        var list = result.Properties;
        if (spec.Properties.Any(p => p.Property is PropertyId.All or PropertyId.Optional))
            foreach (var property in new[] { PropertyId.LocalDate, PropertyId.LocalTime, UtcOffset })
                if (!list.Any(p => p.Property == property && p.Index == null))
                    list.Add(new(property, null, null, null));
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            if (!DeviceOverride(p.Property)) continue;
            list[i] = p.Index == null ? new(p.Property, null, Read(result.Object, p.Property, null), null)
                : new(p.Property, p.Index, null, (ErrorClass.Property, ErrorCode.PropertyIsNotAnArray));
        }
        return result;
    }

    private static WritePropertyRequest DecodeWrite(BacnetReader reader, ObjectId id, byte tag)
    {
        var property = (PropertyId)reader.ContextUnsigned(tag++);
        uint? index = reader.NextIsContext(tag) ? reader.ContextUnsigned(tag) : null;
        reader.Open(++tag);
        List<BacnetValue> values = [];
        while (!reader.NextIsClosing(tag))
        {
            if (reader.Peek() is { Context: false, Number: 0, Length: > 0 } or { Context: false, Number: 1, Length: > 1 })
                throw new BacnetDecodeException("Invalid null or boolean");
            values.Add(reader.Value());
        }
        reader.Close(tag++);
        uint? priority = reader.NextIsContext(tag) ? reader.ContextUnsigned(tag) : null;
        if (priority is < 1 or > 16) throw new BacnetErrorException(RejectReason.ParameterOutOfRange);
        return new(id, property, values, (byte?)priority, index);
    }

    private void Write(WritePropertyRequest request)
    {
        if (request.Object == _device.Id || request.Property == PropertyId.PriorityArray)
        {
            Read(request.Object, request.Property, request.Index);
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.WriteAccessDenied);
        }
        if (_device.Find(request.Object) == null)
        {
            if (_device.Record(request.Object) == null) throw new BacnetErrorException(ErrorClass.Object, ErrorCode.UnknownObject);
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.WriteAccessDenied);
        }
        if (request.Index.HasValue) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        if (request.Values is [{ Value: float number }] && !float.IsFinite(number))
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ValueOutOfRange);
        if (_controller != null) _controller.Write(request);
        else _device.Write(request);
    }

    private Apdu WriteMultiple(BacnetReader reader, Apdu reply)
    {
        // Validate the entire encoding before the first write. Service errors retain earlier successes.
        List<WritePropertyRequest> writes = [];
        do
        {
            var id = Resolve(reader.ContextObjectId(0));
            reader.Open(1);
            do { writes.Add(DecodeWrite(reader, id, 0)); } while (!reader.NextIsClosing(1));
            reader.Close(1);
        } while (!reader.AtEnd);
        foreach (var write in writes)
        {
            try { Write(write); }
            catch (BacnetErrorException error)
            {
                var body = new BacnetWriter().Open(0).Bytes(Apdu.ErrorPayload(error.Class, error.Code)).Close(0)
                    .Open(1).Context(0, write.Object).Context(1, (uint)write.Property);
                if (write.Index is uint index) body.Context(2, index);
                return reply with { Type = PduType.Error, Payload = body.Close(1).ToArray() };
            }
        }
        return reply;
    }

    private Apdu? Unconfirmed(UnconfirmedService service, BacnetReader reader)
    {
        if (service is UnconfirmedService.TimeSynchronization or UnconfirmedService.UtcTimeSynchronization)
        {
            var time = RollingTrendLog.ReadDateTime(reader);
            End(reader);
            var utc = service == UnconfirmedService.TimeSynchronization
                ? TimeZoneInfo.ConvertTimeToUtc(time, _clock.LocalTimeZone) : time;
            _offset = _controller == null ? utc - _clock.GetUtcNow().UtcDateTime :
                TimeZoneInfo.ConvertTimeFromUtc(utc, _clock.LocalTimeZone) - _controller.Now;
            return null;
        }
        if (service is not (UnconfirmedService.WhoHas or UnconfirmedService.WhoIs)) return null;
        if (reader.NextIsContext(0) && !new WhoIs(reader.ContextUnsigned(0), reader.ContextUnsigned(1)).Matches(_device.Instance))
            return null;
        if (service == UnconfirmedService.WhoIs)
        {
            End(reader);
            var identity = _device.IAm with { VendorId = _controller?.Profile.Vendor ?? BacnetDevice.VendorId };
            return Apdu.Unconfirmed(UnconfirmedService.IAm, identity.Encode());
        }

        (ObjectId Id, string Name)? match;
        if (reader.NextIsContext(2))
        {
            var id = reader.ContextObjectId(2);
            var name = id == _device.Id ? _device.Name : _device.NameOf(id);
            match = name == null ? null : (id, name);
        }
        else
        {
            string name = reader.ContextText(3);
            match = name == _device.Name ? (_device.Id, name) : _device.FindAnyByName(name);
        }
        End(reader);
        if (match is not { } hit || !CanInitiate) return null;
        return Apdu.Unconfirmed(UnconfirmedService.IHave, new BacnetWriter().Value(BacnetValue.Object(_device.Id))
            .Value(BacnetValue.Object(hit.Id)).Value(BacnetValue.Text(hit.Name)).ToArray());
    }

    private static void Password(BacnetReader reader, byte tag, bool required)
    {
        var password = reader.NextIsContext(tag) ? reader.ContextText(tag) : null;
        End(reader);
        if ((required || password != null) && password != "eufelia")
            throw new BacnetErrorException(ErrorClass.Security, PasswordFailure);
    }

    private void Control(BacnetReader reader)
    {
        var minutes = reader.NextIsContext(0) ? reader.ContextUnsigned(0) : 0;
        var mode = reader.ContextUnsigned(1);
        Password(reader, 2, required: true);
        if (mode > 2) throw new BacnetErrorException(RejectReason.UndefinedEnumeration);
        if (minutes > ushort.MaxValue) throw new BacnetErrorException(RejectReason.ParameterOutOfRange);
        _mode = (Mode)mode;
        _changed = _clock.GetTimestamp();
        _duration = TimeSpan.FromMinutes(minutes);
        if (_mode == Mode.Disable) _guard.Reset();
    }

    private void Restart(BacnetReader reader)
    {
        var state = reader.ContextUnsigned(0);
        Password(reader, 1, required: false);
        if (state > 1) throw new BacnetErrorException(RejectReason.UndefinedEnumeration);
        foreach (var point in _device.Objects)
        {
            point.Write(new(point.Id, PropertyId.OutOfService, [BacnetValue.Bool(false)]));
            if (point.Access != ObjectAccess.Commandable) continue;
            for (int p = 1; p < 16; p++) point.Command(null, p);
            // Release the controller's network ownership at priority 16 as well as the array slot.
            Write(new(point.Id, PropertyId.PresentValue, [BacnetValue.Null], 16));
        }
        _guard.Reset();
        _mode = Mode.Enable;
        WarmStart = state == 1;
        LastRestart = LocalTime;
    }

    private IEnumerable<EventSummary> Events() => _device.Objects.Select(p => p.Event()).OfType<EventSummary>();

    private static DateTime? Timestamp(BacnetReader reader, byte tag)
    {
        reader.Open(tag);
        DateTime? value = null;
        if (reader.NextIsContext(0)) BacnetTime.Decode(reader.ContextBytes(0));
        else if (reader.NextIsContext(1)) reader.ContextUnsigned(1);
        else
        {
            reader.Open(2);
            value = RollingTrendLog.ReadDateTime(reader);
            reader.Close(2);
        }
        reader.Close(tag);
        return value;
    }

    private void Acknowledge(BacnetReader reader)
    {
        reader.ContextUnsigned(0);
        var id = reader.ContextObjectId(1);
        var state = (EventState)reader.ContextUnsigned(2);
        var occurred = Timestamp(reader, 3);
        reader.ContextText(4);
        Timestamp(reader, 5);
        End(reader);
        var point = _device.Find(id) ?? throw new BacnetErrorException(ErrorClass.Object, ErrorCode.UnknownObject);
        int transition = state switch
        {
            EventState.OffNormal => 0, EventState.Fault => 1, EventState.Normal => 2,
            _ => throw new BacnetErrorException(ErrorClass.Services, InvalidEventState)
        };
        if (point.Event()?.Times[transition] is not DateTime actual)
            throw new BacnetErrorException(ErrorClass.Services, InvalidEventState);
        if (occurred == null || actual.Ticks / 100000 != occurred.Value.Ticks / 100000)
            throw new BacnetErrorException(ErrorClass.Services, InvalidTimestamp);
        point.Acknowledge(state);
    }
}
