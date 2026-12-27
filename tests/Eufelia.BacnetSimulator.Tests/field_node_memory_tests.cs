using System.Net;
using System.Text;
using System.Text.Json;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Runtime;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

public sealed class FieldNodeMemoryTests
{
    private const long PiHeapBytes = 96L << 20;
    private const string Validate = "/api/templates/validate", Load = "/api/templates/load";
    private const string Snapshot = "/api/snapshot", Current = "/api/templates/current";
    private const string MinimalTemplate = """{"id":"test","name":"Test","devices":[{"id":1,"name":"Controller","points":[{"key":"Probe"}]}]}""";

    [Fact]
    public async Task A_stalled_template_upload_rejects_other_whole_site_requests_and_releases_the_slot_on_cancellation()
    {
        using var fixture = new ServerFixture();
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var upload = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var stalled = new RequestStream("POST", Validate, length: 3 << 20, stallRead: true);
        Task<bool> pending = Serve(server, stalled, upload.Token);
        await stalled.WaitingToRead.Task.WaitAsync(timeout.Token);

        foreach (var path in new[] { Validate, Load, Snapshot, Current, "/api/controllers", "/api/devices" })
        {
            bool post = path == Load || path == Validate;
            using var request = new RequestStream(post ? "POST" : "GET", path, length: post ? 3 << 20 : null);
            await Serve(server, request, timeout.Token);
            Assert.StartsWith("HTTP/1.1 503 Service Unavailable\r\n", request.Response);
            Assert.Contains("\r\nRetry-After: 1\r\n", request.Response);
            Assert.Contains("template or snapshot request is in progress", request.Response);
            Assert.False(request.WaitingToRead.Task.IsCompleted);
        }
        Assert.True((await Json(server, "/api/health", timeout.Token)).GetProperty("simulated").GetBoolean());
        using var streamRequest = new RequestStream("GET", "/api/telemetry/stream");
        Assert.True(await Serve(server, streamRequest, timeout.Token));
        Assert.Empty(streamRequest.Response);

        await upload.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var validated = await Json(server, Validate, timeout.Token, MinimalTemplate);
        Assert.True(validated.GetProperty("valid").GetBoolean());
        Assert.Equal(1, validated.GetProperty("pointCount").GetInt32());
    }

