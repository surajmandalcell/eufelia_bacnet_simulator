using System.Globalization;

namespace Eufelia.Core.Protocol;

/// <summary>Combines an object type with its 22-bit instance number.</summary>
public readonly record struct ObjectId(ObjectType Type, uint Instance)
{
    public const uint MaxInstance = 0x3FFFFF;

    public uint Encoded => ((uint)Type << 22) | (Instance & MaxInstance);

    public static ObjectId Decode(uint raw) => new((ObjectType)(raw >> 22), raw & MaxInstance);

    /// <summary>Text form used in URLs and the UI, for example <c>AnalogInput:3</c>.</summary>
    public override string ToString() => $"{Type}:{Instance}";

    public static bool TryParse(string? text, out ObjectId id)
    {
        id = default;
        var parts = text?.Split(':');
        if (parts is not { Length: 2 } || !uint.TryParse(parts[1], out var instance) || instance > MaxInstance) return false;
        if (!Enum.TryParse<ObjectType>(parts[0], true, out var type) || (ushort)type > 1023) return false;
        id = new ObjectId(type, instance);
        return true;
    }
}

/// <summary>Application tags identifying BACnet value types.</summary>
public enum BacnetTag : byte
{
    Null = 0, Boolean = 1, Unsigned = 2, Signed = 3, Real = 4, Double = 5, OctetString = 6, CharacterString = 7,
    BitString = 8, Enumerated = 9, Date = 10, Time = 11, ObjectId = 12,
    /// <summary>Constructed or context-tagged data that is kept as raw bytes.</summary>
    Raw = 255,
}

/// <summary>A typed application value and its BACnet tag.</summary>
public readonly record struct BacnetValue(BacnetTag Tag, object? Value)
{
    public static readonly BacnetValue Null = new(BacnetTag.Null, null);
    public static BacnetValue Bool(bool v) => new(BacnetTag.Boolean, v);
    public static BacnetValue Unsigned(uint v) => new(BacnetTag.Unsigned, v);
    public static BacnetValue Real(double v) => new(BacnetTag.Real, (float)v);
    public static BacnetValue Text(string v) => new(BacnetTag.CharacterString, v);
    public static BacnetValue Enum(uint v) => new(BacnetTag.Enumerated, v);
    public static BacnetValue Bits(params bool[] v) => new(BacnetTag.BitString, v);
    public static BacnetValue Object(ObjectId v) => new(BacnetTag.ObjectId, v);

    public bool IsNull => Tag == BacnetTag.Null;

    /// <summary>Numeric view of the value, or null when it is not a number.</summary>
    public double? AsDouble() => Value switch
    {
        float f => f,
        double d => d,
        uint u => u,
        int i => i,
        bool b => b ? 1 : 0,
        _ => null,
    };

    public override string ToString() => Value switch
    {
        null => "Null",
        bool[] bits => string.Concat(bits.Select(b => b ? '1' : '0')),
        byte[] bytes => Convert.ToHexString(bytes),
        float f => f.ToString("0.###", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        var other => other.ToString() ?? "",
    };
}
