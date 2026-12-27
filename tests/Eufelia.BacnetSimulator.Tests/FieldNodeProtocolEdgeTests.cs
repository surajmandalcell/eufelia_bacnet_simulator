using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.Tests;

public sealed class FieldNodeProtocolEdgeTests
{
    // Like FieldNodeTests, run the solution's actual executable build without a test-project reference.
    private static Type ProtocolType(string name)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var path = Path.Combine(output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName, "src", "Eufelia.BacnetSimulator",
            "bin", output.Parent.Name, "net10.0", "eufelia-fieldnode.dll");
        return Assembly.LoadFrom(path).GetType("Eufelia.FieldNode.Protocol." + name, true)!;
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("Lab", TimeSpan.FromHours(2), "Lab", "Lab");
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks);
        public void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private static readonly BacnetAddress Peer = new(new(IPAddress.Loopback, 47809));
    private static readonly ObjectId Log = new(ObjectType.TrendLog, 1);
    private readonly Clock _clock = new();
    private readonly BacnetDevice _device = new(404, "Simulated lab") { SendsSegments = true, MaxApdu = 480 };
    private readonly BacnetObject _sensor, _binary, _output;
    private readonly object _dispatcher;
    private readonly Func<byte[], BacnetAddress, Apdu?> _handle;
    private readonly Func<List<(BacnetAddress, Apdu)>> _tick;

    public FieldNodeProtocolEdgeTests()
    {
        _sensor = _device.Add(new BacnetObject(ObjectType.AnalogInput, 1, "Zone T"));
        _binary = _device.Add(new BacnetObject(ObjectType.BinaryInput, 1, "Fan"));
        _output = _device.Add(new BacnetObject(ObjectType.AnalogOutput, 1, "Damper", ObjectAccess.Commandable, 42)
            { Minimum = 0, Maximum = 100 });
        var type = ProtocolType("ServiceDispatcher");
        _dispatcher = Activator.CreateInstance(type, _device, _clock)!;
        _handle = type.GetMethod("Handle")!.CreateDelegate<Func<byte[], BacnetAddress, Apdu?>>(_dispatcher);
        _tick = type.GetMethod("Tick")!.CreateDelegate<Func<List<(BacnetAddress, Apdu)>>>(_dispatcher);
        type.GetMethod("AddTrend")!.Invoke(_dispatcher, [1u, _sensor.Id, 3]);
    }

    private T State<T>(string name) => (T)_dispatcher.GetType().GetProperty(name)!.GetValue(_dispatcher)!;
    private Apdu? Send(Apdu packet) => _handle(packet.Encode(), Peer);
    private Apdu Call(ConfirmedService service, byte[] body) => Assert.IsType<Apdu>(Send(Apdu.Confirmed(9, service, body)));
    private Apdu Read(ObjectId id, PropertyId property, uint? index = null) =>
        Call(ConfirmedService.ReadProperty, new ReadPropertyRequest(id, property, index).Encode());
    private BacnetValue Value(ObjectId id, PropertyId property, uint? index = null) =>
        Assert.Single(ReadPropertyRequest.DecodeAck(Read(id, property, index).Payload));
    private Apdu Write(ObjectId id, PropertyId property, BacnetValue v, byte? priority = null) =>
        Call(ConfirmedService.WriteProperty, new WritePropertyRequest(id, property, [v], priority).Encode());
    private static void Error(Apdu reply, ErrorCode code, ErrorClass category = ErrorClass.Property)
    {
        Assert.Equal(PduType.Error, reply.Type);
        Assert.Equal(Apdu.ErrorPayload(category, code), reply.Payload);
    }


    [Fact]
    public void Controller_adapter_preserves_profile_properties_and_exposes_sampled_trend()
    {
        var dispatcher = ProtocolType("ServiceDispatcher");
        var options = dispatcher.Assembly.GetType("Eufelia.FieldNode.Options", true)!;
        var profiles = dispatcher.Assembly.GetType("Eufelia.FieldNode.Profiles", true)!;
        var nodes = (Array)profiles.GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [Activator.CreateInstance(options)])!;
        var node = nodes.GetValue(0)!;
        var instance = Activator.CreateInstance(dispatcher, BindingFlags.Instance | BindingFlags.NonPublic, null, [node], null)!;
        var handle = dispatcher.GetMethod("Handle")!.CreateDelegate<Func<byte[], BacnetAddress, Apdu?>>(instance);
        var iam = handle(Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode(), Peer);
        var identity = IAm.Decode(Assert.IsType<Apdu>(iam).Payload);
        Assert.Equal(7u, identity.VendorId);
        var device = new ObjectId(ObjectType.Device, identity.Instance);
        var query = ReadPropertyMultiple.Encode([new(device, [new(PropertyId.All)])]);
        var result = handle(Apdu.Confirmed(1, ConfirmedService.ReadPropertyMultiple, query).Encode(), Peer);
        var all = Assert.Single(ReadPropertyMultiple.DecodeAck(Assert.IsType<Apdu>(result).Payload));
        Assert.StartsWith("SIM-", all.First((PropertyId)5100)?.ToString());
        dispatcher.GetMethod("Tick")!.Invoke(instance, null);
        var read = new ReadRangeRequest(Log, PropertyId.LogBuffer, 1, 1);
        var trend = handle(Apdu.Confirmed(2, ConfirmedService.ReadRange, read.Encode()).Encode(), Peer);
        Assert.Single(ReadRangeAnswer.Decode(Assert.IsType<Apdu>(trend).Payload).Records);
    }

    [Fact]
    public void Object_list_count_and_every_index_include_device_and_records()
    {
        ObjectId[] objects = [_device.Id, _sensor.Id, _binary.Id, _output.Id, Log];
        Assert.Equal(5u, Value(_device.Id, PropertyId.ObjectList, 0).Value);
        for (uint i = 1; i <= objects.Length; i++)
            Assert.Equal(objects[i - 1], Value(_device.Id, PropertyId.ObjectList, i).Value);
        Error(Read(_device.Id, PropertyId.ObjectList, uint.MaxValue), ErrorCode.InvalidArrayIndex);
        Error(Read(_sensor.Id, PropertyId.ObjectName, 0), ErrorCode.PropertyIsNotAnArray);
    }

    [Fact]
    public void Wildcard_device_resolves_to_local_identity()
    {
        Assert.Equal(_device.Id, Value(new(ObjectType.Device, ObjectId.MaxInstance), PropertyId.ObjectIdentifier).Value);
        var bits = Assert.IsType<bool[]>(Value(_device.Id, PropertyId.ProtocolServicesSupported).Value);
        Assert.True(bits[16] && bits[35] && bits[39]);
        Assert.True(Assert.IsType<bool[]>(Value(_device.Id, PropertyId.ProtocolObjectTypesSupported).Value)[20]);
    }

    [Fact]
    public void Multiple_read_preserves_errors_in_order_and_continues_across_objects()
    {
        var result = ReadPropertyMultiple.DecodeAck(Call(ConfirmedService.ReadPropertyMultiple,
            ReadPropertyMultiple.Encode([new(_sensor.Id, [new(PropertyId.ObjectName), new((PropertyId)9999), new(PropertyId.PresentValue)]),
                new(_output.Id, [new(PropertyId.PriorityArray, 17)]), new(new(ObjectType.AnalogInput, 99), [new(PropertyId.All)])])).Payload);
        Assert.Equal("Zone T", result[0].First(PropertyId.ObjectName)?.Value);
        Assert.Equal((ErrorClass.Property, ErrorCode.UnknownProperty), result[0].Properties[1].Error);
        Assert.Equal(0d, result[0].First(PropertyId.PresentValue)?.AsDouble());
        Assert.Equal((ErrorClass.Property, ErrorCode.InvalidArrayIndex), result[1].Properties[0].Error);
        Assert.Equal((ErrorClass.Object, ErrorCode.UnknownObject), result[2].Properties[0].Error);
    }

    [Theory]
    [InlineData(PropertyId.All, true, true)]
    [InlineData(PropertyId.Required, true, false)]
    [InlineData(PropertyId.Optional, false, true)]
    public void Multiple_read_selects_property_sets(PropertyId selector, bool required, bool optional)
    {
        var query = ReadPropertyMultiple.Encode([new(_device.Id, [new(selector)])]);
        var result = Assert.Single(ReadPropertyMultiple.DecodeAck(Call(ConfirmedService.ReadPropertyMultiple, query).Payload));
        Assert.Equal(required, result.First(PropertyId.ObjectName).HasValue);
        Assert.Equal(optional, result.First(PropertyId.Description).HasValue);
        Assert.Equal(optional, result.First(PropertyId.LocalTime).HasValue);
        Assert.All(result.Properties, p => Assert.Null(p.Error));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sensor_only_accepts_simulation_writes_out_of_service(bool binary)
    {
        var point = binary ? _binary : _sensor;
        var simulated = binary ? BacnetValue.Enum(1) : BacnetValue.Real(27);
        Error(Write(point.Id, PropertyId.PresentValue, simulated), ErrorCode.WriteAccessDenied);
        Assert.Equal(PduType.SimpleAck, Write(point.Id, PropertyId.OutOfService, BacnetValue.Bool(true)).Type);
        Assert.Equal(PduType.SimpleAck, Write(point.Id, PropertyId.PresentValue, simulated).Type);
        point.Update(0);
        Assert.Equal(simulated, Value(point.Id, PropertyId.PresentValue));
        Write(point.Id, PropertyId.OutOfService, BacnetValue.Bool(false));
        point.Update(0);
        Assert.Equal(0, point.PresentValue);
    }

    [Fact]
    public void Every_priority_wins_in_order_then_falls_back_to_relinquish_default()
    {
        Assert.Equal(16u, Value(_output.Id, PropertyId.PriorityArray, 0).Value);
        for (byte p = 16; p > 0; p--)
        {
            Assert.Equal(PduType.SimpleAck, Write(_output.Id, PropertyId.PresentValue, BacnetValue.Real(p), p).Type);
            Assert.Equal(p, Value(_output.Id, PropertyId.PriorityArray, p).AsDouble());
        }
        for (byte p = 1; p <= 16; p++)
        {
            Assert.Equal(p, _output.PresentValue);
            Write(_output.Id, PropertyId.PresentValue, BacnetValue.Null, p);
            Assert.True(Value(_output.Id, PropertyId.PriorityArray, p).IsNull);
        }
        Assert.Equal(42, _output.PresentValue);
        Error(Read(_output.Id, PropertyId.PriorityArray, 17), ErrorCode.InvalidArrayIndex);
    }

    [Fact]
    public void Rejects_bad_priority_and_denies_read_only_or_invalid_values()
    {
        Assert.Equal(PduType.Reject, Write(_output.Id, PropertyId.PresentValue, BacnetValue.Real(5), 17).Type);
        Error(Write(_output.Id, PropertyId.ObjectName, BacnetValue.Text("other")), ErrorCode.WriteAccessDenied);
        Error(Write(_output.Id, PropertyId.PresentValue, BacnetValue.Real(101)), ErrorCode.ValueOutOfRange);
        Error(Write(_output.Id, PropertyId.PresentValue, BacnetValue.Real(double.NaN)), ErrorCode.ValueOutOfRange);
        Write(_binary.Id, PropertyId.OutOfService, BacnetValue.Bool(true));
        Error(Write(_binary.Id, PropertyId.PresentValue, BacnetValue.Enum(2)), ErrorCode.ValueOutOfRange);
        Error(Write(_binary.Id, PropertyId.PresentValue, BacnetValue.Real(1)), ErrorCode.InvalidDataType);
    }

    private BacnetWriter Writes() => new BacnetWriter().Context(0, _sensor.Id).Open(1)
        .Context(0, (uint)PropertyId.OutOfService).Open(2).Value(BacnetValue.Bool(true)).Close(2)
        .Context(0, (uint)PropertyId.PresentValue).Open(2).Value(BacnetValue.Real(19)).Close(2).Close(1)
        .Context(0, _output.Id).Open(1).Context(0, (uint)PropertyId.PresentValue)
        .Open(2).Value(BacnetValue.Real(57)).Close(2).Context(3, 8u).Close(1);

    [Fact]
    public void Multiple_write_applies_ordered_sensor_and_command_changes()
    {
        Assert.Equal(PduType.SimpleAck, Call(ConfirmedService.WritePropertyMultiple, Writes().ToArray()).Type);
        Assert.Equal(19, _sensor.PresentValue);
        Assert.Equal(57, _output.PrioritySnapshot()[7]);
    }

    [Fact]
    public void Multiple_write_reports_first_failed_property_and_keeps_prior_writes()
    {
        var body = Writes().Context(0, _binary.Id).Open(1).Context(0, 85u).Open(2).Value(BacnetValue.Enum(1)).Close(2).Close(1);
        var reply = Call(ConfirmedService.WritePropertyMultiple, body.ToArray());
        Assert.Equal(PduType.Error, reply.Type);
        Assert.Equal(new BacnetWriter().Open(0).Bytes(Apdu.ErrorPayload(ErrorClass.Property, ErrorCode.WriteAccessDenied))
            .Close(0).Open(1).Context(0, _binary.Id).Context(1, 85u).Close(1).ToArray(), reply.Payload);
        Assert.Equal(57, _output.PresentValue);
    }

    [Fact]
    public void Truncated_multiple_write_has_no_side_effects()
    {
        Assert.Equal(PduType.Reject, Call(ConfirmedService.WritePropertyMultiple, Writes().ToArray()[..^1]).Type);
        Assert.Equal(0, _sensor.PresentValue);
        Assert.Equal(42, _output.PresentValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Who_has_returns_device_object_and_exact_name(bool byId)
    {
        var w = new BacnetWriter().Context(0, 403u).Context(1, 404u);
        var query = byId ? w.Context(2, _sensor.Id) : w.Context(3, "Zone T");
        var reply = Assert.IsType<Apdu>(Send(Apdu.Unconfirmed(UnconfirmedService.WhoHas, query.ToArray())));
        Assert.Equal((byte)UnconfirmedService.IHave, reply.Service);
        var r = new BacnetReader(reply.Payload);
        Assert.Equal(_device.Id, r.Value().Value);
        Assert.Equal(_sensor.Id, r.Value().Value);
        Assert.Equal("Zone T", r.Value().Value);
        Assert.True(r.AtEnd);
    }

    [Fact]
    public void Who_has_ignores_case_mismatch_and_excluded_instances()
    {
        Assert.Null(Send(Apdu.Unconfirmed(UnconfirmedService.WhoHas, new BacnetWriter().Context(3, "zone t").ToArray())));
        Assert.Null(Send(Apdu.Unconfirmed(UnconfirmedService.WhoHas, new BacnetWriter()
            .Context(0, 1u).Context(1, 403u).Context(2, _sensor.Id).ToArray())));
    }

    private static BacnetWriter DateTimeBody(BacnetWriter w, DateTime t) => w
        .Value(new(BacnetTag.Date, BacnetDate.From(t).Encode())).Value(new(BacnetTag.Time, BacnetTime.Encode(t.TimeOfDay)));

    [Theory]
    [InlineData(UnconfirmedService.TimeSynchronization, 0)]
    [InlineData(UnconfirmedService.UtcTimeSynchronization, 2)]
    public void Clock_adjustment_is_local_to_the_device(UnconfirmedService service, int hours)
    {
        var requested = new DateTime(2030, 5, 6, 7, 8, 9);
        Assert.Null(Send(Apdu.Unconfirmed(service, DateTimeBody(new(), requested).ToArray())));
        _clock.Advance(15);
        var expected = requested.AddHours(hours).AddSeconds(15);
        Assert.Equal(expected, State<DateTime>("LocalTime"));
        Assert.Equal(BacnetTime.Encode(expected.TimeOfDay), Assert.IsType<byte[]>(Value(_device.Id, PropertyId.LocalTime).Value));
        Assert.Equal(BacnetDate.From(expected).Encode(), Assert.IsType<byte[]>(Value(_device.Id, PropertyId.LocalDate).Value));
    }

    private Apdu Control(uint mode, uint minutes = 0, string password = "eufelia") =>
        Call(ConfirmedService.DeviceCommunicationControl, new BacnetWriter().Context(0, minutes)
            .Context(1, mode).Context(2, password).ToArray());

    [Fact]
    public void Communication_password_failure_preserves_service()
    {
        Error(Control(1, password: "wrong"), (ErrorCode)26, ErrorClass.Security);
        Error(Call(ConfirmedService.DeviceCommunicationControl, new BacnetWriter().Context(1, 1u).ToArray()),
            (ErrorCode)26, ErrorClass.Security);
        Assert.True(State<bool>("CanInitiate"));
    }

    [Fact]
    public void Disable_silences_discovery_and_reads_until_timeout_or_explicit_enable()
    {
        var read = Apdu.Confirmed(1, ConfirmedService.ReadProperty, new ReadPropertyRequest(_device.Id, PropertyId.ObjectName).Encode());
        Assert.Equal(PduType.SimpleAck, Control(1, 1).Type);
        Assert.Null(Send(Apdu.Unconfirmed(UnconfirmedService.WhoIs, [])));
        _clock.Advance(59);
        Assert.Null(Send(read));
        _clock.Advance(1);
        Assert.NotNull(Send(read));
        Control(1);
        Assert.Null(Send(read));
        Control(0);
        Assert.NotNull(Send(read));
    }

    [Fact]
    public void Disable_initiation_allows_reads_and_who_is()
    {
        Control(2);
        Assert.False(State<bool>("CanInitiate"));
        Assert.Equal(PduType.ComplexAck, Read(_device.Id, PropertyId.ObjectName).Type);
        Assert.Equal((byte)UnconfirmedService.IAm, Send(Apdu.Unconfirmed(UnconfirmedService.WhoIs, []))?.Service);
        Assert.Equal(PduType.Reject, Control(3).Type);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Restart_clears_priority_and_records_restart_kind(bool warm)
    {
        Write(_output.Id, PropertyId.PresentValue, BacnetValue.Real(5), 1);
        Write(_output.Id, PropertyId.PresentValue, BacnetValue.Real(11), 16);
        var w = new BacnetWriter().Context(0, warm ? 1u : 0u);
        if (warm) w.Context(1, "eufelia");
        Assert.Equal(PduType.SimpleAck, Call(ConfirmedService.ReinitializeDevice, w.ToArray()).Type);
        Assert.Equal(42, _output.PresentValue);
        Assert.All(_output.PrioritySnapshot(), value => Assert.Null(value));
        Assert.Equal(warm, State<bool>("WarmStart"));
        Assert.Equal(State<DateTime>("LocalTime"), State<DateTime>("LastRestart"));
    }

    [Fact]
    public void Unauthorized_restart_does_not_release_override()
    {
        _output.Command(8, 1);
        Error(Call(ConfirmedService.ReinitializeDevice, new BacnetWriter().Context(0, 0u).Context(1, "wrong").ToArray()),
            (ErrorCode)26, ErrorClass.Security);
        Assert.Equal(8, _output.PresentValue);
    }

    private DateTime FillLog()
    {
        var start = State<DateTime>("LocalTime");
        for (int i = 1; i <= 5; i++)
        {
            _clock.Advance(1);
            _sensor.Update(i);
            _tick();
        }
        return start;
    }

    private static BacnetWriter Range() => new BacnetWriter().Context(0, Log).Context(1, (uint)PropertyId.LogBuffer);

    [Fact]
    public void Read_range_by_position_counts_from_oldest_retained_entry()
    {
        FillLog();
        Assert.Equal(3u, Value(Log, PropertyId.RecordCount).Value);
        Assert.Equal(5u, Value(Log, PropertyId.TotalRecordCount).Value);
        var answer = ReadRangeAnswer.Decode(Call(ConfirmedService.ReadRange,
            new ReadRangeRequest(Log, PropertyId.LogBuffer, 1, 2).Encode()).Payload);
        Assert.True(answer.First);
        Assert.False(answer.Last);
        Assert.Equal(new double?[] { 3, 4 }, answer.Records.Select(r => r.Value.AsDouble()));
        _clock.Advance(86400);
        Assert.Equal(0u, Value(Log, PropertyId.RecordCount).Value);
    }

    [Fact]
    public void Sequence_number_survives_rollover_and_returns_first_sequence_tag()
    {
        FillLog();
        var request = Range().Open(6).Value(BacnetValue.Unsigned(5)).Value(new(BacnetTag.Signed, -2)).Close(6);
        var reply = Call(ConfirmedService.ReadRange, request.ToArray());
        var result = ReadRangeAnswer.Decode(reply.Payload);
        Assert.Equal(new double?[] { 4, 5 }, result.Records.Select(r => r.Value.AsDouble()));
        Assert.True(result.Last);
        Assert.Equal(new byte[] { 0x69, 4 }, reply.Payload[^2..]);
    }

    [Theory]
    [InlineData(-1, 3)]
    [InlineData(1, 5)]
    public void Time_range_excludes_the_reference_in_both_directions(int count, int expected)
    {
        var start = FillLog();
        var query = DateTimeBody(Range().Open(7), start.AddSeconds(4)).Value(new(BacnetTag.Signed, count)).Close(7);
        var result = ReadRangeAnswer.Decode(Call(ConfirmedService.ReadRange, query.ToArray()).Payload);
        Assert.Equal(expected, Assert.Single(result.Records).Value.AsDouble());
    }

    [Fact]
    public void Range_without_selector_and_outside_buffer_are_bounded()
    {
        FillLog();
        Assert.Equal(3, ReadRangeAnswer.Decode(Call(ConfirmedService.ReadRange, Range().ToArray()).Payload).Records.Count);
        var far = new ReadRangeRequest(Log, PropertyId.LogBuffer, uint.MaxValue, int.MinValue);
        Assert.Empty(ReadRangeAnswer.Decode(Call(ConfirmedService.ReadRange, far.Encode()).Payload).Records);
        Assert.Equal(PduType.Reject, Call(ConfirmedService.ReadRange, (far with { Count = 0 }).Encode()).Type);
    }

    [Fact]
    public void Event_information_paginates_by_object_id_and_acknowledges_the_requested_transition()
    {
        var now = State<DateTime>("LocalTime");
        _sensor.SetStatus(true, at: now);
        _binary.SetStatus(false, true, now);
        var events = EventInformation.Decode(Call(ConfirmedService.GetEventInformation, []).Payload).Events;
        Assert.Equal(2, events.Count);
        var later = EventInformation.Decode(Call(ConfirmedService.GetEventInformation,
            EventInformation.EncodeRequest(_sensor.Id)).Payload);
        Assert.Equal(EventState.Fault, Assert.Single(later.Events).State);
        var ack = new AcknowledgeAlarmRequest(_sensor.Id, EventState.OffNormal, events[0].Times[0], "Lab", now);
        Assert.Equal(PduType.SimpleAck, Call(ConfirmedService.AcknowledgeAlarm, ack.Encode()).Type);
        Assert.True(_sensor.Event()!.Acknowledged[0]);
        Assert.False(_binary.Event()!.Acknowledged[1]);
    }

    [Fact]
    public void Old_or_truncated_acknowledgement_does_not_clear_alarm()
    {
        var now = State<DateTime>("LocalTime");
        _sensor.SetStatus(true, at: now);
        var ack = new AcknowledgeAlarmRequest(_sensor.Id, EventState.OffNormal, now.AddMinutes(-1), "Lab", now);
        Error(Call(ConfirmedService.AcknowledgeAlarm, ack.Encode()), (ErrorCode)14, ErrorClass.Services);
        Assert.Equal(PduType.Reject, Call(ConfirmedService.AcknowledgeAlarm, ack.Encode()[..^1]).Type);
        Assert.True(_sensor.Event()!.NeedsAcknowledgement);
    }

    private byte[] LargeRead()
    {
        for (uint i = 2; i < 205; i++) _device.Add(new BacnetObject(ObjectType.AnalogInput, i, $"Point {i}"));
        return Apdu.Confirmed(42, ConfirmedService.ReadProperty, new ReadPropertyRequest(_device.Id, PropertyId.ObjectList).Encode()).Encode();
    }

    [Fact]
    public void Unsegmented_client_receives_abort_then_can_read_each_index()
    {
        var request = LargeRead();
        request[0] = 0;
        var abort = Assert.IsType<Apdu>(_handle(request, Peer));
        Assert.Equal(PduType.Abort, abort.Type);
        Assert.True(abort.FromServer);
        Assert.Equal((byte)AbortReason.SegmentationNotSupported, abort.Reason);
        Assert.Equal(208u, Value(_device.Id, PropertyId.ObjectList, 0).Value);
        Assert.Equal(Log, Value(_device.Id, PropertyId.ObjectList, 208).Value);
    }

    [Theory]
    [InlineData(0x75, 480)]
    [InlineData(0x71, 128)]
    public void Segment_ack_reassembles_under_device_and_client_limits(byte limits, int size)
    {
        var request = LargeRead();
        request[1] = limits;
        var current = _handle(request, Peer);
        List<byte> body = [];
        int seq = 0;
        do
        {
            var segment = Assert.IsType<Apdu>(current);
            Assert.True(segment.Segmented);
            Assert.Equal(seq++, segment.Sequence);
            Assert.InRange(segment.Encode().Length, 6, size);
            body.AddRange(segment.Payload);
            current = _handle([0x40, 42, segment.Sequence, 1], Peer);
            Assert.Equal(segment.MoreFollows, current != null);
        } while (current != null && seq < 256);
        Assert.Equal(208, ReadPropertyRequest.DecodeAck([.. body]).Count);
    }

    [Fact]
    public void Segment_count_limit_and_unsupported_segmented_input_abort_cleanly()
    {
        var request = LargeRead();
        request[1] = 0x11;
        Assert.Equal((byte)AbortReason.BufferOverflow, _handle(request, Peer)?.Reason);
        Assert.Equal((byte)AbortReason.SegmentationNotSupported, _handle([0x08, 5, 42, 0, 1, 12], Peer)?.Reason);
    }

    [Fact]
    public void Segment_retries_are_bounded_and_another_routed_peer_cannot_advance_them()
    {
        var first = Assert.IsType<Apdu>(_handle(LargeRead(), Peer));
        Assert.Null(_handle([0x40, 42, 0, 1], Peer with { Network = 3000, Mac = "02" }));
        Assert.Equal(first.Payload, _handle([0x42, 42, 255, 1], Peer)?.Payload);
        for (int retry = 0; retry < 2; retry++)
        {
            _clock.Advance(1);
            Assert.Equal(first.Payload, Assert.Single(_tick()).Item2.Payload);
        }
        _clock.Advance(1);
        Assert.Empty(_tick());
        Assert.Null(_handle([0x40, 42, 0, 1], Peer));
    }

    [Fact]
    public void Fuzz_and_truncation_increment_diagnostics_without_losing_subsequent_reads()
    {
        var random = new Random(743);
        for (int i = 0; i < 2500; i++)
        {
            byte[] input = new byte[random.Next(550)];
            random.NextBytes(input);
            if (input.Length >= 4 && i % 2 == 0) { input[0] = 2; input[1] = 5; input[3] %= 30; }
            _handle(input, Peer);
        }
        Assert.Null(_handle([], Peer));
        Assert.Equal(PduType.Reject, _handle([0, 5, 99], Peer)?.Type);
        Assert.Equal(PduType.Reject, _handle([0, 5, 99, 12, 0x0C], Peer)?.Type);
        Assert.True(State<long>("MalformedCount") > 500);
        Assert.Equal("Zone T", Value(_sensor.Id, PropertyId.ObjectName).Value);
    }

    private delegate bool Receive(byte[] packet, IPEndPoint from, Action<byte[], IPEndPoint> send, Action<NpduEvent> deliver);

    private Receive Bbmd(IPEndPoint local, bool enabled = true)
    {
        var type = ProtocolType("LabBbmdNode");
        var node = Activator.CreateInstance(type, local, new TransportOptions { EnableBbmd = enabled }, _clock);
        return type.GetMethod("Handle")!.CreateDelegate<Receive>(node);
    }

    private static byte[] Exchange(Receive receive, BvlcFunction fn, byte[] body, IPEndPoint? peer = null)
    {
        byte[]? reply = null;
        Assert.True(receive(new Bvlc(fn, body).Encode(), peer ?? Peer.EndPoint, (data, _) => reply = data, _ => Assert.Fail()));
        return Assert.IsType<byte[]>(reply);
    }

    [Fact]
    public void Bbmd_is_opt_in_and_preserves_other_arguments()
    {
        object?[] args = [new[] { "--small-apdu", "480", "--bbmd" }];
        Assert.Equal(true, ProtocolType("LabBbmdNode").GetMethod("ExtractOption")!.Invoke(null, args));
        Assert.Equal(new[] { "--small-apdu", "480" }, Assert.IsType<string[]>(args[0]));
        Assert.False(Bbmd(Peer.EndPoint, false)(new Bvlc(BvlcFunction.RegisterForeignDevice, [0, 5]).Encode(),
            Peer.EndPoint, (_, _) => Assert.Fail(), _ => Assert.Fail()));
    }

    [Fact]
    public void Registration_refreshes_and_expires_at_ttl_plus_grace()
    {
        var receive = Bbmd(new(IPAddress.Loopback, 47808));
        Assert.Equal(Bvlc.ResultFrame(0), Exchange(receive, BvlcFunction.RegisterForeignDevice, [0, 10]));
        _clock.Advance(9);
        Exchange(receive, BvlcFunction.RegisterForeignDevice, [0, 20]);
        _clock.Advance(49);
        var table = Bvlc.Decode(Exchange(receive, BvlcFunction.ReadForeignDeviceTable, []));
        Assert.Equal(BvlcFunction.ReadForeignDeviceTableAck, table.Function);
        var row = new BacnetReader(table.Body);
        Assert.Equal(Peer.EndPoint, Bvlc.ReadEndPoint(row));
        Assert.Equal(20, row.U16());
        Assert.Equal(1, row.U16());
        Assert.True(row.AtEnd);
        _clock.Advance(1);
        Assert.Empty(Bvlc.Decode(Exchange(receive, BvlcFunction.ReadForeignDeviceTable, [])).Body);
    }

    [Fact]
    public void Distribution_table_includes_local_endpoint_with_unicast_mask()
    {
        var receive = Bbmd(Peer.EndPoint);
        var table = Bvlc.Decode(Exchange(receive, BvlcFunction.ReadBroadcastDistributionTable, []));
        Assert.Equal(BvlcFunction.ReadBroadcastDistributionTableAck, table.Function);
        var row = new BacnetReader(table.Body);
        Assert.Equal(Peer.EndPoint, Bvlc.ReadEndPoint(row));
        Assert.Equal(uint.MaxValue, row.U32());
        Assert.Equal(Bvlc.ResultFrame(0x10), Exchange(receive, BvlcFunction.WriteBroadcastDistributionTable, []));
    }

    [Fact]
    public void Bad_registration_and_unregistered_or_malformed_distribution_are_rejected()
    {
        var receive = Bbmd(new(IPAddress.Loopback, 47808));
        Assert.Equal(Bvlc.ResultFrame(0x30), Exchange(receive, BvlcFunction.RegisterForeignDevice, [4]));
        Assert.Equal(Bvlc.ResultFrame(0x60), Exchange(receive, BvlcFunction.DistributeBroadcastToNetwork, [1, 0, 16, 8]));
        Exchange(receive, BvlcFunction.RegisterForeignDevice, [0, 12]);
        Assert.Equal(Bvlc.ResultFrame(0x60), Exchange(receive, BvlcFunction.DistributeBroadcastToNetwork, [1, 0, 16]));
        Exchange(receive, BvlcFunction.RegisterForeignDevice, [0, 0]);
        Assert.Empty(Bvlc.Decode(Exchange(receive, BvlcFunction.ReadForeignDeviceTable, [])).Body);
    }

    private static IPEndPoint Local(UdpClient client) => (IPEndPoint)client.Client.LocalEndPoint!;

    [Theory]
    [InlineData(UnconfirmedService.IAm)]
    [InlineData(UnconfirmedService.IHave)]
    [InlineData(UnconfirmedService.WhoHas)]
    [InlineData(UnconfirmedService.TimeSynchronization)]
    public void Distribution_rejects_incomplete_service_data_before_delivery(UnconfirmedService service)
    {
        var receive = Bbmd(new(IPAddress.Loopback, 47808));
        Exchange(receive, BvlcFunction.RegisterForeignDevice, [0, 12]);
        var npdu = new Npdu { Payload = Apdu.Unconfirmed(service, []).Encode() };
        Assert.Equal(Bvlc.ResultFrame(0x60), Exchange(receive, BvlcFunction.DistributeBroadcastToNetwork, npdu.Encode()));
    }

    [Fact]
    public async Task Loopback_foreign_device_discovery_preserves_origin_and_excludes_sender()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var source = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receive = Bbmd(Local(server));
        NpduEvent? delivered = null;
        async Task SendToServer(UdpClient client, Bvlc frame)
        {
            await client.SendAsync(frame.Encode(), Local(server), timeout.Token);
            var request = await server.ReceiveAsync(timeout.Token);
            Assert.True(receive(request.Buffer, request.RemoteEndPoint, (data, to) => server.Send(data, to), e => delivered = e));
        }
        foreach (var peer in new[] { source, other })
        {
            await SendToServer(peer, new(BvlcFunction.RegisterForeignDevice, [0, 9]));
            Assert.Equal(Bvlc.ResultFrame(0), (await peer.ReceiveAsync(timeout.Token)).Buffer);
        }
        var body = new Npdu { Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode() }.Encode();
        await SendToServer(source, new(BvlcFunction.DistributeBroadcastToNetwork, body));
        Assert.Equal(Bvlc.Forwarded(Local(source), body), (await other.ReceiveAsync(timeout.Token)).Buffer);
        Assert.Equal(Local(source), delivered?.Source);
        Assert.True(delivered?.Broadcast);
        Assert.Equal(0, source.Available);
    }

    [Fact]
    public async Task Loopback_truncated_read_is_rejected_then_valid_read_succeeds()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        static byte[] Frame(byte[] apdu) => new Bvlc(BvlcFunction.OriginalUnicastNpdu, new Npdu { Payload = apdu }.Encode()).Encode();
        static byte[] Payload(byte[] frame) => Npdu.Decode(Bvlc.Decode(frame).Body).Payload;
        async Task<Apdu> RoundTrip(byte[] bytes)
        {
            await client.SendAsync(Frame(bytes), Local(server), timeout.Token);
            var request = await server.ReceiveAsync(timeout.Token);
            var result = Assert.IsType<Apdu>(_handle(Payload(request.Buffer), new(request.RemoteEndPoint)));
            await server.SendAsync(Frame(result.Encode()), request.RemoteEndPoint, timeout.Token);
            return Apdu.Decode(Payload((await client.ReceiveAsync(timeout.Token)).Buffer));
        }
        var read = Apdu.Confirmed(8, ConfirmedService.ReadProperty, new ReadPropertyRequest(_sensor.Id, PropertyId.ObjectName).Encode()).Encode();
        Assert.Equal(PduType.Reject, (await RoundTrip(read[..^1])).Type);
        Assert.Equal("Zone T", Assert.Single(ReadPropertyRequest.DecodeAck((await RoundTrip(read)).Payload)).Value);
    }
}
