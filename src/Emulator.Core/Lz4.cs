namespace Emulator.Core;

/// <summary>
/// The LZ4 block format, as <c>lz4compress</c> and <c>lz4decompress</c> use it.
/// </summary>
/// <remarks>
/// This is the raw block format, with no frame header and no stored output size: sUNC
/// specifies <c>lz4decompress(data)</c> with no size argument, so the decoder works the
/// length out as it goes. That is always possible, because a block is a self-describing
/// sequence of (literals, match) pairs.
///
/// Written here rather than taken from a package because .NET ships no LZ4, and because
/// the output has to be a real LZ4 block - a script may hand it to something else that
/// expects one. The compressor is a single-pass greedy matcher over a 16-bit hash table,
/// which is what the reference implementation's fast mode does.
/// </remarks>
public static class Lz4
{
    private const int MinMatch = 4;

    /// <summary>The last 5 bytes of a block are always literals.</summary>
    private const int LastLiterals = 5;

    /// <summary>A match may not begin within the final 12 bytes.</summary>
    private const int MatchFindLimit = 12;

    private const int HashBits = 16;
    private const int HashSize = 1 << HashBits;

    /// <summary>A match offset is stored in two bytes, so it cannot reach further back.</summary>
    private const int MaxOffset = 0xFFFF;

    public static byte[] Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length == 0)
            return [];

        var output = new List<byte>(input.Length / 2 + 16);

        // Too short to contain a match at all: one all-literal sequence.
        if (input.Length < MatchFindLimit + MinMatch)
        {
            EmitLastLiterals(output, input);
            return [.. output];
        }

        Span<int> table = new int[HashSize];
        table.Fill(-1);

        int anchor = 0;
        int position = 0;
        int matchLimit = input.Length - MatchFindLimit;

        while (position < matchLimit)
        {
            int hash = Hash(input, position);
            int candidate = table[hash];
            table[hash] = position;

            if (candidate < 0
                || position - candidate > MaxOffset
                || !Matches(input, candidate, position))
            {
                position++;
                continue;
            }

            // Extend the match as far as it will go, stopping short of the final
            // literals the format reserves.
            int length = MinMatch;
            int extendLimit = input.Length - LastLiterals;
            while (position + length < extendLimit && input[candidate + length] == input[position + length])
                length++;

            EmitSequence(output, input[anchor..position], position - candidate, length);

            position += length;
            anchor = position;
        }

        EmitLastLiterals(output, input[anchor..]);
        return [.. output];
    }

    public static byte[] Decompress(ReadOnlySpan<byte> input)
    {
        if (input.Length == 0)
            return [];

        var output = new List<byte>(input.Length * 3);
        int position = 0;

        while (position < input.Length)
        {
            int token = input[position++];

            int literalLength = token >> 4;
            if (literalLength == 15)
                literalLength += ReadLengthExtension(input, ref position);

            if (position + literalLength > input.Length)
                throw new FormatException($"the literal run at offset {position} runs past the end of the block");

            for (int i = 0; i < literalLength; i++)
                output.Add(input[position + i]);

            position += literalLength;

            // A block ends on its literals, with no match to follow.
            if (position == input.Length)
                break;

            if (position + 2 > input.Length)
                throw new FormatException($"the match offset at offset {position} is truncated");

            int offset = input[position] | (input[position + 1] << 8);
            position += 2;

            if (offset == 0)
                throw new FormatException("a match offset of zero is not a valid LZ4 block");

            if (offset > output.Count)
                throw new FormatException($"a match offset of {offset} reaches before the start of the output");

            int matchLength = token & 0x0F;
            if (matchLength == 15)
                matchLength += ReadLengthExtension(input, ref position);

            matchLength += MinMatch;

            // Byte at a time on purpose: LZ4 matches may overlap their own output, which
            // is how a run-length sequence is encoded.
            int start = output.Count - offset;
            for (int i = 0; i < matchLength; i++)
                output.Add(output[start + i]);
        }

        return [.. output];
    }

    private static int ReadLengthExtension(ReadOnlySpan<byte> input, ref int position)
    {
        int total = 0;

        while (true)
        {
            if (position >= input.Length)
                throw new FormatException("a length extension runs past the end of the block");

            byte b = input[position++];
            total += b;

            if (b != 255)
                return total;
        }
    }

    private static void EmitSequence(List<byte> output, ReadOnlySpan<byte> literals, int offset, int matchLength)
    {
        int storedMatch = matchLength - MinMatch;

        int tokenIndex = output.Count;
        output.Add(0);

        WriteLengthExtension(output, literals.Length);

        foreach (byte b in literals)
            output.Add(b);

        output.Add((byte)(offset & 0xFF));
        output.Add((byte)(offset >> 8));

        WriteLengthExtension(output, storedMatch);

        output[tokenIndex] = (byte)(
            (Math.Min(literals.Length, 15) << 4) | Math.Min(storedMatch, 15));
    }

    /// <summary>
    /// Writes the 255-terminated remainder of a length over 14, and nothing at all below
    /// that. The nibble in the token is set by the caller.
    /// </summary>
    private static void WriteLengthExtension(List<byte> output, int length)
    {
        if (length < 15)
            return;

        int remaining = length - 15;

        while (remaining >= 255)
        {
            output.Add(255);
            remaining -= 255;
        }

        output.Add((byte)remaining);
    }

    private static void EmitLastLiterals(List<byte> output, ReadOnlySpan<byte> literals)
    {
        int tokenIndex = output.Count;
        output.Add(0);

        WriteLengthExtension(output, literals.Length);

        foreach (byte b in literals)
            output.Add(b);

        output[tokenIndex] = (byte)(Math.Min(literals.Length, 15) << 4);
    }

    private static bool Matches(ReadOnlySpan<byte> input, int a, int b) =>
        input[a] == input[b]
        && input[a + 1] == input[b + 1]
        && input[a + 2] == input[b + 2]
        && input[a + 3] == input[b + 3];

    private static int Hash(ReadOnlySpan<byte> input, int position)
    {
        uint value = (uint)(
            input[position]
            | (input[position + 1] << 8)
            | (input[position + 2] << 16)
            | (input[position + 3] << 24));

        return (int)((value * 2654435761u) >> (32 - HashBits));
    }
}
