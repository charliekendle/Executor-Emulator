using Emulator.Core.Api;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// <c>require</c>, and the <c>getloadedmodules</c> it closes.
/// </summary>
/// <remarks>
/// <para><strong>Why this is real rather than a refusal.</strong> <c>require</c> was absent
/// altogether, so <c>require(script.Parent.Module)</c> read "attempt to call a nil value" -
/// the one thing <see cref="UnsupportedApi"/> exists to prevent, and the rule this project
/// states most firmly. A named refusal would have satisfied that rule in minutes, and it is
/// not the right answer: the machinery a real one needs is already here. A ModuleScript is
/// an ordinary object in the emulated tree, its <c>Source</c> is an ordinary property, and
/// <see cref="LuauVm.TryLoad"/> is the same compiler the editor's own chunks go through. A
/// refusal would also have left <c>getloadedmodules</c> refusing <em>because</em> require
/// does not work, which is a refusal propped up by another refusal.</para>
///
/// <para><strong>It is behind the loadstring gate</strong>, for the reason <c>loadfile</c>
/// is: a script can assign what it downloaded to a ModuleScript's <c>Source</c> and require
/// it instead of loadstringing it, so gating one and not the other gates nothing. The cost
/// is that an innocent local module needs the setting too, which is the honest consequence
/// of the gate being about compiling a string rather than about where the string came
/// from.</para>
///
/// <para><strong>A module is the emulated client's code, not the executor's.</strong> The
/// chunk is deliberately not registered with <see cref="LuauVm.WasChunkLoadedHere"/>, so
/// <c>isexecutorclosure</c> reports false for a function a module returns. A real executor
/// hands that compilation to Roblox's own loader; reporting the emulator's own loader
/// instead would be the emulator flattering itself, which is the same reasoning behind
/// <see cref="IApiModule.IsExecutorApi"/>.</para>
///
/// <para><strong>What the documentation does not settle.</strong> Roblox's own page gives
/// the signature and nothing else - no error text for a module that returns the wrong
/// number of values, nothing about caching, cycles, or a module that errored on a previous
/// require. The ModuleScript page says only, in a sample's comment, that a module "must
/// return exactly one value". The behaviour below is therefore decided rather than quoted,
/// and each decision is recorded on the code that makes it.</para>
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>Modules that finished loading, in the order they were required.</summary>
    /// <remarks>
    /// A list rather than a set because <c>getloadedmodules</c> hands it back and an
    /// arbitrary order would vary between runs. The registry reference each one holds lives
    /// for the life of the VM, which is what makes a second require return the same value;
    /// the count is bounded by the number of ModuleScripts a script actually requires.
    /// </remarks>
    private readonly List<RobloxInstance> _loadedModuleOrder = [];

    private readonly Dictionary<RobloxInstance, int> _loadedModules = [];

    /// <summary>Modules currently running, for cycle detection.</summary>
    private readonly HashSet<RobloxInstance> _loadingModules = [];

    /// <summary>Modules whose code raised, so a later require says so rather than re-running.</summary>
    /// <remarks>
    /// Re-running would be the plausible-looking answer and the wrong one: a module that
    /// failed halfway may have already mutated the tree, so running it again compounds the
    /// failure instead of reporting it. Roblox caches the failure too.
    /// </remarks>
    private readonly HashSet<RobloxInstance> _erroredModules = [];

    private void InstallRequire(Lua L)
    {
        L.SetGlobalHostFunction("require", Require);

        // debug.loadmodule is Roblox's, not the executor's, and it is the same compilation
        // step as require, so it lives here rather than in DebugApi. The debug table is
        // already installed by the time this module runs - it is the last one - so this
        // extends it in place.
        if (L.GetGlobal("debug") == LuaType.Table)
            L.SetHostFunction(L.AbsIndex(-1), "loadmodule", LoadModuleClosure);

        L.Pop();
    }

    /// <summary>
    /// <c>debug.loadmodule(module)</c>: the closure <c>require</c> would run, uncalled.
    /// </summary>
    /// <remarks>
    /// Undocumented by Roblox. The behaviour implemented is the one the developers who
    /// tried it reported - it hands back "the ModuleScript's executable closure that is
    /// ran on require" - and the rest is decided here.
    ///
    /// Three decisions worth not reversing. It does not touch the require cache in either
    /// direction: a module already required still compiles afresh, and a module loaded
    /// this way is not recorded as loaded, because the caller has been given the closure
    /// rather than the module's value and nothing has run. It is behind the same
    /// loadstring gate as <c>require</c>, for the reason recorded on this class - handing
    /// back a closure over downloaded Source and letting the caller call it is the same
    /// act with one step moved. And a failure to compile raises rather than answering nil,
    /// even though the reported signature allows nil, because a syntax error in the
    /// module's own Source is not the same event as "there is no closure for this".
    /// </remarks>
    private int LoadModuleClosure(Lua L)
    {
        RobloxInstance? module = _bridge.ToInstance(L, 1);

        if (module is null)
            return L.RaiseError($"debug.loadmodule expects a ModuleScript, got {L.TypeName(1)}");

        if (!RobloxClassHierarchy.IsA(module.ClassName, "ModuleScript"))
        {
            return L.RaiseError(
                $"debug.loadmodule expects a ModuleScript, got a {module.ClassName}");
        }

        if (!_context.Settings.AllowLoadstring)
        {
            _context.Console.Security($"debug.loadmodule was refused: {module.GetFullName()}");

            return L.RaiseError(
                "debug.loadmodule is disabled. It compiles a ModuleScript's Source and hands back the " +
                "closure, which is the step loadstring is gated on with the call left to the caller, " +
                "so it is off until you turn loadstring on in Settings.");
        }

        object? source = module.Properties.GetValueOrDefault("Source");

        if (source is not null and not string)
        {
            return L.RaiseError(
                $"{module.GetFullName()}.Source holds a {source.GetType().Name}, not a string, " +
                "so there is nothing to compile");
        }

        string code = (string?)source ?? "";

        _context.Console.Security($"debug.loadmodule: {module.GetFullName()} ({code.Length} bytes)");

        if (!_context.Vm.TryLoad(
                L, code, module.GetFullName(), out string compileError, registerChunk: false))
        {
            return L.RaiseError(compileError);
        }

        PushModuleEnvironment(L, module);
        L.SetFEnv(-2);

        return 1;
    }

    private int Require(Lua L)
    {
        // The forms Roblox's signature lists but this emulator cannot answer are refused by
        // what they are, before anything else, so each says the right thing. Both are
        // refusals rather than attempts for the same reason: the result of a wrong guess
        // here is a module object, and a script computes with it.
        switch (L.TypeOf(1))
        {
            case LuaType.Number:
                _context.NoteApproximated(
                    "require", "an asset id cannot be fetched: there is no asset delivery here");

                return L.RaiseError(
                    "require with an asset id is not supported by this emulator: it asks Roblox to " +
                    "download and insert the model that id names, and nothing here delivers assets. " +
                    "Build the ModuleScript and require that instead.");

            case LuaType.String:
                _context.NoteApproximated(
                    "require", "the string path form needs Luau's require-by-string configuration");

                return L.RaiseError(
                    "require with a path string is not supported by this emulator. The string form " +
                    "resolves through Luau's require-by-string rules - relative paths against the " +
                    "requiring script's own location, and aliases from a .luaurc - and this emulator " +
                    "has neither a script hierarchy on disk nor an alias map to resolve them " +
                    "against. Pass the ModuleScript itself.");
        }

        RobloxInstance? module = _bridge.ToInstance(L, 1);
        if (module is null)
        {
            return L.RaiseError(
                $"require expects a ModuleScript, got {L.TypeName(1)}");
        }

        if (!RobloxClassHierarchy.IsA(module.ClassName, "ModuleScript"))
        {
            return L.RaiseError(
                $"Attempted to call require with a {module.ClassName}, which is not a ModuleScript");
        }

        // Cached before anything else, because the whole point of the cache is that a module
        // runs once: two scripts requiring the same module must get the same value, and
        // identity is something scripts rely on.
        if (_loadedModules.TryGetValue(module, out int cached))
        {
            L.GetRef(cached);
            return 1;
        }

        if (_erroredModules.Contains(module))
        {
            return L.RaiseError(
                $"Requested module experienced an error while loading ({module.GetFullName()})");
        }

        // Luau would not detect this for us: the module's code is a fresh chunk each time, so
        // a cycle is an unbounded recursion through this host function and would exhaust the
        // C stack rather than report anything.
        if (!_loadingModules.Add(module))
        {
            return L.RaiseError(
                $"Requested module was required recursively ({module.GetFullName()})");
        }

        try
        {
            return LoadModule(L, module);
        }
        finally
        {
            _loadingModules.Remove(module);
        }
    }

    private int LoadModule(Lua L, RobloxInstance module)
    {
        if (!_context.Settings.AllowLoadstring)
        {
            _context.Console.Security(
                $"require was refused: {module.GetFullName()}");

            return L.RaiseError(
                "require is disabled. Loading a ModuleScript compiles and runs its Source, which is " +
                "the same step loadstring is gated on - a script can assign what it downloaded to a " +
                "module's Source and require that instead - so it is off until you turn loadstring " +
                "on in Settings.");
        }

        // A ModuleScript with nothing assigned to Source is an empty module, which is what
        // Roblox hands back from Instance.new: it compiles, returns nothing, and fails below
        // for returning nothing. That is a different and more useful report than "Source is
        // not a valid member".
        object? source = module.Properties.GetValueOrDefault("Source");

        if (source is not null and not string)
        {
            return L.RaiseError(
                $"{module.GetFullName()}.Source holds a {source.GetType().Name}, not a string, " +
                "so there is nothing to compile");
        }

        string code = (string?)source ?? "";

        _context.Console.Security($"require: {module.GetFullName()} ({code.Length} bytes)");

        // Named for the module, unquoted, so a runtime error inside it reads
        // "Game.Workspace.Module:3:" the way Roblox's does. Not registered as an executor
        // chunk - see the remarks on this class.
        if (!_context.Vm.TryLoad(
                L, code, module.GetFullName(), out string compileError, registerChunk: false))
        {
            _erroredModules.Add(module);

            // Raised, not returned as nil plus a message. loadstring returns a syntax error
            // because its caller asked for a function and can reasonably handle not getting
            // one; require's caller asked for a value, and there is none.
            return L.RaiseError(compileError);
        }

        PushModuleEnvironment(L, module);
        L.SetFEnv(-2);

        int before = L.Top - 1;

        LuaStatus status = L.PCall(0, -1 /* LUA_MULTRET */);

        if (status != LuaStatus.Ok)
        {
            _erroredModules.Add(module);
            return -1; // the error object is on the stack, for the trampoline to raise
        }

        int results = L.Top - before;

        if (results != 1)
        {
            L.Pop(results);
            _erroredModules.Add(module);

            return L.RaiseError(
                $"Module code did not return exactly one value ({module.GetFullName()} returned " +
                $"{results})");
        }

        _loadedModules[module] = L.Ref(-1);
        _loadedModuleOrder.Add(module);

        return 1;
    }

    /// <summary>
    /// Builds the environment a module's chunk runs in: the executor's globals, with
    /// <c>script</c> pointing at the module.
    /// </summary>
    /// <remarks>
    /// A module cannot simply share the executor environment the way a loadstring'd chunk
    /// does, because <c>script</c> inside a ModuleScript is the module - a script reading
    /// <c>script.Parent</c> to find its siblings is the commonest thing a module does, and
    /// handing it the editor's own detached <c>script</c> would answer silently and wrongly.
    ///
    /// Everything else falls through to the shared environment, writes included: the
    /// metatable's <c>__newindex</c> is the executor environment itself, so a bare global
    /// assigned inside a module is visible to the caller afterwards exactly as it is from
    /// loadstring. Only <c>script</c> is shadowed, and it is a raw key, so neither
    /// metamethod fires for it.
    /// </remarks>
    private void PushModuleEnvironment(Lua L, RobloxInstance module)
    {
        L.NewTable();

        _bridge.PushInstance(L, module);
        L.RawSetField(-2, "script");

        L.NewTable();
        _context.Vm.PushGlobalEnv(L);
        L.PushValue(-1);
        L.SetField(-3, "__index");
        L.SetField(-2, "__newindex");
        L.SetMetatable(-2);
    }
}
