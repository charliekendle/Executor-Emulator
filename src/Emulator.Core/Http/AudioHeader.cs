using System.Buffers.Binary;

namespace Emulator.Core.Http;

/// <summary>Reads an audio file's format and length from its headers, without decoding it.</summary>
/// <remarks>
/// The files are chosen by an untrusted script, so every offset is checked and every loop moves
/// forward. An MP3 has no reliable length field, so its frames are counted.
/// </remarks>
public static class AudioHeader
{
    /// <summary>The format as a file extension without the dot, and the length in seconds.</summary>
    public static (string Format, double Seconds)? Read(ReadOnlySpan<byte> data)
    {
        (string Format, double Seconds)? found =
            data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WAVE"u8) ? ("wav", Wave(data))
            : data.StartsWith("OggS"u8) ? ("ogg", Ogg(data))
            : data.StartsWith("fLaC"u8) ? ("flac", Flac(data))
            : ("mp3", Mp3(data));

        return double.IsFinite(found.Value.Seconds) && found.Value.Seconds > 0 ? found : null;
    }

    private static double Wave(ReadOnlySpan<byte> data)
    {
        uint bytesPerSecond = 0;

        for (long at = 12; at + 8 <= data.Length;)
        {
            ReadOnlySpan<byte> chunk = data[(int)at..];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);

            if (chunk.StartsWith("fmt "u8) && chunk.Length >= 24)
                bytesPerSecond = BinaryPrimitives.ReadUInt32LittleEndian(chunk[16..]);
            else if (chunk.StartsWith("data"u8))
                return bytesPerSecond == 0 ? 0 : Math.Min(size, chunk.Length - 8) / (double)bytesPerSecond;

            // Chunks are padded to an even length.
            at += 8L + size + (size & 1);
        }

        return 0;
    }

    /// <summary>The last page says how many samples came before its end.</summary>
    private static double Ogg(ReadOnlySpan<byte> data)
    {
        int vorbis = data[..Math.Min(data.Length, 512)].IndexOf("\u0001vorbis"u8);
        int opus = data[..Math.Min(data.Length, 512)].IndexOf("OpusHead"u8);
        int last = data.LastIndexOf("OggS"u8);

        if (last < 0 || last + 14 > data.Length)
            return 0;

        double samples = BinaryPrimitives.ReadInt64LittleEndian(data[(last + 6)..]);

        if (vorbis >= 0 && vorbis + 16 <= data.Length)
            return samples / BinaryPrimitives.ReadUInt32LittleEndian(data[(vorbis + 12)..]);

        // Opus always counts at 48 kHz, and says how much of the start to drop.
        return opus >= 0 && opus + 12 <= data.Length
            ? (samples - BinaryPrimitives.ReadUInt16LittleEndian(data[(opus + 10)..])) / 48000
            : 0;
    }

    private static double Flac(ReadOnlySpan<byte> data)
    {
        if (data.Length < 26)
            return 0;

        // STREAMINFO is always first: 20 bits of rate, 8 of format, 36 of sample count.
        ulong packed = BinaryPrimitives.ReadUInt64BigEndian(data[18..]);
        return (packed & 0xF_FFFF_FFFF) / (double)(packed >> 44);
    }

    private static readonly int[] BitratesV1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] BitratesV2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] RatesV1 = [44100, 48000, 32000];

    private static double Mp3(ReadOnlySpan<byte> data)
    {
        int at = 0;

        // An ID3 tag's size has seven bits to a byte.
        if (data.Length >= 10 && data.StartsWith("ID3"u8))
            at = 10 + ((data[6] & 0x7F) << 21 | (data[7] & 0x7F) << 14 | (data[8] & 0x7F) << 7 | (data[9] & 0x7F));

        double seconds = 0;
        int frames = 0;

        while (at >= 0 && at + 4 <= data.Length)
        {
            if (Frame(data[at..]) is not var (length, duration))
            {
                at++;
                continue;
            }

            // The first has to be followed by another, or any two bytes would do for a start.
            if (frames == 0 && (at + length + 4 > data.Length || Frame(data[(at + length)..]) is null))
            {
                at++;
                continue;
            }

            // An encoder's note about the file, in a frame of its own that is not played.
            if (frames++ > 0 || !IsInfoFrame(data.Slice(at, length)))
                seconds += duration;

            at += length;
        }

        return seconds;
    }

    private static bool IsInfoFrame(ReadOnlySpan<byte> frame) =>
        frame[..Math.Min(frame.Length, 48)] is var start && (start.IndexOf("Xing"u8) >= 0 || start.IndexOf("Info"u8) >= 0);

    /// <summary>A layer III frame's length in bytes and seconds.</summary>
    private static (int Length, double Duration)? Frame(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || (data[1] & 0xE0) != 0xE0)
            return null;

        int version = (data[1] >> 3) & 3, layer = (data[1] >> 1) & 3, bitrate = data[2] >> 4, rate = (data[2] >> 2) & 3;

        if (version == 1 || layer != 1 || bitrate is 0 or 15 || rate == 3)
            return null;

        bool one = version == 3;
        int samplesPerSecond = RatesV1[rate] / (one ? 1 : version == 2 ? 2 : 4);
        int samples = one ? 1152 : 576;
        int length = (samples / 8 * (one ? BitratesV1 : BitratesV2)[bitrate] * 1000 / samplesPerSecond) + ((data[2] >> 1) & 1);

        return (length, samples / (double)samplesPerSecond);
    }
}
