using System.Net;
using System.Text;
using System.Text.Json;
using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Protocol;
using Eufelia.FieldNode.Runtime;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

// Keep other whole-site fixtures out of the same heap while saturating a site.
[CollectionDefinition(nameof(SiteBudgetTests), DisableParallelization = true)]
public sealed class SiteBudgetCollection;

[Collection(nameof(SiteBudgetTests))]
public sealed class SiteBudgetTests
{
    private const string Load = "/api/templates/load", Validate = "/api/templates/validate";
    private const long SmallHeap = 96L << 20;

    [Fact]
    public async Task Every_point_can_have_its_own_controller_and_fill_its_advertised_buffer()
    {
        using var fixture = new Fixture();
        var template = JsonSerializer.Serialize(new
        {
            id = "dense", name = "Dense",
            devices = Enumerable.Range(0, 4096).Select(i => new
            {
                id = i, name = $"C{i}", network = 1 + i / 250, mac = 1 + i % 250, points = new[] { new { key = "T" } }
            })
        });
        await fixture.Request(Validate, template);
        await fixture.Request(Load, JsonSerializer.Serialize(new { templateJson = template }));
        var nodes = fixture.Server.Controllers;
        Assert.Equal(4096, nodes.Length);
        var logs = nodes.Select(node => Assert.Single(node.Device.Records.OfType<RollingTrendLog>())).ToArray();
        var capacity = Read(logs[0], PropertyId.BufferSize);
        Assert.InRange(capacity, 1, 131_072 / nodes.Length);
        Assert.All(logs, log => Assert.Equal(capacity, Read(log, PropertyId.BufferSize)));

        var sensor = nodes[0].Device.Objects[0];
        for (int tick = 1; tick <= capacity + 2; tick++)
        {
            sensor.Update(tick);
            fixture.Server.Tick();
        }
        Assert.All(logs, log => Assert.Equal(capacity, Read(log, PropertyId.RecordCount)));
        Assert.Equal(capacity + 2, Read(logs[0], PropertyId.TotalRecordCount));
        var read = new ReadRangeRequest(logs[0].Id, PropertyId.LogBuffer, 1, 1);
        var page = RollingTrendLog.ReadRange(nodes[0].Device, new(read.Encode()), 480);
        Assert.Equal(3d, Assert.Single(ReadRangeAnswer.Decode(page).Records).Value.AsDouble());
        Assert.Equal(20, fixture.Server.HistoryOf(sensor).Length);

        await fixture.Request(Load, """{"presetId":"campus-250"}""");
        Assert.Equal(250, fixture.Server.Controllers.Length);
    }

