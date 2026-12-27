using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Eufelia.Core.Client;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.Tests;

public sealed class FieldNodeApiConsoleTests(FieldNodeApiConsoleTests.Host host) : IClassFixture<FieldNodeApiConsoleTests.Host>
{
    private static readonly int[] DeviceIds = [7001, 5101, 2401, 3641, 8001, 8002, 8003, 1701, 4231, 1001];

    private static JsonElement Device(JsonElement snapshot, int id) =>
        snapshot.GetProperty("controllers").EnumerateArray().Single(c => c.GetProperty("id").GetInt32() == id);

    private static JsonElement Point(JsonElement snapshot, int id, string key) =>
        Device(snapshot, id).GetProperty("points").EnumerateArray().Single(p => p.GetProperty("key").GetString() == key);

    [Fact]
    public async Task Snapshot_health_extends_the_health_route()
    {
        var old = await host.Get("/api/health");
        var health = (await host.Get("/api/snapshot")).GetProperty("health");
        foreach (var name in new[] { "hostname", "adapter", "ip", "broadcast", "online", "udpPort", "rssBytes", "managedBytes",
                     "uptimeSeconds", "rx", "tx", "fault" })
        {
            Assert.Equal(old.GetProperty(name).ValueKind, health.GetProperty(name).ValueKind);
            Assert.NotEqual(JsonValueKind.Null, health.GetProperty(name).ValueKind);
        }
        Assert.Equal(60, health.GetProperty("rxHistory").GetArrayLength());
        Assert.Equal(60, health.GetProperty("txHistory").GetArrayLength());
        Assert.Equal(health.GetProperty("fault").GetString(), health.GetProperty("activeFault").GetString());
        Assert.True(health.GetProperty("bbmdEnabled").GetBoolean());
        Assert.InRange(health.GetProperty("totalRamBytes").GetInt64(), 1, long.MaxValue);
        Assert.True(health.TryGetProperty("availRamBytes", out _));
        Assert.True(health.TryGetProperty("cpuTempC", out _));
        Assert.True(health.TryGetProperty("load1m", out _));
        Assert.InRange(health.GetProperty("rssBytes").GetInt64(), 1, 75L << 20);
    }

    [Fact]
    public async Task Snapshot_describes_ten_controllers_and_their_points()
    {
        var snapshot = await host.Get("/api/snapshot");
        Assert.Equal(DeviceIds, snapshot.GetProperty("controllers").EnumerateArray().Select(c => c.GetProperty("id").GetInt32()));
        (int Id, string Category, int? Network, int Mac, int? Parent)[] expected =
        [
            (7001, "AHU", 3000, 1, 8001), (3641, "AHU", 3000, 4, 8001), (5101, "VAV", 3000, 2, 8001),
            (8001, "Plant Router", null, 0, null), (8003, "MS/TP Sub", 3001, 12, 8001), (4231, "Energy Valve", 3000, 6, 8001)
        ];
        foreach (var (id, category, network, mac, parent) in expected)
        {
            var device = Device(snapshot, id);
            int? Optional(string name) => device.GetProperty(name) is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : null;
            Assert.Equal(category, device.GetProperty("category").GetString());
            Assert.Equal(network, Optional("network"));
            Assert.Equal(mac, device.GetProperty("mac").GetInt32());
            Assert.Equal(parent, Optional("parentRouterId"));
            Assert.Equal(network != null, device.GetProperty("isRouted").GetBoolean());
        }
        Assert.Equal("Johnson Controls", Device(snapshot, 5101).GetProperty("vendorName").GetString());

        var output = Point(snapshot, 1701, "DamperCmd");
        Assert.Equal("AnalogOutput:1", output.GetProperty("objectId").GetString());
        Assert.Equal("AnalogOutput", output.GetProperty("objectType").GetString());
        Assert.Equal(1, output.GetProperty("instance").GetInt32());
        Assert.Equal("%", output.GetProperty("units").GetString());
        Assert.True(output.GetProperty("writable").GetBoolean());
        Assert.False(Point(snapshot, 1701, "SpaceTemp").GetProperty("writable").GetBoolean());
        Assert.Equal("K", Point(snapshot, 4231, "DeltaT").GetProperty("units").GetString());

        await Task.Delay(1500);
        var history = Point(await host.Get("/api/snapshot"), 1701, "SpaceTemp").GetProperty("history20");
        Assert.InRange(history.GetArrayLength(), 1, 20);
    }

