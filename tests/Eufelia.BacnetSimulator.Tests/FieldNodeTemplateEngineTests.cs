using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Eufelia.Core.Client;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Xunit.Abstractions;

namespace Eufelia.Tests;

public sealed class FieldNodeTemplateEngineTests(FieldNodeApiConsoleTests.Host host, ITestOutputHelper output)
    : IClassFixture<FieldNodeApiConsoleTests.Host>
{
    private const string Load = "/api/templates/load", Validate = "/api/templates/validate", Clock = "/api/clock";
    private const string Local = """
        {"id":"custom","name":"Training","devices":[{"id":41,"name":"Zone","points":[
          {"key":"Temp","initial":24,"behavior":{"kind":"constant","value":24}},
          {"key":"Target","objectType":"AnalogValue","initial":22,"covIncrement":1},
          {"key":"Drive","objectType":"AnalogOutput","behavior":{"kind":"pid","pvRef":"Temp","spRef":"Target","kp":10}}
        ]}]}
        """;

    private async Task<JsonElement> Post(string path, object request)
    {
        var (status, result) = await host.Post(path, request as string ?? JsonSerializer.Serialize(request));
        Assert.True(status == HttpStatusCode.OK, result.ToString());
        return result;
    }

    private async Task Reset(string json = Local)
    {
        await Post(Clock, new { paused = true, jumpToIso = "2026-12-21T09:00:00" });
        await Post(Load, new { templateJson = json });
    }

    private async Task<JsonElement> Snapshot() => await host.Get("/api/snapshot");
    private async Task<JsonElement> Point(string key) => (await Snapshot()).GetProperty("controllers")[0]
        .GetProperty("points").EnumerateArray().Single(p => p.GetProperty("key").GetString() == key);
    private async Task<double> Value(string key = "Temp") => (await Point(key)).GetProperty("value").GetDouble();
    private async Task Edit(string behavior)
    {
        using var content = new StringContent(behavior, Encoding.UTF8, "application/json");
        using var result = await host.Http.PutAsync("/api/devices/41/points/Temp/behavior", content);
        Assert.True(result.IsSuccessStatusCode, await result.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Presets_and_snapshot_match_the_console_contract()
    {
        await Post(Load, new { presetId = "lab-10-vendors" });
        var catalog = JsonSerializer.Deserialize<JsonElement>(await host.Http.GetStringAsync("/api/templates"));
        Assert.Equal("lab-10-vendors", catalog.GetProperty("activeId").GetString());
        Assert.Equal([10, 50, 250], catalog.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("deviceCount").GetInt32()));
        Assert.True(catalog.GetProperty("presets")[2].GetProperty("pointCount").GetInt32() >= 3000);
        var snapshot = await Snapshot();
        Assert.Equal(1, snapshot.GetProperty("metrics").GetProperty("parallelWorkers").GetInt32());
        var controllers = snapshot.GetProperty("controllers").EnumerateArray().ToArray();
        Assert.Equal(8, controllers.Select(c => c.GetProperty("vendor").GetInt32()).Distinct().Count());
        var ids = controllers.Select(c => c.GetProperty("id").GetInt32()).ToHashSet();
        Assert.Equal(10, ids.Count);
        Assert.DoesNotContain(5001, ids);
        Assert.Contains(5101, ids);
        Assert.Equal("VAV-101_FEC2611", controllers[1].GetProperty("name").GetString());
        var vavs = controllers.Where(c => c.GetProperty("name").GetString()!.StartsWith("VAV-")).ToArray();
        Assert.Equal(6, vavs.Select(c => c.GetProperty("points")[0].GetProperty("value").GetDouble()).Distinct().Count());
        foreach (var c in controllers)
        {
            foreach (var key in new[] { "location", "systemGroup", "activePhase", "covCount" }) Assert.True(c.TryGetProperty(key, out _));
            foreach (var point in c.GetProperty("points").EnumerateArray())
            {
                Assert.False(point.GetProperty("outOfService").GetBoolean());
                Assert.NotEmpty(point.GetProperty("behaviorSummary").GetString()!);
            }
        }
    }

    [Fact]
    public async Task Lab_office_and_custom_round_trip_without_rebinding()
    {
        foreach (var presetId in new[] { "lab-10-vendors", "office-3floor-50" })
        {
            await Post(Load, new { presetId });
            var template = await host.Http.GetStringAsync("/api/templates/current");
            Assert.Contains("\n  ", template);
            Assert.True((await Post(Validate, template)).GetProperty("valid").GetBoolean());
            await Post(Load, new { templateJson = template });
            var controllers = (await Snapshot()).GetProperty("controllers");
            Assert.Equal(presetId == "lab-10-vendors" ? 10 : 50, controllers.GetArrayLength());
            if (controllers.GetArrayLength() == 50)
                Assert.Equal(42, controllers.EnumerateArray().Count(c => c.GetProperty("systemGroup").GetString() == "Zones"));
        }
        await Reset();
        var snapshot = await Snapshot();
        Assert.True(snapshot.GetProperty("template").GetProperty("custom").GetBoolean());
        Assert.Equal(host.Udp.Port, snapshot.GetProperty("health").GetProperty("udpPort").GetInt32());
        using var wire = new BacnetUdpTransport(new() { Port = 0 });
        using var client = new BacnetClient(wire);
        wire.Start();
        Assert.Equal("Zone", Assert.Single(await client.ReadAsync(new(host.Udp), new(ObjectType.Device, 41), PropertyId.ObjectName)).Value);
    }

    [Theory]
    [InlineData("{", "$")]
    [InlineData("""{"id":"x","name":"X","devices":[]}""", "devices")]
    [InlineData("""{"id":"x","name":"X","devices":[null]}""", "devices[0]")]
    [InlineData("""{"id":"x","name":"X","devices":[{"id":7,"name":"X","points":[{"key":"a"},{"key":"a"}]}]}""", "points[1].key")]
    [InlineData("""{"id":"x","name":"X","devices":[{"id":7,"name":"X","points":[{"key":"a"}]},{"id":7,"name":"Y","points":[{"key":"a"}]}]}""", "devices[1].id")]
    public async Task Invalid_site_reports_path_and_preserves_site(string json, string path)
    {
        await Reset();
        var check = await Post(Validate, json);
        Assert.False(check.GetProperty("valid").GetBoolean());
        Assert.Contains(path, check.GetProperty("errors")[0].GetString());
        var (status, body) = await host.Post(Load, JsonSerializer.Serialize(new { templateJson = json }));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(path, body.GetProperty("errors")[0].GetString());
        Assert.Equal(24, await Value());
    }

    [Theory]
    [InlineData("""{"kind":"sine","base":2,"amplitude":1,"periodSeconds":0}""")]
    [InlineData("""{"kind":"pid","pvRef":"missing","spRef":"Target","kp":1}""")]
    [InlineData("""{"kind":"schedule","rules":[],"fallback":{"kind":"constant","value":1}}""")]
    [InlineData("""{"kind":"expression","formula":"System.exit()"}""")]
    [InlineData("""{"kind":"expression","formula":"ref(\"Bad.Key\")"}""")]
    [InlineData("""{"kind":"constant","value":1e999}""")]
    [InlineData("""{"kind":"unknown"}""")]
    public async Task Invalid_program_reports_point_path(string behavior)
    {
        var json = Local.Replace("""{"kind":"constant","value":24}""", behavior);
        var check = await Post(Validate, json);
        Assert.False(check.GetProperty("valid").GetBoolean());
        Assert.Contains("devices[0].points[0].behavior", check.GetProperty("errors")[0].GetString());
    }

    [Theory]
    [InlineData("""{"type":"constant","value":17}""", 17)]
    [InlineData("""{"kind":"sine","base":4,"amplitude":2,"periodSeconds":60,"phaseSeconds":15}""", 6)]
    [InlineData("""{"kind":"diurnal","min":10,"max":20,"peakHour":9,"noiseAmp":0}""", 20)]
    [InlineData("""{"kind":"randomWalk","base":5,"step":0.3,"min":4,"max":6,"seed":3}""", 5)]
    [InlineData("""{"kind":"ramp","start":3,"end":12,"durationSeconds":1,"loop":false}""", 3)]
    [InlineData("""{"kind":"expression","formula":"if(hour==9,clamp(2^3+abs(-3)%2,1,10),0)"}""", 9)]
    [InlineData("""{"kind":"expression","formula":"min(local(\"Target\"),max(1,lerp(10,20,.5)))+step(4,5)+sin(0)+cos(0)"}""", 17)]
    public async Task Live_program_edit_runs_and_exports_canonical_kind(string behavior, double expected)
    {
        await Reset();
        await Edit(behavior);
        Assert.Equal(expected, await Value(), 3);
        var current = await Point("Temp");
        Assert.True(current.GetProperty("behavior").TryGetProperty("kind", out _));
        Assert.DoesNotContain("\"type\"", await host.Http.GetStringAsync("/api/templates/current"));
    }

    [Fact]
    public async Task Rejected_program_keeps_the_previous_compiled_behavior()
    {
        await Reset();
        using var content = new StringContent("""{"kind":"expression","formula":"1+"}""", Encoding.UTF8, "application/json");
        using var response = await host.Http.PutAsync("/api/devices/41/points/Temp/behavior", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await Post(Clock, new { jumpHour = 7 });
        Assert.Equal(24, await Value());
        Assert.Equal("constant", (await Point("Temp")).GetProperty("behavior").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Cross_device_expression_reads_real_peer_sample()
    {
        await Reset("""
            {"id":"x","name":"Office","devices":[
              {"id":41,"name":"Zone","points":[{"key":"Temp","behavior":{"kind":"expression","formula":"ref(\"AHU.Supply\")+2"}}]},
              {"id":42,"name":"AHU","network":7,"mac":1,"points":[{"key":"Supply","initial":13}]}]}
            """);
        Assert.Equal(15, await Value());
    }

    [Theory]
    [InlineData(1, 6, "Warmup", 19)]
    [InlineData(1, 8, "Occupied", 22)]
    [InlineData(2, 2, "Overnight", 16)]
    [InlineData(6, 10, "Weekend", 14)]
    public async Task Clock_jumps_select_nested_behaviors(int day, int hour, string phase, int expected)
    {
        await Reset();
        await Edit("""
            {"kind":"schedule","rules":[
              {"name":"Warmup","days":[1],"from":"06:00","to":"08:00","behavior":{"kind":"constant","value":19}},
              {"name":"Occupied","days":[1,2,3,4,5],"from":"08:00","to":"18:00","behavior":{"kind":"expression","formula":"hour+14"}},
              {"name":"Overnight","days":[1],"from":"18:00","to":"06:00","behavior":{"kind":"constant","value":16}}
            ],"fallback":{"kind":"constant","value":14}}
            """);
        var result = await Post(Clock, new { dayOfWeek = day, jumpHour = hour });
        Assert.Equal(phase, result.GetProperty("activeSchedulePhase").GetString());
        Assert.Equal(expected, await Value());
    }

    [Fact]
    public async Task Acceleration_advances_ramp_walk_and_thermal_mass_then_pauses()
    {
        await Reset("""
            {"id":"x","name":"Office","devices":[{"id":41,"name":"Zone","points":[
              {"key":"Temp","initial":20,"behavior":{"kind":"thermalZone","outdoorRef":"Outdoor","supplyRef":"Supply",
               "damperRef":"Flow","occupancyRef":"Occ","thermalMass":100,"baseLoadKw":0,"solarGainKw":0}},
              {"key":"Outdoor","initial":20},{"key":"Supply","initial":10},{"key":"Flow","initial":100},{"key":"Occ"},
              {"key":"Walk","behavior":{"kind":"randomWalk","base":5,"step":0.4,"min":4,"max":6,"seed":3}},
              {"key":"Ramp","behavior":{"kind":"ramp","start":1,"end":10,"durationSeconds":5}}
            ]}]}
            """);
        await Post(Clock, new { speedMultiplier = 10 });
        await Task.Delay(1300);
        var paused = await Post(Clock, new { paused = true });
        Assert.Equal(0, paused.GetProperty("speedMultiplier").GetInt32());
        Assert.InRange(await Value(), 12, 19.99);
        Assert.InRange(await Value("Walk"), 4, 6);
        Assert.NotEqual(5, await Value("Walk"));
        Assert.Equal(10, await Value("Ramp"));
        Assert.Equal(10, (await Post(Clock, new { paused = false })).GetProperty("speedMultiplier").GetInt32());
    }

    [Fact]
    public async Task Priority_eight_setpoint_moves_pid_and_releases()
    {
        await Reset();
        using var wire = new BacnetUdpTransport(new() { Port = 0 });
        using var client = new BacnetClient(wire);
        wire.Start();
        var target = new ObjectId(ObjectType.AnalogValue, 1);
        Assert.Equal(20, await Value("Drive"));
        await client.WriteAsync(new(host.Udp), target, PropertyId.PresentValue, BacnetValue.Real(19), 8);
        await Post(Clock, new { speedMultiplier = 1 });
        await Task.Delay(1300);
        Assert.Equal(50, await Value("Drive"));
        var priorities = await client.ReadPriorityArrayAsync(new(host.Udp), target);
        Assert.Equal(16, priorities.Length);
        Assert.Equal(19, priorities[7]);
        await client.WriteAsync(new(host.Udp), target, PropertyId.PresentValue, BacnetValue.Null, 8);
        Assert.Equal(22, await Value("Target"));
    }

    [Fact]
    public async Task Out_of_service_freezes_a_sensor_until_reconnected()
    {
        await Reset();
        await Post("/api/out-of-service", new { deviceId = 41, pointName = "Temp", outOfService = true });
        await Post("/api/write", new { deviceId = 41, pointName = "Temp", value = 31 });
        await Edit("""{"kind":"constant","value":14}""");
        Assert.True((await Point("Temp")).GetProperty("outOfService").GetBoolean());
        Assert.Equal(31, await Value());
        await Post("/api/out-of-service", new { deviceId = 41, pointName = "Temp", outOfService = false });
        await Post(Clock, new { jumpHour = 10 });
        Assert.Equal(14, await Value());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_udp_cov_honors_increment_cancellation_and_lifetime(bool confirmed)
    {
        await Reset();
        using var wire = new BacnetUdpTransport(new() { Port = 0 });
        using var client = new BacnetClient(wire);
        ConcurrentQueue<double> received = new();
        ConcurrentQueue<PduType> types = new();
        wire.NpduReceived += frame =>
        {
            var apdu = Apdu.Decode(frame.Npdu.Payload);
            if (apdu.Type == PduType.ConfirmedRequest && apdu.Service == (byte)ConfirmedService.ConfirmedCovNotification ||
                apdu.Type == PduType.UnconfirmedRequest && apdu.Service == (byte)UnconfirmedService.UnconfirmedCovNotification)
                types.Enqueue(apdu.Type);
        };
        client.CovReceived += e => received.Enqueue(e.Notification.PresentValue!.Value.AsDouble()!.Value);
        wire.Start();
        BacnetAddress peer = new(host.Udp);
        ObjectId target = new(ObjectType.AnalogValue, 1);
        Task Write(double value) => client.WriteAsync(peer, target, PropertyId.PresentValue, BacnetValue.Real(value), 8);
        await Write(20);
        await client.SubscribeCovAsync(peer, target, 91, confirmed, 30);
        await TestCampus.WaitFor(() => received.Count == 1, "initial COV");
        await Write(20.5);
        await Write(21);
        await TestCampus.WaitFor(() => received.Contains(21), "threshold COV");
        Assert.Equal(new double[] { 20, 21 }, received.ToArray());
        await client.UnsubscribeCovAsync(peer, target, 91);
        await Write(24);
        await client.SubscribeCovAsync(peer, target, 92, confirmed, 1);
        await TestCampus.WaitFor(() => received.Contains(24), "renewed COV");
        await Task.Delay(1150);
        await Write(27);
        Assert.Equal(0, (await Snapshot()).GetProperty("metrics").GetProperty("covSubscriptions").GetInt32());
        Assert.Equal(new double[] { 20, 21, 24 }, received.ToArray());
        Assert.Equal(3, types.Count);
        Assert.All(types, type => Assert.Equal(confirmed ? PduType.ConfirmedRequest : PduType.UnconfirmedRequest, type));
    }

    [Fact]
    public async Task Device_clock_and_delta_kelvin_are_visible_on_udp()
    {
        await Reset();
        await Post(Load, new { presetId = "lab-10-vendors" });
        using var wire = new BacnetUdpTransport(new() { Port = 0 });
        using var client = new BacnetClient(wire);
        wire.Start();
        BacnetAddress valve = new(host.Udp, 3000, "06");
        async Task<BacnetValue> Read(ObjectId id, PropertyId property) =>
            Assert.Single(await client.ReadAsync(valve, id, property));
        Assert.Equal(121u, (await Read(new(ObjectType.AnalogInput, 5), PropertyId.Units)).Value);
        Assert.Equal(121u, (await Read(new(ObjectType.AnalogValue, 2), PropertyId.Units)).Value);
        var device = new ObjectId(ObjectType.Device, 4231);
        Assert.Equal(BacnetTag.Signed, (await Read(device, (PropertyId)119)).Tag);
        Assert.Equal(BacnetTime.Encode(TimeSpan.FromHours(9)), Assert.IsType<byte[]>((await Read(device, PropertyId.LocalTime)).Value));
        Assert.Equal(new DateOnly(2026, 12, 21), BacnetDate.Decode(Assert.IsType<byte[]>((await Read(device, PropertyId.LocalDate)).Value)).Exact);
    }

    [Fact]
    public void Five_hundred_controller_server_tick_meets_one_second_budget()
    {
        // Bind the standalone executable once, outside the timed path.
        var binary = Assembly.LoadFrom(host.Binary);
        Type Component(string name) => binary.GetType("Eufelia.FieldNode." + name, true)!;
        var options = Component("Options").GetMethod("Parse")!.Invoke(null, [new[] { "--template", "scale:500" }])!;
        var template = Component("Templates.Presets").GetMethod("Scale")!.Invoke(null, [500])!;
        var count = (int)template.GetType().GetProperty("PointCount")!.GetValue(template)!;
        Assert.True(count >= 5000);
        var site = Activator.CreateInstance(Component("Templates.CompiledSite"), template, options, false)!;
        var workers = (int)site.GetType().GetProperty("ParallelWorkers")!.GetValue(site)!;
        Assert.Equal(Environment.ProcessorCount, workers);
        using var transport = new BacnetUdpTransport(new() { Port = 0 });
        var server = Activator.CreateInstance(Component("FieldServer"), options, transport, site, CancellationToken.None)!;
        Assert.Equal(500, ((Array)server.GetType().GetProperty("Controllers")!.GetValue(server)!).Length);
        var tick = server.GetType().GetMethod("Tick")!.CreateDelegate<Action>(server);
        for (int i = 0; i < 8; i++) tick();
        var samples = new double[51];
        for (int i = 0; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            tick();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(samples);
        output.WriteLine($"500 controllers, {count} points, {workers} workers, median {samples[25]:F4} ms");
        Assert.InRange(samples[25], .0001, 1000);
    }
}
