using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode.Protocol;
using Eufelia.FieldNode.Runtime;

namespace Eufelia.FieldNode;

/// <summary>Validates network, site, clock and fault settings before opening sockets.</summary>
internal sealed record Options
{
    /// <summary>Lists flags, defaults, supported profiles and examples for --help.</summary>
    public static string Usage => $"""
        Eufelia BACnet Simulator
        Simulated BACnet/IP controllers on a real UDP port

        Usage: eufelia-fieldnode [options]
               eufelia-fieldnode offline --help

        Site
          --template NAME|FILE     {string.Join(", ", Templates.Presets.Ids)},
                                   scale:50 to scale:4096, or a JSON file (default {Templates.Presets.Lab})
          --profile KEY            Run one lab controller instead of all ten:
                                   {Lines(Profiles.Catalog.Select(p => p.Key))}
          --device-id BASE         Number the lab controllers from BASE
          --name NAME              Name of the controller, or the start of each name

        Network
          --bind IPv4              Address to listen on (default 0.0.0.0)
          --port PORT              BACnet/IP UDP port (default {TransportOptions.BacnetPort})
          --status-http PORT       Web console and API (default 8425, 0 turns both off)
          --bbmd                   Accept foreign devices and forward their broadcasts
          --allowed-host NAME      Also accept writes sent to this host name or IP address.
                                   Repeat it, or list names in {HostsVariable}

        Clock
          --start ISO-8601         Simulated time at the start, such as 2026-07-15T14:00
                                   (default: the time of this computer)
          --speed N                0 (paused), 1, 10, 60 or 300 times real time (default 1)

        Protocol
          --small-apdu BYTES       Largest APDU, 50 to {Apdu.MaxLength}. Small values force segmentation
          --max-master N           Highest MS/TP address polled, 1 to 127 (default 64)

        Faults
          --fault KEY              Start with a fault (default none):
                                   {Lines(FaultScenarios.All.Select(s => s.Key))}
          --fault ID:KEY           Break only the controller with this device ID. Repeat it for more
          --storm                 Send one burst of 24 Who-Is frames to loopback
          --storm-target IPv4      Send that burst to one host on the local subnet.
                                   Add :PORT for a port other than {TransportOptions.BacnetPort}

          -h, --help               Show this help

        Examples
          eufelia-fieldnode --bind 127.0.0.1
          eufelia-fieldnode --template office-3floor-50
          eufelia-fieldnode --fault 5101:stuck-damper --fault 4231:low-delta-t
          eufelia-fieldnode --bind 127.0.0.1 --start 2026-07-15T14:00 --speed 0

        There is no password. Run it only on an isolated training network.
        """;

    public const string HostsVariable = "FIELDNODE_ALLOWED_HOSTS";

    private static string Lines(IEnumerable<string> keys) =>
        string.Join(",\n" + new string(' ', 27), keys.Chunk(3).Select(row => string.Join(", ", row)));

    public string Profile { get; private set; } = "all";
    public string Template { get; private set; } = Templates.Presets.Lab;
    public string Fault { get; private set; } = "none";
    /// <summary>Faults of single controllers, by device ID.</summary>
    public Dictionary<uint, string> DeviceFaults { get; } = [];
    public HashSet<string> AllowedHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime? Start { get; internal set; }
    public int Speed { get; private set; } = 1;
    public int Port { get; private set; } = TransportOptions.BacnetPort;
    public int Http { get; private set; } = 8425;
    public bool Bbmd { get; private set; }
    public IPAddress Bind { get; private set; } = IPAddress.Any;
    public int MaxApdu { get; private set; } = Apdu.MaxLength;
    public uint MaxMaster { get; private set; } = 64;
    public uint? DeviceId { get; private set; }
    public string? Name { get; private set; }
    public IPAddress? StormTarget { get; private set; }
    public int StormPort { get; private set; } = TransportOptions.BacnetPort;

    public static bool ValidFault(string fault) => FaultScenarios.ValidFault(fault);

