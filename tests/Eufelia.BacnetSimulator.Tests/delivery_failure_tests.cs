using System.Net;
using System.Net.Sockets;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Protocol;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

public sealed class DeliveryFailureTests
{
    private static readonly IPEndPoint Local = new(IPAddress.Loopback, 1);
    private static readonly IPEndPoint Failed = new(IPAddress.Loopback, 2);
    private static readonly IPEndPoint Peer = new(IPAddress.Loopback, 3);
    private static readonly IPEndPoint Foreign = new(IPAddress.Loopback, 4);
    private static readonly IPEndPoint Target = new(IPAddress.Loopback, 5);
    private static readonly Npdu WhoIs = new() { Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode() };

    [Theory]
    [InlineData(0x60)]
    [InlineData(0x10)]
    [InlineData(0x20)]
    [InlineData(0x40)]
    [InlineData(0x50)]
    [InlineData(0xffff)]
    public async Task UnrelatedResultsCannotRefuseRegistration(ushort code)
    {
        using var wire = new BacnetUdpTransport(new(), Local, (_, _) => { });
        var pending = wire.RegisterForeignDeviceAsync(Peer, 60);
        wire.HandleFrame(Bvlc.ResultFrame(code), Peer);
        wire.HandleFrame(Bvlc.ResultFrame(0), Peer);
        Assert.Equal(Registration.Accepted, await pending);
    }

    [Fact]
    public void BroadcastAndForwardingContinueAfterEachFailedCopy()
    {
        List<IPEndPoint> sent = [];
        List<NpduEvent> delivered = [];
        using var wire = new BacnetUdpTransport(new()
        {
            EnableBbmd = true, BbmdPeers = [Failed, Peer], BroadcastTargets = [Failed, Target]
        }, Local, (_, to) =>
        {
            if (to.Equals(Failed)) throw new SocketException();
            sent.Add(to);
        });
        wire.NpduReceived += delivered.Add;
        Assert.True(wire.Bbmd!.Register(Foreign, 60));
        wire.Broadcast(WhoIs);
        Assert.Equal([Target, Peer, Foreign], sent);
        Assert.Throws<SocketException>(() => wire.Send(WhoIs, Failed));

        sent.Clear();
        var origin = new IPEndPoint(IPAddress.Loopback, 6);
        wire.HandleFrame(Bvlc.Forwarded(origin, WhoIs.Encode()), Peer);
        Assert.Equal([Target, Foreign], sent);
        Assert.Equal(origin, Assert.Single(delivered).Source);

        sent.Clear();
        delivered.Clear();
        wire.HandleFrame(new Bvlc(BvlcFunction.DistributeBroadcastToNetwork, WhoIs.Encode()).Encode(), Foreign);
        Assert.Equal([Peer, Target], sent);
        Assert.Equal(Foreign, Assert.Single(delivered).Source);
    }

    [Fact]
    public void LabDistributionStillReachesHealthyDevices()
    {
        var lab = new LabBbmdNode(Local, new() { EnableBbmd = true, BbmdPeers = [Peer] }, TimeProvider.System);
        var register = new Bvlc(BvlcFunction.RegisterForeignDevice, [0, 60]).Encode();
        foreach (var device in new[] { Failed, Foreign })
            lab.Handle(register, device, (_, _) => { }, _ => Assert.Fail());
        List<IPEndPoint> sent = [];
        List<NpduEvent> delivered = [];
        var broadcast = new Bvlc(BvlcFunction.OriginalBroadcastNpdu, WhoIs.Encode()).Encode();
        Assert.True(lab.Handle(broadcast, Target, (_, to) =>
        {
            if (to.Equals(Failed)) throw new SocketException();
            sent.Add(to);
        }, delivered.Add));
        Assert.Equal(Target, Assert.Single(delivered).Source);
        Assert.Equal([Peer, Foreign], sent.OrderBy(ep => ep.Port));
    }

    [Fact]
    public void FailedSubnetAnnouncementStillReachesForeignDevices()
    {
        List<IPEndPoint> sent = [];
        using var wire = new BacnetUdpTransport(new(), Local, (_, to) =>
        {
            if (to.Equals(Local)) throw new SocketException();
            sent.Add(to);
        });
        var options = Options.Parse(["--status-http", "0", "--bbmd"]);
        var site = new CompiledSite(Presets.Get(Presets.Lab, options), options, false);
        var server = new FieldServer(options, wire, site, CancellationToken.None);
        server.UpdateNetwork(new("test", Local.Address, 8, ""));
        wire.HandleFrame(new Bvlc(BvlcFunction.RegisterForeignDevice, [0, 60]).Encode(), Foreign);
        sent.Clear();
        Assert.Null(server.BroadcastIAm());
        Assert.Equal(site.Controllers.Length, sent.Count);
        Assert.All(sent, ep => Assert.Equal(Foreign, ep));
        Assert.All(site.Controllers, node => Assert.Equal(0, server.TrafficOf(node).Tx));
    }
}
