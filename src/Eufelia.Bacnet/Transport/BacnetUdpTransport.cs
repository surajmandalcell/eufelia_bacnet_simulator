using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Eufelia.Core.Protocol;

namespace Eufelia.Core.Transport;

/// <summary>Selects the IPv4 interface and UDP port.</summary>
public sealed record TransportOptions
{
    public const int BacnetPort = 47808;

    public IPAddress Bind { get; init; } = IPAddress.Loopback;
    /// <summary>Local UDP port. 0 picks a free port.</summary>
    public int Port { get; init; } = BacnetPort;
    /// <summary>Where broadcasts go. On loopback this is the list of local BACnet ports.</summary>
    public IReadOnlyList<IPEndPoint> BroadcastTargets { get; init; } = [];
    public bool EnableBbmd { get; init; }
    public IReadOnlyList<IPEndPoint> BbmdPeers { get; init; } = [];
    /// <summary>Lets several programs listen on the same port, so that all of them hear broadcasts.</summary>
    public bool Shared { get; init; }
}

/// <summary>A raw UDP payload seen by a transport, used by the live packet analyzer.</summary>
public sealed record FrameEvent(DateTime Utc, IPEndPoint Source, IPEndPoint Destination, byte[] Data);

/// <summary>Answer of a BBMD to a foreign device registration.</summary>
public enum Registration { None, Accepted, Refused, NoAnswer }

/// <summary>A decoded network packet with its source and broadcast flag.</summary>
public sealed record NpduEvent(Npdu Npdu, IPEndPoint Source, bool Broadcast);

/// <summary>BACnet/IP over UDP: BVLC framing, optional BBMD role, optional foreign device registration.</summary>
public sealed class BacnetUdpTransport : IDisposable
{
    private const int SioUdpConnReset = -1744830452;

    private readonly Socket _socket;
    private readonly Socket? _broadcastSocket;
    private readonly IPAddress? _broadcastAddress;
    private readonly TransportOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private Task? _renewal;
    private IPEndPoint? _foreignBbmd;
    private TaskCompletionSource<ushort>? _pendingResult;

    public IPEndPoint LocalEndPoint { get; }
    public Bbmd? Bbmd { get; }
    public long MalformedFrames;

    public event Action<NpduEvent>? NpduReceived;
    public event Action<FrameEvent>? Frame;

    /// <summary>Optional BVLC handler. Return true to consume the datagram before normal processing.</summary>
    public Func<byte[], IPEndPoint, bool>? DatagramHandler { get; set; }

