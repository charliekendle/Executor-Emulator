using System.Buffers.Binary;

namespace Emulator.Core.Http;

/// <summary>
/// Reads an image's format and size from its first bytes, without decoding it.
/// </summary>
/// <remarks>
/// The images are chosen by an untrusted script. A small file can claim to be enormous, and
/// the memory is spent when it is decoded, so the size has to be known before that.
/// </remarks>
public static class ImageHeader
{
    public static (int Width, int Height)? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]))
        {
            return Sized(
                BinaryPrimitives.ReadUInt32BigEndian(data[16..]), BinaryPrimitives.ReadUInt32BigEndian(data[20..]));
        }

        if (data.Length >= 10 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)))
        {
            return Sized(
                BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]));
        }

        // A negative height only means the rows are stored top first.
        if (data.Length >= 26 && data.StartsWith("BM"u8) && BinaryPrimitives.ReadUInt32LittleEndian(data[14..]) >= 40)
        {
            return Sized(
                BinaryPrimitives.ReadInt32LittleEndian(data[18..]),
                Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(data[22..])));
        }

        return data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8]) ? ReadJpeg(data) : null;
    }

    private static (int Width, int Height)? ReadJpeg(ReadOnlySpan<byte> data)
    {
        for (int at = 2; at + 9 <= data.Length;)
        {
            if (data[at] != 0xFF)
                return null;

            byte marker = data[at + 1];

            // Any number of FF bytes may come before a marker.
            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            // The start of a frame, which holds the size. C4, C8 and CC are other things.
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return Sized(
                    BinaryPrimitives.ReadUInt16BigEndian(data[(at + 7)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[(at + 5)..]));
            }

            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]);
        }

        return null;
    }

    private static (int Width, int Height)? Sized(long width, long height) =>
        width is > 0 and <= int.MaxValue && height is > 0 and <= int.MaxValue ? ((int)width, (int)height) : null;
}
