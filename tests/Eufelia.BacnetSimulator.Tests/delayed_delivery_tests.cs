using System.Net;
using System.Net.Sockets;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

public sealed class DelayedDeliveryTests
{
    private static readonly IPEndPoint Local = new(IPAddress.Loopback, 1);
    private static readonly IPEndPoint Peer = new(IPAddress.Loopback, 2);
    private static readonly byte[] Discovery = new Bvlc(BvlcFunction.OriginalBroadcastNpdu,
        new Npdu { Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode() }.Encode()).Encode();

    [Fact]
    public void LargeDiscoveryEventuallyAnswersForEveryController()
    {
        var clock = new ManualClock();
        List<uint> sent = [];
        using var wire = new BacnetUdpTransport(new(), Local, (bytes, _) =>
        {
            var apdu = Apdu.Decode(Npdu.Decode(Bvlc.Decode(bytes).Body).Payload);
            sent.Add(IAm.Decode(apdu.Payload).Instance);
        });
        var options = Options.Parse(["--status-http", "0", "--fault", "slow-controller"]);
        var site = new CompiledSite(Presets.Scale(250), options, false);
        var server = new FieldServer(options, wire, site, CancellationToken.None) { DelayClock = clock };
        wire.HandleFrame(Discovery, Peer);
        clock.Advance(799);
        Assert.Empty(sent);
        clock.Advance(1);
        Assert.Equal(128, sent.Count);
        clock.Advance(799);
        Assert.Equal(128, sent.Count);
        clock.Advance(1);
        Assert.Equal(server.Controllers.Select(n => n.Device.Instance), sent.Order());
        Assert.Equal(0, server.DelayedRequestsRejected);
        Assert.All(server.Controllers, node => Assert.Equal((1L, 1L), server.TrafficOf(node)));
        Assert.False(clock.Armed);
    }

    [Fact]
    public void SlowPeersShareOneBudgetIncludingFailedAttempts()
    {
        var clock = new ManualClock();
        int failed = 0, delivered = 0;
        using var wire = new BacnetUdpTransport(new(), Local, (_, to) =>
        {
            if (to.Equals(Peer))
            {
                failed++;
                throw new SocketException();
            }
            delivered++;
        });
        var options = Options.Parse(["--status-http", "0", "--fault", "slow-controller"]);
        var site = new CompiledSite(Presets.Scale(150), options, false);
        var server = new FieldServer(options, wire, site, CancellationToken.None) { DelayClock = clock };
        wire.HandleFrame(Discovery, Peer);
        wire.HandleFrame(Discovery, new(IPAddress.Loopback, 3));
        clock.Advance(800);
        Assert.Equal((64, 64), (failed, delivered));
        clock.Advance(800);
        Assert.Equal((128, 128), (failed, delivered));
        clock.Advance(800);
        Assert.Equal((150, 150), (failed, delivered));
        Assert.All(server.Controllers, node => Assert.Equal((2L, 1L), server.TrafficOf(node)));
        Assert.False(clock.Armed);
    }

