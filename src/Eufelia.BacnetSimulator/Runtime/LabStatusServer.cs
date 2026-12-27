using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode.Runtime;

/// <summary>Serves the console, JSON control and monitoring endpoints and the telemetry event stream.</summary>
internal sealed class LabStatusServer(NetworkMonitor network, BacnetUdpTransport transport,
    FieldServer server, Options options)
{
    private sealed record LoadRequest(string? PresetId = null, string? TemplateJson = null);
    private sealed record ServiceRequest(uint DeviceId, string PointName, bool OutOfService);
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;
    // A person reads these errors in a terminal, so a quote stays a quote and not \u0027.
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Lazy<object[]> _presets = new(() => Presets.Ids.Select(id =>
    {
        var t = Presets.Get(id, new());
        return (object)new { t.Id, t.Name, t.Description, deviceCount = t.Devices.Length, t.PointCount };
    }).ToArray());
    private readonly long _start = Stopwatch.GetTimestamp();
    private static readonly string Host = Environment.MachineName;
    private static readonly (string, byte[]) EventStream = ("200 OK", "text/event-stream"u8.ToArray());
    private readonly HostTelemetrySampler _telemetry = new(() =>
    {
        var traffic = server.Packets.Read();
        return (traffic.Rx, traffic.Tx);
    }, () => network.Current?.Name);
    private readonly Lock _streamGate = new();
    private readonly Task[] _streams = [.. Enumerable.Repeat(Task.CompletedTask, 8)];

    public async Task RunAsync(IPAddress address, int port, CancellationToken token)
    {
        using var telemetry = _telemetry;
        using var listener = new TcpListener(address, port);
        listener.Start(8);
        Console.WriteLine($"Simulated lab HTTP {listener.LocalEndpoint}");
        // Four fixed readers, one bounded request per connection. No task queue.
        // Event streams leave these readers, so an open page never keeps one of them.
        var sampling = Task.Run(telemetry.RunAsync, CancellationToken.None);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ListenAsync(listener, token)));
        telemetry.Dispose();
        await Task.WhenAll([sampling, .. _streams]);
    }

    /// <summary>Hands the connection to a free stream slot. The slot then owns it.</summary>
    private bool TryStream(TcpClient client, CancellationToken token)
    {
        lock (_streamGate)
        {
            int slot = Array.FindIndex(_streams, t => t.IsCompleted);
            if (slot < 0) return false;
            _streams[slot] = StreamAsync(client, token);
            return true;
        }
    }

    /// <summary>Streams host telemetry once per second until the subscriber disconnects.</summary>
    private async Task StreamAsync(TcpClient client, CancellationToken token)
    {
        using var connection = client;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            // A phone that lost its network sends no reset. The small buffer soon fills, and the deadline then frees the slot.
            client.SendBufferSize = 8192;
            var stream = client.GetStream();
            var data = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: keep-alive\r\nX-Content-Type-Options: nosniff\r\n\r\n"u8.ToArray();
            while (true)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await stream.WriteAsync(data, deadline.Token);
                data = await _telemetry.NextEventAsync().WaitAsync(deadline.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // The page closed, the network stalled or the program stops. A browser connects again by itself.
        }
    }

    private async Task ListenAsync(TcpListener listener, CancellationToken token)
    {
        var buffer = new byte[4096];
        while (!token.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var stream = client.GetStream();
                var (status, data) = await RequestAsync(stream, buffer, timeout.Token);
                if (data == EventStream.Item2)
                {
                    if (TryStream(client, token)) { client = null; continue; }
                    (status, data) = ("503 Service Unavailable", """{"error":"Too many telemetry streams"}"""u8.ToArray());
                }
                var type = data == LabPanel.Html ? "text/html" : "application/json";
                var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}; charset=utf-8\r\n" +
                    $"Content-Length: {data.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n" +
                    "X-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'none'; " +
                    "script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'\r\n\r\n");
                await stream.WriteAsync(headers, timeout.Token);
                await stream.WriteAsync(data, timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // A dropped reader or expired deadline only closes this connection.
            }
            finally { client?.Dispose(); }
        }
    }

    private static readonly (string, byte[]) BadRequest = ("400 Bad Request", """{"error":"Invalid request or fault"}"""u8.ToArray());
    private const byte ManualOperator = 8;

    /// <summary>Routes reads and checks the host and body size before accepting changes.</summary>
    private async Task<(string, byte[])> RequestAsync(NetworkStream stream, byte[] bytes, CancellationToken token)
    {
        int count = 0, end;
        while ((end = bytes.AsSpan(0, count).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (count == bytes.Length) return BadRequest;
            int read = await stream.ReadAsync(bytes.AsMemory(count), token);
            if (read == 0) return BadRequest;
            count += read;
        }

        var lines = Encoding.ASCII.GetString(bytes, 0, end).Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim())) return BadRequest;
        }
        if (headers.ContainsKey("Transfer-Encoding") ||
            lines[0].Split(' ') is not [var method, var path, "HTTP/1.1" or "HTTP/1.0"]) return BadRequest;
        if (method == "GET")
        {
            if (path == "/") return ("200 OK", LabPanel.Html);
            if (path is "/api/health" or "/api/status") return HealthResponse();
            if (path is "/api/controllers" or "/api/devices") return ("200 OK", server.Consistent(() => Json(Controllers)));
            if (path == "/api/snapshot") return ("200 OK", server.Consistent(() => Json(Snapshot)));
            if (path == "/api/telemetry") return Ok(_telemetry.GetSnapshot());
            if (path == "/api/telemetry/stream") return EventStream;
            if (path == "/api/templates") return Ok(new { activeId = server.Site.Template.Id, presets = _presets.Value });
            if (path == "/api/templates/current") return ("200 OK", server.Consistent(() =>
                JsonSerializer.SerializeToUtf8Bytes(server.Site.Template, TemplateJson.Pretty)));
        }
        var parts = path.Split('/');
        bool edit = method == "PUT" && parts is ["", "api", "devices", _, "points", _, "behavior"];
        if (!edit && (method != "POST" || path is not ("/api/fault" or "/api/write" or "/api/broadcast-iam"
            or "/api/templates/load" or "/api/templates/validate" or "/api/clock" or "/api/out-of-service")))
            return ("404 Not Found", """{"error":"Unknown route"}"""u8.ToArray());

        if (!headers.TryGetValue("Host", out var host) ||
            !Uri.TryCreate($"http://{host}", UriKind.Absolute, out var uri)) return Forbidden("Writes need a valid Host header.");
        // A web page can point its own name at this address (DNS rebinding), so only known names may write.
        if (!(uri.IsLoopback || uri.Host == network.Current?.Address.ToString() || options.AllowedHosts.Contains(uri.IdnHost) ||
              uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase) ||
              uri.Host.Equals(Host + ".local", StringComparison.OrdinalIgnoreCase)))
            return Forbidden($"Host '{uri.IdnHost}' is not allowed for writes. " +
                $"Pass --allowed-host {uri.IdnHost} (or set {Options.HostsVariable}).");
        // A proxy that ends TLS sends the https page of the same host.
        if (headers.TryGetValue("Origin", out var origin) && !origin.Equals($"http://{host}", StringComparison.OrdinalIgnoreCase) &&
            !origin.Equals($"https://{host}", StringComparison.OrdinalIgnoreCase))
            return Forbidden($"Origin '{origin}' does not match host '{host}'. A reverse proxy must pass the Host header on.");
        // The announcement needs no body. One that arrives is still read, so that closing does not reset the connection.
        var announce = path == "/api/broadcast-iam";
        var limit = path.StartsWith("/api/templates/", StringComparison.Ordinal) ? 16 << 20 :
            edit ? 64 << 10 : path is "/api/clock" or "/api/out-of-service" ? 2048 : 256;
        if (!int.TryParse(headers.GetValueOrDefault("Content-Length", announce ? "0" : ""), out var length) ||
            length > limit || length < (announce ? 0 : 1) ||
            !announce && (!headers.TryGetValue("Content-Type", out var type) ||
                !type.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase)))
            return BadRequest;
        var offset = end + 4;
        var rented = offset + length > bytes.Length ? ArrayPool<byte>.Shared.Rent(length) : null;
        try
        {
            var body = rented == null ? bytes.AsMemory(offset, length) : rented.AsMemory(0, length);
            var received = Math.Min(length, count - offset);
            if (rented != null) bytes.AsMemory(offset, received).CopyTo(body);
            if (received < length) await stream.ReadExactlyAsync(body[received..], token);
            return Handle(path, parts, body);
        }
        finally { if (rented != null) ArrayPool<byte>.Shared.Return(rented); }
    }

    private static (string, byte[]) Forbidden(string error) =>
        ("403 Forbidden", JsonSerializer.SerializeToUtf8Bytes(new { error }, Readable));

    private static (string, byte[]) Ok(object result) => ("200 OK", JsonSerializer.SerializeToUtf8Bytes(result, Web));

    /// <summary>Applies point, template, clock and fault changes or requests a device announcement.</summary>
    private (string, byte[]) Handle(string path, string[] parts, ReadOnlyMemory<byte> bytes)
    {
        var announce = path == "/api/broadcast-iam";
        if (announce)
            return server.BroadcastIAm() is not { } result
                ? ("503 Service Unavailable", """{"error":"No network for the broadcast"}"""u8.ToArray())
                : ("200 OK", Json(w =>
                {
                    w.WriteNumber("sent", result.Sent);
                    w.WriteString("destination", result.Target.ToString());
                }));
        try
        {
            if (path is not ("/api/write" or "/api/fault"))
            {
                var json = Encoding.UTF8.GetString(bytes.Span);
                switch (path)
                {
                    case "/api/templates/validate":
                        var candidate = TemplateJson.Parse<SiteTemplate>(json);
                        _ = new CompiledSite(candidate, options, true);
                        return Ok(new { valid = true, errors = Array.Empty<string>(), deviceCount = candidate.Devices.Length, candidate.PointCount });
                    case "/api/templates/load":
                        var load = TemplateJson.Parse<LoadRequest>(json);
                        if ((load.PresetId == null) == (load.TemplateJson == null))
                            throw new ArgumentException("provide either presetId or templateJson");
                        var template = load.PresetId != null ? Presets.Get(load.PresetId, new() { Start = server.Clock.Now }) :
                            TemplateJson.Parse<SiteTemplate>(load.TemplateJson!);
                        var site = new CompiledSite(template, options, load.TemplateJson != null);
                        server.Load(site);
                        return Ok(new { template = template.Summary(site.Custom), clock = server.Clock.View });
                    case "/api/clock":
                        return Ok(server.SetClock(TemplateJson.Parse<ClockChange>(json)));
                    case "/api/out-of-service":
                        var change = TemplateJson.Parse<ServiceRequest>(json);
                        server.SetOutOfService(change.DeviceId, change.PointName, change.OutOfService);
                        return Ok(change);
                    default:
                        if (!uint.TryParse(parts[3], out var id)) throw new ArgumentException("invalid deviceId");
                        var behavior = TemplateJson.Parse<BehaviorSpec>(json);
                        server.SetBehavior(id, Uri.UnescapeDataString(parts[5]), behavior);
                        return ("200 OK", JsonSerializer.SerializeToUtf8Bytes(behavior, TemplateJson.Options));
                }
            }
            using var body = JsonDocument.Parse(bytes, new() { MaxDepth = 2 });
            if (body.RootElement.ValueKind != JsonValueKind.Object) return BadRequest;
            if (path == "/api/write") return server.Consistent(() => Write(body.RootElement));
            if (!body.RootElement.TryGetProperty("fault", out var fault) || fault.ValueKind != JsonValueKind.String ||
                fault.GetString() is not { } name || !Options.ValidFault(name)) return BadRequest;
            uint? device = null;
            if (body.RootElement.TryGetProperty("deviceId", out var target) && target.ValueKind != JsonValueKind.Null &&
                !(target.ValueKind == JsonValueKind.String && target.ValueEquals("all")))
            {
                if (target.ValueKind != JsonValueKind.Number || !target.TryGetUInt32(out var id)) return BadRequest;
                device = id;
            }
            return ("200 OK", server.Consistent(() =>
            {
                server.SetFault(name, device);
                return Json(w =>
                {
                    w.WriteString("fault", name);
                    Number(w, "deviceId", device);
                    DeviceFaults(w);
                });
            }));
        }
        catch (ArgumentException e)
        {
            var errors = new[] { e.Message };
            if (path == "/api/templates/validate") return Ok(new { valid = false, errors, deviceCount = 0, pointCount = 0 });
            return ("400 Bad Request", JsonSerializer.SerializeToUtf8Bytes(new { errors }));
        }
        // A lone surrogate such as "\ud800" is valid JSON, but GetString refuses it.
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return BadRequest; }
    }

    private (string, byte[]) Write(JsonElement body)
    {
        // A missing value is an error. Only an explicit null releases an override.
        if (!body.TryGetProperty("deviceId", out var device) || device.ValueKind != JsonValueKind.Number || !device.TryGetUInt32(out var id) ||
            !body.TryGetProperty("pointName", out var name) || name.ValueKind != JsonValueKind.String ||
            !body.TryGetProperty("value", out var value) || value.ValueKind is not (JsonValueKind.Number or JsonValueKind.Null))
            return BadRequest;
        var priority = ManualOperator;
        if (body.TryGetProperty("priority", out var level) && level.ValueKind != JsonValueKind.Null &&
            (level.ValueKind != JsonValueKind.Number || !level.TryGetByte(out priority) || priority is < 1 or > 16)) return BadRequest;
        try
        {
            var point = server.Write(id, name.GetString()!, value.ValueKind == JsonValueKind.Null ? null : value.GetDouble(), priority);
            if (point == null) return ("404 Not Found", """{"error":"Unknown device or point"}"""u8.ToArray());
            return ("200 OK", Json(w =>
            {
                w.WriteNumber("deviceId", id);
                w.WriteStartObject("point");
                Point(w, point, server.Site.Stations[id]);
                w.WriteEndObject();
            }));
        }
        catch (BacnetErrorException e) { return ("400 Bad Request", Encoding.ASCII.GetBytes($$"""{"error":"{{e.Code}}"}""")); }
    }

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var w = new Utf8JsonWriter(buffer);
        w.WriteStartObject();
        w.WriteBoolean("simulated", true);
        write(w);
        w.WriteEndObject();
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Returns traffic counters and active faults for GET /api/status and /api/health.</summary>
    private (string Status, byte[] Body) HealthResponse() => server.Consistent(() =>
    {
        var state = ReceiverHealth(transport, network.Current);
        return (state.Status, Json(w => Health(w, server.Packets.Read(), state)));
    });

    internal static (string Status, bool Online, bool Receiving) ReceiverHealth(BacnetUdpTransport wire, LanAddress? card)
        => wire.IsReceiving ? ("200 OK", card != null, true) : ("503 Service Unavailable", false, false);

    private void Health(Utf8JsonWriter w, PacketRingBuffer.View traffic, (string Status, bool Online, bool Receiving) state)
    {
        var card = network.Current;
        var board = HardwareTelemetry.Read();
        w.WriteString("hostname", Host);
        w.WriteString("adapter", card?.Name);
        w.WriteString("ip", card?.Address.ToString());
        w.WriteString("broadcast", card?.Broadcast.ToString());
        w.WriteBoolean("online", state.Online);
        w.WriteBoolean("udpReceiving", state.Receiving);
        w.WriteNumber("udpPort", transport.LocalEndPoint.Port);
        w.WriteNumber("rssBytes", Environment.WorkingSet);
        w.WriteNumber("managedBytes", GC.GetTotalMemory(false));
        w.WriteNumber("uptimeSeconds", (long)Stopwatch.GetElapsedTime(_start).TotalSeconds);
        w.WriteNumber("rx", traffic.Rx);
        w.WriteNumber("tx", traffic.Tx);
        w.WriteString("fault", server.Fault);
        Number(w, "totalRamBytes", board.TotalRamBytes);
        Number(w, "availRamBytes", board.AvailRamBytes);
        Number(w, "cpuTempC", board.CpuTempC);
        Number(w, "load1m", board.Load1m);
        w.WriteStartArray("rxHistory");
        foreach (var n in traffic.RxRate) w.WriteNumberValue(n);
        w.WriteEndArray();
        w.WriteStartArray("txHistory");
        foreach (var n in traffic.TxRate) w.WriteNumberValue(n);
        w.WriteEndArray();
        w.WriteString("activeFault", server.Fault);
        DeviceFaults(w);
        w.WriteBoolean("bbmdEnabled", server.BbmdEnabled);
    }

    private void DeviceFaults(Utf8JsonWriter w)
    {
        w.WriteStartObject("deviceFaults");
        foreach (var (id, fault) in server.ActiveFaults) w.WriteString(id.ToString(), fault);
        w.WriteEndObject();
    }

    private static void Number(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v && double.IsFinite(v)) w.WriteNumber(name, Math.Round(v, 3));
        else w.WriteNull(name);
    }

    private void Snapshot(Utf8JsonWriter w)
    {
        var site = server.Site;
        var controllers = site.Controllers;
        w.WritePropertyName("template");
        JsonSerializer.Serialize(w, site.Template.Summary(site.Custom), Web);
        w.WritePropertyName("clock");
        JsonSerializer.Serialize(w, server.Clock.View, Web);
        w.WritePropertyName("metrics");
        JsonSerializer.Serialize(w, new
        {
            server.TickMs, targetTickMs = 1000, site.ParallelWorkers,
            covSubscriptions = server.CovCount(), pointsTotal = site.Template.PointCount
        }, Web);
        var traffic = server.Packets.Read();
        w.WriteStartObject("health");
        Health(w, traffic, ReceiverHealth(transport, network.Current));
        w.WriteEndObject();

        w.WriteStartArray("controllers");
        var router = controllers.FirstOrDefault(c => c.Network == null);
        foreach (var c in controllers)
        {
            var routed = c.Network != null;
            var (rx, tx) = server.TrafficOf(c);
            w.WriteStartObject();
            w.WriteNumber("id", c.Device.Instance);
            w.WriteString("name", c.Device.Name);
            w.WriteNumber("vendor", c.Profile.Vendor);
            w.WriteString("vendorName", c.Profile.Manufacturer);
            w.WriteString("model", c.Profile.Model);
            w.WriteString("category", Category(c));
            var station = site.Stations[c.Device.Instance];
            w.WriteString("location", c.Device.Location);
            w.WriteString("systemGroup", station.Definition.SystemGroup);
            w.WriteString("activePhase", station.ActivePhase);
            w.WriteNumber("covCount", server.CovCount(c));
            Number(w, "network", c.Network);
            w.WriteNumber("mac", c.Mac);
            w.WriteBoolean("isRouted", routed);
            Number(w, "parentRouterId", routed ? router?.Device.Instance : null);
            w.WriteNumber("rxCount", rx);
            w.WriteNumber("txCount", tx);
            w.WriteString("activeFault", c.Supports(c.Fault) ? c.Fault : "none");
            w.WriteStartArray("points");
            foreach (var p in c.Device.Objects)
            {
                w.WriteStartObject();
                Point(w, p, station);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("faults");
        foreach (var fault in FaultScenarios.All)
        {
            var (name, group, diagnose) = Explain(fault);
            w.WriteStartObject();
            w.WriteString("id", fault.Key);
            w.WriteString("name", name);
            w.WriteString("group", group);
            w.WriteString("summary", $"{fault.Cause}. {fault.Symptoms}.");
            w.WriteString("howToDiagnose", diagnose);
            w.WriteStartArray("compatibleDevices");
            foreach (var c in controllers) if (c.Supports(fault.Key)) w.WriteNumberValue(c.Device.Instance);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("packets");
        foreach (var p in traffic.Packets.Take(50))
        {
            w.WriteStartObject();
            w.WriteNumber("seq", p.Seq);
            w.WriteString("utc", p.Utc);
            w.WriteString("dir", p.Sent ? "tx" : "rx");
            w.WriteString("remoteIp", p.RemoteIp);
            w.WriteNumber("remotePort", p.RemotePort);
            Number(w, "deviceId", p.DeviceId);
            w.WriteString("service", p.Service);
            w.WriteString("summary", p.Summary);
            w.WriteNumber("bytes", p.Bytes);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private void Point(Utf8JsonWriter w, BacnetObject p, CompiledSite.Station station)
    {
        var flags = (bool[])p.StatusFlags().Value!; // in alarm, fault, overridden, out of service
        var array = p.PrioritySnapshot();
        var level = Array.FindIndex(array, v => v != null) + 1;
        w.WriteString("key", p.Name);
        w.WriteString("behaviorSummary", station.Summary(p));
        w.WriteBoolean("outOfService", flags[3]);
        if (station.Behavior(p.Name) is { } behavior)
        {
            w.WritePropertyName("behavior");
            JsonSerializer.Serialize(w, behavior, TemplateJson.Options);
        }
        w.WriteString("objectId", p.Id.ToString());
        w.WriteString("objectType", p.Id.Type.ToString());
        w.WriteNumber("instance", p.Id.Instance);
        Number(w, "value", p.PresentValue);
        w.WriteString("units", (uint)p.Units == 121 ? "K" : UnitText.Of(p.Units));
        if (station.Template(p.Name) is { States: > 0 } multi)
        {
            w.WriteNumber("numberOfStates", multi.States);
            if (multi.StateText != null)
            {
                w.WritePropertyName("stateText");
                JsonSerializer.Serialize(w, multi.StateText, Web);
            }
        }
        w.WriteBoolean("writable", p.Access != ObjectAccess.ReadOnly || flags[3]);
        w.WriteBoolean("overridden", flags[2]);
        Number(w, "priority", level > 0 ? level : null);
        if (p.Access == ObjectAccess.Commandable)
        {
            // Slots an operator holds. Slot 16 counts only after a network write, because the simulation fills it otherwise.
            w.WriteStartObject("commands");
            for (int i = 0; i < array.Length; i++)
                if (array[i] is { } held && (i + 1 < BacnetObject.ControllerPriority || station.Node.HoldsDefault(p)))
                    w.WriteNumber((i + 1).ToString(), held);
            w.WriteEndObject();
        }
        w.WriteStartArray("history20");
        foreach (var v in server.HistoryOf(p)) w.WriteNumberValue(Math.Round(v, 3));
        w.WriteEndArray();
    }

    private static string Category(Controller c) => c.Profile.Key switch
    {
        _ when c.Network == 3001 => "MS/TP Sub",
        "delta-ebmgr" => "Plant Router",
        "belimo-ev100" => "Energy Valve",
        "siemens-pxc36" or "distech-ecy303" => "AHU", // the fan coil is a small air handler
        _ => "VAV"
    };

    private static (string Name, string Group, string Diagnose) Explain(FaultScenarios.Scenario fault) => fault.Key switch
    {
        "stuck-damper" => ("Stuck damper", "Mechanical", "Compare the damper command with feedback held at 8%."),
        "low-delta-t" => ("Low delta T", "Mechanical", "Watch DeltaT and PowerKw fall on the Belimo valve."),
        "sensor-drift" => ("Sensor drift", "Control", "Watch the temperature bias rise towards 6 °C."),
        "fighting-coils" => ("Fighting coils", "Control", "Look for heating and cooling at the same time."),
        "override-locked" => ("Locked override", "Control", "Inspect priority 8 on Analog Output 1 for an 85% override."),
        "out-of-service-frozen" => ("Frozen input", "Control", "Check Out_Of_Service on the frozen sensor."),
        "malformed-reply" => ("Malformed reply", "Network", "Inspect the truncated BVLC reply on loopback only."),
        "slow-controller" => ("Slow controller", "Network", "Look for an extra 800 ms of response time."),
        _ => (fault.Key, "Control", fault.Recovery + ".")
    };

    /// <summary>Lists devices and point values for GET /api/devices and /api/controllers.</summary>
    private void Controllers(Utf8JsonWriter w)
    {
        w.WriteStartArray("controllers");
        foreach (var c in server.Controllers)
        {
            w.WriteStartObject();
            w.WriteNumber("id", c.Device.Instance);
            w.WriteString("name", c.Device.Name);
            w.WriteNumber("vendor", c.Profile.Vendor);
            w.WriteString("model", c.Profile.Model);
            w.WriteStartObject("points");
            foreach (var p in c.Device.Objects)
            {
                var value = p.PresentValue;
                if (double.IsFinite(value)) w.WriteNumber(p.Name, value);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
}