    [Fact]
    public async Task A_snapshot_holds_the_slot_until_the_body_write_finishes_or_disconnects()
    {
        using var fixture = new ServerFixture();
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stalled = new RequestStream("GET", Snapshot, stallWrite: true);
        Task<bool> pending = Serve(server, stalled, timeout.Token);
        await stalled.WaitingToWrite.Task.WaitAsync(timeout.Token);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", stalled.Response);

        using var blocked = new RequestStream("POST", Load, body: """{"presetId":"office-3floor-50"}""");
        await Serve(server, blocked, timeout.Token);
        Assert.StartsWith("HTTP/1.1 503 Service Unavailable\r\n", blocked.Response);
        Assert.True((await Json(server, "/api/status", timeout.Token)).GetProperty("simulated").GetBoolean());

        stalled.UnblockWrite.SetException(new IOException("Client disconnected"));
        await Assert.ThrowsAsync<IOException>(() => pending);
        var snapshot = await Json(server, Snapshot, timeout.Token);
        Assert.Equal(10, snapshot.GetProperty("controllers").GetArrayLength());
        Assert.Equal("lab-10-vendors", snapshot.GetProperty("template").GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_snapshot_releases_the_slot_before_the_client_can_read_the_complete_body()
    {
        using var fixture = new ServerFixture();
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var next = new RequestStream("GET", Snapshot);
        using var first = new RequestStream("GET", Snapshot,
            onResponseComplete: () => Serve(server, next, timeout.Token));

        Assert.False(await Serve(server, first, timeout.Token));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", first.Headers);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", next.Headers);
        using var snapshot = JsonDocument.Parse(next.Body);
        Assert.Equal(10, snapshot.RootElement.GetProperty("controllers").GetArrayLength());
    }

    [Fact]
    public async Task Pi_rejects_excess_body_bytes_and_complexity_without_changing_the_site()
    {
        using var fixture = new ServerFixture();
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var oversized = new RequestStream("POST", Validate, length: (4 << 20) + 1);
        await Serve(server, oversized, timeout.Token);
        Assert.StartsWith("HTTP/1.1 413 Content Too Large\r\n", oversized.Response);
        Assert.False(oversized.WaitingToRead.Task.IsCompleted);

        var dense = "[" + string.Join(',', Enumerable.Repeat("0", 200_001)) + "]";
        using var tooManyTokens = new RequestStream("POST", Validate, body: dense);
        await Serve(server, tooManyTokens, timeout.Token);
        Assert.StartsWith("HTTP/1.1 413 Content Too Large\r\n", tooManyTokens.Response);

        var points = Enumerable.Range(0, 820).Select(i => new PointTemplate($"Point {i}")).ToArray();
        var template = new SiteTemplate("large", "Large site", Enumerable.Range(1, 5)
            .Select(i => new DeviceTemplate((uint)i, $"Controller {i}", points, 15, (byte)i)).ToArray());
        using var tooManyPoints = new RequestStream("POST", Validate, body: JsonSerializer.Serialize(template, TemplateJson.Options));
        await Serve(server, tooManyPoints, timeout.Token);
        Assert.StartsWith("HTTP/1.1 413 Content Too Large\r\n", tooManyPoints.Response);

        using var tooLarge = new RequestStream("POST", Load, body: """{"presetId":"scale:251"}""");
        await Serve(server, tooLarge, timeout.Token);
        Assert.StartsWith("HTTP/1.1 413 Content Too Large\r\n", tooLarge.Response);

        using var malformed = new RequestStream("POST", Load, body: """{"templateJson":"{"}""");
        await Serve(server, malformed, timeout.Token);
        Assert.StartsWith("HTTP/1.1 400 Bad Request\r\n", malformed.Response);
        Assert.Equal(Presets.Lab, (await Json(server, Current, timeout.Token)).GetProperty("id").GetString());
        Assert.True((await Json(server, Validate, timeout.Token, MinimalTemplate)).GetProperty("valid").GetBoolean());
    }

    [Theory]
    [InlineData(Presets.Lab, 10, 186)]
    [InlineData(Presets.Office, 50, 615)]
    [InlineData(Presets.Campus, 250, 3075)]
    public async Task Built_in_sites_load_snapshot_export_validate_and_reload_within_the_Pi_limits(string preset,
        int devices, int points)
    {
        using var fixture = new ServerFixture();
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var load = await Json(server, Load, timeout.Token, JsonSerializer.Serialize(new { presetId = preset }));
        Assert.Equal(preset, load.GetProperty("template").GetProperty("id").GetString());

        AssertSnapshot(await Json(server, Snapshot, timeout.Token), devices, points);

        var exported = await Export(server, timeout.Token);
        Assert.Contains("\n  \"id\":", exported);
        var checkedTemplate = await Json(server, Validate, timeout.Token, exported);
        Assert.True(checkedTemplate.GetProperty("valid").GetBoolean());
        Assert.Equal(points, checkedTemplate.GetProperty("pointCount").GetInt32());
        var reloaded = await Json(server, Load, timeout.Token, JsonSerializer.Serialize(new { templateJson = exported }));
        Assert.Equal(devices, reloaded.GetProperty("template").GetProperty("deviceCount").GetInt32());
        Assert.Equal(points, reloaded.GetProperty("template").GetProperty("pointCount").GetInt32());
    }

    private static void AssertSnapshot(JsonElement snapshot, int devices, int points)
    {
        var controllers = snapshot.GetProperty("controllers");
        Assert.Equal(devices, controllers.GetArrayLength());
        Assert.Equal(points, controllers.EnumerateArray().Sum(c => c.GetProperty("points").GetArrayLength()));
        Assert.Equal(points, snapshot.GetProperty("metrics").GetProperty("pointsTotal").GetInt32());
        Assert.Equal(8, snapshot.GetProperty("faults").GetArrayLength());
        Assert.All(controllers.EnumerateArray().SelectMany(c => c.GetProperty("points").EnumerateArray()), point =>
        {
            Assert.True(point.TryGetProperty("history20", out _));
            Assert.True(point.TryGetProperty("priority", out _));
        });
    }

    [Fact]
    public async Task Pi_bounds_the_total_compiled_behavior_graph_in_small_templates()
    {
        using var fixture = new ServerFixture();
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var behavior = new BehaviorSpec { Kind = "expression", Formula = string.Join('-', Enumerable.Repeat("1", 100)) };
        var points = Enumerable.Range(0, 660).Select(i => new PointTemplate($"Probe {i}", Behavior: behavior)).ToArray();
        var site = new SiteTemplate("formulas", "Formula template", [new(1, "Controller", points)]);
        var body = JsonSerializer.Serialize(site, TemplateJson.Options);
        Assert.InRange(body.Length, 1, 256 << 10);
        using var excessive = new RequestStream("POST", Validate, body: body);
        await Serve(server, excessive, timeout.Token);
        Assert.StartsWith("HTTP/1.1 413 Content Too Large\r\n", excessive.Response);

        var smaller = site with { Devices = [site.Devices[0] with { Points = points[..20] }] };
        var accepted = await Json(server, Validate, timeout.Token, JsonSerializer.Serialize(smaller, TemplateJson.Options));
        Assert.True(accepted.GetProperty("valid").GetBoolean());
    }

    [Fact]
    public async Task Larger_scale_presets_remain_available_with_a_larger_heap()
    {
        using var fixture = new ServerFixture(512L << 20);
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loaded = await Json(server, Load, timeout.Token, """{"presetId":"scale:251"}""");
        Assert.Equal(251, loaded.GetProperty("template").GetProperty("deviceCount").GetInt32());
    }

    [Fact]
    public async Task The_HTTP_server_uses_the_runtime_heap_budget_by_default()
    {
        using var fixture = new ServerFixture(heapBytes: null);
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new RequestStream("POST", Load, body: """{"presetId":"scale:251"}""");
        await Serve(server, request, timeout.Token);
        var status = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes <= (128L << 20) ? "413 Content Too Large" : "200 OK";
        Assert.StartsWith($"HTTP/1.1 {status}\r\n", request.Response);
    }

    [Fact]
    public void Existing_constructor_signatures_are_available_to_reflection_callers()
    {
        Assert.NotNull(typeof(CompiledSite).GetConstructor([typeof(SiteTemplate), typeof(Options), typeof(bool)]));
        Assert.NotNull(typeof(LabStatusServer).GetConstructor(
            [typeof(NetworkMonitor), typeof(BacnetUdpTransport), typeof(FieldServer), typeof(Options)]));
    }

    [Fact]
    public async Task Pi_returns_a_complete_error_for_an_oversized_site_response_and_recovers()
    {
        var options = new Options();
        // Each character is escaped as six JSON bytes.
        var site = Presets.Get(Presets.Lab, options) with { Description = new string('é', (8 << 20) / 6 + 1) };
        using var fixture = new ServerFixture(initialSite: site);
        var server = fixture.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var path in new[] { Current, Snapshot })
        {
            using var request = new RequestStream("GET", path);
            await Serve(server, request, timeout.Token);
            Assert.StartsWith("HTTP/1.1 503 Service Unavailable\r\n", request.Response);
            Assert.DoesNotContain("Retry-After:", request.Response);
            Assert.EndsWith("""{"error":"The active site exceeds this server's response size limit."}""", request.Response);
        }
        var controllers = await Json(server, "/api/devices", timeout.Token);
        Assert.Equal(10, controllers.GetProperty("controllers").GetArrayLength());
    }

