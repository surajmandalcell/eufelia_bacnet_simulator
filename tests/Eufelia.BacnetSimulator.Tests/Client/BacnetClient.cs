using System.Collections.Concurrent;
using System.Net;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.Core.Client;

public sealed record DiscoveredDevice(uint Instance, BacnetAddress Address, uint MaxApdu, uint VendorId, DateTime LastSeenUtc);

public sealed record CovEvent(CovNotification Notification, BacnetAddress From, DateTime Utc);

public sealed record ObjectSummary(ObjectId Id, string Name, string Description, double? Value, string Text, uint? Units, bool InAlarm, bool Commandable, string? ActiveText = null, string? InactiveText = null,
    bool Fault = false, bool Overridden = false, bool OutOfService = false);

/// <summary>Answer to Who-Has: this device has an object with the wanted name.</summary>
public sealed record FoundObject(uint Device, ObjectId Object, string Name);

/// <summary>BACnet client: discovery, reads, writes with priority, and change-of-value subscriptions.</summary>
public sealed class BacnetClient : IDisposable
{
    private const int ObjectsPerRequest = 12, ListItemsPerRequest = 20;

    private readonly BacnetUdpTransport _transport;
    /// <summary>One open request. A long answer arrives in segments, which are put together here.</summary>
    private sealed class Pending
    {
        public readonly TaskCompletionSource<Apdu> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly MemoryStream Parts = new();
        public int Next;
        public volatile bool Progress;
    }

    private const int MaxAnswerBytes = 4 * 1024 * 1024, QuietTimeoutsInAnswer = 3;
    private readonly ConcurrentDictionary<(BacnetAddress, byte), Pending> _pending = new();
    private readonly ConcurrentDictionary<uint, DiscoveredDevice> _devices = new();
    private readonly ConcurrentDictionary<uint, ConcurrentDictionary<BacnetAddress, DateTime>> _claims = new();
    private int _invoke;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(1.5);
    public int Retries { get; init; } = 2;

    public event Action<DiscoveredDevice>? DeviceSeen;
    public event Action<CovEvent>? CovReceived;
    public event Action<FoundObject>? ObjectFound;

    public IReadOnlyCollection<DiscoveredDevice> Devices => [.. _devices.Values.OrderBy(d => d.Instance)];

    /// <summary>Device numbers that were announced from more than one address.</summary>
    public IReadOnlyDictionary<uint, IReadOnlyList<BacnetAddress>> DuplicateInstances
        => _claims.Where(c => c.Value.Count > 1).ToDictionary(c => c.Key, c => (IReadOnlyList<BacnetAddress>)[.. c.Value.Keys]);

    public BacnetClient(BacnetUdpTransport transport)
    {
        _transport = transport;
        transport.NpduReceived += OnNpdu;
    }

    public DiscoveredDevice? Find(uint instance) => _devices.GetValueOrDefault(instance);

    /// <summary>Forgets devices, for example before a fresh scan.</summary>
    public void Clear() { _devices.Clear(); _claims.Clear(); }

    /// <summary>Also accepts frames heard by another socket in this process, such as I-Am broadcasts on port 47808.</summary>
    public void OnNpdu(NpduEvent e)
    {
        if (e.Npdu.Message is not null) return;
        var apdu = Apdu.Decode(e.Npdu.Payload);
        var from = BacnetAddress.FromSource(e.Source, e.Npdu);
        switch (apdu.Type)
        {
            case PduType.UnconfirmedRequest when apdu.Service == (byte)UnconfirmedService.IAm: OnIAm(IAm.Decode(apdu.Payload), from); break;
            case PduType.UnconfirmedRequest when apdu.Service == (byte)UnconfirmedService.IHave:
                var have = new BacnetReader(apdu.Payload);
                if (have.Value().Value is ObjectId device && have.Value().Value is ObjectId found) ObjectFound?.Invoke(new(device.Instance, found, have.Value().ToString()));
                break;
            case PduType.UnconfirmedRequest when apdu.Service == (byte)UnconfirmedService.UnconfirmedCovNotification:
                CovReceived?.Invoke(new(CovNotification.Decode(apdu.Payload), from, DateTime.UtcNow));
                break;
            case PduType.ConfirmedRequest when apdu.Service == (byte)ConfirmedService.ConfirmedCovNotification:
                var notification = CovNotification.Decode(apdu.Payload);
                Send(from, new() { Type = PduType.SimpleAck, InvokeId = apdu.InvokeId, Service = apdu.Service }, false);
                CovReceived?.Invoke(new(notification, from, DateTime.UtcNow));
                break;
            case PduType.ComplexAck when apdu.Segmented: OnSegment(apdu, from); break;
            case PduType.SimpleAck or PduType.ComplexAck or PduType.Error or PduType.Reject or PduType.Abort:
                if (_pending.TryRemove((from, apdu.InvokeId), out var waiter)) waiter.Answer.TrySetResult(apdu);
                break;
        }
    }

