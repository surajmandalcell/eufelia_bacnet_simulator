using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Eufelia.Core.Transport;

namespace Eufelia.FieldNode.Runtime;

internal sealed record LanAddress(string Name, IPAddress Address, int Prefix, string Mac)
{
    public IPAddress Subnet => NetworkAddress(Address, Prefix);
    public IPAddress Broadcast => NetworkCards.BroadcastOf(Address, Mask(Prefix));

    private static IPAddress Mask(int prefix)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(prefix);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefix, 32);
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, prefix == 0 ? 0 : uint.MaxValue << (32 - prefix));
        return new IPAddress(bytes);
    }

    private static IPAddress NetworkAddress(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        var mask = Mask(prefix).GetAddressBytes();
        for (int i = 0; i < 4; i++) bytes[i] &= mask[i];
        return new IPAddress(bytes);
    }
}

// Polling also covers DHCP renewals that do not change the carrier state.
internal sealed class NetworkMonitor(IPAddress bind)
{
    private volatile LanAddress? _current;
    private bool _started;
    public LanAddress? Current => _current;

    public void Refresh()
    {
        try
        {
            var cards = NetworkCards.List();
            var card = bind.Equals(IPAddress.Any)
                ? cards.Where(c => !c.IsVirtual && IsLan(c.Address))
                    .OrderByDescending(c => c.HasGateway)
                    .ThenBy(c => c.Name switch { "wlan0" => 0, "eth0" => 1, _ => 2 })
                    .FirstOrDefault()
                : cards.FirstOrDefault(c => c.Address.Equals(bind));
            var nic = card == null ? null : NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == card.Id);
            Update(card == null || nic == null ? null : new(card.Name, card.Address, card.PrefixLength,
                string.Join(':', nic.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")))));
        }
        catch (Exception ex) when (ex is NetworkInformationException or SocketException or IOException)
        {
            Update(null);
        }
    }

    private static bool IsLan(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return !IPAddress.IsLoopback(ip) && bytes[0] is > 0 and < 224 && !(bytes[0] == 169 && bytes[1] == 254);
    }

    internal void Update(LanAddress? next)
    {
        if (_started && next == Current) return;
        _started = true;
        _current = next;
        Console.WriteLine(next == null
            ? $"Waiting for an active IPv4 address ({bind})"
            : $"{next.Name} IPv4 {next.Address} subnet {next.Subnet}/{next.Prefix} broadcast {next.Broadcast} MAC {next.Mac}");
    }

    public async Task WaitAsync(CancellationToken cancellation)
    {
        while (true)
        {
            Refresh();
            if (Current != null) return;
            await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
        }
    }

    // One wildcard socket receives both limited and subnet broadcasts. The kernel
    // chooses the current source IP for unicast I-Am replies, even after a new lease.
    public BacnetUdpTransport Open(int port) => new(new()
    {
        Bind = bind, Port = port, Shared = OperatingSystem.IsLinux() && bind.Equals(IPAddress.Any),
        BroadcastTargets = !bind.Equals(IPAddress.Any) && Current is { } card
            ? [new(card.Broadcast, port)] : []
    });
}
