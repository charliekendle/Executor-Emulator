using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// <c>loadstring</c>: compiles a string of Luau into a callable function.
/// </summary>
/// <remarks>
/// Gated on <see cref="EmulatorSettings.AllowLoadstring"/>, which is off by default, and
/// every call is logged to the console whether it is permitted or not. The reasoning for
/// the gate is on that setting.
///
/// Luau ships no <c>loadstring</c> or <c>load</c> of its own - they are not in its base
/// library at all - so there is nothing here being re-enabled. This is the compiler and
/// loader the emulator already uses for the editor's own scripts, exposed to a script.
///
/// Semantics follow sUNC, which follows Lua: a syntax error is **returned**, as
/// <c>nil, message</c>, not raised. Only a refusal raises, because a refusal is not a
/// result the script could have got from valid code and must not be mistaken for one.
///
/// The loaded chunk shares the running script's environment, so a bare global assigned
/// inside it is visible to the caller afterwards. That works without clearing Luau's
/// <c>safeenv</c> flag only because this VM never calls <c>luaL_sandbox</c>: with no
/// table marked safe, global reads already go through a real lookup rather than the
/// cached import path. If the VM is ever sandboxed, this is the thing that breaks, and
/// the fix is to clear safeenv on the executor environment here.
/// </remarks>
public sealed class LoadStringApi : IApiModule
{
    public string Name => "loadstring";

    public void Install(Lua L, ExecutorContext context)
    {
        L.SetGlobalHostFunction("loadstring", lua => LoadString(lua, context));
    }

    private static int LoadString(Lua L, ExecutorContext context)
    {
        // A genuine string, not Lua's usual number coercion: `loadstring(42)` is a
        // mistake, and compiling "42" so it can fail as a syntax error would report the
        // wrong problem.
        if (L.TypeOf(1) != LuaType.String)
            throw new LuauArgumentException(1, "string", L.TypeName(1));

        string source = L.CheckString(1);

        // Lua's own default: the chunk is named after the string it was compiled from,
        // which is what makes an unnamed chunk's errors still say something useful.
        string chunkName = L.OptString(2, source);

        if (!context.Settings.AllowLoadstring)
        {
            context.Console.Security(
                $"loadstring was refused: {Describe(source)}");

            return L.RaiseError(
                "loadstring is disabled. It compiles and runs a string of code, which is the one step " +
                "between fetching a script and executing it, so it is off until you turn it on in " +
                "Settings. Everything the script already downloaded is in the HTTP Inspector.");
        }

        // Logged before compiling, so a script that crashes the compiler still leaves a
        // record of what it tried to load.
        context.Console.Security($"loadstring: {Describe(source)}");

        if (!context.Vm.TryLoad(L, source, chunkName, out string error, quoteChunkName: true))
        {
            L.PushNil();
            L.PushString(error);
            return 2;
        }

        // The chunk sees the same globals the calling script does, which is what makes a
        // global assigned inside it readable afterwards.
        context.Vm.PushGlobalEnv(L);
        L.SetFEnv(-2);

        return 1;
    }

    /// <summary>A one-line description of a chunk for the console.</summary>
    /// <remarks>
    /// The source is summarised rather than printed. A loader is frequently one enormous
    /// line, and dumping it would bury every other entry in the console; the length is
    /// what the user actually needs to judge it, and the full text is in the Inspector if
    /// it came over HTTP.
    /// </remarks>
    private static string Describe(string source)
    {
        const int Preview = 60;

        string firstLine = source.Split('\n', 2)[0].Trim();

        string preview = firstLine.Length <= Preview
            ? firstLine
            : string.Concat(firstLine.AsSpan(0, Preview), "...");

        return $"{source.Length} bytes, beginning \"{preview}\"";
    }
}
