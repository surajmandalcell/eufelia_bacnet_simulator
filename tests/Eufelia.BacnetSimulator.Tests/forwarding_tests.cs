using System.Net;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.Tests;

public sealed class ForwardingTests
{
    private static readonly IPEndPoint Local = new(IPAddress.Loopback, 1);
    private static readonly IPEndPoint Peer = new(IPAddress.Loopback, 2);
    private static readonly IPEndPoint Other = new(IPAddress.Loopback, 3);
    private static readonly byte[] Forwarded = Bvlc.Forwarded(Other, new Npdu
    {
        Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode()
    }.Encode());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyEnabledPeersCanForward(bool enabled)
    {
        List<IPEndPoint> sent = [];
        List<NpduEvent> received = [];
        using var wire = new BacnetUdpTransport(new()
        {
            EnableBbmd = enabled, BbmdPeers = [Peer], BroadcastTargets = [new(IPAddress.Loopback, 4)]
        }, Local, (_, to) => sent.Add(to));
        wire.NpduReceived += received.Add;
        wire.HandleFrame(Forwarded, Other);
        Assert.Empty(received);
        Assert.Empty(sent);
        wire.HandleFrame(Forwarded, Peer);
        if (enabled)
        {
            Assert.Equal(Other, Assert.Single(received).Source);
            Assert.Equal(4, Assert.Single(sent).Port);
        }
        else
        {
            Assert.Empty(received);
            Assert.Empty(sent);
        }
    }

    [Fact]
    public async Task ForeignDeviceTrustFollowsAcceptedRegistration()
    {
        List<NpduEvent> received = [];
        using var wire = new BacnetUdpTransport(new(), Local, (_, _) => { });
        wire.NpduReceived += received.Add;
        var registration = wire.RegisterForeignDeviceAsync(Peer, 60);
        wire.HandleFrame(Bvlc.ResultFrame(0), Other);
        wire.HandleFrame(Forwarded, Peer);
        Assert.Empty(received);
        wire.HandleFrame(Bvlc.ResultFrame(0x30), Peer);
        Assert.Equal(Registration.Refused, await registration);
        registration = wire.RegisterForeignDeviceAsync(Peer, 60);
        wire.HandleFrame(Bvlc.ResultFrame(0), Peer);
        Assert.Equal(Registration.Accepted, await registration);
        wire.HandleFrame(Forwarded, Other);
        wire.HandleFrame(Forwarded, Peer);
        Assert.Single(received);
        wire.Frame += f => wire.HandleFrame(Bvlc.ResultFrame(0), f.Destination);
        Assert.Equal(Registration.Accepted, await wire.RegisterForeignDeviceAsync(Peer, 0));
        wire.HandleFrame(Forwarded, Peer);
        Assert.Single(received);
    }

    [Fact]
    public void FullTableAllowsRenewalAndSelfRemoval()
    {
        using var wire = new BacnetUdpTransport(new() { EnableBbmd = true }, Local, (_, _) => { });
        var table = wire.Bbmd!;
        for (int port = 2; port < 130; port++) Assert.True(table.Register(new(IPAddress.Loopback, port), 60));
        Assert.True(table.Register(Peer, 90));
        wire.HandleFrame(new Bvlc(BvlcFunction.DeleteForeignDeviceTableEntry, Bvlc.EncodeEndPoint(Peer)).Encode(), Other);
        Assert.False(table.Register(new(IPAddress.Loopback, 130), 60));
        Assert.True(table.Register(Peer, 0));
        Assert.True(table.Register(new(IPAddress.Loopback, 130), 60));
    }
}
