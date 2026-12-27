using System.Buffers.Binary;
using System.Text;

namespace Eufelia.Core.Protocol;

/// <summary>Decoded BACnet tag metadata and payload length.</summary>
public readonly record struct TagHeader(byte Number, bool Context, bool Opening, bool Closing, uint Length);

/// <summary>Bounds-checked decoder. Every overrun throws <see cref="BacnetDecodeException"/>, never an index error.</summary>
public sealed class BacnetReader(ReadOnlyMemory<byte> data)
{
    private const int MaxNesting = 16;

    public int Position { get; private set; }
    public int Remaining => data.Length - Position;
    public bool AtEnd => Remaining == 0;

    public ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > Remaining) throw new BacnetDecodeException($"Truncated: need {count} bytes at offset {Position}, have {Remaining}");
        var span = data.Span.Slice(Position, count);
        Position += count;
        return span;
    }

    public byte Byte() => Take(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public byte[] Rest() => Take(Remaining).ToArray();

    public TagHeader Tag()
    {
        var lead = Byte();
        var number = (byte)(lead >> 4);
        if (number == 15) number = Byte();
        var context = (lead & 0x08) != 0;
        var lvt = lead & 0x07;
        if (context && lvt == 6) return new(number, true, true, false, 0);
        if (context && lvt == 7) return new(number, true, false, true, 0);
        if (lvt > 5) throw new BacnetDecodeException($"Invalid tag 0x{lead:X2} at offset {Position - 1}");
        uint length = (uint)lvt;
        if (lvt == 5)
        {
            length = Byte();
            if (length == 254) length = U16();
            else if (length == 255) length = U32();
        }
        return new(number, context, false, false, length);
    }

    public TagHeader Peek()
    {
        var saved = Position;
        var tag = Tag();
        Position = saved;
        return tag;
    }

    public bool NextIsContext(byte number) => !AtEnd && Peek() is { Context: true, Opening: false, Closing: false } t && t.Number == number;
    public bool NextIsOpening(byte number) => !AtEnd && Peek() is { Opening: true } t && t.Number == number;
    public bool NextIsClosing(byte number) => !AtEnd && Peek() is { Closing: true } t && t.Number == number;

    public void Open(byte number)
    {
        if (Tag() is not { Opening: true } t || t.Number != number) throw new BacnetDecodeException($"Expected opening tag {number}");
    }

    public void Close(byte number)
    {
        if (Tag() is not { Closing: true } t || t.Number != number) throw new BacnetDecodeException($"Expected closing tag {number}");
    }

    private uint UnsignedBody(uint length)
    {
        if (length is 0 or > 4) throw new BacnetDecodeException($"Unsupported integer length {length}");
        uint v = 0;
        foreach (var b in Take((int)length)) v = (v << 8) | b;
        return v;
    }

    private TagHeader ContextTag(byte number)
    {
        var t = Tag();
        if (!t.Context || t.Opening || t.Closing || t.Number != number) throw new BacnetDecodeException($"Expected context tag {number}");
        return t;
    }

    public uint ContextUnsigned(byte number) => UnsignedBody(ContextTag(number).Length);
    public bool ContextBool(byte number) => UnsignedBody(ContextTag(number).Length) != 0;

    public ObjectId ContextObjectId(byte number)
        => ContextTag(number).Length == 4 ? ObjectId.Decode(U32()) : throw new BacnetDecodeException("Object identifier must be 4 bytes");

    /// <summary>The bytes of a context-tagged primitive, without its tag.</summary>
    public byte[] ContextBytes(byte number) => Take(checked((int)Math.Min(ContextTag(number).Length, int.MaxValue))).ToArray();

    public bool[] ContextBits(byte number) => Bits(ContextBytes(number));

    private static bool[] Bits(ReadOnlySpan<byte> body)
    {
        var count = body.Length == 0 || body[0] > 7 ? -1 : (body.Length - 1) * 8 - body[0];
        if (count < 0) throw new BacnetDecodeException("Invalid bit string");
        var bits = new bool[count];
        for (var i = 0; i < count; i++) bits[i] = (body[1 + i / 8] & (0x80 >> (i % 8))) != 0;
        return bits;
    }

    public string ContextText(byte number) => TextBody(ContextTag(number).Length);

    private string TextBody(uint length)
    {
        if (length == 0) return "";
        var bytes = Take(checked((int)Math.Min(length, int.MaxValue)));
        return bytes[0] switch
        {
            0 => Encoding.UTF8.GetString(bytes[1..]),
            4 => Encoding.BigEndianUnicode.GetString(bytes[1..]),
            5 => Encoding.Latin1.GetString(bytes[1..]),
            _ => Encoding.ASCII.GetString(bytes[1..]),
        };
    }

    /// <summary>Reads one application-tagged value. Constructed data is returned as a raw value.</summary>
    public BacnetValue Value()
    {
        var start = Position;
        var t = Tag();
        if (t.Closing) throw new BacnetDecodeException("Unexpected closing tag");
        if (t.Context)
        {
            if (t.Opening) SkipConstructed(t.Number, 0);
            else Take(checked((int)Math.Min(t.Length, int.MaxValue)));
            return new(BacnetTag.Raw, data.Span[start..Position].ToArray());
        }
        var length = (int)Math.Min(t.Length, int.MaxValue);
        switch ((BacnetTag)t.Number)
        {
            case BacnetTag.Null: return BacnetValue.Null;
            case BacnetTag.Boolean: return BacnetValue.Bool(t.Length != 0);
            case BacnetTag.Unsigned: return length > 4 ? new(BacnetTag.OctetString, Take(length).ToArray()) : BacnetValue.Unsigned(UnsignedBody(t.Length));
            case BacnetTag.Enumerated: return BacnetValue.Enum(UnsignedBody(t.Length));
            case BacnetTag.Signed:
                var raw = UnsignedBody(t.Length);
                var shift = 32 - length * 8;
                return new(BacnetTag.Signed, (int)(raw << shift) >> shift);
            case BacnetTag.Real:
                if (length != 4) throw new BacnetDecodeException("Real must be 4 bytes");
                return new(BacnetTag.Real, BinaryPrimitives.ReadSingleBigEndian(Take(4)));
            case BacnetTag.Double:
                if (length != 8) throw new BacnetDecodeException("Double must be 8 bytes");
                return new(BacnetTag.Double, BinaryPrimitives.ReadDoubleBigEndian(Take(8)));
            case BacnetTag.CharacterString: return BacnetValue.Text(TextBody(t.Length));
            case BacnetTag.BitString:
                return new(BacnetTag.BitString, Bits(Take(length)));
            case BacnetTag.ObjectId:
                if (length != 4) throw new BacnetDecodeException("Object identifier must be 4 bytes");
                return BacnetValue.Object(ObjectId.Decode(U32()));
            case BacnetTag.OctetString: return new(BacnetTag.OctetString, Take(length).ToArray());
            case BacnetTag.Date: return new(BacnetTag.Date, Take(length).ToArray());
            case BacnetTag.Time: return new(BacnetTag.Time, Take(length).ToArray());
            default: throw new BacnetDecodeException($"Unknown application tag {t.Number}");
        }
    }

    private void SkipConstructed(byte number, int depth)
    {
        if (depth > MaxNesting) throw new BacnetDecodeException("Constructed data is nested too deeply");
        while (true)
        {
            var t = Tag();
            if (t.Closing)
            {
                if (t.Number != number) throw new BacnetDecodeException("Mismatched closing tag");
                return;
            }
            if (t.Opening) SkipConstructed(t.Number, depth + 1);
            else if (t.Context || t.Number != (byte)BacnetTag.Boolean) Take(checked((int)Math.Min(t.Length, int.MaxValue)));
        }
    }

    /// <summary>Reads values up to and including the closing tag.</summary>
    public List<BacnetValue> ValuesUntilClose(byte number)
    {
        var values = new List<BacnetValue>();
        while (!NextIsClosing(number)) values.Add(Value());
        Close(number);
        return values;
    }
}
