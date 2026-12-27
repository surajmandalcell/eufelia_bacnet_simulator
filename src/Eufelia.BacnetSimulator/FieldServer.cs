using System.Collections;
using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;
using Eufelia.FieldNode.Protocol;
using Eufelia.FieldNode.Runtime;
using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode;

internal sealed class FieldServer
{
    private const int HistoryLength = 20;
    private const int MaxPendingNotifications = 128;
    private const int MaxDelayed = 128;
    private readonly BacnetUdpTransport _transport;
    private readonly CancellationToken _stop;
    private readonly LabBbmdNode? _bbmd;
    private readonly Dictionary<Controller, ServiceDispatcher> _services = [];
    private ushort[] _networks = [];
    private readonly Lock _gate = new();
    private readonly LinkedList<Subscription> _subscriptions = new();
    private readonly Dictionary<Transaction, Pending> _pending = [];
    private readonly Dictionary<Controller, Traffic> _traffic = [];
    private readonly Dictionary<BacnetObject, Queue<double>> _history = [];
    private volatile LanAddress? _lan;
    private sealed record Delayed(uint Revision, long Started, TimeSpan Delay, Func<bool> SendNext);
    private readonly Queue<Delayed> _delayed = new();
    private readonly Queue<long> _delayedAttempts = new();
    private ITimer? _delayTimer;
    internal TimeProvider DelayClock { get; init; } = TimeProvider.System;
    internal long DelayedRequestsRejected { get; private set; }
    private byte _invoke;
    private uint _revision;
    /// <summary>The fault of the whole site. A single controller can differ, see <see cref="Controller.Fault"/>.</summary>
    public string Fault { get; private set; } = "none";
    public CompiledSite Site { get; private set; }
    public Controller[] Controllers => Site.Controllers;
    public SimClock Clock { get; } = new();
    public double TickMs { get; private set; }
    public int CovCount(Controller? node = null) => _subscriptions.Count(s =>
        (node == null || node == s.Node) && s.Expires > Environment.TickCount64);
    public T Consistent<T>(Func<T> read) { lock (_gate) return read(); }
    public PacketRingBuffer Packets { get; }
    public bool BbmdEnabled => _bbmd != null;

    private sealed class Traffic { public long Rx, Tx; }

    private readonly record struct Transaction(Controller Node, BacnetAddress Peer, byte Invoke);
    private sealed class Pending(Apdu notification, Subscription owner)
    {
        public readonly Subscription Owner = owner;
        public readonly Apdu Notification = notification;
        public int Attempts;
        public long Due;
    }

    private sealed class Subscription(Controller node, BacnetAddress peer, BacnetObject point, SubscribeCovRequest request)
    {
        public readonly Controller Node = node;
        public readonly BacnetAddress Peer = peer;
        public readonly BacnetObject Point = point;
        public readonly SubscribeCovRequest Request = request;
        public readonly long Expires = request.Lifetime is > 0 and var seconds
            ? Environment.TickCount64 + seconds * 1000L : long.MaxValue;
        public double Last;
        public bool[]? Flags;
        public Transaction? Waiting;
    }

    public FieldServer(Options options, BacnetUdpTransport transport, CompiledSite site, CancellationToken stop)
    {
        _transport = transport;
        _stop = stop;
        Site = site;
        Clock.Apply(new(options.Speed, JumpToIso: options.Start));
        SetFault(options.Fault, null);
        foreach (var (id, fault) in options.DeviceFaults) SetFault(fault, id);
        Load(site);
        Packets = new(TimeProvider.System, (network, mac) =>
            Site.Routes.GetValueOrDefault((network, network == null ? (byte)0 : mac.FirstOrDefault()))?.Device.Instance);
        if (options.Http != 0)
            transport.Frame += f => Packets.Record(f, sent: f.Source.Equals(transport.LocalEndPoint));
        if (options.Bbmd)
        {
            _bbmd = new(transport.LocalEndPoint, new() { EnableBbmd = true }, TimeProvider.System);
            transport.DatagramHandler = (data, from) =>
            {
                lock (_gate) return _bbmd.Handle(data, from, transport.SendRaw, Receive);
            };
        }
        transport.NpduReceived += Receive;
    }