    public BacnetUdpTransport(TransportOptions options)
    {
        _options = options;
        _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.EnableBroadcast = true;
            _socket.ReceiveBufferSize = 1 << 20;
            if (options.Shared) _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            else if (OperatingSystem.IsWindows()) _socket.ExclusiveAddressUse = true;
            // Without this, one ICMP "port unreachable" answer makes the next receive fail on Windows.
            if (OperatingSystem.IsWindows()) _socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            _socket.Bind(new IPEndPoint(options.Bind, options.Port));
            LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;

            // Keep unicast and replies on the chosen address. A wildcard bind on the main
            // socket would also conflict with the private campus on the same loopback port.
            if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                && !options.Bind.Equals(IPAddress.Any)
                && options.BroadcastTargets.Any(t => !t.Address.Equals(options.Bind))
                && NetworkCards.DirectedBroadcast(options.Bind) is { } broadcast
                && options.BroadcastTargets.Any(t => t.Address.Equals(broadcast)))
            {
                _broadcastAddress = broadcast;
                _broadcastSocket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                // Linux can bind the subnet broadcast directly. On macOS use a wildcard
                // receiver and check the datagram's destination before processing it.
                if (options.Shared || OperatingSystem.IsMacOS())
                    _broadcastSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                if (OperatingSystem.IsMacOS())
                    _broadcastSocket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                _broadcastSocket.Bind(new IPEndPoint(OperatingSystem.IsMacOS() ? IPAddress.Any : broadcast, LocalEndPoint.Port));
            }
        }
        catch
        {
            _broadcastSocket?.Dispose();
            _socket.Dispose();
            throw;
        }
        if (options.EnableBbmd) Bbmd = new() { Peers = options.BbmdPeers };
    }

    public void Start() => _loop ??= Task.Run(() => _broadcastSocket is null
        ? ReceiveLoop(_socket)
        : Task.WhenAll(ReceiveLoop(_socket), ReceiveLoop(_broadcastSocket)));

    private async Task ReceiveLoop(Socket socket)
    {
        var buffer = new byte[65536];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            IPEndPoint remote;
            int length;
            try
            {
                if (socket == _broadcastSocket && OperatingSystem.IsMacOS())
                {
                    var result = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, any, _stop.Token);
                    if (!result.PacketInformation.Address.Equals(_broadcastAddress)) continue;
                    remote = (IPEndPoint)result.RemoteEndPoint;
                    length = result.ReceivedBytes;
                }
                else
                {
                    var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token);
                    remote = (IPEndPoint)result.RemoteEndPoint;
                    length = result.ReceivedBytes;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }

            if (IsSelf(remote)) continue; // our own broadcast, looped back by the network stack
            var data = buffer.AsSpan(0, length).ToArray();
            Frame?.Invoke(new(DateTime.UtcNow, remote, LocalEndPoint, data));
            try { HandleFrame(data, remote); }
            catch (BacnetDecodeException) { Interlocked.Increment(ref MalformedFrames); }
            catch (SocketException) { /* the peer went away while we answered */ }
        }
    }

    private bool IsSelf(IPEndPoint remote) => remote.Port == LocalEndPoint.Port
        && (remote.Address.Equals(LocalEndPoint.Address) || (LocalEndPoint.Address.Equals(IPAddress.Any) && NetworkCards.IsLocal(remote.Address)));

    private void HandleFrame(byte[] data, IPEndPoint remote)
    {
        if (DatagramHandler?.Invoke(data, remote) == true) return;
        var frame = Bvlc.Decode(data);
        switch (frame.Function)
        {
            case BvlcFunction.OriginalUnicastNpdu: Deliver(frame.Body, remote, false); break;
            case BvlcFunction.OriginalBroadcastNpdu:
                Repeat(frame.Body, remote, toLocalSubnet: false, except: null);
                Deliver(frame.Body, remote, true);
                break;
            case BvlcFunction.ForwardedNpdu:
            {
                var r = new BacnetReader(frame.Body);
                var origin = Bvlc.ReadEndPoint(r);
                var npdu = r.Rest();
                if (Bbmd is not null && Bbmd.Peers.Contains(remote))
                {
                    // A peer BBMD sent this: pass it to our subnet and foreign devices, never back to peers.
                    var forwarded = Bvlc.Forwarded(origin, npdu);
                    foreach (var target in _options.BroadcastTargets) SendRaw(forwarded, target);
                    foreach (var f in Bbmd.ForeignDevices) SendRaw(forwarded, f.EndPoint);
                }
                if (!IsSelf(origin)) Deliver(npdu, origin, true);
                break;
            }
            case BvlcFunction.DistributeBroadcastToNetwork:
                if (Bbmd is null || !Bbmd.IsRegistered(remote)) { SendRaw(Bvlc.ResultFrame(0x0060), remote); break; }
                Repeat(frame.Body, remote, toLocalSubnet: true, except: remote);
                Deliver(frame.Body, remote, true);
                break;
            case BvlcFunction.RegisterForeignDevice:
            {
                var ttl = new BacnetReader(frame.Body).U16();
                SendRaw(Bvlc.ResultFrame(Bbmd is not null && Bbmd.Register(remote, ttl) ? (ushort)0 : (ushort)0x0030), remote);
                break;
            }
            case BvlcFunction.ReadBroadcastDistributionTable: SendRaw(Bbmd?.EncodeBroadcastTable(LocalEndPoint) ?? Bvlc.ResultFrame(0x0020), remote); break;
            case BvlcFunction.ReadForeignDeviceTable: SendRaw(Bbmd?.EncodeForeignTable() ?? Bvlc.ResultFrame(0x0040), remote); break;
            case BvlcFunction.DeleteForeignDeviceTableEntry:
            {
                var target = Bvlc.ReadEndPoint(new(frame.Body));
                SendRaw(Bvlc.ResultFrame(Bbmd is not null && Bbmd.Remove(target) ? (ushort)0 : (ushort)0x0050), remote);
                break;
            }
            case BvlcFunction.WriteBroadcastDistributionTable: SendRaw(Bvlc.ResultFrame(0x0010), remote); break;
            case BvlcFunction.Result: _pendingResult?.TrySetResult(new BacnetReader(frame.Body).U16()); break;
        }
    }

    private void Deliver(byte[] body, IPEndPoint source, bool broadcast) => NpduReceived?.Invoke(new(Npdu.Decode(body), source, broadcast));

    /// <summary>BBMD repeat of a broadcast to peers and foreign devices, and to the local subnet when needed.</summary>
    private void Repeat(byte[] npdu, IPEndPoint origin, bool toLocalSubnet, IPEndPoint? except)
    {
        if (Bbmd is null) return;
        var forwarded = Bvlc.Forwarded(origin, npdu);
        foreach (var peer in Bbmd.Peers) if (!peer.Equals(LocalEndPoint)) SendRaw(forwarded, peer);
        foreach (var f in Bbmd.ForeignDevices) if (!f.EndPoint.Equals(except)) SendRaw(forwarded, f.EndPoint);
        if (toLocalSubnet) foreach (var target in _options.BroadcastTargets) if (!IsSelf(target)) SendRaw(forwarded, target);
    }

    public void Send(Npdu npdu, IPEndPoint destination) => SendRaw(new Bvlc(BvlcFunction.OriginalUnicastNpdu, npdu.Encode()).Encode(), destination);

    public void Broadcast(Npdu npdu)
    {
        var body = npdu.Encode();
        if (_foreignBbmd is { } bbmd)
        {
            SendRaw(new Bvlc(BvlcFunction.DistributeBroadcastToNetwork, body).Encode(), bbmd);
            return;
        }
        var frame = new Bvlc(BvlcFunction.OriginalBroadcastNpdu, body).Encode();
        foreach (var target in _options.BroadcastTargets) SendRaw(frame, target);
        Repeat(body, LocalEndPoint, toLocalSubnet: false, except: null);
    }

    public void SendRaw(byte[] frame, IPEndPoint destination)
    {
        try { _socket.SendTo(frame, destination); }
        catch (ObjectDisposedException) { return; }
        Frame?.Invoke(new(DateTime.UtcNow, LocalEndPoint, destination, frame));
    }

    /// <summary>Registers with a remote BBMD and renews at half the lifetime. The state stays readable in <see cref="Registration"/>.</summary>
    public async Task<Registration> RegisterForeignDeviceAsync(IPEndPoint bbmd, ushort ttlSeconds, CancellationToken ct = default)
    {
        if (await RegisterOnce(bbmd, ttlSeconds, ct) != Registration.Accepted) return Registration;
        _foreignBbmd = bbmd;
        _renewal ??= Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, ttlSeconds / 2)));
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token))
                {
                    try { await RegisterOnce(bbmd, ttlSeconds, _stop.Token); }
                    catch (SocketException) { /* network down: try again on the next tick */ }
                }
            }
            catch (OperationCanceledException) { }
        });
        return Registration;
    }

    public Registration Registration { get; private set; }

    private async Task<Registration> RegisterOnce(IPEndPoint bbmd, ushort ttl, CancellationToken ct)
    {
        var pending = _pendingResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SendRaw(new Bvlc(BvlcFunction.RegisterForeignDevice, [(byte)(ttl >> 8), (byte)ttl]).Encode(), bbmd);
        try { Registration = await pending.Task.WaitAsync(TimeSpan.FromSeconds(3), ct) == 0 ? Registration.Accepted : Registration.Refused; }
        catch (TimeoutException) { Registration = Registration.NoAnswer; }
        return Registration;
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _broadcastSocket?.Dispose();
        _socket.Dispose();
        try { Task.WaitAll([_loop ?? Task.CompletedTask, _renewal ?? Task.CompletedTask], TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
        _stop.Dispose();
    }
}

/// <param name="HasGateway">True when this card leads to other networks, which is usual for the main card.</param>
/// <param name="IsVirtual">True for VPN, virtual machine and loopback cards.</param>
public sealed record NetworkCard(string Id, string Name, IPAddress Address, IPAddress Broadcast, int PrefixLength, bool HasGateway, bool IsVirtual);

/// <summary>Enumerates IPv4 adapters and computes broadcast addresses.</summary>
public static class NetworkCards
{
    private static readonly string[] VirtualNames = ["virtual", "hyper-v", "vpn", "tap-", "tunnel", "wireguard", "tailscale", "docker", "vmware"];

    public static IReadOnlyList<NetworkCard> List()
    {
        var cards = new List<NetworkCard>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            var properties = nic.GetIPProperties();
            var gateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            var isVirtual = nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp || nic.NetworkInterfaceType == (NetworkInterfaceType)53
                || VirtualNames.Any(v => nic.Description.Contains(v, StringComparison.OrdinalIgnoreCase));
            foreach (var ip in properties.UnicastAddresses)
            {
                if (ip.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                cards.Add(new(nic.Id, nic.Name, ip.Address, BroadcastOf(ip.Address, ip.IPv4Mask), ip.PrefixLength, gateway, isVirtual));
            }
        }
        return [.. cards.OrderBy(c => !IPAddress.IsLoopback(c.Address))];
    }

    public static IPAddress BroadcastOf(IPAddress address, IPAddress mask)
    {
        if (IPAddress.IsLoopback(address)) return IPAddress.Loopback;
        return SubnetBroadcast(address, mask);
    }

    internal static IPAddress? DirectedBroadcast(IPAddress address)
    {
        var local = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .FirstOrDefault(ip => ip.Address.Equals(address));
        return local is { PrefixLength: < 31 } ? SubnetBroadcast(address, local.IPv4Mask) : null;
    }

    private static IPAddress SubnetBroadcast(IPAddress address, IPAddress mask)
    {
        var a = address.GetAddressBytes();
        var m = mask.GetAddressBytes();
        return new IPAddress(a.Select((b, i) => (byte)(b | ~m[i])).ToArray());
    }

    private static IPAddress[] _local = [];
    private static long _localReadAt = Environment.TickCount64 - 30_001;

    internal static bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (Environment.TickCount64 - Interlocked.Read(ref _localReadAt) > 30_000)
        {
            _local = [.. List().Select(c => c.Address)];
            Interlocked.Exchange(ref _localReadAt, Environment.TickCount64);
        }
        return _local.Contains(address);
    }
}
