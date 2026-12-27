using System.Buffers;
using System.Buffers.Binary;
using Eufelia.Core.Protocol;
using Eufelia.Core.Transport;

namespace Eufelia.Core;

/// <summary>Client requests and server replies on the normal unicast path. One segment of a long answer is one call.</summary>
internal static class Unicast
{
    public static void Send(BacnetUdpTransport transport, BacnetAddress to, Apdu apdu,
        bool expectingReply = false, ushort? network = null, byte[]? source = null)
    {
        // Variable-length routing fields precede the APDU. Only unusually long MACs need a rental.
        var destinationLength = to.Network.HasValue ? to.Mac.Length / 2 : 0;
        if (destinationLength > byte.MaxValue) throw new FormatException("Destination MAC exceeds 255 bytes");
        var capacity = 13 + Apdu.MaxHeader + destinationLength + (source?.Length ?? 0);
        byte[]? rented = null;
        Span<byte> header = capacity <= 32 ? stackalloc byte[32] : (rented = ArrayPool<byte>.Shared.Rent(capacity));
        try
        {
            header[0] = Bvlc.Type;
            header[1] = (byte)BvlcFunction.OriginalUnicastNpdu;
            header[4] = 1;
            header[5] = (byte)((to.Network.HasValue ? 0x20 : 0) | (source is not null ? 8 : 0) | (expectingReply ? 4 : 0));
            var n = 6;
            if (to.Network is { } destination)
            {
                BinaryPrimitives.WriteUInt16BigEndian(header[n..], destination);
                n += 2;
                header[n++] = checked((byte)destinationLength);
                if (Convert.FromHexString(to.Mac, header[n..], out _, out var written) != OperationStatus.Done)
                    throw new FormatException("Invalid destination MAC");
                n += written;
            }
            if (source is not null)
            {
                BinaryPrimitives.WriteUInt16BigEndian(header[n..], network!.Value);
                n += 2;
                header[n++] = checked((byte)source.Length);
                source.CopyTo(header[n..]);
                n += source.Length;
            }
            if (to.Network.HasValue) header[n++] = 255;

            n += apdu.WriteHeader(header[n..]);
            BinaryPrimitives.WriteUInt16BigEndian(header[2..], checked((ushort)(n + apdu.Payload.Length)));
            // SendRaw and Frame observers may retain the datagram. Never publish a rented array.
            byte[] frame = [.. header[..n], .. apdu.Payload];
            transport.SendRaw(frame, to.EndPoint);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
