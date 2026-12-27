using System.Net;
using System.Text;
using System.Text.Json;
using Eufelia.Core.Transport;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Runtime;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

public sealed class LoadOutcomeTests : IDisposable
{
    private const string Load = "/api/templates/load";
    private const string Preset = """{"presetId":"lab-10-vendors"}""";
    private const string Attempt = "0123456789abcdef0123456789abcdef";
    private readonly BacnetUdpTransport _wire = new(new(), new(IPAddress.Loopback, 47808), (_, _) => { });
    private readonly FieldServer _field;
    private readonly LabStatusServer _http;

    public LoadOutcomeTests()
    {
        var options = new Options();
        var site = new SiteTemplate("original", "Original", [new(1, "Controller", [new("Value")])]);
        _field = new(options, _wire, new(site, options, true), CancellationToken.None);
        _http = new(new(IPAddress.Loopback), _wire, _field, options, 96L << 20);
        _field.Tick();
    }

    public void Dispose() => _wire.Dispose();

    private Task<bool> Serve(Exchange exchange, CancellationToken token = default) =>
        _http.ServeAsync(exchange, new byte[4096], token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Escaped_description_or_active_phase_must_fit_before_the_site_changes(bool schedule)
    {
        string large = new('é', (8 << 20) / 6 + 1);
        var behavior = schedule ? $$$"""
            ,"behavior":{"kind":"schedule","rules":[{"name":"{{{large}}}","days":[0,1,2,3,4,5,6],
            "from":"00:00","to":"24:00","behavior":{"kind":"constant","value":1}}],
            "fallback":{"kind":"constant","value":0}}
            """ : "";
        var json = $$$"""
            {"id":"next","name":"Next","description":"{{{(schedule ? "" : large)}}}",
            "devices":[{"id":2,"name":"Second","points":[{"key":"Value"{{{behavior}}}}]}]}
            """;
        // Leave non-ASCII input as UTF-8. Only the escaped reply exceeds the limit.
        var body = JsonSerializer.Serialize(new { templateJson = json }, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        Assert.True(Encoding.UTF8.GetByteCount(body) < 4 << 20);
        using var exchange = new Exchange(Load, body);
        await Serve(exchange);
        Assert.StartsWith("HTTP/1.1 503 ", exchange.Response);
        Assert.DoesNotContain("Retry-After:", exchange.Response);
        Assert.Contains("response size limit", exchange.Json.GetProperty("error").GetString());
        Assert.Equal("original", _field.Site.Template.Id);
        Assert.Equal(1, _field.Clock.Elapsed);
        Assert.Equal("Continuous", _field.Clock.ActiveSchedulePhase);
        using var next = new Exchange(Load, Preset);
        await Serve(next);
        Assert.Equal(2u, _field.Controllers[0].Device.DatabaseRevision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_after_reading_the_body_keeps_the_previous_site(bool large)
    {
        using var stop = new CancellationTokenSource();
        using var exchange = new Exchange(Load, Preset.PadRight(large ? 5000 : 50)) { ReadComplete = stop.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Serve(exchange, stop.Token));
        Assert.Equal("original", _field.Site.Template.Id);
        using var next = new Exchange(Load, Preset);
        await Serve(next);
        Assert.StartsWith("HTTP/1.1 200 ", next.Response);
    }

    [Fact]
    public void Cancellation_during_reply_preparation_preserves_the_clock_history_and_revision()
    {
        var original = _field.Site;
        var point = _field.Controllers[0].Device.FindByName("Value")!;
        var next = new CompiledSite(Presets.Get(Presets.Lab, new()), new(), false);
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => _field.Load(next, stop.Token, _ => stop.Cancel()));
        Assert.Same(original, _field.Site);
        Assert.Equal(1, _field.Clock.Elapsed);
        Assert.Single(_field.HistoryOf(point));
        _field.Load(next);
        Assert.Equal(2u, _field.Controllers[0].Device.DatabaseRevision);
    }

    [Fact]
    public async Task A_stalled_reply_expires_and_releases_the_slot_without_rolling_back_the_load()
    {
        using var exchange = new Exchange(Load, Preset) { Stall = true };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Serve(exchange).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(exchange.WriteToken.IsCancellationRequested);
        using var next = new Exchange("/api/templates/current");
        await Serve(next);
        Assert.Equal(Presets.Lab, next.Json.GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_site_too_large_to_display_still_serves_the_panel_and_preset_catalog()
    {
        var large = _field.Site.Template with { Description = new string('é', (8 << 20) / 6 + 1) };
        _field.Load(new(large, new(), true));
        using var snapshot = new Exchange("/api/snapshot");
        await Serve(snapshot);
        Assert.StartsWith("HTTP/1.1 503 ", snapshot.Response);
        Assert.DoesNotContain("Retry-After:", snapshot.Response);
        using var panel = new Exchange("/");
        await Serve(panel);
        Assert.StartsWith("HTTP/1.1 200 ", panel.Response);
        Assert.InRange(LabPanel.Html.Length, 1, 128 * 1024);
        using var catalog = new Exchange("/api/templates");
        await Serve(catalog);
        var active = catalog.Json.GetProperty("active");
        Assert.Equal("original", active.GetProperty("id").GetString());
        Assert.False(active.TryGetProperty("description", out _));
        Assert.Equal(Presets.Ids, catalog.Json.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_disconnected_reply_can_be_identified_even_after_a_same_preset_reload()
    {
        using var exchange = new Exchange(Load, Preset) { Disconnect = true };
        await Assert.ThrowsAsync<IOException>(() => Serve(exchange));
        Assert.True(exchange.WriteToken.CanBeCanceled);
        Assert.NotEqual(exchange.ReadToken, exchange.WriteToken);
        foreach (var path in new[] { "/api/templates", "/api/snapshot" })
        {
            using var read = new Exchange(path);
            await Serve(read);
            Assert.Equal(Attempt, read.Json.GetProperty("loadId").GetString());
        }
        using var other = new Exchange(Load, Preset, "");
        await Serve(other);
        Assert.Equal(_field.Clock.ActiveSchedulePhase, other.Json.GetProperty("clock").GetProperty("activeSchedulePhase").GetString());
        using var current = new Exchange("/api/templates");
        await Serve(current);
        Assert.Equal(Presets.Lab, current.Json.GetProperty("activeId").GetString());
        Assert.Null(current.Json.GetProperty("loadId").GetString());
    }

    private sealed class Exchange(string path, string? body = null, string id = Attempt) : MemoryStream
    {
        private readonly MemoryStream _input = new(Encoding.UTF8.GetBytes(
            $"{(body == null ? "GET" : "POST")} {path} HTTP/1.1\r\nHost: localhost\r\n" +
            $"Content-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body ?? "")}\r\n" +
            (id == "" ? "" : $"X-Load-Id: {id}\r\n") + $"\r\n{body}"));
        public Action? ReadComplete { get; init; }
        public bool Disconnect { get; init; }
        public bool Stall { get; init; }
        public CancellationToken ReadToken { get; private set; }
        public CancellationToken WriteToken { get; private set; }
        public string Response => Encoding.UTF8.GetString(ToArray());
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Response.Split("\r\n\r\n", 2)[1]);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadToken = cancellationToken;
            int count = await _input.ReadAsync(buffer, cancellationToken);
            if (_input.Position == _input.Length) ReadComplete?.Invoke();
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteToken = cancellationToken;
            if (Stall) return new(Task.Delay(Timeout.Infinite, cancellationToken));
            if (Disconnect && Length > 0) throw new IOException("Reply lost");
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
