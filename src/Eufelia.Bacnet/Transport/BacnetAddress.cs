using System.Net;
using Eufelia.Core.Protocol;

namespace Eufelia.Core.Transport;

/// <summary>Where a BACnet device lives: an IP endpoint, plus a network number and MAC when it sits behind a router.</summary>
public sealed record BacnetAddress(IPEndPoint EndPoint, ushort? Network = null, string Mac = "")
{
    public byte[] MacBytes => Convert.FromHexString(Mac);

    public static BacnetAddress FromSource(IPEndPoint remote, Npdu npdu) => new(remote, npdu.SourceNetwork, Convert.ToHexString(npdu.SourceMac));

    public override string ToString() => Network is { } n ? $"{EndPoint} net {n} mac {Mac}" : EndPoint.ToString();
}
