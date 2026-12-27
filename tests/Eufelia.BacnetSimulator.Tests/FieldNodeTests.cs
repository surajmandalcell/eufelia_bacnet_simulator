using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Eufelia.Core.Client;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.Tests;

public sealed class FieldNodeTests : IDisposable
{
    private readonly BacnetUdpTransport _wire = new(new() { Port = 0 });
    private Process? _node;
    private BacnetClient _client = null!;
    private IPEndPoint _endpoint = null!;

    // Exercise the actual solution build, including its argument parser and socket selection.
    private Task Start(string profile = "all", params string[] options) =>
        StartNode(profile, ["--status-http", "0", .. options]);

    private async Task StartNode(string profile, string[] options)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
        var path = Path.Combine(root.FullName, "src", "Eufelia.BacnetSimulator", "bin", output.Parent.Name,
            "net10.0", "eufelia-fieldnode.dll");
        Assert.True(File.Exists(path), $"Build Eufelia.BacnetSimulator.sln first. Missing {path}");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { path, "--profile", profile, "--bind", "127.0.0.1", "--port", "0" }
        };
        foreach (var option in options) start.ArgumentList.Add(option);
        _node = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string? line;
        do { line = await _node.StandardOutput.ReadLineAsync(timeout.Token); }
        while (line != null && !line.Contains(" UDP "));
        if (line == null) Assert.Fail(await _node.StandardError.ReadToEndAsync());
        _endpoint = IPEndPoint.Parse(line.Split(" UDP ")[1].Split(' ')[0]);
        Assert.Equal(IPAddress.Loopback, _endpoint.Address);
        _client = new(_wire);
        _wire.Start();
    }

    private async Task Discover(int count)
    {
        var frame = new Npdu { DestinationNetwork = Npdu.GlobalBroadcast,
            Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode() };
        _wire.SendRaw(new Bvlc(BvlcFunction.OriginalBroadcastNpdu, frame.Encode()).Encode(), _endpoint);
        await TestCampus.WaitFor(() => _client.Devices.Count >= count, $"{count} I-Am replies");
    }

    private BacnetAddress Address(uint id) => _client.Find(id)!.Address;
    private async Task<BacnetValue> Read(uint id, ObjectId obj, PropertyId property = PropertyId.PresentValue) =>
        Assert.Single(await _client.ReadAsync(Address(id), obj, property));

    [Fact]
    public async Task Global_discovery_exposes_eight_profiles_and_two_routed_stations()
    {
        await Start();
        await Discover(10);
        Assert.Equal(10, _client.Devices.Count);
        (uint Id, uint Vendor, string Model, string Sensor)[] expected =
        [
            (7001, 7, "PXC36.1-E.D", "AHU01.SUP.TMP"), (5101, 5, "Metasys FEC2611", "ZN-T"),
            (2401, 24, "ZN551", "zone_temp"), (3641, 364, "ECLYPSE ECY-303", "SpaceTemp"),
            (8001, 8, "enteliBUS eBMGR", "CHWS-Temp"), (8002, 8, "DAC-606", "ZoneTemp"),
            (8003, 8, "DAC-606", "ZoneTemp"), (1701, 17, "Spyder PUB6438S", "SpaceTemp"),
            (4231, 423, "Energy Valve EV100", "SupplyTemp"), (1001, 10, "SpaceLogic MP-V-7A", "RoomTemp")
        ];
        foreach (var (id, vendor, model, sensor) in expected)
        {
            var device = new ObjectId(ObjectType.Device, id);
            Assert.Equal(vendor, _client.Find(id)!.VendorId);
            Assert.Equal(vendor, (await Read(id, device, PropertyId.VendorIdentifier)).Value);
            Assert.Equal(model, (await Read(id, device, PropertyId.ModelName)).Value);
            Assert.Contains("Simulated", (await Read(id, device, PropertyId.Description)).ToString());
            var input = new ObjectId(ObjectType.AnalogInput, 1);
            Assert.Equal(sensor, (await Read(id, input, PropertyId.ObjectName)).Value);
            Assert.InRange((await Read(id, input)).AsDouble()!.Value, 1, 40);
            Assert.InRange((await Read(id, new(ObjectType.AnalogOutput, 1))).AsDouble()!.Value, 0, 100);
        }
        Assert.Equal(new BacnetAddress(_endpoint, 3001, "0B"), Address(8002));
        Assert.Equal(new BacnetAddress(_endpoint, 3001, "0C"), Address(8003));
        Assert.Equal(new BacnetAddress(_endpoint), Address(8001));
        Assert.Equal(64u, (await Read(8001, new(ObjectType.Device, 8001), PropertyId.MaxMaster)).Value);
        Assert.Empty(_client.DuplicateInstances);
    }

    [Fact]
    public async Task Independent_datagrams_discover_and_read_a_routed_device()
    {
        await Start();
        using var udp = new UdpClient(TestCampus.Loopback(0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // Global Who-Is, then ReadProperty(Model_Name) on network 3001, MAC 12, device 8003.
        await udp.SendAsync(Convert.FromHexString("810B000C0120FFFF00FF1008"), _endpoint, timeout.Token);
        var ids = new HashSet<string>();
        for (int i = 0; i < 10; i++)
        {
            var data = (await udp.ReceiveAsync(timeout.Token)).Buffer;
            int offset = (data[5] & 8) == 0 ? 6 : 9 + data[8];
            Assert.Equal("1000C4", Convert.ToHexString(data, offset, 3));
            Assert.True(ids.Add(Convert.ToHexString(data, offset + 3, 4)));
        }
        Assert.Contains("02001F43", ids);
        await udp.SendAsync(Convert.FromHexString("810A001601240BB9010CFF0005010C0C02001F431946"), _endpoint, timeout.Token);
        var reply = (await udp.ReceiveAsync(timeout.Token)).Buffer;
        Assert.EndsWith("0BB9010C30010C0C02001F4319463E7508004441432D3630363F", Convert.ToHexString(reply));
    }

    [Fact]
    public async Task Priority_eight_overrides_and_relinquishes_the_zone_setpoint()
    {
        await Start();
        await Discover(10);
        var setpoint = new ObjectId(ObjectType.AnalogValue, 1);
        var before = await Read(5101, setpoint);
        await _client.WriteAsync(Address(5101), setpoint, PropertyId.PresentValue, BacnetValue.Real(19), 8);
        Assert.Equal(19, (await Read(5101, setpoint)).AsDouble());
        Assert.Equal(19, (await _client.ReadPriorityArrayAsync(Address(5101), setpoint))[7]);
        await _client.WriteAsync(Address(5101), setpoint, PropertyId.PresentValue, BacnetValue.Null, 8);
        Assert.Equal(before, await Read(5101, setpoint));
        Assert.Null((await _client.ReadPriorityArrayAsync(Address(5101), setpoint))[7]);
        var damper = new ObjectId(ObjectType.AnalogOutput, 1);
        for (byte p = 1; p <= 16; p++)
            await _client.WriteAsync(Address(5101), damper, PropertyId.PresentValue, BacnetValue.Real(p), p);
        await Task.Delay(1100);
        for (byte p = 1; p <= 16; p++)
        {
            Assert.Equal(p, (await Read(5101, damper)).AsDouble());
            await _client.WriteAsync(Address(5101), damper, PropertyId.PresentValue, BacnetValue.Null, p);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Temperature_cov_includes_live_changes_after_initial_value(bool confirmed)
    {
        await Start();
        await Discover(10);
        var values = new ConcurrentQueue<double>();
        var sensor = new ObjectId(ObjectType.AnalogInput, 1);
        _client.CovReceived += e =>
        {
            if (e.Notification.Device == 7001 && e.Notification.Object == sensor && e.Notification.ProcessId == 51 &&
                e.Notification.PresentValue?.AsDouble() is double number) values.Enqueue(number);
        };
        await _client.SubscribeCovAsync(Address(7001), sensor, 51, confirmed, 30);
        await TestCampus.WaitFor(() => values.Distinct().Count() >= 2, "live supply temperature COV");
        await _client.UnsubscribeCovAsync(Address(7001), sensor, 51);
    }

    [Fact]
    public async Task Stuck_damper_feedback_stays_at_eight_percent_despite_command_then_recovers()
    {
        await StartNode("all", []);
        await Discover(10);
        using var http = new HttpClient { BaseAddress = new("http://127.0.0.1:8425/") };
        Assert.Contains("stuck-damper", await http.GetStringAsync("/"));
        async Task SetFault(string fault)
        {
            using var body = new StringContent(JsonSerializer.Serialize(new { fault }), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync("/api/fault", body);
            response.EnsureSuccessStatusCode();
        }
        await SetFault("stuck-damper");
        var feedback = new ObjectId(ObjectType.AnalogInput, 3);
        var command = new ObjectId(ObjectType.AnalogOutput, 1);
        await _client.WriteAsync(Address(5101), command, PropertyId.PresentValue, BacnetValue.Real(95), 8);
        await Task.Delay(1100);
        Assert.Equal(95, (await Read(5101, command)).AsDouble());
        Assert.Equal(8, (await Read(5101, feedback)).AsDouble());
        using var status = JsonDocument.Parse(await http.GetStringAsync("/api/health"));
        Assert.True(status.RootElement.GetProperty("simulated").GetBoolean());
        Assert.Equal("stuck-damper", status.RootElement.GetProperty("fault").GetString());
        await SetFault("none");
        await Task.Delay(1200);
        Assert.True((await Read(5101, feedback)).AsDouble() > 8);
    }

    [Fact]
    public async Task Segmented_reads_preserve_vendor_properties_and_weekly_schedule()
    {
        await Start("all", "--small-apdu", "128");
        await Discover(10);
        var device = new ObjectId(ObjectType.Device, 7001);
        Assert.Equal(128u, _client.Find(7001)!.MaxApdu);
        var all = await _client.ReadAllAsync(Address(7001), device);
        Assert.Equal(7u, all.Single(p => p.Property == PropertyId.VendorIdentifier).Values![0].Value);
        Assert.StartsWith("SIM-", all.Single(p => (uint)p.Property == 5100).Values![0].ToString());
        Assert.Equal("ZN-T", (await Read(5101, new(ObjectType.AnalogInput, 1), (PropertyId)2390)).Value);
        Assert.Equal("PI", (await Read(8001, new(ObjectType.Loop, 1), (PropertyId)1042)).Value);
        Assert.Equal(0u, (await Read(8001, new(ObjectType.Program, 1), (PropertyId)1042)).Value);
        var week = WeeklySchedule.FromValues(await _client.ReadAsync(Address(7001), new(ObjectType.Schedule, 1), PropertyId.WeeklySchedule));
        Assert.Equal(7, week.Count);
        Assert.Equal(TimeSpan.FromHours(7), week[0][0].Time);
        Assert.Empty(week[6]);
    }

    [Fact]
    public async Task Who_has_finds_a_routed_sensor_with_partial_RPM_and_trend_history()
    {
        await Start();
        await Discover(10);
        var found = new TaskCompletionSource<FoundObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.ObjectFound += obj => found.TrySetResult(obj);
        var who = Apdu.Unconfirmed(UnconfirmedService.WhoHas, new BacnetWriter().Context(3, "zone_temp").ToArray());
        var frame = new Npdu { DestinationNetwork = Npdu.GlobalBroadcast, Payload = who.Encode() };
        _wire.SendRaw(new Bvlc(BvlcFunction.OriginalBroadcastNpdu, frame.Encode()).Encode(), _endpoint);
        var sensor = await found.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new FoundObject(2401, new(ObjectType.AnalogInput, 1), "zone_temp"), sensor);
        var address = Address(sensor.Device);
        var result = Assert.Single(await _client.ReadManyAsync(address,
            [new(sensor.Object, [new(PropertyId.ObjectName), new((PropertyId)9999), new(PropertyId.PresentValue)])]));
        Assert.Equal(sensor.Name, Assert.Single(result.Properties[0].Values!).Value);
        Assert.Equal((ErrorClass.Property, ErrorCode.UnknownProperty), result.Properties[1].Error);
        Assert.InRange(Assert.Single(result.Properties[2].Values!).AsDouble()!.Value, 1, 40);
        var log = await _client.ReadLogAsync(address, new(ObjectType.TrendLog, 1), 10);
        Assert.NotEmpty(log.Records);
        Assert.InRange(log.Records[0].Value.AsDouble()!.Value, 1, 40);
    }

    [Fact]
    public async Task Bbmd_registers_a_foreign_device_and_distributes_discovery_once()
    {
        await Start("all", "--bbmd");
        using var foreign = new UdpClient(TestCampus.Loopback(0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task<Bvlc> Exchange(Bvlc request)
        {
            await foreign.SendAsync(request.Encode(), _endpoint, timeout.Token);
            return Bvlc.Decode((await foreign.ReceiveAsync(timeout.Token)).Buffer);
        }
        var result = await Exchange(new(BvlcFunction.RegisterForeignDevice, [0, 60]));
        Assert.Equal(Bvlc.ResultFrame(0), result.Encode());
        var table = await Exchange(new(BvlcFunction.ReadForeignDeviceTable, []));
        Assert.Equal(BvlcFunction.ReadForeignDeviceTableAck, table.Function);
        Assert.Equal(10, table.Body.Length);
        Assert.Equal(Bvlc.EncodeEndPoint((IPEndPoint)foreign.Client.LocalEndPoint!), table.Body[..6]);
        var who = Apdu.Unconfirmed(UnconfirmedService.WhoIs, new WhoIs(4231, 4231).Encode());
        var frame = new Npdu { DestinationNetwork = Npdu.GlobalBroadcast, Payload = who.Encode() };
        var response = await Exchange(new(BvlcFunction.DistributeBroadcastToNetwork, frame.Encode()));
        var identity = IAm.Decode(Apdu.Decode(Npdu.Decode(response.Body).Payload).Payload);
        Assert.Equal(4231u, identity.Instance);
        Assert.Equal(423u, identity.VendorId);
        Assert.Equal(Bvlc.ResultFrame(0), (await Exchange(new(BvlcFunction.RegisterForeignDevice, [0, 0]))).Encode());
        Assert.Empty((await Exchange(new(BvlcFunction.ReadForeignDeviceTable, []))).Body);
    }

    [Fact]
    public async Task Bbmd_is_disabled_by_default()
    {
        await Start();
        Assert.Equal(Registration.Refused, await _wire.RegisterForeignDeviceAsync(_endpoint, 60));
    }

    [Fact]
    public async Task Routed_clock_synchronization_only_changes_the_addressed_device()
    {
        await Start();
        await Discover(10);
        var time = new DateTime(2035, 7, 10, 12, 0, 0);
        _client.SetClock(Address(8002), time);
        async Task<DateOnly?> Date(uint id) => BacnetDate.Decode(Assert.IsType<byte[]>(
            (await Read(id, new(ObjectType.Device, id), PropertyId.LocalDate)).Value)).Exact;
        Assert.Equal(DateOnly.FromDateTime(time), await Date(8002));
        Assert.NotEqual(DateOnly.FromDateTime(time), await Date(8003));
    }

    [Fact]
    public async Task Restart_restores_communication_and_releases_routed_commands()
    {
        await Start();
        await Discover(10);
        var address = Address(8003);
        var command = new ObjectId(ObjectType.AnalogOutput, 1);
        await _client.WriteAsync(address, command, PropertyId.PresentValue, BacnetValue.Real(80), 8);
        Assert.Equal(80, (await _client.ReadPriorityArrayAsync(address, command))[7]);
        await _client.SetCommunicationAsync(address, false, 1, "eufelia");
        await _client.RestartAsync(address, true);
        Assert.Null((await _client.ReadPriorityArrayAsync(address, command))[7]);
    }

    [Fact]
    public async Task Small_apdu_aborts_long_reads_when_client_declines_segments()
    {
        await Start("siemens-pxc36", "--small-apdu", "50");
        using var client = new UdpClient(TestCampus.Loopback(0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = new ReadPropertyRequest(new(ObjectType.Device, 7001), PropertyId.ObjectList);
        var request = Apdu.Confirmed(72, ConfirmedService.ReadProperty, read.Encode()) with { AcceptsSegments = false };
        var frame = new Npdu { Payload = request.Encode(), ExpectingReply = true };
        await client.SendAsync(new Bvlc(BvlcFunction.OriginalUnicastNpdu, frame.Encode()).Encode(), _endpoint, timeout.Token);
        var reply = Apdu.Decode(Npdu.Decode(Bvlc.Decode((await client.ReceiveAsync(timeout.Token)).Buffer).Body).Payload);
        Assert.Equal(PduType.Abort, reply.Type);
        Assert.True(reply.FromServer);
        Assert.Equal(72, reply.InvokeId);
        Assert.Equal((byte)AbortReason.SegmentationNotSupported, reply.Reason);
    }

    [Fact]
    public async Task Slow_controller_delays_discovery_without_serializing_the_rack()
    {
        await Start("all", "--fault", "slow-controller");
        var start = Stopwatch.GetTimestamp();
        await Discover(10);
        Assert.True(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(750));
    }

    [Fact]
    public async Task Malformed_reply_truncates_only_the_loopback_unicast_datagram()
    {
        await Start("jci-fec2611", "--fault", "malformed-reply");
        using var client = new UdpClient(TestCampus.Loopback(0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var frame = new Npdu { Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode() };
        await client.SendAsync(new Bvlc(BvlcFunction.OriginalUnicastNpdu, frame.Encode()).Encode(), _endpoint, timeout.Token);
        var reply = (await client.ReceiveAsync(timeout.Token)).Buffer;
        Assert.Equal((byte)BvlcFunction.OriginalUnicastNpdu, reply[1]);
        Assert.Equal(reply.Length + 1, (reply[2] << 8) | reply[3]);
        Assert.Throws<BacnetDecodeException>(() => Bvlc.Decode(reply));
    }

    [Fact]
    public async Task Max_master_excludes_station_twelve()
    {
        await Start("delta-ebmgr", "--max-master", "11", "--device-id", "9100", "--name", "Lab");
        await Discover(2);
        Assert.Equal(11u, (await Read(9100, new(ObjectType.Device, 9100), PropertyId.MaxMaster)).Value);
        Assert.Equal("Lab", (await Read(9100, new(ObjectType.Device, 9100), PropertyId.ObjectName)).Value);
        Assert.Equal("0B", Address(9101).Mac);
        Assert.Null(_client.Find(9102));
    }

    [Fact]
    public async Task Directed_burst_delivers_24_scoped_requests_to_one_loopback_listener()
    {
        using var monitor = new UdpClient(TestCampus.Loopback(0));
        var local = (IPEndPoint)monitor.Client.LocalEndPoint!;
        await Start("jci-fec2611", "--storm", "--storm-target", local.ToString());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        for (var i = 1; i <= 24; i++)
        {
            var packet = await monitor.ReceiveAsync(timeout.Token);
            Assert.True(IPAddress.IsLoopback(packet.RemoteEndPoint.Address));
            // Context tags 0 and 1 both specify device 7001.
            Assert.Equal("810B000E010010080A1B591A1B59", Convert.ToHexString(packet.Buffer));
        }
    }

    public void Dispose()
    {
        _client?.Dispose();
        _wire.Dispose();
        if (_node is { HasExited: false }) { _node.Kill(); _node.WaitForExit(5000); }
        _node?.Dispose();
    }
}

internal static class TestCampus
{
    public static IPEndPoint Loopback(int port) => new(IPAddress.Loopback, port);

    public static async Task WaitFor(Func<bool> condition, string what, int seconds = 5)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(seconds), $"Timed out waiting for {what}");
            await Task.Delay(20);
        }
    }
}
