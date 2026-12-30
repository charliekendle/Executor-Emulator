using System.Diagnostics;
using System.Globalization;
using System.Text;
using Emulator.Core.Roblox;
using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// The Roblox engine globals Luau itself does not define, beyond <c>tick</c> and
/// <c>time</c>: the deprecated clock and version pairs, <c>collectgarbage</c>, and the
/// three <c>utf8</c> members Roblox adds to Luau's own library.
/// </summary>
/// <remarks>
/// All of these are the client's rather than an executor's, so they install under
/// <see cref="LuauVm.HostFunctionsAreExecutorApi"/> false - the state
/// <see cref="BaseApi.Install"/> is already in when it calls here.
///
/// They are absent-global territory, which is the house rule this file exists to satisfy:
/// a script calling <c>elapsedTime()</c> against a nil dies on "attempt to call a nil
/// value", naming neither the function nor a reason. Anti-tamper routines go further than
/// calling them - several compare <c>elapsedTime</c> with <c>ElapsedTime</c> and
/// <c>gcinfo</c> with <c>collectgarbage</c> and treat equality as proof of a faked
/// environment, because in a real client each pair is two distinct closures. Four of the
/// suites measured in the twenty-ninth round failed on exactly that comparison, with both
/// sides nil.
///
/// <para>Each name therefore gets its own registration. Two calls to
/// <c>SetGlobalHostFunction</c> produce two closures with different host-function ids, so
/// the inequality falls out of how they are installed rather than having to be arranged;
/// pointing both names at one <see cref="HostFunction"/> delegate would still give one
/// closure per call, but writing them as one registration and two <c>SetGlobal</c>s would
/// not. <c>EachLegacyAliasIsItsOwnClosure</c> holds the line.</para>
/// </remarks>
public sealed partial class BaseApi
{
    /// <summary>
    /// When this process started, which is what <c>elapsedTime</c> measures from.
    /// </summary>
    /// <remarks>
    /// Roblox documents <c>elapsedTime</c> as seconds since the Roblox instance started
    /// running, which is the application rather than the game - so the emulator's own
    /// process start is the faithful anchor, and it is read once rather than per call.
    /// It is deliberately a different quantity from <c>time()</c>, which measures from
    /// the VM's clock and so reports less: in Roblox too, the application has been up
    /// longer than the game instance.
    /// </remarks>
    private static readonly DateTime ProcessStart =
        Process.GetCurrentProcess().StartTime.ToUniversalTime();

    private static void InstallEngineGlobals(Lua L, ExecutorContext context)
    {
        // Two registrations, not one function under two names: see the remarks.
        L.SetGlobalHostFunction("elapsedTime", ElapsedTime);
        L.SetGlobalHostFunction("ElapsedTime", ElapsedTime);

        L.SetGlobalHostFunction("version", Version);
        L.SetGlobalHostFunction("Version", Version);

        L.SetGlobalHostFunction("collectgarbage", lua => CollectGarbage(lua, context));

        // Roblox's own, and the only way a script without an executor can see its identity.
        L.SetGlobalHostFunction("printidentity", lua =>
        {
            context.Console.Output($"{lua.OptString(1, "Current identity is")} {ThreadTagger.IdentityOf(lua)}");
            return 0;
        });

        InstallUtf8Additions(L, context);
    }

    private static int ElapsedTime(Lua L)
    {
        L.PushNumber((DateTime.UtcNow - ProcessStart).TotalSeconds);
        return 1;
    }

    /// <summary>
    /// The installed Roblox client's version, in Roblox's four-part dotted form.
    /// </summary>
    /// <remarks>
    /// There is no running client to ask, so the honest answer is the one on this machine:
    /// the newest <c>RobloxPlayerBeta.exe</c> under <c>%LOCALAPPDATA%\Roblox\Versions</c>,
    /// whose file version is already the shape <c>version()</c> documents (generation,
    /// version, patch, commit - 0.751.0.7511605). Inventing a plausible build number was
    /// the alternative and is the worse one: a script comparing it against a real release
    /// would branch on a lie rather than fail. With nothing installed it refuses, naming
    /// what is missing.
    /// </remarks>
    private static int Version(Lua L)
    {
        string? version = RobloxInstall.ClientVersion;

        if (version is null)
        {
            return L.RaiseError(
                "version() reports the Roblox client installed on this machine, and no Roblox " +
                "installation was found under %LOCALAPPDATA%\\Roblox\\Versions. There is no " +
                "running client here to ask for a build number, and this emulator will not " +
                "invent one.");
        }

        L.PushString(version);
        return 1;
    }