    /// <summary>Accepts one piece of a long answer and asks for the next. A piece that was missed is asked for again by the device's own timer.</summary>
    private void OnSegment(Apdu apdu, BacnetAddress from)
    {
        if (!_pending.TryGetValue((from, apdu.InvokeId), out var p)) return;
        lock (p)
        {
            var expected = (byte)p.Next;
            if (apdu.Sequence == expected)
            {
                if (p.Parts.Length + apdu.Payload.Length > MaxAnswerBytes) { _pending.TryRemove((from, apdu.InvokeId), out _); p.Answer.TrySetException(new BacnetDecodeException("The answer is too long")); return; }
                p.Parts.Write(apdu.Payload);
                p.Next++;
                p.Progress = true;
            }
            else if (apdu.Sequence != (byte)(expected - 1)) return;
            Send(from, new() { Type = PduType.SegmentAck, InvokeId = apdu.InvokeId, Sequence = apdu.Sequence, Window = 1 }, false);
            if (apdu.MoreFollows || apdu.Sequence != expected) return;
            _pending.TryRemove((from, apdu.InvokeId), out _);
            p.Answer.TrySetResult(apdu with { Segmented = false, MoreFollows = false, Payload = p.Parts.ToArray() });
        }
    }

    private void OnIAm(IAm iAm, BacnetAddress from)
    {
        var device = new DiscoveredDevice(iAm.Instance, from, iAm.MaxApdu, iAm.VendorId, DateTime.UtcNow);
        _claims.GetOrAdd(iAm.Instance, _ => new())[from] = device.LastSeenUtc;
        _devices[iAm.Instance] = device;
        DeviceSeen?.Invoke(device);
    }

    private void Send(BacnetAddress to, Apdu apdu, bool expectingReply) => Unicast.Send(_transport, to, apdu, expectingReply);

    /// <summary>Sends a global Who-Is broadcast. Answers arrive through <see cref="DeviceSeen"/>.</summary>
    public void SendWhoIs(uint? low = null, uint? high = null) => _transport.Broadcast(WhoIsFrame(low, high));

    /// <summary>Sends Who-Is straight to one address, for networks where broadcasts do not pass.</summary>
    public void SendWhoIs(IPEndPoint target, uint? low = null, uint? high = null) => _transport.Send(WhoIsFrame(low, high), target);

    /// <summary>Asks the whole network which device has an object with this exact name. Answers arrive through <see cref="ObjectFound"/>.</summary>
    public void SendWhoHas(string name) => _transport.Broadcast(new()
    {
        DestinationNetwork = Npdu.GlobalBroadcast, Payload = Apdu.Unconfirmed(UnconfirmedService.WhoHas, new BacnetWriter().Context(3, name).ToArray()).Encode(),
    });

    private static Npdu WhoIsFrame(uint? low, uint? high) => new()
    {
        DestinationNetwork = Npdu.GlobalBroadcast, Payload = Apdu.Unconfirmed(UnconfirmedService.WhoIs, new WhoIs(low, high).Encode()).Encode(),
    };

    public async Task<IReadOnlyCollection<DiscoveredDevice>> DiscoverAsync(TimeSpan listen, uint? low = null, uint? high = null, CancellationToken ct = default)
    {
        SendWhoIs(low, high);
        await Task.Delay(listen, ct);
        return Devices;
    }