    [Fact]
    public async Task Snapshot_lists_eight_faults_and_marks_only_compatible_controllers()
    {
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await host.Post("/api/fault", """{"fault":"low-delta-t"}""")).Status);
            var snapshot = await host.Get("/api/snapshot");
            var faults = snapshot.GetProperty("faults").EnumerateArray().ToList();
            Assert.Equal(8, faults.Count);
            foreach (var fault in faults)
            {
                Assert.Contains(fault.GetProperty("group").GetString(), new[] { "Mechanical", "Control", "Network" });
                Assert.NotEqual(fault.GetProperty("id").GetString(), fault.GetProperty("name").GetString());
                Assert.NotEmpty(fault.GetProperty("summary").GetString()!);
                Assert.NotEmpty(fault.GetProperty("howToDiagnose").GetString()!);
                Assert.NotEqual(0, fault.GetProperty("compatibleDevices").GetArrayLength());
            }
            var valve = faults.Single(f => f.GetProperty("id").GetString() == "low-delta-t").GetProperty("compatibleDevices");
            Assert.Equal(4231, Assert.Single(valve.EnumerateArray().ToList()).GetInt32());
            Assert.Equal("low-delta-t", Device(snapshot, 4231).GetProperty("activeFault").GetString());
            Assert.Equal("none", Device(snapshot, 5101).GetProperty("activeFault").GetString());
        }
        finally { await host.Post("/api/fault", """{"fault":"none"}"""); }
    }

    [Fact]
    public async Task Write_overrides_a_setpoint_notifies_a_subscriber_and_releases()
    {
        using var wire = new BacnetUdpTransport(new() { Port = 0 });
        using var client = new BacnetClient(wire);
        double? seen = null;
        client.CovReceived += e => { if (e.Notification.Device == 2401) seen = e.Notification.PresentValue?.AsDouble(); };
        wire.Start();
        var setpoint = new ObjectId(ObjectType.AnalogValue, 1);
        var zone = new BacnetAddress(host.Udp, 3000, "03");
        await client.SubscribeCovAsync(zone, setpoint, 7, false, 60);
        await TestCampus.WaitFor(() => seen == 23, "the first COV value");

        var (status, reply) = await host.Post("/api/write", """{"deviceId":2401,"pointName":"cool_stpt","value":19.5,"priority":5}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var point = reply.GetProperty("point");
        Assert.Equal(19.5, point.GetProperty("value").GetDouble());
        Assert.True(point.GetProperty("overridden").GetBoolean());
        Assert.Equal(5, point.GetProperty("priority").GetInt32());
        await TestCampus.WaitFor(() => seen == 19.5, "the COV value of the write");
        Assert.Equal(19.5, (await client.ReadPriorityArrayAsync(zone, setpoint))[4]);

        (status, reply) = await host.Post("/api/write", """{"deviceId":2401,"pointName":"cool_stpt","value":null,"priority":5}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(reply.GetProperty("point").GetProperty("overridden").GetBoolean());
        await TestCampus.WaitFor(() => seen == 23, "the COV value of the release");

        var snapshot = await host.Get("/api/snapshot");
        Assert.NotEqual(0, Device(snapshot, 2401).GetProperty("rxCount").GetInt64());
        Assert.NotEqual(0, Device(snapshot, 2401).GetProperty("txCount").GetInt64());
        var packets = snapshot.GetProperty("packets").EnumerateArray().ToList();
        Assert.InRange(packets.Count, 1, 50);
        var subscribe = packets.Last(p => p.GetProperty("service").GetString() == "SubscribeCov" && p.GetProperty("dir").GetString() == "rx");
        Assert.Equal(2401, subscribe.GetProperty("deviceId").GetInt32());
        Assert.Equal("127.0.0.1", subscribe.GetProperty("remoteIp").GetString());
        Assert.Equal(wire.LocalEndPoint.Port, subscribe.GetProperty("remotePort").GetInt32());
        Assert.Equal("AnalogValue:1", subscribe.GetProperty("summary").GetString());
        Assert.True(packets.Zip(packets.Skip(1)).All(p => p.First.GetProperty("seq").GetInt64() == p.Second.GetProperty("seq").GetInt64() + 1));
    }

    [Fact]
    public async Task Points_list_the_priorities_an_operator_holds()
    {
        async Task<string[]> Held(string body)
        {
            var (status, reply) = await host.Post("/api/write", $$"""{"deviceId":1701,"pointName":"DamperCmd",{{body}}}""");
            Assert.Equal(HttpStatusCode.OK, status);
            return [.. reply.GetProperty("point").GetProperty("commands").EnumerateObject().Select(c => $"{c.Name}={c.Value}")];
        }
        // The simulation fills slot 16 every second. That is no operator command.
        Assert.Empty(Point(await host.Get("/api/snapshot"), 1701, "DamperCmd").GetProperty("commands").EnumerateObject());
        Assert.False(Point(await host.Get("/api/snapshot"), 1701, "SpaceTemp").TryGetProperty("commands", out _));
        Assert.Equal(["10=40"], await Held("\"value\":40,\"priority\":10"));
        Assert.Equal(["8=60", "10=40"], await Held("\"value\":60"));
        Assert.Equal(["8=60", "10=40", "16=20"], await Held("\"value\":20,\"priority\":16"));
        Assert.Equal(["10=40", "16=20"], await Held("\"value\":null"));
        Assert.Equal(["16=20"], await Held("\"value\":null,\"priority\":10"));
        Assert.Empty(await Held("\"value\":null,\"priority\":16"));
    }

    [Theory]
    [InlineData("""{"deviceId":9,"pointName":"ZN-SP","value":1}""", 404, "Unknown")]
    [InlineData("""{"deviceId":5101,"pointName":"nope","value":1}""", 404, "Unknown")]
    [InlineData("""{"deviceId":5101,"pointName":"ZN-T","value":1}""", 400, "WriteAccessDenied")]
    [InlineData("""{"deviceId":5101,"pointName":"ZN-SP","value":400}""", 400, "ValueOutOfRange")]
    [InlineData("""{"deviceId":5101,"pointName":"ZN-SP","value":1e999}""", 400, "ValueOutOfRange")]
    [InlineData("""{"deviceId":5101,"pointName":"OCC-CMD","value":0.5}""", 400, "ValueOutOfRange")]
    [InlineData("""{"deviceId":5101,"pointName":"ZN-SP"}""", 400, "Invalid")]
    [InlineData("""{"deviceId":5101,"pointName":"ZN-SP","value":"20"}""", 400, "Invalid")]
    [InlineData("""{"deviceId":5101,"pointName":"ZN-SP","value":20,"priority":0}""", 400, "Invalid")]
    [InlineData("""{"deviceId":5101,"pointName":"ZN-SP","value":20,"priority":17}""", 400, "Invalid")]
    [InlineData("""{"deviceId":-1,"pointName":"ZN-SP","value":20}""", 400, "Invalid")]
    [InlineData("[]", 400, "Invalid")]
    public async Task Refused_write_changes_nothing(string json, int status, string error)
    {
        var reply = await host.Post("/api/write", json);
        Assert.Equal(status, (int)reply.Status);
        Assert.Contains(error, reply.Body.GetProperty("error").GetString());
        Assert.False(Point(await host.Get("/api/snapshot"), 5101, "ZN-SP").GetProperty("overridden").GetBoolean());
    }

    // Each unhandled exception ended one of the four HTTP readers, and the fourth ended the process.
    [Theory]
    [InlineData("/api/fault", """{"fault":"\ud800"}""")]
    [InlineData("/api/write", """{"deviceId":5101,"pointName":"\ud800","value":1}""")]
    public async Task Invalid_text_does_not_stop_the_HTTP_readers(string path, string json)
    {
        for (int i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.BadRequest, (await host.Post(path, json)).Status);
        await host.Get("/api/health");
    }

    [Theory]
    [InlineData("/api/write")]
    [InlineData("/api/broadcast-iam")]
    public async Task Another_website_cannot_send_commands(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("""{"deviceId":5101,"pointName":"ZN-SP","value":19}""", Encoding.UTF8, "application/json"),
            Headers = { { "Origin", "http://example.com" } }
        };
        using var response = await host.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Broadcast_announces_every_controller_to_the_subnet_and_foreign_devices()
    {
        using var wire = new BacnetUdpTransport(new() { Port = 0 });
        using var client = new BacnetClient(wire);
        wire.Start();
        Assert.Equal(Registration.Accepted, await wire.RegisterForeignDeviceAsync(host.Udp, 60));

        using (var empty = await host.Http.PostAsync("/api/broadcast-iam", null)) Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        var (status, reply) = await host.Post("/api/broadcast-iam", "{}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(10, reply.GetProperty("sent").GetInt32());
        Assert.Equal(host.Udp.ToString(), reply.GetProperty("destination").GetString());

        await TestCampus.WaitFor(() => client.Devices.Count == 10, "ten announcements");
        Assert.Equal(DeviceIds.Order(), client.Devices.Select(d => (int)d.Instance).Order());
        Assert.Equal(new BacnetAddress(host.Udp, 3001, "0B"), client.Find(8002)!.Address);
        Assert.Equal(5u, client.Find(5101)!.VendorId);
        var sent = (await host.Get("/api/snapshot")).GetProperty("packets").EnumerateArray()
            .Where(p => p.GetProperty("service").GetString() == "IAm" && p.GetProperty("dir").GetString() == "tx");
        Assert.Equal(DeviceIds.Order(), sent.Select(p => p.GetProperty("deviceId").GetInt32()).Distinct().Order());
    }

    [Fact]
    public async Task Device_instances_are_unique_and_match_the_status_API()
    {
        var devices = await host.Get("/api/devices");
        var ids = devices.GetProperty("controllers").EnumerateArray().Select(d => d.GetProperty("id").GetInt32());
        Assert.Equal(DeviceIds.Order(), ids.Order());
        Assert.True((await host.Get("/api/status")).TryGetProperty("activeFault", out _));
    }

    // Eufelia.Tests has no reference to the standalone FieldNode executable.
    private Type RuntimeType(string name) => Assembly.LoadFrom(host.Binary).GetType("Eufelia.FieldNode.Runtime." + name, throwOnError: true)!;
    private static T Get<T>(object from, string name) => (T)from.GetType().GetProperty(name)!.GetValue(from)!;

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private (Action<byte[], bool> Record, Func<object> Read) Buffer(TimeProvider clock)
    {
        var type = RuntimeType("PacketRingBuffer");
        Func<ushort?, byte[], uint?> device = (network, mac) => network == 3000 && mac is [2] ? 5101u : null;
        var buffer = Activator.CreateInstance(type, clock, device)!;
        var peer = new IPEndPoint(IPAddress.Parse("192.0.2.7"), 47808);
        var local = new IPEndPoint(IPAddress.Any, 47808);
        return ((data, sent) => type.GetMethod("Record")!.Invoke(buffer,
                [new FrameEvent(DateTime.UtcNow, sent ? local : peer, sent ? peer : local, data), sent]),
            () => type.GetMethod("Read")!.Invoke(buffer, null)!);
    }

    private static byte[] Frame(Apdu apdu, ushort? network = null, params byte[] mac) => new Bvlc(BvlcFunction.OriginalUnicastNpdu,
        new Npdu { DestinationNetwork = network, DestinationMac = mac, Payload = apdu.Encode() }.Encode()).Encode();

    private static readonly byte[] WhoIsFrame = Frame(Apdu.Unconfirmed(UnconfirmedService.WhoIs, []));

    [Fact]
    public void Ring_keeps_the_last_80_packets_newest_first()
    {
        var (record, read) = Buffer(new Clock());
        Assert.Empty(Get<Array>(read(), "Packets"));
        for (int i = 0; i < 200; i++) record(WhoIsFrame, i % 4 == 0);
        var view = read();
        Assert.Equal((150L, 50L), (Get<long>(view, "Rx"), Get<long>(view, "Tx")));
        Assert.Equal(Enumerable.Range(121, 80).Reverse().Select(i => (long)i),
            Get<Array>(view, "Packets").Cast<object>().Select(p => Get<long>(p, "Seq")));
    }

    [Fact]
    public void Rate_buckets_hold_one_minute_and_forget_older_seconds()
    {
        var clock = new Clock();
        var (record, read) = Buffer(clock);
        void Send(int count, bool sent) { for (int i = 0; i < count; i++) record(WhoIsFrame, sent); }
        Send(3, false);
        clock.Advance(1);
        Send(2, true);
        clock.Advance(4);
        Send(1, false);
        var view = read();
        Assert.Equal([3, 0, 0, 0, 0, 1], Get<int[]>(view, "RxRate")[^6..]);
        Assert.Equal([0, 2, 0, 0, 0, 0], Get<int[]>(view, "TxRate")[^6..]);
        clock.Advance(55);
        view = read();
        Assert.Equal(60, Get<int[]>(view, "RxRate").Length);
        Assert.Equal(1, Get<int[]>(view, "RxRate").Sum());
        Assert.Equal(2, Get<int[]>(view, "TxRate")[0]);
        clock.Advance(1000);
        view = read();
        Assert.Equal(0, Get<int[]>(view, "RxRate").Sum() + Get<int[]>(view, "TxRate").Sum());
        Assert.Equal((4L, 2L), (Get<long>(view, "Rx"), Get<long>(view, "Tx")));
    }

    [Fact]
    public async Task Ring_counts_every_packet_from_parallel_writers()
    {
        var (record, read) = Buffer(TimeProvider.System);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(n => Task.Run(() =>
        {
            for (int i = 0; i < 1000; i++) { record(WhoIsFrame, n % 2 == 0); if (i % 100 == 0) read(); }
        })));
        var view = read();
        Assert.Equal((2000L, 2000L), (Get<long>(view, "Rx"), Get<long>(view, "Tx")));
        Assert.Equal(80, Get<Array>(view, "Packets").Cast<object>().Select(p => Get<long>(p, "Seq")).Distinct().Count());
    }

    [Fact]
    public void Packets_name_the_service_and_survive_hostile_frames()
    {
        var (record, read) = Buffer(new Clock());
        (string Service, string Summary, uint? Device) Last(byte[] data)
        {
            record(data, false);
            var packet = Get<Array>(read(), "Packets").GetValue(0)!;
            Assert.Equal(data.Length, Get<int>(packet, "Bytes"));
            Assert.InRange(Get<string>(packet, "Summary").Length, 1, 121);
            return (Get<string>(packet, "Service"), Get<string>(packet, "Summary"),
                (uint?)packet.GetType().GetProperty("DeviceId")!.GetValue(packet));
        }

        Assert.Equal(("WhoIs", "All devices", null), Last(WhoIsFrame));
        Assert.Equal(("IAm", "Device 4000, vendor 555", 4000u),
            Last(Frame(Apdu.Unconfirmed(UnconfirmedService.IAm, new IAm(4000, 1476, 0, 555).Encode()))));
        var setpoint = new ObjectId(ObjectType.AnalogValue, 1);
        Assert.Equal(("ReadProperty", "AnalogValue:1 PresentValue", 5101u), Last(Frame(Apdu.Confirmed(1,
            ConfirmedService.ReadProperty, new ReadPropertyRequest(setpoint, PropertyId.PresentValue).Encode()), 3000, 2)));
        byte[] Write(BacnetValue value) => Frame(Apdu.Confirmed(1, ConfirmedService.WriteProperty,
            new WritePropertyRequest(setpoint, PropertyId.PresentValue, [value], 8).Encode()), 3000, 2);
        Assert.Equal(("WriteProperty", "AnalogValue:1 PresentValue = 19.5, priority 8", 5101u), Last(Write(BacnetValue.Real(19.5))));
        Last(Write(BacnetValue.Text(new string('x', 1000))));
        Assert.Equal("Malformed", Last([]).Service);
        Assert.Equal("Malformed", Last(new byte[2000]).Service);

        var random = new Random(8425);
        var valid = Write(BacnetValue.Real(1));
        for (int i = 0; i < 5000; i++)
        {
            var data = (byte[])valid.Clone();
            for (int n = 0; n < 3; n++) data[random.Next(4, data.Length)] = (byte)random.Next(256);
            Last(data);
        }
    }

    private object Hardware(string root) => RuntimeType("HardwareTelemetry").GetMethod("Read")!.Invoke(null, [root])!;
    private static object? Reading(object from, string name) => from.GetType().GetProperty(name)!.GetValue(from);

    [Fact]
    public void Reads_the_board_files_of_a_Pi()
    {
        var root = Directory.CreateTempSubdirectory("fieldnode-board");
        try
        {
            void Put(string path, string text)
            {
                var file = Path.Combine(root.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }
            Put("sys/class/thermal/thermal_zone0/temp", "48312\n");
            Put("proc/loadavg", "0.42 0.30 0.10 1/123 4567\n");
            Put("proc/meminfo", "MemTotal:         437000 kB\nMemFree:           50000 kB\nMemAvailable:     201000 kB\n");
            var board = Hardware(root.FullName);
            Assert.Equal(48.312, Reading(board, "CpuTempC"));
            Assert.Equal(0.42, Reading(board, "Load1m"));
            Assert.Equal(437000L * 1024, Reading(board, "TotalRamBytes"));
            Assert.Equal(201000L * 1024, Reading(board, "AvailRamBytes"));
            Put("sys/class/thermal/thermal_zone0/temp", "not a number");
            Assert.Null(Reading(Hardware(root.FullName), "CpuTempC"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Falls_back_without_the_Linux_files()
    {
        var board = Hardware(Path.Combine(AppContext.BaseDirectory, "no-such-root"));
        Assert.Null(Reading(board, "CpuTempC"));
        Assert.Null(Reading(board, "Load1m"));
        Assert.InRange((long)Reading(board, "TotalRamBytes")!, 1, long.MaxValue);
        if (Reading(board, "AvailRamBytes") is long available) Assert.InRange(available, 0, long.MaxValue);
    }

    public sealed class Host : IAsyncLifetime
    {
        private Process? _process;
        public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(8) };
        public IPEndPoint Udp { get; private set; } = null!;
        public string Binary { get; private set; } = null!;

        public async Task<JsonElement> Get(string path)
        {
            using var response = await Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
            Assert.True(json.GetProperty("simulated").GetBoolean());
            return json;
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, string json)
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(path, content);
            return (response.StatusCode, JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync()));
        }

        public async Task InitializeAsync()
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            Binary = Path.Combine(root.FullName, "src", "Eufelia.BacnetSimulator", "bin", output.Parent.Name, "net10.0", "eufelia-fieldnode.dll");
            Assert.True(File.Exists(Binary), $"Build Eufelia.BacnetSimulator.sln first. Missing {Binary}");
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Http.BaseAddress = new($"http://127.0.0.1:{port}/");
            _process = Process.Start(new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true, UseShellExecute = false,
                ArgumentList = { Binary, "--bind", "127.0.0.1", "--port", "0", "--status-http", port.ToString(), "--bbmd" },
                Environment = { ["DOTNET_GCHeapHardLimit"] = "0x6000000", ["DOTNET_EnableDiagnostics"] = "0" }
            })!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (await _process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (!line.Contains(" UDP ")) continue;
                Udp = IPEndPoint.Parse(line.Split(" UDP ")[1].Split(' ')[0]);
                return;
            }
            Assert.Fail("The Pi host exited before opening its BACnet socket.");
        }

        public async Task DisposeAsync()
        {
            Http.Dispose();
            if (_process is { HasExited: false })
            {
                _process.Kill();
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            _process?.Dispose();
        }
    }
}
