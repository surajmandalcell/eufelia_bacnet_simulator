using System.Net;
using System.Threading.Channels;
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
    public async Task RenewalTimeoutKeepsBothRoutesUntilOriginalExpiry()
    {
        using var fixture = new LeaseFixture();
        await fixture.Register();
        var (_, timeout) = await fixture.BeginRenewal(30);
        fixture.Clock.AdvanceTo(33);
        timeout.Fire();

        await fixture.WaitForRegistration(Registration.NoAnswer);
        fixture.AssertRoute(Peer);
        fixture.Clock.AdvanceTo(59);
        fixture.AssertRoute(Peer);
        fixture.Clock.AdvanceTo(60);
        fixture.AssertRoute(null);
    }

    [Fact]
    public async Task RenewalTimeoutAfterExpiryCannotRestoreTrust()
    {
        using var fixture = new LeaseFixture();
        await fixture.Register(ttl: 4);
        var (_, timeout) = await fixture.BeginRenewal(2);
        fixture.Clock.AdvanceTo(4);
        fixture.AssertRoute(null);
        fixture.Clock.AdvanceTo(5);
        timeout.Fire();

        await fixture.WaitForRegistration(Registration.NoAnswer);
        fixture.AssertRoute(null);
    }

    [Fact]
    public async Task RefusalRevokesTrustDuringTheOriginalLifetime()
    {
        using var fixture = new LeaseFixture();
        await fixture.Register();
        await fixture.BeginRenewal(30);
        fixture.Wire.HandleFrame(Bvlc.ResultFrame(0x30), Peer);

        await fixture.WaitForRegistration(Registration.Refused);
        fixture.AssertRoute(null);
    }

    [Fact]
    public async Task AcceptedRenewalStartsANewLifetime()
    {
        using var fixture = new LeaseFixture();
        await fixture.Register();
        var (timer, timeout) = await fixture.BeginRenewal(30);
        fixture.Clock.AdvanceTo(33);
        timeout.Fire();
        await fixture.WaitForRegistration(Registration.NoAnswer);
        fixture.Clock.AdvanceTo(60);
        timer.Fire();
        await fixture.ExpectRequest(Peer, 60);
        fixture.Wire.HandleFrame(Bvlc.ResultFrame(0), Peer);
        await fixture.WaitForRegistration(Registration.Accepted);

        fixture.Clock.AdvanceTo(119);
        fixture.AssertRoute(Peer);
        fixture.Clock.AdvanceTo(120);
        fixture.AssertRoute(null);
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 60)]
    [InlineData(false, 0)]
    public async Task ReplacementTimeoutDropsThePreviousLease(bool differentPeer, ushort ttl)
    {
        using var fixture = new LeaseFixture();
        await fixture.Register();
        await fixture.BeginRenewal(30);
        var endpoint = differentPeer ? Other : Peer;
        var replacement = fixture.Wire.RegisterForeignDeviceAsync(endpoint, ttl);
        await fixture.ExpectRequest(endpoint, ttl);
        fixture.AssertRoute(null);
        if (differentPeer) fixture.Wire.HandleFrame(Bvlc.ResultFrame(0), Peer);

        var timeout = await fixture.Clock.NextTimer(3);
        fixture.Clock.AdvanceTo(33);
        timeout.Fire();
        Assert.Equal(Registration.NoAnswer, await replacement);
        fixture.AssertRoute(null);
    }

    [Fact]
    public async Task CancellingAReplacementDoesNotRestoreThePreviousLease()
    {
        using var fixture = new LeaseFixture();
        using var cancellation = new CancellationTokenSource();
        await fixture.Register();
        await fixture.BeginRenewal(30);
        var replacement = fixture.Wire.RegisterForeignDeviceAsync(Other, 60, cancellation.Token);
        await fixture.ExpectRequest(Other, 60);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);
        fixture.Wire.HandleFrame(Bvlc.ResultFrame(0), Other);
        fixture.AssertRoute(null);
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

    private sealed class LeaseFixture : IDisposable
    {
        private static readonly IPEndPoint LocalTarget = new(IPAddress.Loopback, 4);
        private readonly Channel<(Bvlc Frame, IPEndPoint Target)> _requests = Channel.CreateUnbounded<(Bvlc, IPEndPoint)>();
        private readonly List<(BvlcFunction Function, IPEndPoint Target)> _broadcasts = [];
        private int _received;
        public RegistrationClock Clock { get; } = new();
        public BacnetUdpTransport Wire { get; }

        public LeaseFixture()
        {
            Wire = new(new() { BroadcastTargets = [LocalTarget] }, Local, (data, target) =>
            {
                var frame = Bvlc.Decode(data);
                if (frame.Function == BvlcFunction.RegisterForeignDevice) _requests.Writer.TryWrite((frame, target));
                else _broadcasts.Add((frame.Function, target));
            }, Clock);
            Wire.NpduReceived += _ => _received++;
        }

        public async Task ExpectRequest(IPEndPoint endpoint, ushort ttl)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (frame, target) = await _requests.Reader.ReadAsync(deadline.Token);
            Assert.Equal(endpoint, target);
            Assert.Equal(ttl, new BacnetReader(frame.Body).U16());
        }

        public async Task Register(ushort ttl = 60)
        {
            var registration = Wire.RegisterForeignDeviceAsync(Peer, ttl);
            await ExpectRequest(Peer, ttl);
            await Clock.NextTimer(3);
            Wire.HandleFrame(Bvlc.ResultFrame(0), Peer);
            Assert.Equal(Registration.Accepted, await registration);
        }

        public async Task<(ManualTimer Periodic, ManualTimer Timeout)> BeginRenewal(int seconds)
        {
            var timer = await Clock.NextTimer(seconds);
            Clock.AdvanceTo(seconds);
            timer.Fire();
            await ExpectRequest(Peer, (ushort)(seconds * 2));
            return (timer, await Clock.NextTimer(3));
        }

        public async Task WaitForRegistration(Registration expected)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Wire.Registration != expected) await Task.Delay(1, deadline.Token);
        }

        public void AssertRoute(IPEndPoint? bbmd)
        {
            foreach (var sender in new[] { Peer, Other })
            {
                _received = 0;
                Wire.HandleFrame(Forwarded, sender);
                Assert.Equal(sender.Equals(bbmd) ? 1 : 0, _received);
            }

            _broadcasts.Clear();
            Wire.Broadcast(new() { Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode() });
            Assert.Equal(bbmd is null ? (BvlcFunction.OriginalBroadcastNpdu, LocalTarget)
                : (BvlcFunction.DistributeBroadcastToNetwork, bbmd), Assert.Single(_broadcasts));
        }

        public void Dispose() => Wire.Dispose();
    }

    private sealed class RegistrationClock : TimeProvider
    {
        private readonly Channel<(TimeSpan Due, ManualTimer Timer)> _timers = Channel.CreateUnbounded<(TimeSpan, ManualTimer)>();
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void AdvanceTo(int seconds) => Interlocked.Exchange(ref _timestamp, TimeSpan.FromSeconds(seconds).Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            _timers.Writer.TryWrite((dueTime, timer));
            return timer;
        }

        public async Task<ManualTimer> NextTimer(int expectedSeconds)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (due, timer) = await _timers.Reader.ReadAsync(deadline.Token);
            Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), due);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