    /// <summary>
    /// Roblox's sandboxed <c>collectgarbage</c>: <c>"count"</c> and nothing else.
    /// </summary>
    /// <remarks>
    /// The restriction and its wording are Roblox's, not a limit of this emulator - the
    /// client refuses every other operation so a script cannot force or disable a
    /// collection. The message is matched to the character because scripts read it:
    /// Mercury's anti-tamper does <c>string.find(err, "must be called with 'count'", 1,
    /// true)</c> on the failure of <c>collectgarbage("collect")</c> and folds the result
    /// into a fingerprint, so a differently-worded refusal is a silent wrong answer
    /// rather than a visible one.
    ///
    /// It answers in kilobytes, as a number, from the same figure <c>gcinfo</c> reports -
    /// which rounds to an integer, so the two do not return an identical value either.
    /// </remarks>
    private static int CollectGarbage(Lua L, ExecutorContext context)
    {
        string operation = L.OptString(1, "");

        if (operation != "count")
            return L.RaiseError("collectgarbage must be called with 'count'");

        L.PushNumber(context.Vm.TotalBytes / 1024.0);
        return 1;
    }

    // ------------------------------------------------------------------ utf8

    /// <summary>
    /// <c>nfcnormalize</c>, <c>nfdnormalize</c> and <c>graphemes</c>, which Roblox adds to
    /// Luau's <c>utf8</c> library.
    /// </summary>
    /// <remarks>
    /// Extends the existing table rather than replacing it, as <c>DebugApi</c> does with
    /// <c>debug</c>: the other six members are Luau's own.
    ///
    /// The normalizers are .NET's <see cref="string.Normalize(NormalizationForm)"/>, which
    /// is the same Unicode algorithm Roblox runs - checked rather than assumed, against the
    /// two vectors Luraph's anti-tamper carries, which it compares byte for byte. Hangul
    /// composition is the part worth naming, since it is algorithmic rather than tabular
    /// and so is where two implementations part company; both vectors are Hangul and both
    /// match.
    /// </remarks>
    private static void InstallUtf8Additions(Lua L, ExecutorContext context)

    {
        if (L.GetGlobal("utf8") != LuaType.Table)
        {
            L.Pop();
            return;
        }

        int utf8Idx = L.AbsIndex(-1);

        context.Vm.HostFunctionScope = "utf8";

        L.SetHostFunction(utf8Idx, "nfcnormalize", lua => Normalize(lua, NormalizationForm.FormC));
        L.SetHostFunction(utf8Idx, "nfdnormalize", lua => Normalize(lua, NormalizationForm.FormD));
        L.SetHostFunction(utf8Idx, "graphemes", Graphemes);

        context.Vm.HostFunctionScope = null;

        L.Pop();
    }

    /// <summary>
    /// Reads argument <paramref name="arg"/> as the byte string it is.
    /// </summary>
    /// <remarks>
    /// Not <c>CheckString</c>, which decodes to UTF-16 and would lose a byte that is not
    /// valid UTF-8 before this code could report it. The type check is made here so a
    /// number is refused rather than coerced: <c>lua_tolstring</c> rewrites the slot it
    /// coerces (landmine 22), and these functions are handed strings.
    /// </remarks>
    private static byte[]? CheckBytes(Lua L, int arg)
    {
        if (L.TypeOf(arg) != LuaType.String)
            throw new LuauArgumentException(arg, "string", L.TypeName(arg));

        return L.ToBytes(arg);
    }

    /// <summary>
    /// Decodes a byte string as UTF-8, or null if it is not valid UTF-8.
    /// </summary>
    private static string? Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static int Normalize(Lua L, NormalizationForm form)
    {
        byte[]? bytes = CheckBytes(L, 1);

        if (bytes is null)
            return L.RaiseError("utf8 normalization: the argument is not a string");

        if (Decode(bytes) is not { } text)
            return L.RaiseError("utf8 normalization: the string is not valid UTF-8");

        L.PushBytes(Encoding.UTF8.GetBytes(text.Normalize(form)));
        return 1;
    }

