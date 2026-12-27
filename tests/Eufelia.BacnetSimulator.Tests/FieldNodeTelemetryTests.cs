using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace Eufelia.Tests;

public sealed class FieldNodeTelemetryTests(FieldNodeRuntimeTests.PiHost host, ITestOutputHelper output)
    : IClassFixture<FieldNodeRuntimeTests.PiHost>
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private delegate object? Parser(ReadOnlySpan<byte> text);
    private delegate object? AdapterParser(ReadOnlySpan<byte> text, string? preferred);

    // Eufelia.Tests has no reference to the standalone FieldNode executable.
    private Type RuntimeType(string name) => Assembly.LoadFrom(host.Binary).GetType("Eufelia.FieldNode." + name, throwOnError: true)!;
    private Type Sampler => RuntimeType("Runtime.HostTelemetrySampler");
    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, value?.GetType() ?? typeof(object), JsonSerializerOptions.Web);
    private static long Long(JsonElement e, string name) => e.GetProperty(name).GetInt64();
    private static double Double(JsonElement e, string name) => e.GetProperty(name).GetDouble();
    private static bool IsNull(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null;

    private JsonElement Parse(string parser, string text) =>
        Json(Sampler.GetMethod(parser, Any)!.CreateDelegate<Parser>()(Encoding.UTF8.GetBytes(text)));

    private JsonElement ParseNetDev(string text, string? preferred) =>
        Json(Sampler.GetMethod("ParseNetDev", Any)!.CreateDelegate<AdapterParser>()(Encoding.UTF8.GetBytes(text), preferred));

    private const string PiStat = """
        cpu  10132 153 6084 446012 1201 0 310 0 0 0
        cpu0 2533 40 1521 111503 300 0 200 0 0 0
        cpu1 2533 38 1521 111503 300 0 50 0 0 0
        cpu2 2533 37 1521 111503 300 0 40 0 0 0
        cpu3 2533 38 1521 111503 301 0 20 0 0 0
        intr 5012345 0 0 31 1200
        ctxt 9876543

        """;

    private const string PiMemory = "MemTotal:         437000 kB\nMemFree:           50000 kB\nMemAvailable:     201000 kB\n" +
        "SwapCached:            0 kB\nSwapTotal:        102396 kB\nSwapFree:          90000 kB\nHugePages_Total:       0\n";

    private const string NetTitle = "Inter-|   Receive                                                |  Transmit\n" +
        " face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed\n";

    private const string PiNet = NetTitle +
        "    lo: 9999999999 10 0 0 0 0 0 0 9999999999 10 0 0 0 0 0 0\n" +
        " wlan0: 1234567 8901 0 12 0 0 0 0 765432 4321 0 0 0 0 0 0\n";

    private const string PiDisks = " 179       0 mmcblk0 9000 3000 800000 60000 4000 5000 200000 90000 0 40000 150000 0 0 0 0 0 0\n" +
        " 179       1 mmcblk0p1 100 50 4000 200 1 0 1 0 0 100 200 0 0 0 0 0 0\n" +
        " 179       2 mmcblk0p2 8900 2950 796000 59800 3999 5000 199999 90000 0 39900 149800 0 0 0 0 0 0\n" +
        "   7       0 loop0 10 0 70 0 0 0 0 0 0 0 0 0 0 0 0 0 0\n";

    [Fact]
    public void Reads_processor_time_of_a_Pi_with_idle_and_iowait_as_not_busy()
    {
        var cpus = Parse("ParseStat", PiStat);
        Assert.Equal(5, cpus.GetArrayLength());
        Assert.Equal(10132 + 153 + 6084 + 310, Long(cpus[0], "busy"));
        Assert.Equal(10132 + 153 + 6084 + 446012 + 1201 + 310, Long(cpus[0], "total"));
        Assert.Equal(2533 + 38 + 1521 + 20, Long(cpus[4], "busy"));
    }

    [Fact]
    public void Counts_guest_time_of_a_workstation_once_and_steal_time_as_busy()
    {
        var cpu = Assert.Single(Parse("ParseStat", "cpu  1000 10 200 5000 50 5 5 30 400 7\n").EnumerateArray().ToList());
        Assert.Equal(1250, Long(cpu, "busy"));
        Assert.Equal(6300, Long(cpu, "total"));
    }

    [Fact]
    public void Reads_memory_and_swap()
    {
        var memory = Parse("ParseMemInfo", PiMemory);
        Assert.Equal(437000L * 1024, Long(memory, "total"));
        Assert.Equal(201000L * 1024, Long(memory, "available"));
        Assert.Equal(102396L * 1024, Long(memory, "swapTotal"));
        Assert.Equal(90000L * 1024, Long(memory, "swapFree"));
        // Kernels before 3.14 have no MemAvailable.
        Assert.Equal(5 * 1024, Long(Parse("ParseMemInfo", "MemTotal: 10 kB\nMemFree: 5 kB\n"), "available"));
    }

    [Theory]
    [InlineData(null, "enp5s0", 5000, 7000)] // the busiest one, but no container bridge
    [InlineData("wlp4s0", "wlp4s0", 300, 400)] // the adapter of the BACnet network wins
    [InlineData("lo", "enp5s0", 5000, 7000)]
    public void Picks_the_adapter_in_use(string? preferred, string name, long rx, long tx)
    {
        var adapter = ParseNetDev(NetTitle +
            "    lo: 90000 1 0 0 0 0 0 0 90000 1 0 0 0 0 0 0\n" +
            "enp5s0:5000 1 0 0 0 0 0 0 7000 1 0 0 0 0 0 0\n" + // old kernels leave out the space
            "wlp4s0: 300 1 0 0 0 0 0 0 400 1 0 0 0 0 0 0\n" +
            "docker0: 80000 1 0 0 0 0 0 0 80000 1 0 0 0 0 0 0\nveth12ab: 80000 1 0 0 0 0 0 0 80000 1 0 0 0 0 0 0\n", preferred);
        Assert.Equal((name, rx, tx), (adapter.GetProperty("name").GetString()!, Long(adapter, "in"), Long(adapter, "out")));
    }

    [Fact]
    public void Adds_up_whole_disks_and_leaves_out_partitions_and_mapped_volumes()
    {
        var card = Parse("ParseDiskStats", PiDisks);
        Assert.Equal((800000L * 512, 200000L * 512), (Long(card, "in"), Long(card, "out")));

        static string Line(string name, int read, int written) => $" 8 0 {name} 1 2 {read} 4 5 6 {written} 8 0 10 11\n";
        var workstation = Parse("ParseDiskStats", Line("nvme0n1", 100, 200) + Line("nvme0n1p1", 90, 190) + Line("sda", 10, 20) +
            Line("sda1", 9, 19) + Line("sdaa", 1, 2) + Line("dm-0", 90, 190) + Line("md127", 90, 190) + Line("zram0", 7, 7));
        Assert.Equal((111L * 512, 222L * 512), (Long(workstation, "in"), Long(workstation, "out")));
        Assert.Equal(JsonValueKind.Null, Parse("ParseDiskStats", Line("loop0", 1, 1)).ValueKind);
    }

    [Fact]
    public void Parsers_survive_damaged_text()
    {
        var random = new Random(8425);
        foreach (var (parser, valid) in new[] { ("ParseStat", PiStat), ("ParseMemInfo", PiMemory), ("ParseDiskStats", PiDisks), ("net", PiNet) })
            for (int i = 0; i < 500; i++)
            {
                var text = new StringBuilder(valid, 0, random.Next(valid.Length), valid.Length);
                for (int n = 0; n < 5 && text.Length > 0; n++) text[random.Next(text.Length)] = (char)random.Next(128);
                if (parser == "net") ParseNetDev(text.ToString(), "wlan0"); else Parse(parser, text.ToString());
            }
    }

    // ---- The sampler on a folder that looks like another computer ----

    private sealed class Board : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fieldnode-telemetry");
        private readonly object _sampler;
        public (long Rx, long Tx) Bacnet;

        public Board(Type sampler, params (string Path, string Text)[] files)
        {
            foreach (var (path, text) in files) Put(path, text);
            _sampler = Activator.CreateInstance(sampler, () => Bacnet, () => (string?)"wlan0", _root.FullName, null)!;
            Call("FindGpus");
        }

        public void Put(string path, string text)
        {
            var file = Path.Combine(_root.FullName, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        private object? Call(string method) => _sampler.GetType().GetMethod(method, Any)!.Invoke(_sampler, null);
        public void Tick() => Call("Tick");
        public JsonElement Snapshot() => Json(Call("GetSnapshot"));
        public JsonElement Gpus() { Tick(); return Snapshot().GetProperty("current").GetProperty("gpus"); }

        public void Dispose()
        {
            ((IDisposable)_sampler).Dispose();
            _root.Delete(true);
        }
    }

    private Board Pi() => new(Sampler, ("proc/stat", PiStat), ("proc/meminfo", PiMemory), ("proc/net/dev", PiNet), ("proc/diskstats", PiDisks),
        ("proc/loadavg", "0.42 0.30 0.10 1/123 4567\n"), ("proc/device-tree/model", "Raspberry Pi Zero 2 W Rev 1.0\0"),
        ("sys/class/thermal/thermal_zone0/type", "cpu-thermal\n"), ("sys/class/thermal/thermal_zone0/temp", "48312\n"));

    [Fact]
    public void Turns_counters_of_a_Pi_into_rates()
    {
        using var pi = Pi();
        pi.Put("proc/stat", PiStat.Replace("cpu  10132 153 6084 446012", "cpu  10232 153 6084 446312"));
        pi.Put("proc/net/dev", PiNet.Replace("1234567", "9234567"));
        pi.Put("proc/diskstats", PiDisks.Replace("mmcblk0 9000 3000 800000", "mmcblk0 9000 3000 900000"));
        pi.Bacnet = (100, 0);
        Thread.Sleep(20);
        pi.Tick();
        var now = pi.Snapshot().GetProperty("current");
        var (cpu, memory, network, disk) = (now.GetProperty("cpu"), now.GetProperty("memory"), now.GetProperty("network"), now.GetProperty("disk"));
        Assert.Equal(25, Double(cpu, "totalPct"));
        Assert.Equal(4, cpu.GetProperty("perCorePct").GetArrayLength());
        Assert.Equal(4, Long(cpu, "coreCount"));
        Assert.Equal((0.42, 0.30, 48.3), (Double(cpu, "load1m"), Double(cpu, "load5m"), Double(cpu, "tempC")));
        Assert.Equal(236000L * 1024, Long(memory, "usedBytes"));
        Assert.Equal(54, Double(memory, "usedPct"));
        Assert.Equal(12396L * 1024, Long(memory, "swapUsedBytes"));
        Assert.Equal("wlan0", network.GetProperty("adapter").GetString());
        Assert.Equal(9234567, Long(network, "totalRxBytes"));
        Assert.True(Long(network, "rxBytesPerSec") > 0 && Double(network, "bacnetRxPerSec") > 0 && Long(disk, "readBytesPerSec") > 0);
        Assert.Equal((0L, 0d, 0L), (Long(network, "txBytesPerSec"), Double(network, "bacnetTxPerSec"), Long(disk, "writeBytesPerSec")));

        pi.Put("proc/net/dev", PiNet.Replace("1234567", "5")); // the adapter came back and counts from zero
        pi.Tick();
        Assert.Equal(0, Long(pi.Snapshot().GetProperty("current").GetProperty("network"), "rxBytesPerSec"));
    }

    [Fact]
    public void Shows_the_VideoCore_of_a_Pi_without_an_invented_load()
    {
        using var pi = Pi();
        var gpu = Assert.Single(pi.Gpus().EnumerateArray().ToList());
        Assert.Equal(("VideoCore", "Broadcom", 48.3), (gpu.GetProperty("name").GetString(), gpu.GetProperty("vendor").GetString(), Double(gpu, "tempC")));
        Assert.True(IsNull(gpu, "utilPct") && IsNull(gpu, "vramUsedBytes") && IsNull(gpu, "powerW"));
        Assert.Equal(0, pi.Snapshot().GetProperty("history").GetProperty("gpuPct").GetArrayLength());
    }

    [Fact]
    public void Reads_the_GPUs_of_a_workstation()
    {
        const string card = "sys/class/drm/card1/device/";
        using var pc = new Board(Sampler, ("sys/class/drm/card1-DP-1/status", "connected\n"), (card + "vendor", "0x1002\n"),
            (card + "device", "0x744c\n"), (card + "gpu_busy_percent", "37\n"), (card + "mem_info_vram_used", "2147483648\n"),
            (card + "mem_info_vram_total", "25753026560\n"), (card + "hwmon/hwmon3/temp1_input", "61000\n"),
            (card + "hwmon/hwmon3/power1_average", "182000000\n"), ("sys/class/drm/card2/device/vendor", "0x8086\n"),
            ("sys/class/drm/card2/device/device", "0x4680\n"), ("sys/class/drm/card3/device/vendor", "0x10de\n"),
            ("proc/driver/nvidia/gpus/0000_01_00.0/information", "Model: \t\t NVIDIA GeForce RTX 4090\nIRQ:   \t\t 140\n"));
        var gpus = pc.Gpus().EnumerateArray().ToList();
        Assert.Equal(["NVIDIA GeForce RTX 4090", "AMD GPU 0x744c", "Intel GPU 0x4680"], gpus.Select(g => g.GetProperty("name").GetString()));
        Assert.Equal([0, 1, 2], gpus.Select(g => g.GetProperty("index").GetInt32()));
        Assert.True(IsNull(gpus[0], "utilPct") && IsNull(gpus[2], "utilPct"));
        var amd = gpus[1];
        Assert.Equal((37d, 61d, 182d), (Double(amd, "utilPct"), Double(amd, "tempC"), Double(amd, "powerW")));
        Assert.Equal((2147483648, 25753026560), (Long(amd, "vramUsedBytes"), Long(amd, "vramTotalBytes")));
        Assert.Equal(37, pc.Snapshot().GetProperty("history").GetProperty("gpuPct")[0].GetDouble());

        pc.Put(card + "power/runtime_status", "suspended\n"); // too late for this sampler: a missing file is asked for once
        Assert.Equal(37, Double(pc.Gpus()[1], "utilPct"));
        using var laptop = new Board(Sampler, (card + "vendor", "0x1002\n"), (card + "gpu_busy_percent", "37\n"),
            (card + "power/runtime_status", "suspended\n"));
        Assert.Equal(0, Double(laptop.Gpus()[0], "utilPct"));
    }

    [Fact]
    public void Works_without_proc_and_sys_and_ignores_a_virtual_display()
    {
        using var other = new Board(Sampler, ("sys/class/drm/card0/device/vendor", "0x1af4\n"));
        Assert.Equal(0, other.Gpus().GetArrayLength());
        var now = other.Snapshot().GetProperty("current");
        Assert.InRange(Double(now.GetProperty("cpu"), "totalPct"), 0, 100);
        Assert.True(IsNull(now.GetProperty("cpu"), "load1m") && IsNull(now.GetProperty("cpu"), "tempC") && IsNull(now.GetProperty("disk"), "readBytesPerSec"));
        Assert.InRange(Long(now.GetProperty("memory"), "totalBytes"), 1, long.MaxValue);
        Assert.InRange(Long(now.GetProperty("disk"), "totalBytes"), 1, long.MaxValue);
    }

    [Fact]
    public void Reads_a_processor_list_larger_than_the_first_buffer()
    {
        var stat = string.Concat(Enumerable.Range(-1, 257).Select(i => $"cpu{(i < 0 ? "" : i)} 1000000 2000 300000 40000000 5000 0 6000 0 0 0\n"));
        using var server = new Board(Sampler, ("proc/stat", stat));
        server.Tick();
        Assert.Equal(256, server.Snapshot().GetProperty("current").GetProperty("cpu").GetProperty("perCorePct").GetArrayLength());
    }

    [Fact]
    public void Keeps_the_newest_sixty_samples_and_no_more_memory()
    {
        using var pi = Pi();
        Assert.Equal(0, pi.Snapshot().GetProperty("history").GetProperty("memPct").GetArrayLength());
        for (int i = 0; i < 200; i++)
        {
            if (i == 199) pi.Put("proc/meminfo", PiMemory.Replace("201000", "437000"));
            pi.Tick();
        }
        var history = pi.Snapshot().GetProperty("history");
        foreach (var name in new[] { "cpuPct", "memPct", "netRxKbps", "netTxKbps", "diskReadKbps", "diskWriteKbps" })
            Assert.Equal(60, history.GetProperty(name).GetArrayLength());
        Assert.Equal((54, 0), (history.GetProperty("memPct")[0].GetDouble(), history.GetProperty("memPct")[59].GetDouble()));

        var before = GC.GetTotalMemory(true);
        var (allocated, watch) = (GC.GetAllocatedBytesForCurrentThread(), Stopwatch.StartNew());
        for (int i = 0; i < 1000; i++) pi.Tick();
        output.WriteLine($"One tick: {watch.Elapsed.TotalMilliseconds / 1000:F3} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1000} bytes");
        var grown = GC.GetTotalMemory(true) - before;
        output.WriteLine($"Memory kept after 1000 more ticks: {grown} bytes");
        // Other test classes run at the same time, so this only catches a sampler that keeps its samples.
        Assert.InRange(grown, long.MinValue, 64L << 20);
    }

    // ---- HTTP ----

    private static async Task<JsonElement> Telemetry(HttpClient http) =>
        JsonSerializer.Deserialize<JsonElement>(await http.GetStringAsync("/api/telemetry"));

    private static Task<HttpResponseMessage> Open(HttpClient http) => http.GetAsync("/api/telemetry/stream", HttpCompletionOption.ResponseHeadersRead);

    private static async Task<JsonElement> NextEvent(StreamReader reader)
    {
        Assert.Equal("event: telemetry", await reader.ReadLineAsync());
        var data = (await reader.ReadLineAsync())!;
        Assert.StartsWith("data: {", data);
        Assert.Equal("", await reader.ReadLineAsync());
        return JsonSerializer.Deserialize<JsonElement>(data["data: ".Length..]);
    }

    [Fact]
    public async Task Snapshot_holds_plausible_values_of_this_computer()
    {
        await TestCampus.WaitFor(() => Telemetry(host.Http).Result.GetProperty("history").GetProperty("cpuPct").GetArrayLength() >= 2, "two samples");
        var snapshot = await Telemetry(host.Http);
        var now = snapshot.GetProperty("current");
        Assert.InRange(DateTime.UtcNow - now.GetProperty("utc").GetDateTime(), TimeSpan.FromSeconds(-5), TimeSpan.FromSeconds(30));
        Assert.InRange(Double(now.GetProperty("cpu"), "totalPct"), 0, 100);
        Assert.InRange(Long(now.GetProperty("cpu"), "coreCount"), 1, 4096);
        var memory = now.GetProperty("memory");
        Assert.InRange(Long(memory, "usedBytes"), 1, Long(memory, "totalBytes"));
        Assert.InRange(Long(memory, "processRssBytes"), 1, long.MaxValue);
        Assert.InRange(Long(now.GetProperty("network"), "rxBytesPerSec"), 0, long.MaxValue);
        Assert.InRange(Long(now.GetProperty("disk"), "freeBytes"), 1, Long(now.GetProperty("disk"), "totalBytes"));
        Assert.Equal(JsonValueKind.Array, now.GetProperty("gpus").ValueKind);
        foreach (var series in snapshot.GetProperty("history").EnumerateObject())
        {
            Assert.InRange(series.Value.GetArrayLength(), 0, 60);
            Assert.All(series.Value.EnumerateArray().ToList(), v => Assert.InRange(v.GetDouble(), 0, double.MaxValue));
        }
    }

    [Fact]
    public async Task Streams_events_while_other_requests_are_answered()
    {
        // More streams than the server has request readers.
        var streams = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Open(host.Http)));
        try
        {
            Assert.All(streams, s => Assert.Equal("text/event-stream", s.Content.Headers.ContentType?.MediaType));
            using var reader = new StreamReader(await streams[0].Content.ReadAsStreamAsync());
            var events = Task.Run(async () => new[] { await NextEvent(reader), await NextEvent(reader), await NextEvent(reader) });
            int answered = 0;
            for (; !events.IsCompleted; answered++) await host.Get("/api/snapshot");
            var utc = (await events).Select(e => e.GetProperty("utc").GetDateTime()).ToArray();
            Assert.True(utc[0] < utc[1] && utc[1] < utc[2]);
            Assert.InRange(answered, 3, int.MaxValue);
        }
        finally { foreach (var stream in streams) stream.Dispose(); }
    }

    // The same objects as Program, inside this process, so that a task that never ends is visible.
    private async Task<(Task Server, HttpClient Http, IDisposable Transport)> StartServer(CancellationToken token)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        object New(string type, params object?[] args) => Activator.CreateInstance(RuntimeType(type), Any, null, args, null)!;
        object Static(string type, string method, params object?[] args) => RuntimeType(type).GetMethod(method, Any)!.Invoke(null, args)!;

        var options = Static("Options", "Parse", [new[] { "--bind", "127.0.0.1", "--port", "0", "--status-http", port.ToString() }]);
        var site = New("Templates.CompiledSite", Static("Templates.Presets", "Get", "lab-10-vendors", options), options, false);
        var network = New("Runtime.NetworkMonitor", IPAddress.Loopback);
        network.GetType().GetMethod("Refresh")!.Invoke(network, null);
        var transport = (IDisposable)network.GetType().GetMethod("Open")!.Invoke(network, [0])!;
        var lab = New("Runtime.LabStatusServer", network, transport, New("FieldServer", options, transport, site, token), options);
        var server = (Task)lab.GetType().GetMethod("RunAsync")!.Invoke(lab, [IPAddress.Loopback, port, token])!;
        if (server.IsFaulted) await server;
        return (server, new() { BaseAddress = new($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(8) }, transport);
    }

    [Fact]
    public async Task Refuses_a_ninth_stream_frees_closed_ones_and_stops_with_open_ones()
    {
        using var stop = new CancellationTokenSource();
        var (server, http, transport) = await StartServer(stop.Token);
        using (transport)
        using (http)
        {
            var streams = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Open(http)));
            Assert.All(streams, s => Assert.Equal(HttpStatusCode.OK, s.StatusCode));
            using (var ninth = await Open(http)) Assert.Equal(HttpStatusCode.ServiceUnavailable, ninth.StatusCode);
            foreach (var stream in streams) stream.Dispose();

            HttpResponseMessage? open = null;
            await TestCampus.WaitFor(() =>
            {
                open = Open(http).Result;
                if (open.IsSuccessStatusCode) return true;
                open.Dispose();
                return false;
            }, "a free stream");
            using (open)
            using (var reader = new StreamReader(await open!.Content.ReadAsStreamAsync()))
            {
                await NextEvent(reader);
                stop.Cancel();
                // Ends only when every reader, stream and the sampler ended.
                await server.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            }
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("/api/health"));
        }
    }
}