    [Fact]
    public void LaterDiscoveryDoesNotDelayReadyMatches()
    {
        var clock = new ManualClock();
        List<uint> sent = [];
        using var wire = new BacnetUdpTransport(new(), Local, (bytes, _) =>
        {
            var apdu = Apdu.Decode(Npdu.Decode(Bvlc.Decode(bytes).Body).Payload);
            sent.Add(IAm.Decode(apdu.Payload).Instance);
        });
        var options = Options.Parse(["--status-http", "0", "--fault", "slow-controller"]);
        var site = new CompiledSite(Presets.Scale(50), options, false);
        var server = new FieldServer(options, wire, site, CancellationToken.None) { DelayClock = clock };
        server.SetFault("none", 10012);
        var limited = new Bvlc(BvlcFunction.OriginalBroadcastNpdu, new Npdu
        {
            Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, new WhoIs(10010, 10014).Encode()).Encode()
        }.Encode()).Encode();
        wire.HandleFrame(limited, Peer);
        clock.Advance(400);
        wire.HandleFrame(limited, Peer);
        Assert.Equal([10012u, 10012u], sent);
        clock.Advance(400);
        Assert.Equal([10010u, 10011u, 10013u, 10014u], sent.Skip(2));
        clock.Advance(400);
        Assert.Equal([10010u, 10011u, 10013u, 10014u], sent.Skip(6));
        Assert.False(clock.Armed);
    }

    [Fact]
    public void BusySlowPointLeavesRoomForWaitingNotifications()
    {
        var clock = new ManualClock();
        List<uint> sent = [];
        using var wire = new BacnetUdpTransport(new(), Local, (bytes, _) =>
        {
            var apdu = Apdu.Decode(Npdu.Decode(Bvlc.Decode(bytes).Body).Payload);
            if (apdu.Type == PduType.UnconfirmedRequest) sent.Add(CovNotification.Decode(apdu.Payload).ProcessId);
        });
        var options = Options.Parse(["--status-http", "0", "--speed", "0"]);
        var site = new CompiledSite(Presets.Scale(50), options, false);
        var server = new FieldServer(options, wire, site, CancellationToken.None) { DelayClock = clock };
        var point = server.Controllers[0].Device.Objects[0];
        for (uint process = 0; process < 160; process++)
        {
            var request = new SubscribeCovRequest(process, point.Id, false, 60);
            var npdu = new Npdu { Payload = Apdu.Confirmed(1, ConfirmedService.SubscribeCov, request.Encode()).Encode() };
            wire.HandleFrame(new Bvlc(BvlcFunction.OriginalUnicastNpdu, npdu.Encode()).Encode(), Peer);
        }
        Assert.Equal(160, sent.Count);
        sent.Clear();
        server.SetFault("slow-controller", null);
        for (int turn = 1; turn <= 2; turn++)
        {
            point.Update(point.PresentValue + 10);
            server.Tick();
            clock.Advance(800);
            Assert.Equal(turn * 128, sent.Count);
        }
        Assert.Equal(160, sent.Distinct().Count());
        Assert.Equal(0, server.DelayedRequestsRejected);
    }

    [Fact]
    public void OverflowIsCountedAndReloadAndStopRetireQueuedWork()
    {
        var clock = new ManualClock();
        using var stop = new CancellationTokenSource();
        int sent = 0;
        using var wire = new BacnetUdpTransport(new(), Local, (_, _) => sent++);
        var options = Options.Parse(["--status-http", "0", "--fault", "slow-controller"]);
        var site = new CompiledSite(Presets.Scale(50), options, false);
        var server = new FieldServer(options, wire, site, stop.Token) { DelayClock = clock };
        var node = server.Controllers[1];
        var request = new Bvlc(BvlcFunction.OriginalUnicastNpdu, new Npdu
        {
            DestinationNetwork = node.Network, DestinationMac = [node.Mac],
            Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode()
        }.Encode()).Encode();
        for (int i = 0; i < 129; i++) wire.HandleFrame(request, Peer);
        Assert.Equal(1, server.DelayedRequestsRejected);
        clock.Advance(800);
        Assert.Equal(128, sent);
        wire.HandleFrame(Discovery, Peer);
        server.Load(site);
        wire.HandleFrame(request, Peer);
        clock.Advance(800);
        Assert.Equal(129, sent);
        wire.HandleFrame(Discovery, Peer);
        stop.Cancel();
        clock.Advance(800);
        Assert.Equal(129, sent);
        Assert.False(clock.Armed);
    }

    private sealed class ManualClock : TimeProvider, ITimer
    {
        private long _now, _due;
        private TimerCallback? _callback;
        public bool Armed => _callback != null;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.False(Armed);
            _callback = callback;
            Change(dueTime, period);
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            _due = _now + (long)dueTime.TotalMilliseconds;
            return true;
        }

        public void Advance(int milliseconds)
        {
            _now += milliseconds;
            if (_now >= _due) _callback?.Invoke(null);
        }

        public void Dispose() => _callback = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