    public static Options Parse(string[] args)
    {
        Options o = new() { Bbmd = LabBbmdNode.ExtractOption(ref args) };
        bool storm = false;
        HashSet<string> seen = [];
        foreach (var name in (Environment.GetEnvironmentVariable(HostsVariable) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) AllowHost(HostsVariable, name);
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!seen.Add(key) && key is not ("--fault" or "--allowed-host")) throw new ArgumentException($"Duplicate option {key}.");
            if (key == "--storm") { storm = true; continue; }
            if (++i >= args.Length || args[i].StartsWith("--")) throw new ArgumentException($"Missing value for {key}.");
            var value = args[i];
            int Number(int min, int max) => int.TryParse(value, out var n) && n >= min && n <= max
                ? n : throw new ArgumentException($"{key} requires {min} through {max}.");
            IPAddress Address() => IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
                ? ip : throw new ArgumentException($"{key} requires IPv4.");
            switch (key)
            {
                case "--template": o.Template = value; break;
                case "--profile" when value == "all" || Profiles.Catalog.Any(p => p.Key == value): o.Profile = value; break;
                case "--fault" when ValidFault(value):
                    if (o.Fault != "none") throw new ArgumentException("Give --fault only once without a device ID.");
                    o.Fault = value; break;
                case "--fault" when value.Split(':') is [var target, var fault] && uint.TryParse(target, out var id) && ValidFault(fault):
                    if (!o.DeviceFaults.TryAdd(id, fault)) throw new ArgumentException($"Give --fault only once for {id}.");
                    break;
                case "--allowed-host": AllowHost(key, value); break;
                case "--start":
                    o.Start = DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd", "yyyy-MM-ddTHH:mmK", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"],
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start) && start.Year is >= 1900 and <= 2154
                        // The simulated clock has no time zone. It shows the time as it is written.
                        ? start.DateTime : throw new ArgumentException("--start requires ISO 8601 from 1900 through 2154, such as 2026-07-15T14:00.");
                    break;
                case "--speed" when value is "0" or "1" or "10" or "60" or "300": o.Speed = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--speed": throw new ArgumentException("--speed requires 0, 1, 10, 60 or 300.");
                case "--port": o.Port = Number(0, 65535); break;
                case "--bind": o.Bind = Address(); break;
                case "--device-id": o.DeviceId = (uint)Number(0, 4194302); break;
                case "--name" when value.Length <= 64 && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl):
                    o.Name = value; break;
                case "--max-master": o.MaxMaster = (uint)Number(1, 127); break;
                case "--small-apdu": o.MaxApdu = Number(50, Apdu.MaxLength); break;
                case "--status-http": o.Http = Number(0, 65535); break;
                case "--storm-target":
                    if (!IPEndPoint.TryParse(value, out var endpoint) || endpoint.AddressFamily != AddressFamily.InterNetwork)
                        throw new ArgumentException("--storm-target requires IPv4 or IPv4:port.");
                    o.StormTarget = endpoint.Address;
                    if (endpoint.Port > 0) o.StormPort = endpoint.Port;
                    break;
                default: throw new ArgumentException($"Invalid option or value for {key}.");
            }
        }
        if (!storm && o.StormTarget != null) throw new ArgumentException("--storm-target requires --storm.");
        if (storm) o.StormTarget ??= IPAddress.Loopback;
        return o;

        void AllowHost(string source, string name)
        {
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown)
                throw new ArgumentException($"{source} requires a host name or IP address without http:// and port, not '{name}'.");
            o.AllowedHosts.Add(name);
        }
    }

    public IPEndPoint? StormDestination(LanAddress card)
    {
        if (StormTarget == null) return null;
        if (!StormTarget.Equals(IPAddress.Loopback) &&
            (StormTarget.GetAddressBytes()[0] is 0 or 127 or >= 224 || card.Prefix is 0 or >= 31 ||
             !(card with { Address = StormTarget }).Subnet.Equals(card.Subnet) ||
             StormTarget.Equals(card.Subnet) || StormTarget.Equals(card.Broadcast)))
            throw new ArgumentException("Use a single --storm-target host on the selected subnet.");
        return new(StormTarget, StormPort);
    }
}
