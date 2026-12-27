using System.ComponentModel;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Eufelia.FieldNode.Runtime;

/// <summary>One reading of the real computer, not of the simulation. A value the system does not offer is null.</summary>
internal sealed record HostTelemetrySample(DateTime Utc, long UptimeSeconds, HostCpuSample Cpu, HostMemorySample Memory,
    HostGpuSample[] Gpus, HostNetworkSample Network, HostDiskSample Disk);

/// <param name="ProcessCpuPct">Share of the whole machine, so it compares with <paramref name="TotalPct"/>.</param>
internal sealed record HostCpuSample(double TotalPct, double[] PerCorePct, double? Load1m, double? Load5m, double? TempC,
    double ProcessCpuPct, int CoreCount);

internal sealed record HostMemorySample(long TotalBytes, long UsedBytes, long AvailableBytes, double UsedPct,
    long SwapTotalBytes, long SwapUsedBytes, long ProcessRssBytes, long ManagedHeapBytes);

internal sealed record HostGpuSample(int Index, string Name, string Vendor, double? UtilPct, long? VramUsedBytes,
    long? VramTotalBytes, double? TempC, double? PowerW);

internal sealed record HostNetworkSample(string? Adapter, long RxBytesPerSec, long TxBytesPerSec, long TotalRxBytes,
    long TotalTxBytes, double BacnetRxPerSec, double BacnetTxPerSec);

/// <summary>Capacity of the system drive, and the traffic of all physical disks.</summary>
internal sealed record HostDiskSample(string Mount, long TotalBytes, long UsedBytes, long FreeBytes, double UsedPct,
    long? ReadBytesPerSec, long? WriteBytesPerSec);

/// <summary>Up to one minute, oldest first. Kbps is kilobits per second. A series the system does not offer is empty.</summary>
/// <param name="GpuPct">The busiest GPU.</param>
internal sealed record HostTelemetryHistory(double[] CpuPct, double[] MemPct, double[] NetRxKbps, double[] NetTxKbps,
    double[] DiskReadKbps, double[] DiskWriteKbps, double[] GpuPct);

internal sealed record HostTelemetrySnapshot(HostTelemetrySample Current, HostTelemetryHistory History);

/// <summary>Reads the host once per second without child processes, and keeps one minute of history.</summary>
/// <param name="bacnet">Total BACnet packets received and sent.</param>
/// <param name="adapter">Name of the adapter in use, if known.</param>
/// <param name="root">Folder that holds proc and sys.</param>
internal sealed class HostTelemetrySampler : IDisposable
{
    public const int Capacity = 60;
    private const int Series = 7, MaxFileBytes = 64 << 10;

    internal readonly record struct CpuTimes(long Busy, long Total);
    internal sealed record MemInfo(long Total, long Available, long SwapTotal, long SwapFree);
    internal sealed record IoCounters(string? Name, long In, long Out);
    private sealed record Counters(long Time, CpuTimes[] Cpu, TimeSpan Process, IoCounters? Network, IoCounters? Disk, (long Rx, long Tx) Bacnet);

    private readonly Func<(long Rx, long Tx)> _bacnet;
    private readonly Func<string?> _adapter;
    private readonly string _root;
    private readonly TimeProvider _clock;
    private readonly PeriodicTimer _timer;
    private readonly DriveInfo _drive = new(Path.GetPathRoot(AppContext.BaseDirectory)!);
    private byte[] _scratch = new byte[4096];
    // Read clears a path that does not exist, so a missing file costs one exception and not one per second.
    private string? _stat, _load, _memory, _net, _disks, _cpuTemp;
    private Gpu[] _gpus = [];
    private bool _nvml;
    private Counters? _last;

    private readonly Lock _gate = new();
    private readonly double[,] _history = new double[Series, Capacity];
    private long _count;
    private HostTelemetrySample _current;
    private TaskCompletionSource<byte[]>? _next;

