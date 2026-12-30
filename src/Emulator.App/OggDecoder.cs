using System.IO;
using System.Text;
using NVorbis;

namespace Emulator.App;

/// <summary>Turns an Ogg Vorbis file into a 16-bit WAV file.</summary>
internal static class OggDecoder
{
    /// <summary>A small file can hold hours of silence, so what is written has a limit.</summary>
    private const int MaxSeconds = 20 * 60;

    public static void WriteWave(byte[] ogg, string file)
    {
        using var reader = new VorbisReader(new MemoryStream(ogg, writable: false), closeOnDispose: true);
        int channels = reader.Channels, rate = reader.SampleRate;

        if (channels is < 1 or > 8 || rate is < 1 or > 192_000)
            throw new InvalidDataException($"{channels} channels at {rate} Hz is not supported");

        using var writer = new BinaryWriter(File.Create(file), Encoding.ASCII);
        WriteHeader(writer, channels, rate, 0);

        float[] samples = new float[channels * 4096];
        byte[] bytes = new byte[samples.Length * 2];
        long left = (long)MaxSeconds * rate * channels, written = 0;

        while (left > 0 && reader.ReadSamples(samples, 0, (int)Math.Min(samples.Length, left)) is > 0 and var read)
        {
            for (int i = 0; i < read; i++)
            {
                short sample = (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
                BitConverter.TryWriteBytes(bytes.AsSpan(i * 2), sample);
            }

            writer.Write(bytes, 0, read * 2);
            left -= read;
            written += read * 2;
        }

        // Now that the length is known.
        writer.Seek(0, SeekOrigin.Begin);
        WriteHeader(writer, channels, rate, (uint)Math.Min(written, uint.MaxValue - 36));
    }

    private static void WriteHeader(BinaryWriter writer, int channels, int rate, uint length)
    {
        writer.Write("RIFF"u8);
        writer.Write(36 + length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(length);
    }
}
