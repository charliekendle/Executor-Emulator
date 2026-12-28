using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// The engine half of the <c>debug</c> library: the profiler markers and the memory
/// categories.
/// </summary>
/// <remarks>
/// These are the Roblox client's, not an executor's, which is why they are installed with
/// <see cref="LuauVm.HostFunctionsAreExecutorApi"/> false by the module that owns them and
/// why they are kept in their own file.
///
/// Neither collects anything: there is no profiler here and no allocator to attribute. That
/// is not a stub - what a script can <em>observe</em> of them is their contract, and all of
/// that is real. <c>profileend</c> without a matching <c>profilebegin</c> raises, as it does
/// in Roblox, and the memory category is a genuine per-thread value that a coroutine cannot
/// leak back to its caller. A script reading it back gets what it set, which is the whole
/// observable surface.
///
/// They matter because they are absent-global territory: a script calling
/// <c>debug.profilebegin</c> against a `nil` dies on "attempt to call a nil value", which
/// names neither the function nor a reason - the house rule about an absent global being an
/// unnamed refusal. Obfuscators and anti-tamper routines call both.
///
/// Per-thread state lives in a weak-keyed registry table rather than a managed dictionary,
/// so a dead coroutine's category is collected with it instead of being held for the life
/// of the VM (landmine 10's reasoning, one step smaller).
/// </remarks>
public sealed partial class DebugApi
{
    private int _threadStateRef = Lua.NoRef;

    private void InstallEngineHalf(Lua L, ExecutorContext context, int debugIdx)
    {
        CreateThreadStateTable(L);

        // These five are the client's, not the executor's, so isexecutorclosure has to say
        // no about them even though this emulator supplies them - the rest of this module
        // is the executor's and is registered under the opposite flag. Answering yes here
        // would be a tell in itself: no real executor adds debug.profilebegin.
        context.Vm.HostFunctionsAreExecutorApi = false;

        L.SetHostFunction(debugIdx, "profilebegin", ProfileBegin);
        L.SetHostFunction(debugIdx, "profileend", ProfileEnd);
        L.SetHostFunction(debugIdx, "getmemorycategory", GetMemoryCategory);
        L.SetHostFunction(debugIdx, "setmemorycategory", SetMemoryCategory);
        L.SetHostFunction(debugIdx, "resetmemorycategory", ResetMemoryCategory);

        InstallDumps(L, context, debugIdx);

        // Through the interface, because the module takes the default implementation.
        context.Vm.HostFunctionsAreExecutorApi = ((IApiModule)this).IsExecutorApi;
    }

    /// <summary>
    /// The three dump functions, each refusing for its own reason.
    /// </summary>
    /// <remarks>
    /// All three are present-and-refusing rather than absent, because an absent global is
    /// an unnamed refusal: a script calling <c>debug.dumpheap</c> against a nil dies on
    /// "attempt to call a nil value", which names neither the function nor a reason.
    ///
    /// They refuse for three different reasons, which is the point of writing them
    /// separately. Roblox's own documentation says <c>dumpcodesize</c> is available only
    /// in Studio's command bar and raises anywhere else, so a *script* calling it gets an
    /// error in a real client too - this one just gives a different reason for it. The
    /// same restriction is reported for <c>dumpheap</c>, by the developers who tried it.
    /// <c>dumprefs</c> is neither documented nor enabled: the client has it switched off,
    /// and it answers an unrecognised target with its own "unknown target".
    /// </remarks>
    private static void InstallDumps(Lua L, ExecutorContext context, int debugIdx)
    {
        L.SetHostFunction(debugIdx, "dumpheap", lua =>
        {
            context.NoteApproximated(
                "debug.dumpheap", "Studio's command bar is the only place a real client allows it");

            return lua.RaiseError(
                "debug.dumpheap is not supported by this emulator. In a real client it writes the " +
                "Luau heap to a luauheap_<timestamp>.json file and is allowed only from Studio's " +
                "command bar, so a script calling it errors there as well. There is no command bar " +
                "here and nothing would read the file.");
        });

        L.SetHostFunction(debugIdx, "dumpcodesize", lua =>
        {
            context.NoteApproximated(
                "debug.dumpcodesize", "nothing here compiles native code, so there is no size to report");

            return lua.RaiseError(
                "debug.dumpcodesize is not supported by this emulator. It reports the native code " +
                "size of functions in scripts that opted into native code generation with --!native, " +
                "and this VM interprets bytecode and generates no native code. Roblox allows it only " +
                "from Studio's command bar in any case.");
        });

        L.SetHostFunction(debugIdx, "dumprefs", lua =>
        {
            context.NoteApproximated(
                "debug.dumprefs", "it is a Roblox-internal diagnostic and is switched off in the client");

            return lua.RaiseError(
                "debug.dumprefs is not supported by this emulator. It is an undocumented Roblox " +
                "internal that takes the name of a target to dump references for, rejects anything " +
                "it does not know with 'unknown target', and is disabled in the shipped client - so " +
                "there is no behaviour here to reproduce.");
        });
    }

