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

/// <summary>Faults of single controllers, allowed hosts, the start clock, announcements and multi-state points.</summary>
public sealed class FieldNodeOperationTests(FieldNodeApiConsoleTests.Host host) : IClassFixture<FieldNodeApiConsoleTests.Host>
{
    private const string Modes = """
        {"id":"modes","name":"Modes","devices":[{"id":41,"name":"FCU","points":[
          {"key":"Occupancy","objectType":"MultiStateInput","initial":2,"stateText":["Occupied","Unoccupied"]},
          {"key":"Speed","objectType":"MultiStateOutput","initial":1,"numberOfStates":4},
          {"key":"Mode","objectType":"MultiStateValue","initial":2,"numberOfStates":3,"stateText":["Off","Low","High"]}
        ]}]}
        """;

    private static readonly ObjectId Occupancy = new(ObjectType.MultiStateInput, 1), Speed = new(ObjectType.MultiStateOutput, 1),
        Mode = new(ObjectType.MultiStateValue, 1);

    private async Task Load(object site)
    {
        var (status, body) = await host.Post("/api/templates/load", JsonSerializer.Serialize(site));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
    }

    private async Task Lab()
    {
        await Load(new { presetId = "lab-10-vendors" });
        await host.Post("/api/fault", """{"fault":"none"}""");
    }

