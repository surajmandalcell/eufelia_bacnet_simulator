using System.Collections;
using System.Collections.Concurrent;
using Eufelia.Core.Protocol;

namespace Eufelia.Core.Device;

/// <summary>A BACnet device: a device object, its analog and binary points, and its schedules, calendars and trend logs.</summary>
public sealed class BacnetDevice
{
    /// <summary>Vendor 555 is the number ASHRAE keeps for examples and tests. Replace it when a real vendor ID is assigned.</summary>
    public const uint VendorId = 555;
    private const uint SegmentsSent = 1, SegmentationNone = 3;

    private static readonly ConfirmedService[] Confirmed =
        [ConfirmedService.AcknowledgeAlarm, ConfirmedService.GetAlarmSummary, ConfirmedService.SubscribeCov, ConfirmedService.ReadProperty, ConfirmedService.ReadPropertyMultiple, ConfirmedService.WriteProperty,
         ConfirmedService.DeviceCommunicationControl, ConfirmedService.ReinitializeDevice];

    private static readonly PropertyId[] DeviceProperties =
    [
        PropertyId.ObjectIdentifier, PropertyId.ObjectName, PropertyId.ObjectType, PropertyId.SystemStatus, PropertyId.VendorName,
        PropertyId.VendorIdentifier, PropertyId.ModelName, PropertyId.FirmwareRevision, PropertyId.ApplicationSoftwareVersion,
        PropertyId.Location, PropertyId.Description, PropertyId.ProtocolVersion, PropertyId.ProtocolRevision,
        PropertyId.ProtocolServicesSupported, PropertyId.ProtocolObjectTypesSupported, PropertyId.ObjectList,
        PropertyId.MaxApduLengthAccepted, PropertyId.SegmentationSupported, PropertyId.ApduTimeout,
        PropertyId.NumberOfApduRetries, PropertyId.DeviceAddressBinding, PropertyId.DatabaseRevision,
    ];

    private readonly ConcurrentDictionary<ObjectId, BacnetObject> _objects = new(1, 16);
    private readonly ConcurrentDictionary<string, BacnetObject> _names = new(1, 16, StringComparer.Ordinal);
    private readonly Lock _add = new();
    private readonly ObjectList _ordered = new();
    internal event Action? ObjectAdded;

    // Only Add writes. Publish the count last so readers always see an initialized prefix,
    // even while the backing array grows. Each enumeration keeps its original length.
    private sealed class ObjectList : IReadOnlyList<BacnetObject>
    {
        private BacnetObject[] _items = [];
        private volatile int _count;
        public int Count => _count;
        public BacnetObject this[int index] => (uint)index < (uint)Count
            ? _items[index] : throw new ArgumentOutOfRangeException(nameof(index));

        public void Append(BacnetObject item)
        {
            int n = Count;
            if (n == _items.Length) Array.Resize(ref _items, Math.Max(4, n * 2));
            _items[n] = item;
            _count = n + 1;
        }

