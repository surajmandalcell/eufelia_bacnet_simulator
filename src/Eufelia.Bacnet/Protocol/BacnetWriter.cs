using System.Buffers.Binary;
using System.Text;

namespace Eufelia.Core.Protocol;

/// <summary>Encodes BACnet primitive data and tags (ASHRAE 135 clause 20.2).</summary>
public sealed class BacnetWriter
{
    private byte[] _buffer = new byte[256];

    public int Length { get; private set; }

    public byte[] ToArray() => _buffer.AsSpan(0, Length).ToArray();

    private Span<byte> Reserve(int count)
    {
        if (Length + count > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + count));
        var span = _buffer.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public BacnetWriter Byte(byte v) { Reserve(1)[0] = v; return this; }
    public BacnetWriter U16(ushort v) { BinaryPrimitives.WriteUInt16BigEndian(Reserve(2), v); return this; }
    public BacnetWriter U32(uint v) { BinaryPrimitives.WriteUInt32BigEndian(Reserve(4), v); return this; }
    public BacnetWriter Bytes(ReadOnlySpan<byte> v) { v.CopyTo(Reserve(v.Length)); return this; }

    private void Tag(byte number, bool context, uint length)
    {
        var lead = (byte)((number < 15 ? number << 4 : 0xF0) | (context ? 0x08 : 0) | (length < 5 ? (int)length : 5));
        Byte(lead);
        if (number >= 15) Byte(number);
        if (length < 5) return;
        if (length < 254) Byte((byte)length);
        else if (length <= ushort.MaxValue) Byte(254).U16((ushort)length);
        else Byte(255).U32(length);
    }

    private BacnetWriter Bracket(byte number, int marker)
    {
        Byte((byte)((number < 15 ? number << 4 : 0xF0) | 0x08 | marker));
        return number >= 15 ? Byte(number) : this;
    }

    public BacnetWriter Open(byte number) => Bracket(number, 6);
    public BacnetWriter Close(byte number) => Bracket(number, 7);

    private static int UnsignedLength(uint v) => v switch { < 0x100 => 1, < 0x10000 => 2, < 0x1000000 => 3, _ => 4 };

    private BacnetWriter Minimal(uint v, int length)
    {
        for (var shift = (length - 1) * 8; shift >= 0; shift -= 8) Byte((byte)(v >> shift));
        return this;
    }

    public BacnetWriter Context(byte number, uint v)
    {
        var length = UnsignedLength(v);
        Tag(number, true, (uint)length);
        return Minimal(v, length);
    }

    public BacnetWriter Context(byte number, bool v) { Tag(number, true, 1); return Byte(v ? (byte)1 : (byte)0); }

    public BacnetWriter Context(byte number, ObjectId id) { Tag(number, true, 4); return U32(id.Encoded); }

    public BacnetWriter Context(byte number, string v) { TextBody(number, true, v); return this; }

    /// <summary>Writes a context-tagged primitive from its raw bytes.</summary>
    public BacnetWriter ContextBytes(byte number, ReadOnlySpan<byte> v) { Tag(number, true, (uint)v.Length); return Bytes(v); }

    public BacnetWriter ContextBits(byte number, params ReadOnlySpan<bool> bits) => ContextBytes(number, Pack(bits));

    private static byte[] Pack(ReadOnlySpan<bool> bits)
    {
        var packed = new byte[1 + (bits.Length + 7) / 8];
        packed[0] = (byte)((packed.Length - 1) * 8 - bits.Length);
        for (var i = 0; i < bits.Length; i++) if (bits[i]) packed[1 + i / 8] |= (byte)(0x80 >> (i % 8));
        return packed;
    }

    private void TextBody(byte number, bool context, string v)
    {
        var utf8 = Encoding.UTF8.GetBytes(v);
        Tag(number, context, (uint)utf8.Length + 1);
        Byte(0).Bytes(utf8); // character set 0 = UTF-8
    }

    /// <summary>Writes one application-tagged value.</summary>
    public BacnetWriter Value(BacnetValue value)
    {
        var tag = (byte)value.Tag;
        switch (value.Tag)
        {
            case BacnetTag.Null: Tag(tag, false, 0); break;
            case BacnetTag.Boolean: Tag(tag, false, (bool)value.Value! ? 1u : 0u); break;
            case BacnetTag.Unsigned:
            case BacnetTag.Enumerated:
                var u = (uint)value.Value!;
                var length = UnsignedLength(u);
                Tag(tag, false, (uint)length);
                Minimal(u, length);
                break;
            case BacnetTag.Signed:
                var s = (int)value.Value!;
                var size = s is >= sbyte.MinValue and <= sbyte.MaxValue ? 1 : s is >= short.MinValue and <= short.MaxValue ? 2 : 4;
                Tag(tag, false, (uint)size);
                Minimal((uint)s, size);
                break;
            case BacnetTag.Real:
                Tag(tag, false, 4);
                BinaryPrimitives.WriteSingleBigEndian(Reserve(4), (float)value.Value!);
                break;
            case BacnetTag.Double:
                Tag(tag, false, 8);
                BinaryPrimitives.WriteDoubleBigEndian(Reserve(8), (double)value.Value!);
                break;
            case BacnetTag.CharacterString: TextBody(tag, false, (string)value.Value!); break;
            case BacnetTag.BitString:
                var packed = Pack((bool[])value.Value!);
                Tag(tag, false, (uint)packed.Length);
                Bytes(packed);
                break;
            case BacnetTag.ObjectId: Tag(tag, false, 4); U32(((ObjectId)value.Value!).Encoded); break;
            case BacnetTag.OctetString:
            case BacnetTag.Date:
            case BacnetTag.Time:
                var bytes = (byte[])value.Value!;
                Tag(tag, false, (uint)bytes.Length);
                Bytes(bytes);
                break;
            case BacnetTag.Raw: Bytes((byte[])value.Value!); break;
            default: throw new NotSupportedException($"Cannot encode {value.Tag}");
        }
        return this;
    }

    public BacnetWriter Values(IEnumerable<BacnetValue> values)
    {
        foreach (var v in values) Value(v);
        return this;
    }
}