    private static Dictionary<string, string> Faults(JsonElement answer) => answer.GetProperty("deviceFaults")
        .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);

    private async Task<JsonElement> Controller(int id) => (await host.Get("/api/controllers")).GetProperty("controllers")
        .EnumerateArray().Single(c => c.GetProperty("id").GetInt32() == id);

    private async Task<JsonElement> Fault(string json, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var (status, body) = await host.Post("/api/fault", json);
        Assert.True(status == expected, $"{(int)status} {body}");
        return body;
    }

    [Fact]
    public async Task A_fault_stays_on_the_controller_it_was_given_to()
    {
        await Lab();
        var reply = await Fault("""{"fault":"stuck-damper","deviceId":5101}""");
        Assert.Equal(5101, reply.GetProperty("deviceId").GetInt32());
        Assert.Equal(new() { ["5101"] = "stuck-damper" }, Faults(reply));
        reply = await Fault("""{"fault":"low-delta-t","deviceId":4231}""");
        Assert.Equal(new() { ["5101"] = "stuck-damper", ["4231"] = "low-delta-t" }, Faults(reply));
        var health = await host.Get("/api/health");
        Assert.Equal("none", health.GetProperty("fault").GetString());
        Assert.Equal(2, Faults(health).Count);

        await TestCampus.WaitFor(() => Controller(5101).Result.GetProperty("points").GetProperty("DPR-POS").GetDouble() == 8, "stuck damper");
        var shown = (await host.Get("/api/snapshot")).GetProperty("controllers").EnumerateArray()
            .ToDictionary(c => c.GetProperty("id").GetInt32(), c => c.GetProperty("activeFault").GetString());
        Assert.Equal(new() { [5101] = "stuck-damper", [4231] = "low-delta-t" }, shown.Where(c => c.Value != "none").ToDictionary());
        // This controller has the same damper, but no fault.
        Assert.NotEqual(8, (await Controller(2401)).GetProperty("points").GetProperty("damper_pos").GetDouble());

        Assert.Equal(new() { ["4231"] = "low-delta-t" }, Faults(await Fault("""{"fault":"none","deviceId":5101}""")));
        await Fault("""{"fault":"none"}""");
    }

    [Theory]
    [InlineData("""{"fault":"sensor-drift"}""")]
    [InlineData("""{"fault":"sensor-drift","deviceId":null}""")]
    [InlineData("""{"fault":"sensor-drift","deviceId":"all"}""")]
    public async Task A_fault_for_all_controllers_replaces_the_single_ones(string json)
    {
        await Lab();
        await Fault("""{"fault":"stuck-damper","deviceId":5101}""");
        var reply = await Fault(json);
        Assert.Equal(JsonValueKind.Null, reply.GetProperty("deviceId").ValueKind);
        Assert.Equal("sensor-drift", Faults(reply)["5101"]);
        Assert.True(Faults(reply).Count > 1);
        // One controller can still leave the site-wide fault.
        Assert.DoesNotContain("5101", Faults(await Fault("""{"fault":"none","deviceId":5101}""")).Keys);
        Assert.Empty(Faults(await Fault("""{"fault":"none"}""")));
    }

    [Theory]
    [InlineData("""{"fault":"stuck-damper","deviceId":9}""", "no controller 9")]
    [InlineData("""{"fault":"low-delta-t","deviceId":5101}""", "no equipment")]
    [InlineData("""{"fault":"stuck-damper","deviceId":"5101x"}""", null)]
    [InlineData("""{"fault":"stuck-damper","deviceId":-1}""", null)]
    [InlineData("""{"fault":"stuck-damper","deviceId":1.5}""", null)]
    public async Task A_fault_that_fits_no_controller_changes_nothing(string json, string? reason)
    {
        await Lab();
        await Fault("""{"fault":"stuck-damper","deviceId":2401}""");
        var body = await Fault(json, HttpStatusCode.BadRequest);
        if (reason != null) Assert.Contains(reason, body.GetProperty("errors")[0].GetString());
        Assert.Equal(new() { ["2401"] = "stuck-damper" }, Faults(await host.Get("/api/health")));
        await Fault("""{"fault":"none"}""");
    }

    [Fact]
    public async Task Another_host_name_needs_the_flag_or_the_variable()
    {
        await using var node = await Node.Start(new() { ["FIELDNODE_ALLOWED_HOSTS"] = "lab.example, 10.9.8.7" },
            "--allowed-host", "Fieldnode.Lan", "--allowed-host", "second.lan");
        foreach (var name in new[] { "fieldnode.lan", "FIELDNODE.LAN:8425", "second.lan", "lab.example", "10.9.8.7:80", "localhost" })
            Assert.Equal(HttpStatusCode.OK, (await node.Write(name)).Status);
        Assert.Equal(HttpStatusCode.OK, (await node.Write("lab.example", "https://lab.example")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await node.Write("lab.example", "https://evil.example")).Status);

        var (status, body) = await node.Write("evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("Host 'evil.example' is not allowed for writes. Pass --allowed-host evil.example (or set FIELDNODE_ALLOWED_HOSTS).",
            body.GetProperty("error").GetString());
        // Without the flag the protection is unchanged.
        Assert.Equal(HttpStatusCode.Forbidden, (await Node.Write(host.Http, "fieldnode.lan")).Status);
    }

    [Fact]
    public async Task A_paused_start_gives_the_same_readings_every_time()
    {
        string[] options = ["--start", "2026-07-15T14:00", "--speed", "0", "--fault", "5101:stuck-damper", "--fault", "4231:low-delta-t"];
        await using var first = await Node.Start([], options);
        await using var second = await Node.Start([], options);
        async Task<string> Points(Node node) => string.Join('\n', (await node.Get("/api/controllers")).GetProperty("controllers")
            .EnumerateArray().Select(c => $"{c.GetProperty("id")} {c.GetProperty("points")}"));

        var before = await Points(first);
        await Task.Delay(2200);
        Assert.Equal(before, await Points(first));
        Assert.Equal(before, await Points(second));
        var clock = (await first.Get("/api/snapshot")).GetProperty("clock");
        Assert.StartsWith("2026-07-15T14:00:00", clock.GetProperty("simTimeIso").GetString());
        Assert.True(clock.GetProperty("paused").GetBoolean());
        Assert.Equal(new() { ["5101"] = "stuck-damper", ["4231"] = "low-delta-t" }, Faults(await first.Get("/api/health")));
    }

    [Fact]
    public async Task Speed_moves_the_clock_from_the_start_time()
    {
        await using var node = await Node.Start([], "--start", "2026-07-15T06:00:00Z", "--speed", "300");
        DateTime Now() => DateTime.Parse(node.Get("/api/snapshot").Result.GetProperty("clock").GetProperty("simTimeIso").GetString()!,
            null, System.Globalization.DateTimeStyles.RoundtripKind);
        await TestCampus.WaitFor(() => Now().TimeOfDay >= TimeSpan.FromMinutes(6 * 60 + 10), "ten simulated minutes");
        Assert.Equal(new(2026, 7, 15), DateOnly.FromDateTime(Now()));
    }

    [Theory]
    [InlineData("--speed requires", "--speed", "2")]
    [InlineData("--start requires", "--start", "tomorrow")]
    [InlineData("--start requires", "--start", "07/15/2026")]
    [InlineData("--allowed-host requires", "--allowed-host", "http://lab.example")]
    [InlineData("--allowed-host requires", "--allowed-host", "lab.example:8425")]
    [InlineData("only once", "--fault", "5101:stuck-damper", "--fault", "5101:sensor-drift")]
    [InlineData("only once", "--fault", "stuck-damper", "--fault", "sensor-drift")]
    [InlineData("--fault", "--fault", "5101:storm")]
    [InlineData("no controller 9", "--fault", "9:stuck-damper")]
    public async Task A_wrong_option_stops_the_start_with_a_reason(string reason, params string[] options)
    {
        using var process = Node.Launch(host.Binary, [], ["--bind", "127.0.0.1", "--port", "0", "--status-http", "0", .. options]);
        var error = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains(reason, await error);
        Assert.DoesNotContain("   at ", await error);
    }

    [Fact]
    public async Task Announces_each_controller_once_at_the_start()
    {
        await using var node = await Node.Start([]);
        var packets = (await node.Get("/api/snapshot")).GetProperty("packets").EnumerateArray()
            .Where(p => p.GetProperty("dir").GetString() == "tx" && p.GetProperty("service").GetString() == "IAm")
            .Select(p => p.GetProperty("deviceId").GetInt32()).ToArray();
        Assert.Equal(10, packets.Length);
        Assert.Equal(10, packets.Distinct().Count());
        using var udp = new Wire(node.Udp);
        Assert.Equal(1u, await udp.Revision(5101));
    }

    [Fact]
    public async Task A_reload_announces_the_site_and_raises_the_database_revision()
    {
        await Lab();
        using var udp = new Wire(host.Udp);
        var heard = new ConcurrentQueue<uint>();
        Assert.Equal(Registration.Accepted, await udp.Transport.RegisterForeignDeviceAsync(host.Udp, 60));
        udp.Transport.NpduReceived += e =>
        {
            var apdu = Apdu.Decode(e.Npdu.Payload);
            if (apdu.Type == PduType.UnconfirmedRequest && apdu.Service == (byte)UnconfirmedService.IAm)
                heard.Enqueue(IAm.Decode(apdu.Payload).Instance);
        };
        await Load(new { templateJson = Modes });
        await TestCampus.WaitFor(() => !heard.IsEmpty, "I-Am after a reload");
        var before = await udp.Revision(41);
        await Load(new { templateJson = Modes.Replace("\"Mode\"", "\"FanMode\"") });
        Assert.Equal(before + 1, await udp.Revision(41));
        await Task.Delay(300);
        Assert.Equal([41u, 41u], heard.ToArray());
        // A refused template changes nothing.
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Post("/api/templates/load", """{"templateJson":"{"}""")).Status);
        Assert.Equal(before + 1, await udp.Revision(41));
    }

    [Fact]
    public async Task A_reload_keeps_the_fault_of_a_controller_that_is_still_there()
    {
        await Lab();
        await Fault("""{"fault":"stuck-damper","deviceId":5101}""");
        await Load(new { presetId = "lab-10-vendors" });
        Assert.Equal(new() { ["5101"] = "stuck-damper" }, Faults(await host.Get("/api/health")));
        await Load(new { templateJson = Modes });
        Assert.Empty(Faults(await host.Get("/api/health")));
    }

    [Fact]
    public async Task Multi_state_points_use_unsigned_states_from_one()
    {
        await Load(new { templateJson = Modes });
        using var udp = new Wire(host.Udp);
        foreach (var (id, state, count) in new[] { (Occupancy, 2u, 2u), (Speed, 1u, 4u), (Mode, 2u, 3u) })
        {
            Assert.Equal(BacnetValue.Unsigned(state), await udp.Read(id));
            Assert.Equal(BacnetValue.Unsigned(count), await udp.Read(id, PropertyId.NumberOfStates));
        }
        Assert.Equal(["Off", "Low", "High"], (await udp.Client.ReadAsync(udp.Peer, Mode, PropertyId.StateText)).Select(v => v.Value));
        Assert.Equal(BacnetValue.Unsigned(3), await udp.Read(Mode, PropertyId.StateText, 0));
        Assert.Equal("High", (await udp.Read(Mode, PropertyId.StateText, 3)).Value);
        await Refused(ErrorCode.InvalidArrayIndex, () => udp.Read(Mode, PropertyId.StateText, 4));
        // No texts were given for this one, and states have no units.
        await Refused(ErrorCode.UnknownProperty, () => udp.Read(Speed, PropertyId.StateText));
        await Refused(ErrorCode.UnknownProperty, () => udp.Read(Mode, PropertyId.Units));

        var all = Assert.Single(await udp.Client.ReadManyAsync(udp.Peer, [new(Mode, [new(PropertyId.All)])])).Properties;
        Assert.All(all, p => Assert.Null(p.Error));
        Assert.Equal(BacnetValue.Unsigned(2), Assert.Single(all.Single(p => p.Property == PropertyId.PresentValue).Values!));
        Assert.Equal(16, all.Single(p => p.Property == PropertyId.PriorityArray).Values!.Count);
        Assert.DoesNotContain(all, p => p.Property is PropertyId.Units or PropertyId.CovIncrement);
    }

    [Fact]
    public async Task Multi_state_writes_use_the_priority_array_and_notify_subscribers()
    {
        await Load(new { templateJson = Modes });
        using var udp = new Wire(host.Udp);
        var heard = new ConcurrentQueue<BacnetValue>();
        udp.Client.CovReceived += e => heard.Enqueue(e.Notification.PresentValue!.Value);
        await udp.Client.SubscribeCovAsync(udp.Peer, Mode, 7, false, 30);
        Task Write(ObjectId id, BacnetValue value) => udp.Client.WriteAsync(udp.Peer, id, PropertyId.PresentValue, value, 8);

        await Write(Mode, BacnetValue.Unsigned(3));
        Assert.Equal(BacnetValue.Unsigned(3), await udp.Read(Mode));
        Assert.Equal(BacnetValue.Unsigned(3), await udp.Read(Mode, PropertyId.PriorityArray, 8));
        await Refused(ErrorCode.ValueOutOfRange, () => Write(Mode, BacnetValue.Unsigned(0)));
        await Refused(ErrorCode.ValueOutOfRange, () => Write(Mode, BacnetValue.Unsigned(4)));
        await Refused(ErrorCode.InvalidDataType, () => Write(Mode, BacnetValue.Real(2)));
        await Refused(ErrorCode.WriteAccessDenied, () => Write(Occupancy, BacnetValue.Unsigned(1)));
        await Write(Mode, BacnetValue.Null);
        Assert.Equal(BacnetValue.Unsigned(2), await udp.Read(Mode));
        await TestCampus.WaitFor(() => heard.Count == 3, "three notifications");
        Assert.Equal([BacnetValue.Unsigned(2), BacnetValue.Unsigned(3), BacnetValue.Unsigned(2)], heard.ToArray());

        // The console sends a plain number. Half a state is not a state.
        Assert.Equal(HttpStatusCode.OK, (await host.Post("/api/write", """{"deviceId":41,"pointName":"Speed","value":4}""")).Status);
        Assert.Equal(BacnetValue.Unsigned(4), await udp.Read(Speed));
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Post("/api/write", """{"deviceId":41,"pointName":"Speed","value":1.5}""")).Status);
        var point = (await host.Get("/api/snapshot")).GetProperty("controllers")[0].GetProperty("points").EnumerateArray()
            .Single(p => p.GetProperty("key").GetString() == "Mode");
        Assert.Equal(3, point.GetProperty("numberOfStates").GetInt32());
        Assert.Equal("Low", point.GetProperty("stateText")[1].GetString());
    }

    [Theory]
    [InlineData("\"objectType\":\"MultiStateValue\",\"initial\":1", "numberOfStates")]
    [InlineData("\"objectType\":\"MultiStateValue\",\"initial\":1,\"numberOfStates\":0", "numberOfStates")]
    [InlineData("\"objectType\":\"MultiStateValue\",\"initial\":1,\"numberOfStates\":257", "numberOfStates")]
    [InlineData("\"objectType\":\"MultiStateValue\",\"initial\":1,\"numberOfStates\":3,\"stateText\":[\"Off\"]", "stateText")]
    [InlineData("\"objectType\":\"MultiStateInput\",\"initial\":0,\"numberOfStates\":3", "initial")]
    [InlineData("\"objectType\":\"MultiStateOutput\",\"initial\":4,\"numberOfStates\":3", "initial")]
    [InlineData("\"objectType\":\"MultiStateOutput\",\"initial\":1.5,\"numberOfStates\":3", "initial")]
    [InlineData("\"objectType\":\"AnalogValue\",\"initial\":1,\"numberOfStates\":3", "numberOfStates")]
    [InlineData("\"objectType\":\"MultiStateValue\",\"initial\":1,\"numberOfStates\":3,\"behavior\":{\"kind\":\"constant\",\"value\":9}", "points[0]")]
    public async Task A_wrong_multi_state_point_is_refused_with_its_path(string point, string path)
    {
        var (_, check) = await host.Post("/api/templates/validate",
            $$"""{"id":"x","name":"X","devices":[{"id":7,"name":"X","points":[{"key":"a",{{point}}}]}]}""");
        Assert.False(check.GetProperty("valid").GetBoolean(), check.ToString());
        Assert.Contains(path, check.GetProperty("errors")[0].GetString());
    }

    private static async Task Refused(ErrorCode code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<BacnetErrorException>(action)).Code);

    private sealed class Wire : IDisposable
    {
        public BacnetUdpTransport Transport { get; } = new(new() { Port = 0 });
        public BacnetClient Client { get; }
        public BacnetAddress Peer { get; }

        public Wire(IPEndPoint node)
        {
            Client = new(Transport);
            Peer = new(node);
            Transport.Start();
        }

        public async Task<BacnetValue> Read(ObjectId id, PropertyId property = PropertyId.PresentValue, uint? index = null) =>
            Assert.Single(await Client.ReadAsync(Peer, id, property, index));

        // Lab controllers sit behind the virtual router on network 3000. A template site is on IP.
        public async Task<uint> Revision(uint device) => (uint)Assert.Single(await Client.ReadAsync(
            device == 5101 ? new(Peer.EndPoint, 3000, "02") : Peer, new(ObjectType.Device, device), PropertyId.DatabaseRevision)).Value!;

        public void Dispose() { Client.Dispose(); Transport.Dispose(); }
    }

    /// <summary>One FieldNode with its own options.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
        private Process _process = null!;
        public IPEndPoint Udp { get; private set; } = null!;

        public static Process Launch(string binary, Dictionary<string, string> environment, string[] options)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, ArgumentList = { binary }
            };
            foreach (var option in options) start.ArgumentList.Add(option);
            foreach (var (name, value) in environment) start.Environment[name] = value;
            return Process.Start(start)!;
        }

        public static async Task<Node> Start(Dictionary<string, string> environment, params string[] options)
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var binary = Path.Combine(output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName, "src", "Eufelia.BacnetSimulator",
                "bin", output.Parent.Name, "net10.0", "eufelia-fieldnode.dll");
            Assert.True(File.Exists(binary), $"Build Eufelia.BacnetSimulator.sln first. Missing {binary}");
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var node = new Node();
            node._http.BaseAddress = new($"http://127.0.0.1:{port}/");
            node._process = Launch(binary, environment, ["--bind", "127.0.0.1", "--port", "0", "--status-http", $"{port}", .. options]);
            // The health route answers only when the site is loaded and announced, as a CI script expects.
            for (var wait = Stopwatch.StartNew(); ; await Task.Delay(50))
            {
                Assert.True(wait.Elapsed < TimeSpan.FromSeconds(20) && !node._process.HasExited, "FieldNode did not start.");
                try
                {
                    var health = await node.Get("/api/health");
                    node.Udp = new(IPAddress.Loopback, health.GetProperty("udpPort").GetInt32());
                    return node;
                }
                catch (HttpRequestException) { /* not listening yet */ }
            }
        }

        public async Task<JsonElement> Get(string path) => JsonSerializer.Deserialize<JsonElement>(await _http.GetStringAsync(path));

        public Task<(HttpStatusCode Status, JsonElement Body)> Write(string hostName, string? origin = null) => Write(_http, hostName, origin);

        public static async Task<(HttpStatusCode Status, JsonElement Body)> Write(HttpClient http, string hostName, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/fault")
            {
                Content = new StringContent("""{"fault":"none"}""", Encoding.UTF8, "application/json"), Headers = { Host = hostName }
            };
            if (origin != null) request.Headers.Add("Origin", origin);
            using var response = await http.SendAsync(request);
            return (response.StatusCode, JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync()));
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            if (!_process.HasExited)
            {
                _process.Kill();
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            _process.Dispose();
        }
    }
}
