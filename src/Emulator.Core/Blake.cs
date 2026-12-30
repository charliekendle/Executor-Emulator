using System.Buffers.Binary;
using System.Numerics;

namespace Emulator.Core;

/// <summary>
/// BLAKE2b and BLAKE3 at 256 bits, unkeyed: the two of <c>Enum.HashAlgorithm</c> that .NET
/// does not have.
/// </summary>
/// <remarks>
/// Written from RFC 7693 and the BLAKE3 specification rather than taken as a package: the one
/// for BLAKE3 is a native binary per platform. Checked against BLAKE3's published test vectors
/// on both sides of every block, chunk and subtree boundary, and against Python's BLAKE2b.
/// </remarks>
internal static class Blake
{
    public const int DigestLength = 32;

    // -------------------------------------------------------------- BLAKE2b

    private const int Block2Length = 128;

    private static readonly ulong[] Iv2 =
    [
        0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1,
        0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179,
    ];

    private static readonly byte[][] Sigma =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
        [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3],
        [11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4],
        [7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8],
        [9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13],
        [2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9],
        [12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11],
        [13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10],
        [6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5],
        [10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0],
    ];

    public static byte[] Hash2b(ReadOnlySpan<byte> input)
    {
        ulong[] state = [.. Iv2];
        state[0] ^= 0x01010000 ^ DigestLength;

        ulong consumed = 0;

        // The last block is held back even when it is full, because it is compressed with
        // the final flag set.
        while (input.Length > Block2Length)
        {
            consumed += Block2Length;
            Compress2b(state, input[..Block2Length], consumed, last: false);
            input = input[Block2Length..];
        }

        Span<byte> padded = stackalloc byte[Block2Length];
        padded.Clear();
        input.CopyTo(padded);
        Compress2b(state, padded, consumed + (ulong)input.Length, last: true);

        byte[] digest = new byte[DigestLength];
        for (int i = 0; i < DigestLength / 8; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(digest.AsSpan(i * 8), state[i]);

        return digest;
    }

    private static void Compress2b(ulong[] state, ReadOnlySpan<byte> block, ulong consumed, bool last)
    {
        Span<ulong> m = stackalloc ulong[16];
        for (int i = 0; i < 16; i++)
            m[i] = BinaryPrimitives.ReadUInt64LittleEndian(block[(i * 8)..]);

        Span<ulong> v = stackalloc ulong[16];
        state.CopyTo(v);
        Iv2.CopyTo(v[8..]);

        v[12] ^= consumed;
        if (last)
            v[14] = ~v[14];

        for (int round = 0; round < 12; round++)
        {
            byte[] s = Sigma[round % 10];

            Mix2b(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
            Mix2b(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
            Mix2b(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
            Mix2b(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
            Mix2b(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
            Mix2b(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
            Mix2b(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
            Mix2b(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
        }

        for (int i = 0; i < 8; i++)
            state[i] ^= v[i] ^ v[i + 8];
    }

    private static void Mix2b(Span<ulong> v, int a, int b, int c, int d, ulong x, ulong y)
    {
        v[a] += v[b] + x;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 32);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 24);
        v[a] += v[b] + y;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 63);
    }

    // --------------------------------------------------------------- BLAKE3

    private const int Block3Length = 64;
    private const int ChunkLength = 1024;

    private const uint ChunkStart = 1, ChunkEnd = 2, Parent = 4, Root = 8;

    private static readonly uint[] Iv3 =
    [
        0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
    ];

    private static readonly byte[] Permutation = [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];

    public static byte[] Hash3(ReadOnlySpan<byte> input)
    {
        uint[] words = Subtree(input, 0, Root);

        byte[] digest = new byte[DigestLength];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(i * 4), words[i]);

        return digest;
    }

    /// <summary>
    /// The chaining value of a run of chunks. The left half of a split is the largest power of
    /// two of chunks that leaves something on the right, so the depth is the logarithm of the
    /// length and the recursion is at most 21 deep for the largest buffer Luau allows.
    /// </summary>
    private static uint[] Subtree(ReadOnlySpan<byte> input, ulong firstChunk, uint root)
    {
        if (input.Length <= ChunkLength)
            return Chunk(input, firstChunk, root);

        int leftChunks = 1 << BitOperations.Log2((uint)((input.Length - 1) / ChunkLength));
        int leftLength = leftChunks * ChunkLength;

        uint[] left = Subtree(input[..leftLength], firstChunk, 0);
        uint[] right = Subtree(input[leftLength..], firstChunk + (ulong)leftChunks, 0);

        return Compress3(Iv3, [.. left, .. right], 0, Block3Length, Parent | root);
    }

    private static uint[] Chunk(ReadOnlySpan<byte> input, ulong counter, uint root)
    {
        uint[] chaining = Iv3;
        uint start = ChunkStart;
        byte[] padded = new byte[Block3Length];

        while (true)
        {
            int length = Math.Min(input.Length, Block3Length);
            bool last = input.Length <= Block3Length;

            Array.Clear(padded);
            input[..length].CopyTo(padded);

            uint[] block = new uint[16];
            for (int i = 0; i < block.Length; i++)
                block[i] = BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(i * 4));

            chaining = Compress3(chaining, block, counter, (uint)length, start | (last ? ChunkEnd | root : 0));

            if (last)
                return chaining;

            start = 0;
            input = input[length..];
        }
    }

    private static uint[] Compress3(uint[] chaining, uint[] block, ulong counter, uint length, uint flags)
    {
        Span<uint> v =
        [
            chaining[0], chaining[1], chaining[2], chaining[3],
            chaining[4], chaining[5], chaining[6], chaining[7],
            Iv3[0], Iv3[1], Iv3[2], Iv3[3],
            (uint)counter, (uint)(counter >> 32), length, flags,
        ];

        Span<uint> m = stackalloc uint[16];
        Span<uint> permuted = stackalloc uint[16];
        block.CopyTo(m);

        for (int round = 0; round < 7; round++)
        {
            Mix3(v, 0, 4, 8, 12, m[0], m[1]);
            Mix3(v, 1, 5, 9, 13, m[2], m[3]);
            Mix3(v, 2, 6, 10, 14, m[4], m[5]);
            Mix3(v, 3, 7, 11, 15, m[6], m[7]);
            Mix3(v, 0, 5, 10, 15, m[8], m[9]);
            Mix3(v, 1, 6, 11, 12, m[10], m[11]);
            Mix3(v, 2, 7, 8, 13, m[12], m[13]);
            Mix3(v, 3, 4, 9, 14, m[14], m[15]);

            for (int i = 0; i < 16; i++)
                permuted[i] = m[Permutation[i]];

            permuted.CopyTo(m);
        }

        uint[] result = new uint[8];
        for (int i = 0; i < result.Length; i++)
            result[i] = v[i] ^ v[i + 8];

        return result;
    }

    private static void Mix3(Span<uint> v, int a, int b, int c, int d, uint x, uint y)
    {
        v[a] += v[b] + x;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] += v[b] + y;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 7);
    }
}