    private async Task<Apdu> RequestAsync(BacnetAddress to, ConfirmedService service, byte[] payload, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var waiter = new Pending();
            byte invoke;
            var tries = 0;
            do
            {
                if (++tries > 256) throw new InvalidOperationException($"256 requests are already open to {to}");
                invoke = (byte)Interlocked.Increment(ref _invoke);
            }
            while (!_pending.TryAdd((to, invoke), waiter));
            try
            {
                Send(to, Apdu.Confirmed(invoke, service, payload), true);
                var answer = await AnswerOf(waiter, ct);
                return answer.Type switch
                {
                    PduType.Error => throw DecodeError(answer),
                    PduType.Reject => throw new BacnetErrorException((RejectReason)answer.Reason),
                    PduType.Abort => throw new BacnetErrorException((AbortReason)answer.Reason),
                    _ => answer,
                };
            }
            // A write is repeated only when no answer came back. Writing the same value twice is safe in BACnet.
            catch (TimeoutException) when (attempt < Retries) { }
            catch (TimeoutException) { throw new TimeoutException($"No answer from {to} after {attempt + 1} tries"); }
            finally { _pending.TryRemove(KeyValuePair.Create((to, invoke), waiter)); }
        }
    }

    /// <summary>Waits for the whole answer. While segments arrive, the clock starts again with each one.</summary>
    private async Task<Apdu> AnswerOf(Pending p, CancellationToken ct)
    {
        for (var quiet = 0; ;)
        {
            try { return await p.Answer.Task.WaitAsync(Timeout, ct); }
            catch (TimeoutException) when (p.Next > 0 && (p.Progress || ++quiet < QuietTimeoutsInAnswer))
            {
                if (p.Progress) quiet = 0;
                p.Progress = false;
            }
        }
    }

    private static BacnetErrorException DecodeError(Apdu answer)
    {
        var r = new BacnetReader(answer.Payload);
        return r.Value().Value is uint c && r.Value().Value is uint code ? new((ErrorClass)c, (ErrorCode)code) : new(ErrorClass.Services, ErrorCode.Other);
    }

    public async Task<List<BacnetValue>> ReadAsync(BacnetAddress to, ObjectId id, PropertyId property, uint? index = null, CancellationToken ct = default)
        => ReadPropertyRequest.DecodeAck((await RequestAsync(to, ConfirmedService.ReadProperty, new ReadPropertyRequest(id, property, index).Encode(), ct)).Payload);

    public async Task<List<ReadResult>> ReadManyAsync(BacnetAddress to, IEnumerable<ReadSpec> specs, CancellationToken ct = default)
        => ReadPropertyMultiple.DecodeAck((await RequestAsync(to, ConfirmedService.ReadPropertyMultiple, ReadPropertyMultiple.Encode(specs), ct)).Payload);

    /// <summary>Writes a value. A Null value relinquishes the given priority level.</summary>
    public Task WriteAsync(BacnetAddress to, ObjectId id, PropertyId property, BacnetValue value, byte? priority = null, CancellationToken ct = default)
        => WriteAsync(to, id, property, [value], priority, null, ct);

    /// <summary>Writes a whole list, or one item of an array when an index is given.</summary>
    public Task WriteAsync(BacnetAddress to, ObjectId id, PropertyId property, IReadOnlyList<BacnetValue> values, byte? priority, uint? index, CancellationToken ct = default)
        => RequestAsync(to, ConfirmedService.WriteProperty, new WritePropertyRequest(id, property, values, priority, index).Encode(), ct);

    // ---------- trend logs, alarms and device control ----------

    /// <summary>The newest records of a trend log, oldest first, and the number of records in the device.</summary>
    public async Task<(uint Total, List<LogRecord> Records)> ReadLogAsync(BacnetAddress to, ObjectId log, int newest, CancellationToken ct = default)
    {
        var total = (await ReadAsync(to, log, PropertyId.RecordCount, null, ct)) is [{ Value: uint n }, ..] ? n : 0;
        var records = new List<LogRecord>();
        var next = total > newest ? total - (uint)newest + 1 : 1;
        var ask = 100;
        while (next <= total)
        {
            ReadRangeAnswer answer;
            try { answer = ReadRangeAnswer.Decode((await RequestAsync(to, ConfirmedService.ReadRange, new ReadRangeRequest(log, PropertyId.LogBuffer, next, ask).Encode(), ct)).Payload); }
            catch (BacnetErrorException e) when (e.Abort is not null && ask > 1) { ask /= 2; continue; }
            if (answer.Records.Count == 0) break;
            records.AddRange(answer.Records);
            next += (uint)answer.Records.Count;
            if (answer.Last) break;
        }
        return (total, records);
    }

    /// <summary>All objects of a device that need attention. Older devices know only the short alarm summary.</summary>
    public async Task<List<EventSummary>> ReadEventsAsync(BacnetAddress to, CancellationToken ct = default)
    {
        const int limit = 2000;
        var all = new List<EventSummary>();
        try
        {
            while (all.Count < limit)
            {
                var (events, more) = EventInformation.Decode((await RequestAsync(to, ConfirmedService.GetEventInformation, EventInformation.EncodeRequest(all.Count == 0 ? null : all[^1].Object), ct)).Payload);
                all.AddRange(events);
                if (!more || events.Count == 0) break;
            }
            return all;
        }
        catch (BacnetErrorException) when (all.Count == 0) { return EventInformation.DecodeAlarms((await RequestAsync(to, ConfirmedService.GetAlarmSummary, [], ct)).Payload); }
    }

    public Task AcknowledgeAsync(BacnetAddress to, AcknowledgeAlarmRequest request, CancellationToken ct = default) => RequestAsync(to, ConfirmedService.AcknowledgeAlarm, request.Encode(), ct);

    public Task RestartAsync(BacnetAddress to, bool warm, string? password = null, CancellationToken ct = default)
    {
        var w = new BacnetWriter().Context(0, warm ? 1u : 0u);
        if (!string.IsNullOrEmpty(password)) w.Context(1, password);
        return RequestAsync(to, ConfirmedService.ReinitializeDevice, w.ToArray(), ct);
    }

    /// <summary>Tells a device to be quiet for some minutes, or to speak again.</summary>
    public Task SetCommunicationAsync(BacnetAddress to, bool on, ushort minutes, string? password = null, CancellationToken ct = default)
    {
        var w = new BacnetWriter();
        if (!on) w.Context(0, (uint)minutes);
        w.Context(1, on ? 0u : 1u);
        if (!string.IsNullOrEmpty(password)) w.Context(2, password);
        return RequestAsync(to, ConfirmedService.DeviceCommunicationControl, w.ToArray(), ct);
    }

    /// <summary>Sends the date and time to one device. BACnet has no answer to this message.</summary>
    public void SetClock(BacnetAddress to, DateTime local) => Send(to, Apdu.Unconfirmed(UnconfirmedService.TimeSynchronization, new BacnetWriter().DateTime(local).ToArray()), false);

    public Task SubscribeCovAsync(BacnetAddress to, ObjectId id, uint processId, bool confirmed, uint lifetimeSeconds, CancellationToken ct = default)
        => RequestAsync(to, ConfirmedService.SubscribeCov, new SubscribeCovRequest(processId, id, confirmed, lifetimeSeconds).Encode(), ct);

    public Task UnsubscribeCovAsync(BacnetAddress to, ObjectId id, uint processId, CancellationToken ct = default)
        => RequestAsync(to, ConfirmedService.SubscribeCov, new SubscribeCovRequest(processId, id, null, null).Encode(), ct);

    /// <summary>Reads the object list. Falls back to one entry at a time when the list does not fit in one packet.</summary>
    public async Task<List<ObjectId>> ReadObjectListAsync(DiscoveredDevice device, CancellationToken ct = default)
    {
        var id = new ObjectId(ObjectType.Device, device.Instance);
        try { return Identifiers(await ReadAsync(device.Address, id, PropertyId.ObjectList, null, ct)); }
        catch (BacnetErrorException e) when (e.Abort is not null)
        {
            var count = (await ReadAsync(device.Address, id, PropertyId.ObjectList, 0, ct))[0].Value is uint n ? n : 0;
            var list = new List<ObjectId>();
            foreach (var part in Enumerable.Range(1, (int)Math.Min(count, ObjectId.MaxInstance)).Select(i => (uint)i).Chunk(ListItemsPerRequest)) list.AddRange(await ReadListItemsAsync(device.Address, id, part, ct));
            return list;
        }
    }

    private async Task<List<ObjectId>> ReadListItemsAsync(BacnetAddress to, ObjectId device, uint[] items, CancellationToken ct)
    {
        try
        {
            var answer = await ReadManyAsync(to, [new(device, [.. items.Select(i => new PropertyReference(PropertyId.ObjectList, i))])], ct);
            var ids = Identifiers(answer.SelectMany(a => a.Properties).SelectMany(p => p.Values ?? []));
            if (ids.Count == items.Length) return ids;
        }
        catch (BacnetErrorException) { /* this controller answers only one question at a time */ }
        var one = new List<ObjectId>();
        foreach (var i in items) one.AddRange(Identifiers(await ReadAsync(to, device, PropertyId.ObjectList, i, ct)));
        return one;
    }

    private static List<ObjectId> Identifiers(IEnumerable<BacnetValue> values) => [.. values.Select(v => v.Value).OfType<ObjectId>()];

    private static readonly PropertyReference[] SummaryProperties =
        [new(PropertyId.ObjectName), new(PropertyId.Description), new(PropertyId.PresentValue), new(PropertyId.Units), new(PropertyId.StatusFlags), new(PropertyId.RelinquishDefault),
         new(PropertyId.ActiveText), new(PropertyId.InactiveText)];

    /// <summary>Name, value, units and alarm state of every object except the device object.</summary>
    /// <param name="progress">Number of objects read, and number of objects in the device.</param>
    public async Task<List<ObjectSummary>> ReadSummariesAsync(DiscoveredDevice device, CancellationToken ct = default, Action<int, int>? progress = null)
    {
        var ids = (await ReadObjectListAsync(device, ct)).Where(o => o.Type != ObjectType.Device).ToList();
        var summaries = new List<ObjectSummary>();
        // Each object needs about 30 bytes in the request, and small controllers accept only short requests.
        var size = Math.Clamp(((int)device.MaxApdu - 20) / 30, 1, ObjectsPerRequest);
        for (var at = 0; at < ids.Count;)
        {
            progress?.Invoke(summaries.Count, ids.Count);
            var chunk = ids.Skip(at).Take(size).ToArray();
            List<ReadResult> answer;
            try { answer = await ReadManyAsync(device.Address, chunk.Select(id => new ReadSpec(id, SummaryProperties)), ct); }
            // The answer was too long. All later questions are shorter too, because the objects of one device are alike.
            catch (BacnetErrorException e) when (e.Abort is not null && size > 1) { size /= 2; continue; }
            catch (BacnetErrorException) { answer = await ReadWithFallbackAsync(device.Address, chunk, SummaryProperties, ct); }
            at += chunk.Length;
            foreach (var r in answer)
            {
                var value = r.First(PropertyId.PresentValue);
                var flags = r.First(PropertyId.StatusFlags)?.Value as bool[];
                summaries.Add(new(r.Object, r.First(PropertyId.ObjectName)?.ToString() ?? r.Object.ToString(), r.First(PropertyId.Description)?.ToString() ?? "",
                    value?.AsDouble(), value?.ToString() ?? "", r.First(PropertyId.Units)?.Value as uint?,
                    flags is [true, ..], r.First(PropertyId.RelinquishDefault) is not null,
                    r.First(PropertyId.ActiveText)?.ToString(), r.First(PropertyId.InactiveText)?.ToString(),
                    flags is [_, true, ..], flags is [_, _, true, ..], flags is [_, _, _, true, ..]));
            }
        }
        progress?.Invoke(ids.Count, ids.Count);
        return summaries;
    }

    /// <summary>Only present value and status flags, for repeated updates. Asks for fewer objects at a time when the answer does not fit.</summary>
    public async Task<List<ReadResult>> ReadValuesAsync(BacnetAddress to, ObjectId[] ids, CancellationToken ct = default)
    {
        var results = new List<ReadResult>();
        foreach (var chunk in ids.Chunk(ObjectsPerRequest * 2)) results.AddRange(await ReadWithFallbackAsync(to, chunk, ValueProperties, ct));
        return results;
    }

    private static readonly PropertyReference[] ValueProperties = [new(PropertyId.PresentValue), new(PropertyId.StatusFlags)];

    private async Task<List<ReadResult>> ReadWithFallbackAsync(BacnetAddress to, ObjectId[] ids, PropertyReference[] properties, CancellationToken ct)
    {
        try { return await ReadManyAsync(to, ids.Select(id => new ReadSpec(id, properties)), ct); }
        catch (BacnetErrorException e) when (e.Abort is not null && ids.Length > 1)
        {
            var half = ids.Length / 2;
            return [.. await ReadWithFallbackAsync(to, ids[..half], properties, ct), .. await ReadWithFallbackAsync(to, ids[half..], properties, ct)];
        }
        catch (BacnetErrorException)
        {
            // Small controllers may not support ReadPropertyMultiple at all.
            var results = new List<ReadResult>();
            foreach (var id in ids) results.Add(new(id, await ReadOneByOneAsync(to, id, properties, ct)));
            return results;
        }
    }

    private async Task<List<PropertyResult>> ReadOneByOneAsync(BacnetAddress to, ObjectId id, IEnumerable<PropertyReference> properties, CancellationToken ct)
    {
        var results = new List<PropertyResult>();
        foreach (var p in properties)
        {
            try { results.Add(new(p.Property, p.Index, await ReadAsync(to, id, p.Property, p.Index, ct), null)); }
            catch (BacnetErrorException e) { results.Add(new(p.Property, p.Index, null, (e.Class, e.Code))); }
        }
        return results;
    }

    /// <summary>Every property the object reports, including the priority array.</summary>
    public async Task<List<PropertyResult>> ReadAllAsync(BacnetAddress to, ObjectId id, CancellationToken ct = default)
    {
        try { return (await ReadManyAsync(to, [new(id, [new(PropertyId.All)])], ct))[0].Properties; }
        catch (BacnetErrorException) { return await ReadOneByOneAsync(to, id, SummaryProperties.Append(new(PropertyId.PriorityArray)), ct); }
    }

    /// <summary>The 16 command levels, highest priority first. Null means the level is free.</summary>
    public async Task<double?[]> ReadPriorityArrayAsync(BacnetAddress to, ObjectId id, CancellationToken ct = default)
        => [.. (await ReadAsync(to, id, PropertyId.PriorityArray, null, ct)).Select(v => v.AsDouble())];

    /// <summary>First occupied level for each readable array. A free array has a null winner.</summary>
    public async Task<Dictionary<ObjectId, byte?>> ReadActivePrioritiesAsync(BacnetAddress to, IEnumerable<ObjectId> ids, CancellationToken ct = default)
    {
        var result = new Dictionary<ObjectId, byte?>();
        foreach (var chunk in ids.Chunk(ObjectsPerRequest))
        {
            var rows = await ReadWithFallbackAsync(to, chunk, [new(PropertyId.PriorityArray)], ct);
            foreach (var row in rows)
                if (row.Properties.Find(p => p.Property == PropertyId.PriorityArray)?.Values is { Count: 16 } levels)
                    result[row.Object] = WinningLevel(levels);
        }
        return result;
    }

    public static byte? WinningLevel(List<BacnetValue> levels) =>
        levels.Count == 16 && levels.FindIndex(v => !v.IsNull) is >= 0 and var index ? (byte)(index + 1) : null;

    public void Dispose()
    {
        _transport.NpduReceived -= OnNpdu;
        foreach (var waiter in _pending.Values) waiter.Answer.TrySetCanceled();
    }
}
