using System.Net;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

public sealed class NotificationFairnessTests
{
    [Fact]
    public void ChangingPointCannotReclaimEveryReleasedSlot()
    {
        List<(uint Process, byte Invoke)> sent = [];
        using var wire = new BacnetUdpTransport(new(), new(IPAddress.Loopback, 1), (bytes, _) =>
        {
            var apdu = Apdu.Decode(Npdu.Decode(Bvlc.Decode(bytes).Body).Payload);
            if (apdu.Type == PduType.ConfirmedRequest)
                sent.Add((CovNotification.Decode(apdu.Payload).ProcessId, apdu.InvokeId));
            else Assert.Equal(PduType.SimpleAck, apdu.Type);
        });
        var options = Options.Parse(["--status-http", "0", "--speed", "0"]);
        var site = new CompiledSite(Presets.Scale(50), options, false);
        var server = new FieldServer(options, wire, site, CancellationToken.None);
        var point = server.Controllers[0].Device.Objects[0];
        void Receive(byte[] payload)
        {
            var npdu = new Npdu { Payload = payload };
            wire.HandleFrame(new Bvlc(BvlcFunction.OriginalUnicastNpdu, npdu.Encode()).Encode(),
                new(IPAddress.Loopback, 2));
        }

        for (uint process = 0; process < 160; process++)
        {
            var request = new SubscribeCovRequest(process, point.Id, true, 60);
            Receive(Apdu.Confirmed(1, ConfirmedService.SubscribeCov, request.Encode()).Encode());
        }
        Assert.Equal(128, sent.Count);
        // Hold 127 transactions open. The last receiver immediately acknowledges
        // each update while every other unsent subscription is also eligible.
        for (int i = 0; i < 66; i++)
        {
            point.Update(point.PresentValue + 10);
            Receive([0x20, sent[^1].Invoke, (byte)ConfirmedService.ConfirmedCovNotification]);
            Assert.Equal(129 + i, sent.Count);
        }
        Assert.Equal(160, sent.Select(s => s.Process).Distinct().Count());
        Assert.Equal(33, sent.TakeLast(33).Select(s => s.Process).Distinct().Count());
    }
}