        public IEnumerator<BacnetObject> GetEnumerator()
        {
            var n = Count;
            var items = _items;
            for (var i = 0; i < n; i++) yield return items[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private readonly ConcurrentDictionary<ObjectId, RecordObject> _records = new(1, 4);

    public uint Instance { get; }
    public string Name { get; }
    public string Model { get; init; } = "Eufelia Virtual Controller";
    public string Location { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>The largest answer this device sends in one packet. Small controllers use 480 bytes.</summary>
    public int MaxApdu { get; init; } = Apdu.MaxLength;
    /// <summary>The device can split an answer that does not fit in one packet.</summary>
    public bool SendsSegments { get; init; }
    /// <summary>Clients read the object list again when this number changes.</summary>
    public uint DatabaseRevision { get; set; } = 1;
    public IReadOnlyList<BacnetObject> Objects => _ordered;
    public IReadOnlyCollection<RecordObject> Records => [.. _records.Values];
    /// <summary>Everything in the object list, except the device itself. Records come last, in a fixed order.</summary>
    public IEnumerable<ObjectId> ObjectIds => _ordered.Select(o => o.Id).Concat(RecordIds);
    private IEnumerable<ObjectId> RecordIds => _records.Keys.OrderBy(id => id.Type).ThenBy(id => id.Instance);

    public int ObjectCount => _ordered.Count;

    /// <summary>Points in registration order, excluding the device object. Offsets start at zero.</summary>
    public IReadOnlyList<BacnetObject> GetObjectsPage(int offset, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var length = Math.Min(limit, ObjectCount - offset);
        if (length <= 0) return [];
        var page = new BacnetObject[length];
        for (var i = 0; i < length; i++) page[i] = _ordered[offset + i];
        return page;
    }
    public ObjectId Id => new(ObjectType.Device, Instance);

    public BacnetDevice(uint instance, string name) => (Instance, Name) = (instance, name);

    public BacnetObject Add(BacnetObject o)
    {
        lock (_add)
        {
            if (!_objects.TryAdd(o.Id, o)) throw new ArgumentException($"Duplicate object {o.Id}", nameof(o));
            _names.TryAdd(o.Name, o); // Who-Has returns the first match for duplicate names.
            _ordered.Append(o);
            ObjectAdded?.Invoke();
        }
        return o;
    }

    public T Add<T>(T record) where T : RecordObject
    {
        if (!_records.TryAdd(record.Id, record)) throw new ArgumentException($"Duplicate object {record.Id}", nameof(record));
        return record;
    }

    public BacnetObject? Find(ObjectId id) => _objects.GetValueOrDefault(id);
    public BacnetObject? FindByName(string name) => _names.GetValueOrDefault(name);
    public RecordObject? Record(ObjectId id) => _records.GetValueOrDefault(id);

    /// <summary>The number and name of an object, by its exact name.</summary>
    public (ObjectId Id, string Name)? FindAnyByName(string name)
        => FindByName(name) is { } point ? (point.Id, name) : _records.Values.FirstOrDefault(r => r.Name == name) is { } record ? (record.Id, name) : null;

    public string? NameOf(ObjectId id) => Find(id)?.Name ?? Record(id)?.Name;

    public IAm IAm => new(Instance, (uint)MaxApdu, SendsSegments ? SegmentsSent : SegmentationNone, VendorId);

    private ObjectId Resolve(ObjectId id) => id is { Type: ObjectType.Device, Instance: ObjectId.MaxInstance } ? Id : id; // wildcard

    public List<BacnetValue> Read(ObjectId id, PropertyId property, uint? index)
    {
        id = Resolve(id);
        if (id == Id) return ReadDevice(property, index);
        if (Record(id) is { } record) return record.Read(property, index);
        var o = Find(id) ?? throw new BacnetErrorException(ErrorClass.Object, ErrorCode.UnknownObject);
        return o.Read(property, index);
    }

    public ReadResult ReadMany(ReadSpec spec)
    {
        var id = Resolve(spec.Object);
        var results = new List<PropertyResult>();
        foreach (var reference in spec.Properties)
        {
            IEnumerable<PropertyReference> expanded = [reference];
            if (reference.Property is PropertyId.All or PropertyId.Required or PropertyId.Optional)
            {
                IReadOnlyList<PropertyId>? list = id == Id ? DeviceProperties : Find(id)?.PropertyList() ?? Record(id)?.PropertyList();
                if (list is not null) expanded = list.Where(p => reference.Property == PropertyId.All || IsOptional(p) == (reference.Property == PropertyId.Optional)).Select(p => new PropertyReference(p));
            }
            foreach (var p in expanded)
            {
                try { results.Add(new(p.Property, p.Index, Read(id, p.Property, p.Index), null)); }
                catch (BacnetErrorException e) { results.Add(new(p.Property, p.Index, null, (e.Class, e.Code))); }
            }
        }
        return new(id, results);
    }

    private static bool IsOptional(PropertyId p) => p is PropertyId.Description or PropertyId.Location or PropertyId.Reliability
        or PropertyId.ActiveText or PropertyId.InactiveText or PropertyId.MinPresValue or PropertyId.MaxPresValue or PropertyId.CovIncrement;

    private List<BacnetValue> ReadDevice(PropertyId property, uint? index)
    {
        if (property == PropertyId.ObjectList)
        {
            var count = (uint)(_ordered.Count + _records.Count) + 1;
            return index switch
            {
                null => [BacnetValue.Object(Id), .. ObjectIds.Select(BacnetValue.Object)],
                0 => [BacnetValue.Unsigned(count)],
                1 => [BacnetValue.Object(Id)],
                var i when i <= count => [BacnetValue.Object(i - 2 < _ordered.Count ? _ordered[(int)i - 2].Id : RecordIds.ElementAt((int)i - 2 - _ordered.Count))],
                _ => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.InvalidArrayIndex),
            };
        }
        if (!DeviceProperties.Contains(property)) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.UnknownProperty);
        if (index is not null) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.PropertyIsNotAnArray);
        if (property == PropertyId.DeviceAddressBinding) return [];
        return
        [
            property switch
            {
                PropertyId.ObjectIdentifier => BacnetValue.Object(Id),
                PropertyId.ObjectName => BacnetValue.Text(Name),
                PropertyId.ObjectType => BacnetValue.Enum((uint)ObjectType.Device),
                PropertyId.SystemStatus => BacnetValue.Enum(0),
                PropertyId.VendorName => BacnetValue.Text("Eufelia virtual device"),
                PropertyId.VendorIdentifier => BacnetValue.Unsigned(VendorId),
                PropertyId.ModelName => BacnetValue.Text(Model),
                PropertyId.FirmwareRevision or PropertyId.ApplicationSoftwareVersion => BacnetValue.Text("0.1.0"),
                PropertyId.Location => BacnetValue.Text(Location),
                PropertyId.Description => BacnetValue.Text(Description),
                PropertyId.ProtocolVersion => BacnetValue.Unsigned(1),
                PropertyId.ProtocolRevision => BacnetValue.Unsigned(14),
                PropertyId.ProtocolServicesSupported => Services(),
                PropertyId.ProtocolObjectTypesSupported => ObjectTypes(),
                PropertyId.MaxApduLengthAccepted => BacnetValue.Unsigned((uint)MaxApdu),
                PropertyId.SegmentationSupported => BacnetValue.Enum(SendsSegments ? SegmentsSent : SegmentationNone),
                PropertyId.ApduTimeout => BacnetValue.Unsigned(3000),
                PropertyId.NumberOfApduRetries => BacnetValue.Unsigned(3),
                PropertyId.DatabaseRevision => BacnetValue.Unsigned(DatabaseRevision),
                _ => throw new BacnetErrorException(ErrorClass.Property, ErrorCode.UnknownProperty),
            },
        ];
    }

    private static BacnetValue Services()
    {
        var bits = new bool[40];
        foreach (var s in Confirmed) bits[(int)s] = true;
        bits[33] = true; // who-has
        bits[34] = true; // who-is
        bits[35] = true; // read-range
        bits[39] = true; // get-event-information
        return BacnetValue.Bits(bits);
    }

    private static BacnetValue ObjectTypes()
    {
        var bits = new bool[55];
        for (var i = 0; i <= 5; i++) bits[i] = true;
        foreach (var t in new[] { ObjectType.Calendar, ObjectType.Device, ObjectType.Schedule, ObjectType.TrendLog }) bits[(int)t] = true;
        return BacnetValue.Bits(bits);
    }

    public void Write(WritePropertyRequest request)
    {
        var id = Resolve(request.Object);
        if (id == Id) throw new BacnetErrorException(ErrorClass.Property, ErrorCode.WriteAccessDenied);
        if (Record(id) is { } record) { record.Write(request); return; }
        var o = Find(id) ?? throw new BacnetErrorException(ErrorClass.Object, ErrorCode.UnknownObject);
        o.Write(request);
    }
}
