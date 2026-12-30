using System.Buffers.Text;
using System.Security.Cryptography;
using Emulator.Luau;
using ZstdSharp.Unsafe;

namespace Emulator.Core.Roblox;

/// <summary>
/// EncodingService: Base64, zstd and the five hashes, all over buffers.
/// </summary>
/// <remarks>
/// The signatures, the digest sizes, the default level and its range are from Roblox's own
/// page. The wording of the errors is this emulator's: the page says only that a call throws.
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>The largest decompressed size the page allows, which is also Luau's largest buffer.</summary>
    private const ulong MaxDecompressedLength = 1UL << 30;

    private void ConfigureEncodingService(RobloxInstance service)
    {
        CustomMethod(service, "Base64Encode", lua =>
        {
            byte[] input = CheckBuffer(lua, 2);
            byte[] output = new byte[Base64.GetMaxEncodedToUtf8Length(input.Length)];
            Base64.EncodeToUtf8(input, output, out _, out int written);
            lua.PushBuffer(output.AsSpan(0, written));
            return 1;
        });

        CustomMethod(service, "Base64Decode", lua =>
        {
            byte[] input = CheckBuffer(lua, 2);
            byte[] output = new byte[Base64.GetMaxDecodedFromUtf8Length(input.Length)];

            if (Base64.DecodeFromUtf8(input, output, out _, out int written) != System.Buffers.OperationStatus.Done)
                return lua.RaiseError("Base64Decode: the input is not valid Base64");

            lua.PushBuffer(output.AsSpan(0, written));
            return 1;
        });

        CustomMethod(service, "ComputeBufferHash", lua =>
        {
            byte[] input = CheckBuffer(lua, 2);
            if (ResolveEnumArgument(lua, 3, "HashAlgorithm") is not { } algorithm)
                return -1;

            lua.PushBuffer(ComputeHash(algorithm, input));
            return 1;
        });

        CustomMethod(service, "ComputeStringHash", lua =>
        {
            lua.CheckString(2);
            byte[] input = lua.ToBytes(2) ?? [];
            if (ResolveEnumArgument(lua, 3, "HashAlgorithm") is not { } algorithm)
                return -1;

            lua.PushBytes(ComputeHash(algorithm, input));
            return 1;
        });

        CustomMethod(service, "CompressBuffer", lua =>
        {
            byte[] input = CheckBuffer(lua, 2);
            if (ResolveEnumArgument(lua, 3, "CompressionAlgorithm") is null)
                return -1;

            int level = lua.OptInteger(4, 1);
            if (level is < -7 or > 22)
                return lua.RaiseError($"CompressBuffer: the compression level must be from -7 to 22, got {level}");

            using var zstd = new ZstdSharp.Compressor(level);
            lua.PushBuffer(zstd.Wrap(input));
            return 1;
        });

        CustomMethod(service, "DecompressBuffer", lua =>
        {
            byte[] input = CheckBuffer(lua, 2);
            if (ResolveEnumArgument(lua, 3, "CompressionAlgorithm") is null)
                return -1;

            if (DecompressedLength(input) is not { } length)
                return lua.RaiseError("DecompressBuffer: the input does not say how large its contents are, or is not valid");

            byte[] output;
            try
            {
                using var zstd = new ZstdSharp.Decompressor();
                output = new byte[length];
                if (zstd.Unwrap(input, output) != length)
                    return lua.RaiseError("DecompressBuffer: the input is not valid");
            }
            catch (ZstdSharp.ZstdException)
            {
                return lua.RaiseError("DecompressBuffer: the input is not valid");
            }

            lua.PushBuffer(output);
            return 1;
        });

        CustomMethod(service, "GetDecompressedBufferSize", lua =>
        {
            byte[] input = CheckBuffer(lua, 2);
            if (ResolveEnumArgument(lua, 3, "CompressionAlgorithm") is null)
                return -1;

            if (DecompressedLength(input) is { } length)
                lua.PushNumber(length);
            else
                lua.PushNil();

            return 1;
        });
    }

    private static byte[] CheckBuffer(Lua L, int arg) =>
        L.TypeOf(arg) == LuaType.Buffer
            ? L.ToBufferBytes(arg)!
            : throw new LuauArgumentException(arg, "buffer", L.TypeName(arg));

    private static byte[] ComputeHash(string algorithm, byte[] input) => algorithm switch
    {
        "Blake2b" => Blake.Hash2b(input),
        "Blake3" => Blake.Hash3(input),
        "Md5" => MD5.HashData(input),
        "Sha1" => SHA1.HashData(input),
        "Sha256" => SHA256.HashData(input),
        _ => throw new InvalidOperationException($"Enum.HashAlgorithm.{algorithm} has no implementation here"),
    };

    /// <summary>
    /// What the frame's header says it holds, or null where it does not say, is not a frame, or
    /// claims more than the page allows.
    /// </summary>
    private static unsafe int? DecompressedLength(byte[] input)
    {
        ulong length;
        fixed (byte* start = input)
            length = Methods.ZSTD_getFrameContentSize(start, (nuint)input.Length);

        // Unknown and invalid are the two largest values, so one comparison covers all three.
        return length > MaxDecompressedLength ? null : (int)length;
    }
}
