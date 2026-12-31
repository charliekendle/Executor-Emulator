using System.Text;
using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// Output and diagnostic globals: <c>print</c>, <c>warn</c>, the <c>rconsole*</c> family
/// and the <c>Drawing</c>-free parts of what scripts expect to exist.
/// </summary>
/// <remarks>
/// <c>print</c> replaces Luau's own, which writes to stdout and would be invisible in a
/// windowed application. Argument formatting follows Roblox: values are joined with a
/// space (not a tab, as stock Lua does) and each is converted with <c>tostring</c> so
/// that <c>__tostring</c> on emulated Roblox objects is honoured.
/// </remarks>
public sealed partial class BaseApi : IApiModule
{
    public string Name => "base";

    /// <summary>
    /// False: <c>print</c>, <c>warn</c>, <c>tick</c> and <c>time</c> are Roblox's own.
    /// The <c>rconsole</c> family in this module is not, and says so where it is
    /// installed.
    /// </summary>
    public bool IsExecutorApi => false;

    public void Install(Lua L, ExecutorContext context)
    {
        // Roblox's shared table: one table every script in a client sees, which loaders read a
        // key from (shared.Key) as often as from _G. A plain table, as in a real client.
        L.NewTable();
        L.SetGlobal("shared");

        L.SetGlobalHostFunction("print", lua =>
        {
            context.Console.Output(Join(lua, " "));
            return 0;
        });

        L.SetGlobalHostFunction("warn", lua =>
        {
            context.Console.Warning(Join(lua, " "));
            return 0;
        });

        // Everything from here to the end of the rconsole family is an executor addition
        // rather than something a Roblox client provides, which is what
        // isexecutorclosure has to report about it.
        context.Vm.HostFunctionsAreExecutorApi = true;

        // Roblox has no global 'info'; several executors add one that prefixes output.
        L.SetGlobalHostFunction("rconsoleprint", lua =>
        {
            context.Console.Output(lua.OptString(1, ""));
            return 0;
        });

        L.SetGlobalHostFunction("rconsoleinfo", lua =>
        {
            context.Console.Info(lua.OptString(1, ""));
            return 0;
        });

        L.SetGlobalHostFunction("rconsolewarn", lua =>
        {
            context.Console.Warning(lua.OptString(1, ""));
            return 0;
        });

        L.SetGlobalHostFunction("rconsoleerr", lua =>
        {
            context.Console.Error(lua.OptString(1, ""));
            return 0;
        });

        L.SetGlobalHostFunction("rconsoleclear", _ =>
        {
            context.Console.Clear();
            return 0;
        });

        // rconsolename/rconsolecreate address a separate console window the emulator
        // does not open; accept and ignore rather than error, since scripts call them
        // for cosmetics and failing would stop otherwise-working code.
        L.SetGlobalHostFunction("rconsolecreate", _ => 0);
        L.SetGlobalHostFunction("rconsoledestroy", _ => 0);
        L.SetGlobalHostFunction("rconsolename", _ => 0);

        L.SetGlobalHostFunction("identifyexecutor_version", lua =>
        {
            lua.PushString(context.Settings.ExecutorVersion);
            return 1;
        });

        context.Vm.HostFunctionsAreExecutorApi = false;

        // tick() and time() are Roblox globals that Luau itself does not define.
        L.SetGlobalHostFunction("tick", lua =>
        {
            lua.PushNumber(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
            return 1;
        });

        L.SetGlobalHostFunction("time", lua =>
        {
            lua.PushNumber(Lua.Clock());
            return 1;
        });

        // The rest of the engine's own globals, and the utf8 members Roblox adds.
        InstallEngineGlobals(L, context);
    }

    /// <summary>
    /// Converts every argument with <c>tostring</c> semantics and joins them.
    /// </summary>
    /// <remarks>
    /// Iterates upward from 1 to <c>Top</c> rather than using a fixed arity, so varargs
    /// work. <c>ToDisplayString</c> is used instead of <c>ToStringValue</c> because the
    /// latter would turn a table into nil rather than "table: 0x…" and would not run
    /// <c>__tostring</c>.
    /// </remarks>
    private static string Join(Lua L, string separator)
    {
        int count = L.Top;
        if (count == 0)
            return "";

        if (count == 1)
            return L.ToDisplayString(1);

        var builder = new StringBuilder();
        for (int i = 1; i <= count; i++)
        {
            if (i > 1)
                builder.Append(separator);

            builder.Append(L.ToDisplayString(i));
        }

        return builder.ToString();
    }
}
