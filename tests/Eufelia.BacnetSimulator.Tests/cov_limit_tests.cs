using System.Net;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

public sealed class CovLimitTests
{
    [Theory]
    [InlineData(2, 128)]
    [InlineData(10, 160)]
    public void SharedLimitsAllowRenewalCancellationAndRecovery(int count, int limit)
    {
        List<Apdu> replies = [];
        using var wire = new BacnetUdpTransport(new(), new(IPAddress.Loopback, 1),
            (bytes, _) => replies.Add(Apdu.Decode(Npdu.Decode(Bvlc.Decode(bytes).Body).Payload)));
        var options = Options.Parse(["--status-http", "0"]);
        var template = Presets.Get(Presets.Lab, options);
        var site = new CompiledSite(template with { Devices = template.Devices[..count] }, options, false);
        var server = new FieldServer(options, wire, site, CancellationToken.None);

        void Request(int index, bool? confirmed, PduType expected = PduType.SimpleAck)
        {
            var node = server.Controllers[index % count];
            var request = new SubscribeCovRequest((uint)index, node.Device.Objects[0].Id, confirmed,
                confirmed.HasValue ? 60u : null);
            var npdu = new Npdu
            {
                DestinationNetwork = node.Network, DestinationMac = node.Network == null ? [] : [node.Mac],
                Payload = Apdu.Confirmed(1, ConfirmedService.SubscribeCov, request.Encode()).Encode()
            };
            int before = replies.Count;
            wire.HandleFrame(new Bvlc(BvlcFunction.OriginalUnicastNpdu, npdu.Encode()).Encode(),
                new(IPAddress.Loopback, 2 + index % 3));
            Assert.Equal(expected, replies[before].Type);
        }

        int ConfirmedCount() => replies.Count(a => a.Type == PduType.ConfirmedRequest);
        for (int i = 0; i < limit; i++) Request(i, true);
        Assert.Equal(128, ConfirmedCount());
        Request(limit, true, PduType.Error);
        Request(0, true);
        Assert.Equal(limit, server.CovCount());
        Assert.Equal(129, ConfirmedCount());
        Request(0, null);
        Assert.Equal(limit - 1, server.CovCount());
        Assert.Equal(count == 10 ? 130 : 129, ConfirmedCount());
        Request(limit, false);
        Assert.Equal(PduType.UnconfirmedRequest, replies[^1].Type);
        server.Load(site);
        Assert.Equal(0, server.CovCount());
        Request(0, true);
        Assert.Equal(PduType.ConfirmedRequest, replies[^1].Type);
    }
}