    /// <summary>
    /// One table in the registry, keyed weakly by thread, holding each thread's memory
    /// category and how deep its profiler markers are nested.
    /// </summary>
    private void CreateThreadStateTable(Lua L)
    {
        L.CreateTable(0, 4);

        L.CreateTable(0, 1);
        L.PushString("k");
        L.SetField(-2, "__mode");
        L.SetMetatable(-2);

        _threadStateRef = L.Ref(-1);
        L.Pop();
    }

    /// <summary>
    /// Pushes the running thread's state table, creating it if this is its first use.
    /// Leaves one value on the stack.
    /// </summary>
    private void PushThreadState(Lua L)
    {
        L.GetRef(_threadStateRef);
        L.PushThread();

        if (L.RawGet(-2) == LuaType.Table)
        {
            // Leave the state on top and drop the table it came from.
            L.Remove(-2);
            return;
        }

        L.Pop();

        L.CreateTable(0, 2);

        // Key and value both, because RawSet pops the pair and the state has to survive.
        L.PushThread();
        L.PushValue(-2);
        L.RawSet(-4);

        L.Remove(-2);
    }

    /// <summary>
    /// What a thread's category is before anything sets one.
    /// </summary>
    /// <remarks>
    /// Roblox attributes a thread's allocations to the script that created it, so the
    /// default is a name rather than a constant. Read natively from the call info, which
    /// runs none of the script's code and so cannot raise.
    /// </remarks>
    private static string DefaultCategory(Lua L)
    {
        for (int level = 1; level <= 8; level++)
        {
            if (!L.GetInfo(level, out string source, out _, out _))
                break;

            if (source.Length > 0 && source != "[C]")
                return source;
        }

        return "Script";
    }

    private int ProfileBegin(Lua L)
    {
        // Roblox requires a label, and rejects one with a NUL in it because the profiler
        // stores it as a C string.
        string label = L.CheckString(1);

        if (label.Contains('\0'))
            return L.RaiseError("debug.profilebegin: the label must not contain a NUL character");

        PushThreadState(L);

        int depth = L.RawGetField(-1, "depth") == LuaType.Number ? L.ToInteger(-1) : 0;
        L.Pop();

        L.PushInteger(depth + 1);
        L.RawSetField(-2, "depth");
        L.Pop();

        return 0;
    }

    private int ProfileEnd(Lua L)
    {
        PushThreadState(L);

        int depth = L.RawGetField(-1, "depth") == LuaType.Number ? L.ToInteger(-1) : 0;
        L.Pop();

        if (depth <= 0)
        {
            L.Pop();
            return L.RaiseError("debug.profileend: called without a matching debug.profilebegin");
        }

        L.PushInteger(depth - 1);
        L.RawSetField(-2, "depth");
        L.Pop();

        return 0;
    }

    private int GetMemoryCategory(Lua L)
    {
        PushThreadState(L);

        if (L.RawGetField(-1, "category") == LuaType.String)
        {
            L.Remove(-2);
            return 1;
        }

        L.Pop(2);
        L.PushString(DefaultCategory(L));
        return 1;
    }

    /// <summary>Sets this thread's category and answers with the one it replaced.</summary>
    private int SetMemoryCategory(Lua L)
    {
        string category = L.CheckString(1);

        PushThreadState(L);

        string previous = L.RawGetField(-1, "category") == LuaType.String
            ? L.ToStringValue(-1)!
            : DefaultCategory(L);

        L.Pop();

        L.PushString(category);
        L.RawSetField(-2, "category");
        L.Pop();

        L.PushString(previous);
        return 1;
    }

    private int ResetMemoryCategory(Lua L)
    {
        PushThreadState(L);

        L.PushNil();
        L.RawSetField(-2, "category");
        L.Pop();

        return 0;
    }
}
