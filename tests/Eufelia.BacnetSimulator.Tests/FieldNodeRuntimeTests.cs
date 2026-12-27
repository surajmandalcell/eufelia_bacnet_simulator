using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Eufelia.Core.Protocol;
using Xunit.Abstractions;

namespace Eufelia.Tests;

public sealed class FieldNodeRuntimeTests(FieldNodeRuntimeTests.PiHost host, ITestOutputHelper output)
    : IClassFixture<FieldNodeRuntimeTests.PiHost>
{
    // Eufelia.Tests has no reference to the standalone FieldNode executable.
    private Type RuntimeType(string name) => Assembly.LoadFrom(host.Binary)
        .GetType("Eufelia.FieldNode.Runtime." + name, throwOnError: true)!;

    private object Card(string ip, int prefix) =>
        Activator.CreateInstance(RuntimeType("LanAddress"), "wlan0", IPAddress.Parse(ip), prefix, "02:00:00:00:00:01")!;

    [Theory]
    [InlineData("192.168.0.45", 24, "192.168.0.0", "192.168.0.255")]
    [InlineData("172.19.99.88", 16, "172.19.0.0", "172.19.255.255")]
    [InlineData("10.23.5.18", 23, "10.23.4.0", "10.23.5.255")]
    public void Calculates_subnet_and_directed_broadcast(string ip, int prefix, string subnet, string broadcast)
    {
        var card = Card(ip, prefix);
        Assert.Equal(IPAddress.Parse(subnet), card.GetType().GetProperty("Subnet")!.GetValue(card));
        Assert.Equal(IPAddress.Parse(broadcast), card.GetType().GetProperty("Broadcast")!.GetValue(card));
    }

    [Fact]
    public void Reconnect_replaces_the_previous_DHCP_lease()
    {
        var type = RuntimeType("NetworkMonitor");
        var monitor = Activator.CreateInstance(type, IPAddress.Any);
        var update = type.GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var current = type.GetProperty("Current")!;
        foreach (var lease in new[] { null, Card("192.168.0.10", 24), null, Card("10.2.3.4", 16) })
        {
            update.Invoke(monitor, [lease]);
            Assert.Same(lease, current.GetValue(monitor));
        }
    }

    [Fact]
    public async Task Serves_live_controllers_and_applies_and_clears_faults()
    {
        using var response = await host.Http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Simulated controllers", html);
        Assert.Contains("curl '+location.origin+'/api/status", html);
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, 128 * 1024);
        var health = await host.Get("/api/health");
        Assert.True(health.GetProperty("online").GetBoolean());
        Assert.Equal("127.0.0.1", health.GetProperty("ip").GetString());
        Assert.Equal(host.Udp.Port, health.GetProperty("udpPort").GetInt32());
        var devices = (await host.Get("/api/controllers")).GetProperty("controllers");
        Assert.Equal(10, devices.GetArrayLength());
        Assert.Equal(7, devices[0].GetProperty("vendor").GetInt32());
        Assert.Equal("PXC36.1-E.D", devices[0].GetProperty("model").GetString());
        Assert.Equal(7001, devices[0].GetProperty("id").GetInt32());

        foreach (var fault in new[] { "stuck-damper", "sensor-drift", "fighting-coils", "override-locked",
                     "out-of-service-frozen", "low-delta-t", "malformed-reply", "slow-controller", "none" })
        {
            if (fault != "none") Assert.Contains($"'{fault}'", html);
            using var body = new StringContent(JsonSerializer.Serialize(new { fault }), Encoding.UTF8, "application/json");
            using var post = await host.Http.PostAsync("/api/fault", body);
            Assert.Equal(HttpStatusCode.OK, post.StatusCode);
            Assert.Equal(fault, JsonSerializer.Deserialize<JsonElement>(await post.Content.ReadAsStringAsync()).GetProperty("fault").GetString());
            Assert.Equal(fault, (await host.Get("/api/health")).GetProperty("fault").GetString());
            if (fault != "stuck-damper") continue;
            await Task.Delay(1200);
            var jci = (await host.Get("/api/controllers")).GetProperty("controllers")[1];
            Assert.Equal(8, jci.GetProperty("points").GetProperty("DPR-POS").GetDouble());
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"fault":"storm"}""")]
    [InlineData("""{"fault":1}""")]
    public async Task Invalid_fault_leaves_state_unchanged(string json)
    {
        var before = await host.Get("/api/health");
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Http.PostAsync("/api/fault", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before.GetProperty("fault").GetString(), (await host.Get("/api/health")).GetProperty("fault").GetString());
    }

    [Fact]
    public async Task Ten_thousand_Who_Is_cycles_stay_inside_the_Pi_budget()
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var who = Apdu.Unconfirmed(UnconfirmedService.WhoIs, new WhoIs(7001, 7001).Encode());
        var data = new Bvlc(BvlcFunction.OriginalBroadcastNpdu, new Npdu { Payload = who.Encode() }.Encode()).Encode();
        var start = await host.Get("/api/health");
        long rss = 0, managed = 0;
        for (int i = 1; i <= 10_000; i++)
        {
            await client.SendAsync(data, host.Udp, timeout.Token);
            var reply = await client.ReceiveAsync(timeout.Token);
            Assert.Equal(host.Udp, reply.RemoteEndPoint);
            var apdu = Apdu.Decode(Npdu.Decode(Bvlc.Decode(reply.Buffer).Body).Payload);
            Assert.Equal((byte)UnconfirmedService.IAm, apdu.Service);
            Assert.Equal(7001u, IAm.Decode(apdu.Payload).Instance);
            if (i % 1000 != 0) continue;
            var sample = await host.Get("/api/health");
            rss = Math.Max(rss, sample.GetProperty("rssBytes").GetInt64());
            managed = Math.Max(managed, sample.GetProperty("managedBytes").GetInt64());
        }
        var end = await host.Get("/api/health");
        output.WriteLine($"10,000 replies, peak sampled RSS {rss} bytes, managed {managed} bytes");
        foreach (var counter in new[] { "rx", "tx" })
            Assert.Equal(10_000, end.GetProperty(counter).GetInt64() - start.GetProperty(counter).GetInt64());
        Assert.InRange(rss, 1, 96L << 20);
        Assert.InRange(managed, 1, 32L << 20);
    }

    // Measure the same executable that the Pi deploy script publishes, excluding the test runner.
    public sealed class PiHost : IAsyncLifetime
    {
        private Process? _process;
        public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(8) };
        public IPEndPoint Udp { get; private set; } = null!;
        public string Binary { get; private set; } = null!;

        public async Task<JsonElement> Get(string path)
        {
            using var response = await Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
            Assert.True(json.GetProperty("simulated").GetBoolean());
            return json;
        }

        public async Task InitializeAsync()
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            var project = Path.Combine(root.FullName, "src", "Eufelia.BacnetSimulator");
            var config = output.Parent.Name;
            Binary = Path.Combine(project, "bin", config, "net10.0", "eufelia-fieldnode.dll");
            Assert.True(File.Exists(Binary), $"Build Eufelia.BacnetSimulator.sln first. Missing {Binary}");

            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Http.BaseAddress = new($"http://127.0.0.1:{port}/");
            _process = Process.Start(new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true, UseShellExecute = false,
                ArgumentList = { Binary, "--bind", "127.0.0.1", "--port", "0", "--status-http", port.ToString() },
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
