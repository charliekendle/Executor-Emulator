using Emulator.Core;
using Xunit;

namespace Emulator.Tests;

/// <summary>base64 and LZ4, through Luau and against the codec directly.</summary>
public sealed class EncodingTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // ---------------------------------------------------------------- base64

    [Fact]
    public void Base64EncodeMatchesTheDocumentedExample()
    {
        // From sUNC's own page, chosen because it contains a NUL and a control byte: a
        // text-based implementation truncates at the NUL and passes nothing else.
        Assert.Equal("RHVtbXlTdHJpbmcAAg==", fixture.Single("""
            print(base64encode("DummyString\0\2"))
            """));
    }

    [Fact]
    public void Base64RoundTripsEveryByteValue()
    {
        // All 256 byte values, so a signed/unsigned slip or a UTF-8 round trip anywhere
        // in the path would change the result.
        Assert.Equal("256 true", fixture.Single("""
            local bytes = {}
            for i = 0, 255 do
                bytes[i + 1] = string.char(i)
            end

            local original = table.concat(bytes)
            local roundTripped = base64decode(base64encode(original))

            print(#original, roundTripped == original)
            """));
    }

    [Fact]
    public void Base64DecodeRejectsInvalidInput()
    {
        string error = fixture.Error("""print(base64decode("not valid base64!!"))""");

        Assert.Contains("base64decode", error);
        Assert.Contains("not valid base64", error);
    }

    // ------------------------------------------------------------------ lz4

    [Fact]
    public void Lz4CompressMatchesTheDocumentedExampleLength()
    {
        // sUNC documents this exact input compressing from 43 bytes to 34. Matching the
        // length is the cheapest evidence that the output is a real LZ4 block with a
        // real match in it, rather than literals with a wrapper around them.
        Assert.Equal("43 34", fixture.Single("""
            local input = "Hello, world! Hello, world! Goodbye, world!"
            print(#input, #lz4compress(input))
            """));
    }

    [Fact]
    public void Lz4RoundTripsAndActuallyCompresses()
    {
        Assert.Equal("true true", fixture.Single("""
            local input = string.rep("abcdefgh", 200)
            local compressed = lz4compress(input)

            print(lz4decompress(compressed) == input, #compressed < #input)
            """));
    }

    [Fact]
    public void Lz4RoundTripsBinaryData()
    {
        Assert.Equal("true", fixture.Single("""
            local bytes = {}
            for i = 1, 1000 do
                bytes[i] = string.char((i * 37) % 256)
            end

            local input = table.concat(bytes)
            print(lz4decompress(lz4compress(input)) == input)
            """));
    }

    [Fact]
    public void Lz4DecompressRejectsAMalformedBlock()
    {
        // A token claiming 15+ literals with nothing following it.
        string error = fixture.Error("""print(lz4decompress("\240\255"))""");

        Assert.Contains("lz4decompress", error);
    }

    // ------------------------------------------------------- the codec itself

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(255)]
    [InlineData(4096)]
    public void Lz4RoundTripsAtEveryLengthBoundary(int length)
    {
        // The literal-length encoding changes shape at 15 and again every 255 bytes, and
        // the compressor refuses to look for matches below 16 bytes, so these are where
        // an off-by-one lives.
        var input = new byte[length];
        for (int i = 0; i < length; i++)
            input[i] = (byte)(i * 31 % 251);

        Assert.Equal(input, Lz4.Decompress(Lz4.Compress(input)));
    }

    [Fact]
    public void Lz4RoundTripsAnOverlappingRun()
    {
        // A long run of one byte is encoded as a match that overlaps its own output,
        // which only decodes correctly if the copy is done a byte at a time.
        byte[] input = new byte[500];
        Array.Fill(input, (byte)'z');

        byte[] compressed = Lz4.Compress(input);

        Assert.Equal(input, Lz4.Decompress(compressed));
        Assert.True(compressed.Length < 50, $"a 500-byte run compressed to {compressed.Length} bytes");
    }
}