    public HostTelemetrySampler(Func<(long Rx, long Tx)> bacnet, Func<string?> adapter, string root = "/", TimeProvider? clock = null)
    {
        (_bacnet, _adapter, _root, _clock) = (bacnet, adapter, root, clock ?? TimeProvider.System);
        _timer = new(TimeSpan.FromSeconds(1), _clock);
        string At(string path) => Path.Combine(root, path);
        (_stat, _load, _memory, _net, _disks) =
            (At("proc/stat"), At("proc/loadavg"), At("proc/meminfo"), At("proc/net/dev"), At("proc/diskstats"));
        _cpuTemp = CpuThermalZone();
        // The baseline of the rates, which stay 0 until the first tick. It does not enter the history.
        _current = Sample();
    }

    /// <summary>Samples until <see cref="Dispose"/>.</summary>
    public async Task RunAsync()
    {
        FindGpus();
        try { while (await _timer.WaitForNextTickAsync()) Tick(); }
        finally { if (_nvml) Nvml.nvmlShutdown(); }
    }

    public void Dispose() => _timer.Dispose();

    public HostTelemetrySnapshot GetSnapshot()
    {
        lock (_gate)
        {
            double[] Line(int series) => [.. Enumerable.Range(0, (int)Math.Min(_count, Capacity))
                .Select(i => _history[series, (Math.Max(0, _count - Capacity) + i) % Capacity]).Where(double.IsFinite)];
            return new(_current, new(Line(0), Line(1), Line(2), Line(3), Line(4), Line(5), Line(6)));
        }
    }

