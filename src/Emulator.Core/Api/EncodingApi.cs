using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// <c>base64encode</c>, <c>base64decode</c>, <c>lz4compress</c> and <c>lz4decompress</c>.
/// </summary>
/// <remarks>
/// All four are byte-exact rather than text operations. Luau strings are byte strings and
/// scripts use these on binary - sUNC's own example decodes base64 into a playable MP3 -
/// so everything here goes through <see cref="Lua.ToBytes"/> and
/// <see cref="Lua.PushBytes"/> rather than the UTF-16 string helpers, which would mangle
/// any byte that is not valid UTF-8.
///
/// Only the names sUNC documents are installed. The commonly seen aliases
/// (<c>crypt.base64encode</c> and friends) are deliberately absent rather than guessed at.
/// </remarks>
public sealed class EncodingApi : IApiModule
{
    public string Name => "encoding";

    public void Install(Lua L, ExecutorContext context)
    {
        L.SetGlobalHostFunction("base64encode", lua =>
        {
            byte[] data = CheckBytes(lua, 1, "base64encode");
            lua.PushString(Convert.ToBase64String(data));
            return 1;
        });

        L.SetGlobalHostFunction("base64decode", lua =>
        {
            byte[] data = CheckBytes(lua, 1, "base64decode");

            // Convert.FromBase64String rejects embedded whitespace-free garbage with a
            // FormatException whose message does not name the input, so the failure is
            // reported here instead of letting the dispatcher phrase it.
            try
            {
                lua.PushBytes(Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(data)));
            }
            catch (FormatException ex)
            {
                return lua.RaiseError($"base64decode: the input is not valid base64 ({ex.Message})");
            }

            return 1;
        });

        L.SetGlobalHostFunction("lz4compress", lua =>
        {
            byte[] data = CheckBytes(lua, 1, "lz4compress");
            lua.PushBytes(Lz4.Compress(data));
            return 1;
        });

        L.SetGlobalHostFunction("lz4decompress", lua =>
        {
            byte[] data = CheckBytes(lua, 1, "lz4decompress");

            try
            {
                lua.PushBytes(Lz4.Decompress(data));
            }
            catch (FormatException ex)
            {
                return lua.RaiseError($"lz4decompress: {ex.Message}");
            }

            return 1;
        });
    }

    /// <summary>Reads a string argument as raw bytes, without coercing numbers.</summary>
    private static byte[] CheckBytes(Lua L, int arg, string name)
    {
        if (L.TypeOf(arg) != LuaType.String)
            throw new LuauArgumentException(arg, "string", L.TypeName(arg));

        return L.ToBytes(arg) ?? throw new InvalidOperationException($"{name}: the argument could not be read");
    }
}