    public void Load(CompiledSite site, CancellationToken token = default, Action<SimClock>? prepareReply = null)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            foreach (var node in site.Controllers)
            {
                if (site == Site) continue; // the first load, where the options set the faults
                node.Fault = Fault;
                // A controller keeps its own fault when the new site has the same device.
                if (Site.Stations.GetValueOrDefault(node.Device.Instance)?.Node.Fault is { } own && own != Fault && node.Supports(own))
                    node.Fault = own;
            }
            foreach (var station in site.Stations.Values)
                if (station.Definition.ProfileId != null)
                {
                    station.Node.Now = Clock.Now;
                    station.Node.Scan(station.Node.Fault);
                }
            // The first scan chooses the active schedule name, which is part of the load reply.
            // Keep the running clock and revision intact if that reply cannot be prepared.
            var next = new SimClock();
            next.Apply(new(Clock.SpeedMultiplier, JumpToIso: Clock.Now));
            site.Scan(next, 0);
            prepareReply?.Invoke(next);
            token.ThrowIfCancellationRequested();

            _revision++;
            foreach (var node in site.Controllers) node.Device.DatabaseRevision = _revision;
            Clock.ResetElapsed();
            Clock.ActiveSchedulePhase = next.ActiveSchedulePhase;
            _subscriptions.Clear();
            _pending.Clear();
            _traffic.Clear();
            _history.Clear();
            _services.Clear();
            Site = site;
            TickMs = 0;
            _networks = [.. Controllers.Where(n => n.Network != null).Select(n => n.Network!.Value).Distinct()];
            foreach (var node in Controllers)
            {
                _services[node] = new(node, site.TrendCapacity) { Subscribe = (peer, request) => Subscribe(node, peer, request) };
                _traffic[node] = new();
                foreach (var point in node.Device.Objects) _history[point] = new(HistoryLength);
            }
            // Nothing is sent during the first load, because the network is not known yet.
            BroadcastIAm();
        }
    }

    /// <summary>Starts or, with "none", clears a fault. Without a device it replaces the faults of all controllers.</summary>
    /// <exception cref="ArgumentException">The site has no such controller, or it cannot show the fault.</exception>
    public void SetFault(string fault, uint? deviceId)
    {
        lock (_gate)
        {
            if (deviceId is not { } id)
            {
                Fault = fault;
                foreach (var node in Controllers) node.Fault = fault;
                return;
            }
            var target = Site.Stations.GetValueOrDefault(id)?.Node ??
                throw new ArgumentException($"This site has no controller {id}.");
            if (!target.Supports(fault))
                throw new ArgumentException($"{target.Device.Name} ({id}) has no equipment for the fault {fault}.");
            target.Fault = fault;
        }
    }

    /// <summary>Every controller that shows a fault now.</summary>
    public IEnumerable<(uint DeviceId, string Fault)> ActiveFaults => Controllers
        .Where(c => c.Fault != "none" && c.Supports(c.Fault)).Select(c => (c.Device.Instance, c.Fault));

    public object SetClock(ClockChange change)
    {
        lock (_gate)
        {
            Clock.Apply(change);
            if (change.JumpHour != null || change.DayOfWeek != null || change.JumpToIso != null)
            {
                Site.Scan(Clock, 0);
                Notify();
            }
            return Clock.View;
        }
    }

    public void SetBehavior(uint deviceId, string key, BehaviorSpec behavior, bool constrained = false)
    {
        lock (_gate)
        {
            Site.Change(deviceId, key, behavior, Clock, constrained);
            Notify();
        }
    }

    public void SetOutOfService(uint deviceId, string key, bool flag)
    {
        lock (_gate)
        {
            var node = Site.Stations.GetValueOrDefault(deviceId)?.Node;
            if (node?.Device.FindByName(key) is not { } point) throw new ArgumentException("Unknown device or point");
            node.Write(new(point.Id, PropertyId.OutOfService, [BacnetValue.Bool(flag)]));
            Notify();
        }
    }

    public void UpdateNetwork(LanAddress? card)
    {
        _lan = card;
        if (_bbmd == null) return;
        int port = _transport.LocalEndPoint.Port;
        lock (_gate)
            _bbmd.UpdateNetwork(new(card?.Address ?? IPAddress.Any, port),
                card is { Prefix: > 0 and < 31 } && !IPAddress.IsLoopback(card.Address)
                    ? [new(card.Broadcast, port)] : []);
    }

    /// <summary>Packets addressed to this controller, broadcasts included, and packets it sent.</summary>
    public (long Rx, long Tx) TrafficOf(Controller node) =>
        (Interlocked.Read(ref _traffic[node].Rx), Interlocked.Read(ref _traffic[node].Tx));

    /// <summary>One sample per second, oldest first.</summary>
    public double[] HistoryOf(BacnetObject point) { lock (_gate) return [.. _history[point]]; }

    /// <summary>An operator command from the lab panel. A null value releases the priority. Returns null for an unknown point.</summary>
    /// <exception cref="BacnetErrorException">The point refuses the value, as it would for a network write.</exception>
    public BacnetObject? Write(uint deviceId, string pointName, double? value, byte priority)
    {
        var node = Site.Stations.GetValueOrDefault(deviceId)?.Node;
        if (node?.Device.FindByName(pointName) is not { } point) return null;
        // The cast to a state would round 0.5 down to a valid one.
        var states = point.Id.Type.IsMultiState();
        if (point.IsBinary && value is not (null or 0 or 1) || states && value is { } state && !point.IsState(state))
            throw new BacnetErrorException(ErrorClass.Property, ErrorCode.ValueOutOfRange);
        var encoded = value is not { } v ? BacnetValue.Null : point.IsBinary ? BacnetValue.Enum((uint)v) :
            states ? BacnetValue.Unsigned((uint)v) : BacnetValue.Real(v);
        lock (_gate)
        {
            node.Write(new(point.Id, PropertyId.PresentValue, [encoded], priority));
            Notify();
        }
        return point;
    }

    /// <summary>Announces every controller to the subnet. Returns null while there is no network.</summary>
    public (int Sent, IPEndPoint Target)? BroadcastIAm()
    {
        if (_lan is not { } card) return null;
        int port = _transport.LocalEndPoint.Port, sent = 0;
        bool subnetFailed = false;
        IPEndPoint origin = new(card.Address, port), target = new(card.Broadcast, port);
        var whoIs = Apdu.Unconfirmed(UnconfirmedService.WhoIs, []).Encode();
        lock (_gate)
            foreach (var (node, services) in _services)
            {
                // Device Communication Control can silence a controller.
                if (!services.CanInitiate || services.Handle(whoIs, new(target)) is not { } iam) continue;
                var npdu = new Npdu
                {
                    SourceNetwork = node.Network, SourceMac = node.Network == null ? [] : [node.Mac],
                    DestinationNetwork = Npdu.GlobalBroadcast, Payload = iam.Encode()
                };
                var data = new Bvlc(BvlcFunction.OriginalBroadcastNpdu, npdu.Encode()).Encode();
                try
                {
                    _transport.SendRaw(data, target);
                    Interlocked.Increment(ref _traffic[node].Tx);
                    sent++;
                }
                catch (SocketException) { subnetFailed = true; }
                // Foreign devices are outside the subnet and get their copy from the BBMD.
                _bbmd?.Handle(data, origin, _transport.SendRaw, Receive);
            }
        return subnetFailed && sent == 0 ? null : (sent, target);
    }

    private void Receive(NpduEvent e)
    {
        var frame = e.Npdu;
        if (frame.Message != null)
        {
            if (frame.Message != NetworkMessage.WhoIsRouterToNetwork || _networks.Length == 0 ||
                frame.Payload.Length is not (0 or 2) ||
                frame.Payload.Length == 2 && !_networks.Contains(new BacnetReader(frame.Payload).U16())) return;
            var routes = new BacnetWriter();
            foreach (var network in _networks) routes.U16(network);
            _transport.Send(new() { Message = NetworkMessage.IAmRouterToNetwork, Payload = routes.ToArray() }, e.Source);
            return;
        }
        if (frame.Payload.Length == 0 || frame.SourceNetwork is 0 or Npdu.GlobalBroadcast) return;
        var peer = BacnetAddress.FromSource(e.Source, frame);
        var dest = frame.DestinationNetwork;
        bool unconfirmed = frame.Payload[0] == 0x10;
        if (!unconfirmed && (e.Broadcast || dest == Npdu.GlobalBroadcast ||
            dest != null && frame.DestinationMac.Length != 1)) return;

        lock (_gate)
        {
            BitArray? slow = null;
            int last = -1;
            if (!unconfirmed || dest is not (null or Npdu.GlobalBroadcast) && frame.DestinationMac.Length == 1)
            {
                if (Site.Routes.TryGetValue((dest, dest == null ? (byte)0 : frame.DestinationMac[0]), out var target))
                    Dispatch(target, _services[target]);
                return;
            }
            for (int i = 0; i < Controllers.Length; i++)
            {
                var node = Controllers[i];
                if (dest is not (null or Npdu.GlobalBroadcast) &&
                    (node.Network != dest || frame.DestinationMac.Length != 0 &&
                     !frame.DestinationMac.AsSpan().SequenceEqual([node.Mac]))) continue;
                Dispatch(node, _services[node], i);
            }
            if (slow != null) DelayDiscovery(peer, [.. frame.Payload], slow, last);

            void Dispatch(Controller node, ServiceDispatcher services, int index = -1)
            {
                Interlocked.Increment(ref _traffic[node].Rx);
                // Only replies to a confirmed notification retire a COV transaction.
                // A client Abort belongs to the dispatcher's segmented response instead.
                if (frame.Payload is [0x20, _, (byte)ConfirmedService.ConfirmedCovNotification]
                    or [0x50, _, (byte)ConfirmedService.ConfirmedCovNotification, ..] or [0x60 or 0x71, _, _])
                {
                    if (_pending.Remove(new(node, peer, frame.Payload[1]), out var pending))
                    {
                        pending.Owner.Waiting = null;
                        Notify();
                    }
                    return;
                }
                if (services.Handle(frame.Payload, peer) is not { } reply) return;
                if (index >= 0 && frame.Payload is [0x10, (byte)UnconfirmedService.WhoIs or (byte)UnconfirmedService.WhoHas, ..]
                    && FaultScenarios.ReplyDelay(node.Fault) > TimeSpan.Zero)
                {
                    slow ??= new(Controllers.Length);
                    slow[index] = true;
                    last = index;
                    return;
                }
                Send(node, peer, reply);
                if (reply.Type == PduType.SimpleAck) Notify();
            }
        }
    }

    private void Send(Controller node, BacnetAddress peer, Apdu pdu)
    {
        var fault = node.Fault;
        var delay = FaultScenarios.ReplyDelay(fault);
        if (delay == TimeSpan.Zero) SendNow(node, peer, pdu, fault);
        else Delay(delay, () =>
        {
            SendNow(node, peer, pdu, fault);
            return false;
        });
    }

    // A single discovery can address thousands of slow controllers. Keep only
    // the validated request and a bit per matching controller. Only read-only
    // Who-Is and Who-Has replies may be regenerated as capacity becomes free.
    private void DelayDiscovery(BacnetAddress peer, byte[] request, BitArray matches, int last)
    {
        var fault = Controllers[last].Fault;
        int index = 0;
        Delay(FaultScenarios.ReplyDelay(fault), () =>
        {
            while (!matches[index]) index++;
            var node = Controllers[index++];
            if (_services[node].Handle(request, peer) is { } reply)
                SendNow(node, peer, reply, fault);
            return index <= last;
        });
    }

    private void SendNow(Controller node, BacnetAddress peer, Apdu pdu, string fault)
    {
        var npdu = new Npdu
        {
            SourceNetwork = node.Network, SourceMac = node.Network == null ? [] : [node.Mac],
            DestinationNetwork = peer.Network, DestinationMac = peer.MacBytes,
            ExpectingReply = pdu.Type == PduType.ConfirmedRequest, Payload = pdu.Encode()
        };
        var data = new Bvlc(BvlcFunction.OriginalUnicastNpdu, npdu.Encode()).Encode();
        try
        {
            _transport.SendRaw(FaultScenarios.PrepareReply(fault, peer.EndPoint.Address, data), peer.EndPoint);
            Interlocked.Increment(ref _traffic[node].Tx);
        }
        catch (SocketException) { /* A lost peer must not interrupt the next controller scan. */ }
    }

    private void Delay(TimeSpan delay, Func<bool> sendNext)
    {
        if (_stop.IsCancellationRequested) return;
        if (_delayed.TryPeek(out var head) && head.Revision != _revision) _delayed.Clear();
        if (_delayed.Count >= MaxDelayed)
        {
            if (++DelayedRequestsRejected == 1)
                Console.Error.WriteLine($"Delayed request dropped. The site has {MaxDelayed} pending requests.");
            return;
        }
        _delayed.Enqueue(new(_revision, DelayClock.GetTimestamp(), delay, sendNext));
        _delayTimer ??= DelayClock.CreateTimer(_ => DrainDelayed(), null, delay, Timeout.InfiniteTimeSpan);
    }

    // A ready request gets one turn at a time.
    // The last 128 attempts enforce the original site-wide rate even when
    // several large discoveries overlap or a destination repeatedly fails.
    private void DrainDelayed()
    {
        lock (_gate)
        {
            int waiting = 0;
            var earliest = TimeSpan.MaxValue;
            while (_delayed.TryPeek(out var next) && next.Revision == _revision && !_stop.IsCancellationRequested)
            {
                long start = next.Started;
                if (_delayedAttempts.Count == MaxDelayed) start = Math.Max(start, _delayedAttempts.Peek());
                var wait = next.Delay - DelayClock.GetElapsedTime(start);
                if (wait > TimeSpan.Zero)
                {
                    // A later request may still be waiting for its initial delay
                    // while an earlier discovery has more replies ready.
                    _delayed.Enqueue(_delayed.Dequeue());
                    if (wait < earliest) earliest = wait;
                    if (++waiting < _delayed.Count) continue;
                    var due = TimeSpan.FromMilliseconds(Math.Ceiling(earliest.TotalMilliseconds));
                    _delayTimer!.Change(due, Timeout.InfiniteTimeSpan);
                    return;
                }
                waiting = 0;
                earliest = TimeSpan.MaxValue;
                if (_delayedAttempts.Count == MaxDelayed) _delayedAttempts.Dequeue();
                _delayedAttempts.Enqueue(DelayClock.GetTimestamp());
                _delayed.Dequeue();
                if (next.SendNext()) _delayed.Enqueue(next);
            }
            _delayed.Clear();
            _delayTimer?.Dispose();
            _delayTimer = null;
        }
    }

    private void Transmit(Transaction key, Pending p)
    {
        p.Due = Environment.TickCount64 + 3000;
        p.Attempts++;
        Send(key.Node, key.Peer, p.Notification);
    }

    private void Subscribe(Controller node, BacnetAddress peer, SubscribeCovRequest request)
    {
        var point = node.Device.Find(request.Object) ?? throw new BacnetErrorException(ErrorClass.Object, ErrorCode.UnknownObject);
        for (var item = _subscriptions.First; item != null; item = item.Next)
        {
            var s = item.Value;
            if (s.Node != node || s.Point != point || s.Peer != peer || s.Request.ProcessId != request.ProcessId) continue;
            if (s.Waiting is { } key) _pending.Remove(key);
            if (request.IsCancellation) _subscriptions.Remove(item);
            else item.Value = new(node, peer, point, request); // Renew in place, preserving the queue order.
            return;
        }
        if (request.IsCancellation) return;
        int limit = Math.Max(128, Controllers.Length * 16);
        if (_subscriptions.Count >= limit)
        {
            var now = Environment.TickCount64;
            for (var item = _subscriptions.First; item != null;)
            {
                var next = item.Next;
                if (item.Value.Expires <= now) Remove(item);
                item = next;
            }
        }
        if (_subscriptions.Count >= limit)
            throw new BacnetErrorException(ErrorClass.Resources, ErrorCode.CovSubscriptionFailed);
        _subscriptions.AddLast(new Subscription(node, peer, point, request));
    }

    private void Remove(LinkedListNode<Subscription> item)
    {
        if (item.Value.Waiting is { } key) _pending.Remove(key);
        _subscriptions.Remove(item);
    }

    private void Notify()
    {
        var now = Environment.TickCount64;
        // Visit each subscription once. A sender using a shared slot goes behind all
        // waiters, even if its value changes again before the next free slot.
        var next = _subscriptions.First;
        for (int left = _subscriptions.Count; left > 0 && next != null; left--)
        {
            var item = next;
            next = item.Next;
            var s = item.Value;
            if (s.Expires <= now) { Remove(item); continue; }
            if (!_services[s.Node].CanInitiate || s.Waiting != null) continue;
            bool delayed = FaultScenarios.ReplyDelay(s.Node.Fault) > TimeSpan.Zero;
            if (delayed && _delayed.Count == MaxDelayed) continue;
            if (s.Request.Confirmed == true && _pending.Count >= MaxPendingNotifications) continue;
            var value = s.Point.PresentValue;
            var status = s.Point.StatusFlags();
            var flags = (bool[])status.Value!;
            if (s.Flags != null && flags.AsSpan().SequenceEqual(s.Flags) &&
                (value == s.Last || !s.Point.IsBinary && Math.Abs(value - s.Last) < s.Point.CovIncrement)) continue;
            var remaining = s.Expires == long.MaxValue ? 0 : (uint)((s.Expires - now + 999) / 1000);
            var body = new CovNotification(s.Request.ProcessId, s.Node.Device.Instance, s.Point.Id, remaining,
                [(PropertyId.PresentValue, s.Node.Read(s.Point.Id, PropertyId.PresentValue, null)), (PropertyId.StatusFlags, [status])]).Encode();
            if (delayed || s.Request.Confirmed == true)
            {
                _subscriptions.Remove(item);
                _subscriptions.AddLast(item);
            }
            if (s.Request.Confirmed == true)
            {
                Transaction id;
                do { id = new(s.Node, s.Peer, ++_invoke); } while (_pending.ContainsKey(id));
                s.Waiting = id;
                var apdu = Apdu.Confirmed(id.Invoke, ConfirmedService.ConfirmedCovNotification, body);
                Transmit(id, _pending[id] = new(apdu, s));
            }
            else Send(s.Node, s.Peer, Apdu.Unconfirmed(UnconfirmedService.UnconfirmedCovNotification, body));
            (s.Last, s.Flags) = (value, flags);
        }
    }

    public void Tick()
    {
        lock (_gate)
        {
            var start = Stopwatch.GetTimestamp();
            _bbmd?.Expire();
            for (var second = 0; second < Clock.SpeedMultiplier; second++)
            {
                Clock.Advance();
                if (Clock.SpeedMultiplier == 0) break;
                Site.Scan(Clock, 1);
                if (_subscriptions.Count != 0) Notify();
            }
            foreach (var (node, services) in _services)
            {
                var points = node.Device.Objects;
                for (var i = 0; i < points.Count; i++)
                {
                    var point = points[i];
                    var samples = _history[point];
                    if (samples.Count == HistoryLength) samples.Dequeue();
                    samples.Enqueue(point.PresentValue);
                }
                foreach (var (peer, packet) in services.Tick()) Send(node, peer, packet);
            }
            if (Clock.SpeedMultiplier == 0) Notify();
            foreach (var (key, p) in _pending)
                if (p.Due <= Environment.TickCount64)
                {
                    if (p.Attempts >= 4 || !_services[key.Node].CanInitiate)
                    {
                        _pending.Remove(key);
                        p.Owner.Waiting = null;
                    }
                    else Transmit(key, p);
                }
            TickMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }
}