    /// <summary>
    /// An iterator over the string's grapheme clusters, yielding each cluster's first and
    /// last byte position.
    /// </summary>
    /// <remarks>
    /// Clusters are .NET's text elements
    /// (<see cref="StringInfo.GetNextTextElementLength(ReadOnlySpan{char})"/>), which
    /// implement UAX #29's extended grapheme cluster rules - the same definition Roblox's
    /// own iterator uses. Not compared with a live client.
    ///
    /// <para>The whole string is segmented here, once, and the boundaries are handed to the
    /// iterator as a Luau array it walks by index. The alternative - re-segmenting from the
    /// current offset on each step - is quadratic, and a script iterating a long string is
    /// the only reason to call this at all. The cursor lives in that same table under
    /// <c>"i"</c> because a C closure's upvalue cannot be reassigned from managed code.</para>
    ///
    /// <para><c>i</c> and <c>j</c> are documented with no default, which would make
    /// <c>utf8.graphemes(s)</c> an error. Luau's own <c>utf8</c> functions default the pair
    /// to 1 and -1 and the library's own preamble explains negative indices, so they are
    /// defaulted the same way here rather than refusing the commonest call.</para>
    /// </remarks>
    private static int Graphemes(Lua L)
    {
        byte[]? bytes = CheckBytes(L, 1);

        if (bytes is null)
            return L.RaiseError("utf8.graphemes: the argument is not a string");

        int i = Position(L.OptInteger(2, 1), bytes.Length);
        int j = Position(L.OptInteger(3, -1), bytes.Length);

        if (i < 1)
            return L.RaiseError("utf8.graphemes: the initial position is out of bounds");

        if (j > bytes.Length)
            return L.RaiseError("utf8.graphemes: the final position is out of bounds");

        if (Decode(bytes) is not { } whole)
            return L.RaiseError("utf8.graphemes: the string is not valid UTF-8");

        // The slice is taken in bytes, because the positions are byte positions, and then
        // decoded on its own: a slice that cuts a codepoint in half is a caller error and
        // has to be reported as one rather than silently producing a replacement character.
        int length = j - i + 1;

        if (length <= 0)
        {
            PushIterator(L, []);
            return 1;
        }

        if (Decode(bytes.AsSpan(i - 1, length).ToArray()) is not { } slice)
            return L.RaiseError("utf8.graphemes: the range does not begin and end on a character");

        var bounds = new List<int>();
        int offset = i;

        for (int at = 0; at < slice.Length;)
        {
            int chars = StringInfo.GetNextTextElementLength(slice.AsSpan(at));
            int size = Encoding.UTF8.GetByteCount(slice.AsSpan(at, chars));

            bounds.Add(offset);
            bounds.Add(offset + size - 1);

            offset += size;
            at += chars;
        }

        PushIterator(L, bounds);
        return 1;
    }

    /// <summary>Resolves a position that may count from the end, as the library does.</summary>
    private static int Position(int position, int length) =>
        position < 0 ? length + position + 1 : position;

    private static void PushIterator(Lua L, List<int> bounds)
    {
        L.CreateTable(bounds.Count, 1);

        for (int k = 0; k < bounds.Count; k++)
        {
            L.PushInteger(bounds[k]);
            L.RawSetI(-2, k + 1);
        }

        L.PushInteger(1);
        L.RawSetField(-2, "i");

        L.PushHostFunction("graphemes", NextGrapheme, upvalues: 1);
    }

    private static int NextGrapheme(Lua L)
    {
        // HostUpvalueIndex, not UpvalueIndex: the trampoline's id is Luau upvalue 1. The
        // type check is landmine 14 - a release Luau would read a light userdata as a
        // table pointer rather than complain.
        int state = Lua.HostUpvalueIndex(1);

        if (L.TypeOf(state) != LuaType.Table)
            return L.RaiseError("utf8.graphemes: the iterator lost its state");

        L.RawGetField(state, "i");
        int at = L.ToInteger(-1);
        L.Pop();

        if (L.RawGetI(state, at) != LuaType.Number)
        {
            L.Pop();
            return 0;
        }

        L.RawGetI(state, at + 1);

        L.PushInteger(at + 2);
        L.RawSetField(state, "i");

        return 2;
    }
}
