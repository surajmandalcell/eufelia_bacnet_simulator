using System.Collections.Concurrent;
using System.Net;
using Eufelia.Core.Protocol;

namespace Eufelia.Core.Transport;

/// <summary>A BBMD registration with its lifetime in seconds and UTC expiry.</summary>
public sealed record ForeignDevice(IPEndPoint EndPoint, ushort TimeToLive, DateTime ExpiresUtc);

/// <summary>
/// BACnet/IP Broadcast Management Device (Annex J.4 and J.5). It repeats broadcasts between IP subnets and to
/// registered foreign devices. Writing the distribution table over the network is refused on purpose.
/// </summary>
public sealed class Bbmd
{
    private const int GraceSeconds = 30;
    private const int MaxForeignDevices = 128;
    private readonly Lock _registrationGate = new();

    private readonly ConcurrentDictionary<IPEndPoint, ForeignDevice> _foreign = new();

    /// <summary>Other BBMDs that receive every local broadcast.</summary>
    public IReadOnlyList<IPEndPoint> Peers { get; set; } = [];

    public IReadOnlyCollection<ForeignDevice> ForeignDevices
    {
        get
        {
            var now = DateTime.UtcNow;
            foreach (var entry in _foreign.Values) if (entry.ExpiresUtc < now) _foreign.TryRemove(entry.EndPoint, out _);
            return [.. _foreign.Values];
        }
    }

    public bool Register(IPEndPoint ep, ushort ttl)
    {
        lock (_registrationGate)
        {
            if (ttl == 0) { Remove(ep); return true; }
            if (ForeignDevices.Count >= MaxForeignDevices && !_foreign.ContainsKey(ep)) return false;
            _foreign[ep] = new(ep, ttl, DateTime.UtcNow.AddSeconds(ttl + GraceSeconds));
            return true;
        }
    }

    public bool Remove(IPEndPoint ep) => _foreign.TryRemove(ep, out _);
    public bool IsRegistered(IPEndPoint ep) => ForeignDevices.Any(f => f.EndPoint.Equals(ep));

    internal byte[] EncodeBroadcastTable(IPEndPoint self)
    {
        var w = new BacnetWriter();
        foreach (var ep in Peers.Prepend(self)) w.Bytes(Bvlc.EncodeEndPoint(ep)).U32(uint.MaxValue);
        return new Bvlc(BvlcFunction.ReadBroadcastDistributionTableAck, w.ToArray()).Encode();
    }

    internal byte[] EncodeForeignTable()
    {
        var w = new BacnetWriter();
        foreach (var f in ForeignDevices)
            w.Bytes(Bvlc.EncodeEndPoint(f.EndPoint)).U16(f.TimeToLive).U16((ushort)Math.Clamp((f.ExpiresUtc - DateTime.UtcNow).TotalSeconds, 0, ushort.MaxValue));
        return new Bvlc(BvlcFunction.ReadForeignDeviceTableAck, w.ToArray()).Encode();
    }
}