    [Theory]
    [InlineData(Presets.Office, 50)]
    [InlineData(Presets.Campus, 250)]
    public async Task Built_in_rolling_logs_can_fill_and_still_serve_a_snapshot(string preset, int count)
    {
        using var fixture = new Fixture();
        await fixture.Request(Load, Json(new { presetId = preset }));
        var logs = fixture.Server.Controllers.SelectMany(c => c.Device.Records).OfType<RollingTrendLog>().ToArray();
        Assert.Equal(count, logs.Length);
        int capacity = 131_072 / count;
        for (int tick = 0; tick <= capacity; tick++) fixture.Server.Tick();
        Assert.All(logs, log => Assert.Equal(capacity, Read(log, PropertyId.RecordCount)));
        await fixture.Request("/api/snapshot");
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public async Task Mixed_sites_keep_native_logs_and_only_share_the_remaining_space_between_analog_sources(
        int heapMiB, bool constrained)
    {
        using var fixture = new Fixture((long)heapMiB << 20);
        var lab = Presets.Get(Presets.Lab, new());
        var extra = Enumerable.Range(0, 51).Select(i => new DeviceTemplate((uint)i, $"C{i}",
            [new("T", i == 50 ? ObjectType.BinaryInput : ObjectType.AnalogInput)], 3000, (byte)(100 + i)));
        var site = lab with { Devices = [.. lab.Devices, .. extra] };
        var templateJson = JsonSerializer.Serialize(site, TemplateJson.Options);
        await fixture.Request(Load, JsonSerializer.Serialize(new { templateJson }));
        var records = fixture.Server.Controllers.SelectMany(node => node.Device.Records).ToList();
        var native = records.OfType<TrendLogObject>().ToList();
        Assert.Equal(10, native.Count);
        Assert.All(native, log => Assert.Equal(360u, log.BufferSize));
        var rolling = records.OfType<RollingTrendLog>().ToList();
        Assert.Equal(50, rolling.Count);
        int expected = constrained ? (131_072 - 2 * 360 * native.Count) / rolling.Count : 3600;
        Assert.All(rolling, log => Assert.Equal(expected, Read(log, PropertyId.BufferSize)));
    }

    [Fact]
    public async Task Native_logs_that_cannot_fit_are_rejected_before_replacing_the_site()
    {
        using var fixture = new Fixture();
        var previous = fixture.Server.Site;
        var plant = previous.Template.Devices.Single(d => d.ProfileId == 8001);
        var devices = Enumerable.Range(1, 183).Select(i => plant with
        {
            Id = (uint)i, Name = $"Plant {i}", Network = 3000, Mac = (byte)i
        }).ToArray();
        var site = new SiteTemplate("plants", "Plants", devices);
        Assert.True(site.PointCount < 4096);
        var templateJson = JsonSerializer.Serialize(site, TemplateJson.Options);
        await fixture.Request(Validate, templateJson, 413);
        await fixture.Request(Load, JsonSerializer.Serialize(new { templateJson }), 413);
        Assert.Same(previous, fixture.Server.Site);
        await fixture.Request(Validate, JsonSerializer.Serialize(site with { Devices = devices[..182] }, TemplateJson.Options));
    }

    private static int Read(RecordObject log, PropertyId property) =>
        (int)Assert.IsType<uint>(Assert.Single(log.Read(property, null)).Value);

    private const string First = "/api/devices/1/points/T0/behavior", Second = "/api/devices/2/points/T0/behavior";

    private static BehaviorSpec Sum(int terms) => new()
    {
        Kind = "expression", Formula = string.Join('+', Enumerable.Repeat("1", terms))
    };

    private static SiteTemplate FormulaSite()
    {
        // 512 behavior roots and 127 operands each consume exactly 65,536 nodes.
        var formula = Sum(127);
        return new("formulas", "Formulas", Enumerable.Range(1, 2).Select(i =>
            new DeviceTemplate((uint)i, $"Controller {i}", Enumerable.Range(0, 256)
                .Select(j => new PointTemplate($"T{j}", Behavior: formula)).ToArray(), 1, (byte)i)).ToArray());
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, TemplateJson.Options);

    [Fact]
    public void Startup_uses_the_runtime_heap_and_a_larger_heap_allows_more_nodes()
    {
        var template = FormulaSite();
        var points = template.Devices[0].Points;
        points[0] = points[0] with { Behavior = Sum(128) };
        if (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes <= (128L << 20))
            Assert.Throws<TemplateLimitException>(() => new CompiledSite(template, new(), true));
        else
            _ = new CompiledSite(template, new(), true);

        var site = new CompiledSite(template, new(), true, constrained: false);
        site.Change(2, "T0", Sum(128), new());
        Assert.Equal(128d, site.Stations[2].Node.Device.FindByName("T0")!.PresentValue);
    }

    [Fact]
    public async Task Initial_site_edits_observe_the_server_budget_before_any_HTTP_load()
    {
        using var fixture = new Fixture(initial: FormulaSite());
        var site = fixture.Server.Site;
        var station = site.Stations[1];
        var before = station.Behavior("T0");
        await fixture.Request(First, Json(Sum(128)), 413);
        Assert.False(site.Custom);
        Assert.Same(before, station.Behavior("T0"));
        Assert.Equal(127d, station.Node.Device.FindByName("T0")!.PresentValue);
        await fixture.Request(First, Json(Sum(126)));
        Assert.True(site.Custom);
        await fixture.Request(Second, Json(Sum(128)));
    }

    [Fact]
    public async Task Loads_and_live_replacements_share_one_budget_and_only_successful_edits_change_it()
    {
        using var fixture = new Fixture();
        var site = FormulaSite();
        await fixture.Request(Load, Json(new { templateJson = Json(site) }));
        var active = fixture.Server.Site;
        var point = active.Stations[1].Node.Device.FindByName("T0")!;
        var schedule = new BehaviorSpec
        {
            Kind = "schedule",
            Rules = [new("Day", [0, 1, 2, 3, 4, 5, 6], "00:00", "24:00", Sum(125))],
            Fallback = new() { Kind = "constant", Value = 1 }
        };
        await fixture.Request(First, Json(schedule));
        await fixture.Request(First, Json(schedule));
        Assert.Equal(125d, point.PresentValue);

        var larger = schedule with { Fallback = Sum(1) };
        var points = site.Devices[0].Points;
        points[0] = points[0] with { Behavior = larger };
        await fixture.Request(Validate, Json(site), 413);
        await fixture.Request(Load, Json(new { templateJson = Json(site) }), 413);
        Assert.Same(active, fixture.Server.Site);
        await fixture.Request(First, Json(larger), 413);
        await fixture.Request(First, Json(new { kind = "expression", formula = "1+unknown" }), 400);
        await fixture.Request(Second, Json(Sum(128)), 413);
        Assert.Equal(Json(schedule), Json(active.Stations[1].Behavior("T0")));
        await fixture.Request(Second, Json(Sum(127)));
        Assert.Equal(125d, point.PresentValue);
        await fixture.Request(First, Json(Sum(126)));
        await fixture.Request(Second, Json(Sum(128)));
        Assert.Equal(126d, point.PresentValue);
        Assert.Equal(128d, active.Stations[2].Node.Device.FindByName("T0")!.PresentValue);
        await fixture.Request(First, Json(Sum(127)), 413);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly BacnetUdpTransport _wire = new(new(), new(IPAddress.Loopback, 1), (_, _) => { });
        private readonly LabStatusServer _http;
        public FieldServer Server { get; }

        public Fixture(long heap = SmallHeap, SiteTemplate? initial = null)
        {
            var options = Options.Parse(["--speed", "0"]);
            Server = new(options, _wire, new(initial ?? Presets.Get(Presets.Lab, options), options, false), CancellationToken.None);
            _http = new(new(IPAddress.Loopback), _wire, Server, options, heap);
        }

        public async Task Request(string path, string json = "", int status = 200)
        {
            var method = json.Length == 0 ? "GET" : path.EndsWith("/behavior", StringComparison.Ordinal) ? "PUT" : "POST";
            using var stream = new MemoryStream();
            stream.Write(Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: localhost\r\n" +
                $"Content-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n"));
            stream.Write(Encoding.UTF8.GetBytes(json));
            var offset = (int)stream.Length;
            stream.Position = 0;
            await _http.ServeAsync(stream, new byte[4096], CancellationToken.None);
            var response = Encoding.UTF8.GetString(stream.GetBuffer(), offset, (int)stream.Length - offset);
            Assert.StartsWith($"HTTP/1.1 {status} ", response);
            if (path == Validate && status == 200) Assert.Contains("\"valid\":true", response);
        }

        public void Dispose() => _wire.Dispose();
    }
}