    [Fact]
    public void Idle_traffic_ticks_expire_packet_summaries_without_resetting_totals_or_sequence()
    {
        var clock = new Clock();
        var ring = new PacketRingBuffer(clock, (_, _) => null);
        byte[] whoIs = new Bvlc(BvlcFunction.OriginalUnicastNpdu,
            new Npdu { Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode() }.Encode()).Encode();
        var frame = new FrameEvent(DateTime.UnixEpoch.AddYears(70), new(IPAddress.Parse("192.0.2.2"), 47808),
            new(IPAddress.Loopback, 47808), whoIs);
        for (int i = 0; i < 81; i++) ring.Record(frame, false);
        clock.Advance(TimeSpan.FromSeconds(30));
        ring.Record(frame with { Utc = DateTime.UnixEpoch }, true);

        clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        Assert.Equal(Enumerable.Range(3, 80).Reverse().Select(i => (long)i), ring.Read().Packets.Select(p => p.Seq));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal((81L, 1L), ring.Totals());
        var view = ring.Read();
        Assert.Equal(82, Assert.Single(view.Packets).Seq);
        Assert.Equal(0, view.RxRate.Sum());
        Assert.Equal(1, view.TxRate.Sum());

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal((81L, 1L), ring.Totals());
        Assert.Empty(ring.Read().Packets);
        Assert.Equal(0, ring.Read().TxRate.Sum());
        ring.Record(frame, false);
        Assert.Equal(83, Assert.Single(ring.Read().Packets).Seq);
    }