    /// <summary>The next sample as one Server-Sent Event. All waiting readers share the same bytes.</summary>
    public Task<byte[]> NextEventAsync()
    {
        lock (_gate) return (_next ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    internal void Tick()
    {
        var s = Sample();
        static double Kilobits(long? bytes) => bytes is { } b ? Math.Round(b * 8 / 1000d, 1) : double.NaN;
        ReadOnlySpan<double> row = [s.Cpu.TotalPct, s.Memory.UsedPct, Kilobits(s.Network.RxBytesPerSec), Kilobits(s.Network.TxBytesPerSec),
            Kilobits(s.Disk.ReadBytesPerSec), Kilobits(s.Disk.WriteBytesPerSec), s.Gpus.Max(g => g.UtilPct) ?? double.NaN];
        TaskCompletionSource<byte[]>? waiting;
        lock (_gate)
        {
            for (int i = 0; i < Series; i++) _history[i, _count % Capacity] = row[i];
            _count++;
            _current = s;
            (waiting, _next) = (_next, null);
        }
        waiting?.SetResult([.. "event: telemetry\ndata: "u8, .. JsonSerializer.SerializeToUtf8Bytes(s, JsonSerializerOptions.Web), .. "\n\n"u8]);
    }

    private HostTelemetrySample Sample()
    {
        var now = new Counters(_clock.GetTimestamp(), ParseStat(Read(ref _stat)), Environment.CpuUsage.TotalTime,
            ReadNetwork(), ParseDiskStats(Read(ref _disks)), _bacnet());
        var before = _last ?? now;
        _last = now;
        var seconds = _clock.GetElapsedTime(before.Time, now.Time).TotalSeconds;
        // A counter restarts at zero when its adapter or disk comes back.
        double Rate(long to, long from) => seconds > 0 ? Math.Max(0, (to - from) / seconds) : 0;

        var cores = now.Cpu.Length > 1 ? now.Cpu.Length - 1 : Environment.ProcessorCount;
        var process = Percent((now.Process - before.Process).TotalSeconds, seconds * cores);
        double[] cpu = now.Cpu.Length == before.Cpu.Length
            ? [.. now.Cpu.Zip(before.Cpu, (a, b) => Percent(a.Busy - b.Busy, a.Total - b.Total))] : new double[now.Cpu.Length];
        var load = Read(ref _load);
        double? load1 = Decimal(ref load), load5 = Decimal(ref load);

        var sameAdapter = now.Network?.Name == before.Network?.Name;
        long? DiskRate(Func<IoCounters, long> of) => now.Disk is { } d ? (long)Rate(of(d), of(before.Disk ?? d)) : null;
        var (total, used, free) = DriveSpace();
        return new(_clock.GetUtcNow().UtcDateTime, Environment.TickCount64 / 1000,
            // Without /proc/stat, this process is the only processor reading there is.
            new(cpu.Length > 0 ? cpu[0] : process, cpu.Length > 1 ? cpu[1..] : [], load1, load5, Scaled(ref _cpuTemp, 1000), process, cores),
            ReadMemory(), ReadGpus(),
            new(now.Network?.Name, sameAdapter ? (long)Rate(now.Network?.In ?? 0, before.Network?.In ?? 0) : 0,
                sameAdapter ? (long)Rate(now.Network?.Out ?? 0, before.Network?.Out ?? 0) : 0, now.Network?.In ?? 0, now.Network?.Out ?? 0,
                Math.Round(Rate(now.Bacnet.Rx, before.Bacnet.Rx), 1), Math.Round(Rate(now.Bacnet.Tx, before.Bacnet.Tx), 1)),
            new(_drive.Name, total, used, free, Percent(used, used + free), DiskRate(d => d.In), DiskRate(d => d.Out)));
    }

    private HostMemorySample ReadMemory()
    {
        var memory = ParseMemInfo(Read(ref _memory));
        if (memory == null)
        {
            // Windows and macOS. The runtime refreshes the memory load only during a collection.
            GC.Collect(0);
            var gc = GC.GetGCMemoryInfo();
            memory = new(gc.TotalAvailableMemoryBytes, Math.Max(0, gc.TotalAvailableMemoryBytes - gc.MemoryLoadBytes), 0, 0);
        }
        var used = memory.Total - memory.Available;
        return new(memory.Total, used, memory.Available, Percent(used, memory.Total), memory.SwapTotal,
            memory.SwapTotal - memory.SwapFree, Environment.WorkingSet, GC.GetTotalMemory(false));
    }

    private IoCounters? ReadNetwork()
    {
        var text = Read(ref _net);
        if (_net != null) return ParseNetDev(text, _adapter());
        try
        {
            var up = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)).Select(n =>
            {
                var io = n.GetIPStatistics();
                return new IoCounters(n.Name, io.BytesReceived, io.BytesSent);
            }).ToList();
            return up.Find(n => n.Name == _adapter()) ?? up.MaxBy(n => n.In + n.Out);
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { return null; }
    }

    private (long Total, long Used, long Free) DriveSpace()
    {
        try { return (_drive.TotalSize, _drive.TotalSize - _drive.TotalFreeSpace, _drive.AvailableFreeSpace); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
    }

    /// <summary>The whole file in the shared buffer, valid until the next call. Empty when it cannot be read.</summary>
    private ReadOnlySpan<byte> Read(ref string? path)
    {
        if (path == null) return default;
        try
        {
            using var file = File.OpenHandle(path, share: FileShare.ReadWrite);
            int count = 0, read;
            while ((read = RandomAccess.Read(file, _scratch.AsSpan(count), count)) > 0)
            {
                count += read;
                if (count < _scratch.Length) continue;
                // Hosts with many processors or disks need more than the first 4 KiB. The size stays capped.
                if (count == MaxFileBytes) return _scratch.AsSpan(0, _scratch.AsSpan().LastIndexOf((byte)'\n') + 1);
                Array.Resize(ref _scratch, count * 2);
            }
            return _scratch.AsSpan(0, count);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { path = null; }
        catch (IOException) { } // a sensor that is busy or asleep
        return default;
    }

    private string Text(string path)
    {
        string? file = path;
        return Encoding.UTF8.GetString(Read(ref file)).Trim('\0', '\n', ' ');
    }

    private long? Whole(ref string? path) =>
        long.TryParse(Read(ref path).TrimEnd((byte)'\n'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;

    private double? Scaled(ref string? path, double divisor) => Whole(ref path) is { } n ? Math.Round(n / divisor, 1) : null;

    private string[] Folders(string path, string pattern)
    {
        try
        {
            var folders = Directory.GetDirectories(Path.Combine(_root, path), pattern);
            Array.Sort(folders, StringComparer.Ordinal);
            return folders;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    // A PC also lists the mainboard and the wireless card as zones.
    private string? CpuThermalZone()
    {
        var zones = Folders("sys/class/thermal", "thermal_zone*");
        var zone = Array.Find(zones, z => Text(Path.Combine(z, "type")) is var type &&
            (type == "x86_pkg_temp" || type.Contains("cpu", StringComparison.OrdinalIgnoreCase))) ?? zones.FirstOrDefault();
        return zone == null ? null : Path.Combine(zone, "temp");
    }

    // ---- GPUs ----

    private sealed class Gpu(string name, string vendor)
    {
        public readonly string Name = name, Vendor = vendor;
        public string? Busy, VramUsed, VramTotal, Temp, Power, Sleep;
        public nint? Nvml;
    }

    internal void FindGpus()
    {
        var found = new List<Gpu>();
        var nvidia = Folders("proc/driver/nvidia/gpus", "*");
        if (_root == "/" && (nvidia.Length > 0 || OperatingSystem.IsWindows())) found.AddRange(Nvml.Open(out _nvml));
        if (!_nvml)
            found.AddRange(nvidia.Select(card => new Gpu(ParseNvidiaModel(Text(Path.Combine(card, "information"))) ?? "NVIDIA GPU", "NVIDIA")));
        foreach (var card in Folders("sys/class/drm", "card*"))
        {
            if (Path.GetFileName(card).Contains('-')) continue; // a connector such as card0-HDMI-A-1
            string At(string file) => Path.Combine(card, "device", file);
            var vendor = Text(At("vendor")) switch { "0x1002" => "AMD", "0x8086" => "Intel", "0x10de" => "NVIDIA", _ => null };
            // The virtual display of a cloud server is no GPU. The NVIDIA driver was asked above.
            if (vendor == null || vendor == "NVIDIA" && nvidia.Length > 0) continue;
            var product = Text(At("product_name"));
            var sensors = Folders(At("hwmon"), "hwmon*").FirstOrDefault();
            found.Add(new(product != "" ? product : $"{vendor} GPU {Text(At("device"))}", vendor)
            {
                Busy = At("gpu_busy_percent"), VramUsed = At("mem_info_vram_used"), VramTotal = At("mem_info_vram_total"),
                Sleep = At("power/runtime_status"), Temp = sensors == null ? null : Path.Combine(sensors, "temp1_input"),
                // The name differs between AMD generations.
                Power = sensors == null ? null : new[] { "power1_average", "power1_input" }
                    .Select(f => Path.Combine(sensors, f)).FirstOrDefault(File.Exists)
            });
        }
        // The VideoCore shares the chip and its one sensor with the processor. Its driver reports no load.
        if (Text(Path.Combine(_root, "proc/device-tree/model")).StartsWith("Raspberry Pi", StringComparison.Ordinal))
            found.Add(new("VideoCore", "Broadcom") { Temp = _cpuTemp });
        _gpus = [.. found];
    }

    private HostGpuSample[] ReadGpus() => [.. _gpus.Select((g, i) =>
    {
        if (g.Nvml is { } device) return Nvml.Read(device, i, g.Name);
        // A sensor read would wake a sleeping laptop GPU every second.
        if (Read(ref g.Sleep).StartsWith("suspended"u8)) return new(i, g.Name, g.Vendor, 0, null, null, null, null);
        return new HostGpuSample(i, g.Name, g.Vendor, Whole(ref g.Busy), Whole(ref g.VramUsed), Whole(ref g.VramTotal),
            Scaled(ref g.Temp, 1000), Scaled(ref g.Power, 1_000_000));
    })];

    /// <summary>The NVIDIA driver library. It answers in this process, unlike nvidia-smi.</summary>
    private static class Nvml
    {
        private const string Library = "nvml";
        [StructLayout(LayoutKind.Sequential)] private struct Load { public uint Gpu, Memory; }
        [StructLayout(LayoutKind.Sequential)] private struct Vram { public ulong Total, Free, Used; }

        [DllImport(Library)] private static extern int nvmlInit_v2();
        [DllImport(Library)] internal static extern int nvmlShutdown();
        [DllImport(Library)] private static extern int nvmlDeviceGetCount_v2(out uint count);
        [DllImport(Library)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
        [DllImport(Library)] private static extern int nvmlDeviceGetName(nint device, [Out] byte[] name, uint length);
        [DllImport(Library)] private static extern int nvmlDeviceGetUtilizationRates(nint device, out Load load);
        [DllImport(Library)] private static extern int nvmlDeviceGetMemoryInfo(nint device, out Vram vram);
        [DllImport(Library)] private static extern int nvmlDeviceGetTemperature(nint device, int sensor, out uint celsius);
        [DllImport(Library)] private static extern int nvmlDeviceGetPowerUsage(nint device, out uint milliwatts);

        static Nvml() => NativeLibrary.SetDllImportResolver(typeof(Nvml).Assembly, (name, _, _) => name == Library &&
            NativeLibrary.TryLoad(OperatingSystem.IsWindows() ? "nvml.dll" : "libnvidia-ml.so.1", out var library) ? library : 0);

        public static List<Gpu> Open(out bool open)
        {
            open = false;
            var found = new List<Gpu>();
            try
            {
                if (nvmlInit_v2() != 0) return found;
                open = true;
                if (nvmlDeviceGetCount_v2(out var count) != 0) return found;
                for (uint i = 0; i < count; i++)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(i, out var device) != 0) continue;
                    var name = new byte[96];
                    found.Add(new(nvmlDeviceGetName(device, name, 96) == 0 ? Encoding.UTF8.GetString(name).TrimEnd('\0') : "NVIDIA GPU",
                        "NVIDIA") { Nvml = device });
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
            return found;
        }

        public static HostGpuSample Read(nint device, int index, string name)
        {
            var memory = nvmlDeviceGetMemoryInfo(device, out var vram) == 0;
            return new(index, name, "NVIDIA", nvmlDeviceGetUtilizationRates(device, out var load) == 0 ? load.Gpu : null,
                memory ? (long)vram.Used : null, memory ? (long)vram.Total : null,
                nvmlDeviceGetTemperature(device, 0, out var celsius) == 0 ? celsius : null,
                nvmlDeviceGetPowerUsage(device, out var milliwatts) == 0 ? Math.Round(milliwatts / 1000d, 1) : null);
        }
    }

    // ---- Parsers. Bad text gives zero or null and never an exception. ----

    /// <summary>All processors together first, then each one. Empty without processor lines.</summary>
    internal static CpuTimes[] ParseStat(ReadOnlySpan<byte> text)
    {
        var cpus = new List<CpuTimes>();
        while (text.StartsWith("cpu"u8))
        {
            var line = Cut(ref text, '\n');
            Cut(ref line, ' ');
            long total = 0, idle = 0;
            // user nice system idle iowait irq softirq steal. The guest times after them are already in user and nice.
            for (int i = 0; i < 8; i++)
            {
                var ticks = Number(ref line);
                total += ticks;
                if (i is 3 or 4) idle += ticks;
            }
            cpus.Add(new(total - idle, total));
        }
        return [.. cpus];
    }

    internal static MemInfo? ParseMemInfo(ReadOnlySpan<byte> text)
    {
        long total = 0, free = 0, swapTotal = 0, swapFree = 0;
        long? available = null;
        while (!text.IsEmpty)
        {
            var line = Cut(ref text, '\n');
            var key = Cut(ref line, ':');
            var bytes = Number(ref line) * 1024;
            if (key.SequenceEqual("MemTotal"u8)) total = bytes;
            else if (key.SequenceEqual("MemFree"u8)) free = bytes;
            else if (key.SequenceEqual("MemAvailable"u8)) available = bytes;
            else if (key.SequenceEqual("SwapTotal"u8)) swapTotal = bytes;
            else if (key.SequenceEqual("SwapFree"u8)) swapFree = bytes;
        }
        return total <= 0 ? null : new(total, Math.Min(available ?? free, total), swapTotal, Math.Min(swapFree, swapTotal));
    }

    /// <summary>The preferred adapter, or else the busiest one that is not internal to this computer.</summary>
    internal static IoCounters? ParseNetDev(ReadOnlySpan<byte> text, string? preferred)
    {
        IoCounters? best = null;
        while (!text.IsEmpty)
        {
            var line = Cut(ref text, '\n');
            if (!line.Contains((byte)':')) continue; // the two title lines
            var name = Encoding.UTF8.GetString(Cut(ref line, ':')).Trim();
            if (name == "lo") continue;
            var rx = Number(ref line);
            for (int i = 0; i < 7; i++) Number(ref line);
            var adapter = new IoCounters(name, rx, Number(ref line));
            if (name == preferred) return adapter;
            if (name.StartsWith("veth", StringComparison.Ordinal) || name.StartsWith("docker", StringComparison.Ordinal) ||
                name.StartsWith("br-", StringComparison.Ordinal) || name.StartsWith("virbr", StringComparison.Ordinal)) continue;
            if (best == null || adapter.In + adapter.Out > best.In + best.Out) best = adapter;
        }
        return best;
    }

    /// <summary>Bytes read and written by all physical disks. Null when there is none.</summary>
    internal static IoCounters? ParseDiskStats(ReadOnlySpan<byte> text)
    {
        long read = 0, written = 0;
        bool any = false;
        while (!text.IsEmpty)
        {
            var line = Cut(ref text, '\n');
            Number(ref line);
            Number(ref line);
            var name = Word(ref line);
            // Partitions, RAID and encrypted volumes would count the same bytes twice.
            bool disk = name.StartsWith("nvme"u8) || name.StartsWith("mmcblk"u8) ? !name.Contains((byte)'p')
                : (name.StartsWith("sd"u8) || name.StartsWith("vd"u8) || name.StartsWith("xvd"u8) || name.StartsWith("hd"u8)) &&
                  !char.IsAsciiDigit((char)name[^1]);
            if (!disk) continue;
            any = true;
            Number(ref line);
            Number(ref line);
            read += Number(ref line);
            for (int i = 0; i < 3; i++) Number(ref line);
            written += Number(ref line);
        }
        return any ? new(null, read * 512, written * 512) : null; // always 512, whatever the sector size of the disk
    }

    internal static string? ParseNvidiaModel(string information) => information.Split('\n')
        .FirstOrDefault(l => l.StartsWith("Model:", StringComparison.Ordinal))?["Model:".Length..].Trim();

    private static ReadOnlySpan<byte> Cut(ref ReadOnlySpan<byte> rest, char end)
    {
        int at = rest.IndexOf((byte)end);
        var part = at < 0 ? rest : rest[..at];
        rest = at < 0 ? default : rest[(at + 1)..];
        return part;
    }

    private static ReadOnlySpan<byte> Word(ref ReadOnlySpan<byte> line)
    {
        line = line.TrimStart((byte)' ');
        return Cut(ref line, ' ');
    }

    private static long Number(ref ReadOnlySpan<byte> line) =>
        long.TryParse(Word(ref line), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static double? Decimal(ref ReadOnlySpan<byte> line) =>
        double.TryParse(Word(ref line), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static double Percent(double part, double whole) => whole > 0 ? Math.Clamp(Math.Round(100 * part / whole, 1), 0, 100) : 0;
}