    private sealed class ServerFixture : IDisposable
    {
        private readonly BacnetUdpTransport _transport = new(new(), new(IPAddress.Loopback, 47808), (_, _) => { });
        public LabStatusServer Server { get; }

        public ServerFixture(long? heapBytes = PiHeapBytes, SiteTemplate? initialSite = null)
        {
            _transport.StartReceiving(token => Task.Delay(Timeout.Infinite, token));
            var options = new Options();
            var site = new CompiledSite(initialSite ?? Presets.Get(Presets.Lab, options), options, initialSite != null);
            var simulation = new FieldServer(options, _transport, site, CancellationToken.None);
            Server = new(new(IPAddress.Loopback), _transport, simulation, options, heapBytes);
        }

        public void Dispose() => _transport.Dispose();
    }

    private static Task<bool> Serve(LabStatusServer server, RequestStream request, CancellationToken token) =>
        server.ServeAsync(request, new byte[4096], token);

    private static async Task<string> Export(LabStatusServer server, CancellationToken token)
    {
        using var request = new RequestStream("GET", Current);
        Assert.False(await Serve(server, request, token));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", request.Headers);
        return Encoding.UTF8.GetString(request.Body.Span);
    }

    private static async Task<JsonElement> Json(LabStatusServer server, string path, CancellationToken token, string? body = null)
    {
        using var request = new RequestStream(body == null ? "GET" : "POST", path, body);
        Assert.False(await Serve(server, request, token));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", request.Headers);
        using var document = JsonDocument.Parse(request.Body);
        return document.RootElement.Clone();
    }

    private sealed class Clock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _time;
        public void Advance(TimeSpan elapsed) => _time += elapsed.Ticks;
    }

    private sealed class RequestStream(string method, string path, string? body = null, int? length = null,
        bool stallRead = false, bool stallWrite = false, Func<Task>? onResponseComplete = null) : Stream
    {
        private readonly MemoryStream _input = CreateInput(method, path, body ?? "", length);
        private readonly MemoryStream _output = new();
        public TaskCompletionSource WaitingToRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WaitingToWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource UnblockWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ReadOnlyMemory<byte> Output => _output.GetBuffer().AsMemory(0, (int)_output.Length);
        private int HeaderEnd => Output.Span.IndexOf("\r\n\r\n"u8);
        public string Response => Encoding.UTF8.GetString(Output.Span);
        public string Headers => Encoding.UTF8.GetString(Output.Span[..HeaderEnd]);
        public ReadOnlyMemory<byte> Body => Output[(HeaderEnd + 4)..];

        private static MemoryStream CreateInput(string method, string path, string body, int? length)
        {
            int bodyLength = Encoding.UTF8.GetByteCount(body);
            var header = $"{method} {path} HTTP/1.1\r\nHost: localhost\r\n" +
                $"Content-Type: application/json\r\nContent-Length: {length ?? bodyLength}\r\n\r\n";
            int headerLength = Encoding.UTF8.GetByteCount(header);
            var data = new byte[headerLength + bodyLength];
            Encoding.UTF8.GetBytes(header, data.AsSpan(0, headerLength));
            Encoding.UTF8.GetBytes(body, data.AsSpan(headerLength));
            return new(data);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_input.Position < _input.Length) return await _input.ReadAsync(buffer, cancellationToken);
            WaitingToRead.TrySetResult();
            if (stallRead) await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stallWrite && _output.Length > 0)
            {
                WaitingToWrite.TrySetResult();
                await UnblockWrite.Task.WaitAsync(cancellationToken);
            }
            await _output.WriteAsync(buffer, cancellationToken);
            // The client can issue its next request before this write returns to the server.
            if (onResponseComplete != null && HeaderEnd >= 0 &&
                Headers.Contains($"\r\nContent-Length: {Body.Length}\r\n", StringComparison.Ordinal))
                await onResponseComplete();
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _input.Dispose(); _output.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
