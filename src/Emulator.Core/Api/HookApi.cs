using Emulator.Core.Roblox;
using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// Function and metamethod hooking, caller identity, and namecall interception.
/// </summary>
/// <remarks>
/// These work by replacing a Luau <c>Closure</c>'s body in place, so every existing
/// reference to the function calls the replacement — the same mechanism a real executor
/// uses. None of it needs Roblox engine internals; it needs Luau internals, which are
/// available because the VM is linked statically.
///
/// The one real constraint is Luau's closure layout: a closure's upvalue array is sized
/// when it is allocated, so a replacement needing more upvalues than the target was
/// built with has nowhere to put them. When that happens the error says so precisely
/// rather than failing vaguely.
/// </remarks>
public sealed class HookApi : IApiModule
{
    public string Name => "hooks";

    /// <summary>
    /// Compiled factory that wraps any callable in a Lua closure.
    /// </summary>
    /// <remarks>
    /// Needed when a Lua function is hooked with a C function: a Lua closure cannot take
    /// a C body in place, so the C function is wrapped in a one-upvalue Lua closure first
    /// and the Lua-over-Lua swap is used instead.
    /// </remarks>
    private const string WrapperFactorySource = """
        return function(inner)
            return function(...)
                return inner(...)
            end
        end
        """;

    /// <summary>
    /// Builds the table <c>restorefunction</c> reads: hooked closure -> first original.
    /// </summary>
    /// <remarks>
    /// Weak keys, so a hooked function nothing refers to any more does not keep its
    /// original alive. Keyed by the closure object rather than by a pointer because a
    /// pointer would survive the collection of the thing it pointed at and could be
    /// reused by a later allocation.
    /// </remarks>
    private const string OriginalsTableSource = """
        return setmetatable({}, { __mode = "k" })
        """;

    private int _wrapperFactoryRef = -1;
    private int _originalsRef = -1;
    private ExecutorContext _context = null!;

    public void Install(Lua L, ExecutorContext context)
    {
        _context = context;

        BuildWrapperFactory(L, context);
        _originalsRef = BuildChunk(L, context, OriginalsTableSource, "HookOriginals");

        L.SetGlobalHostFunction("hookfunction", lua => HookFunction(lua, context));
        L.SetGlobalHostFunction("replaceclosure", lua => HookFunction(lua, context));
        L.SetGlobalHostFunction("hookmetamethod", lua => HookMetamethod(lua, context));

        L.SetGlobalHostFunction("iscclosure", lua =>
        {
            lua.PushBoolean(lua.IsFunction(1) && lua.IsCClosure(1));
            return 1;
        });

        L.SetGlobalHostFunction("islclosure", lua =>
        {
            lua.PushBoolean(lua.IsFunction(1) && !lua.IsCClosure(1));
            return 1;
        });

        L.SetGlobalHostFunction("clonefunction", lua =>
        {
            if (!lua.IsFunction(1))
                return lua.RaiseError("clonefunction expects a function");

            if (lua.IsCClosure(1))
            {
                // Luau's own clone covers Lua closures only. Rebuilding the C closure
                // keeps the copy a C closure, which a Lua wrapper would not; fall back
                // to wrapping only if the rebuild is impossible.
                if (lua.CloneCClosure(1))
                    return 1;

                return WrapCallable(lua, 1);
            }

            lua.CloneFunction(1);
            return 1;
        });

        L.SetGlobalHostFunction("newcclosure", lua =>
        {
            if (!lua.IsFunction(1))
                return lua.RaiseError("newcclosure expects a function");

            string debugName = lua.OptString(2, "newcclosure");

            lua.PushValue(1);

            if (!lua.PushNewCClosure(debugName))
            {
                lua.Pop();
                return lua.RaiseError("newcclosure: the wrapper could not be created");
            }

            return 1;
        });

        L.SetGlobalHostFunction("restorefunction", lua => RestoreFunction(lua));

        L.SetGlobalHostFunction("isexecutorclosure", lua =>
        {
            if (!lua.IsFunction(1))
                return lua.RaiseError("isexecutorclosure expects a function");

            lua.PushBoolean(IsExecutorClosure(lua, 1, context));
            return 1;
        });

        L.SetGlobalHostFunction("getfunctionhash", lua => GetFunctionHash(lua));

        L.SetGlobalHostFunction("getnamecallmethod", lua =>
        {
            string? method = lua.NamecallMethod();

            if (method is null)
            {
                // Outside a __namecall there is genuinely no method name to report.
                lua.PushNil();
                return 1;
            }

            lua.PushString(method);
            return 1;
        });

        L.SetGlobalHostFunction("checkcaller", lua =>
        {
            lua.PushBoolean(ThreadTagger.IsExecutorThread(lua));
            return 1;
        });

        L.SetGlobalHostFunction("getcallingscript", lua =>
        {
            // The script global for the run in progress.
            if (lua.GetGlobal("script") == LuaType.Nil)
            {
                lua.Pop();
                lua.PushNil();
            }

            return 1;
        });
    }

    private void BuildWrapperFactory(Lua L, ExecutorContext context) =>
        _wrapperFactoryRef = BuildChunk(L, context, WrapperFactorySource, "HookWrapper");

    /// <summary>Runs a one-line Luau chunk at install time and refs its single result.</summary>
    private static int BuildChunk(Lua L, ExecutorContext context, string source, string chunkName)
    {
        int baseTop = L.Top;

        if (!context.Vm.TryLoad(L, source, chunkName, out string error))
            throw new InvalidOperationException($"{chunkName} failed to compile: {error}");

        if (L.PCall(0, 1) != LuaStatus.Ok)
        {
            string message = L.ToStringValue(-1) ?? "unknown error";
            L.Top = baseTop;
            throw new InvalidOperationException($"{chunkName} failed to run: {message}");
        }

        int reference = L.Ref(-1);
        L.Pop();
        return reference;
    }

    /// <summary>Wraps the callable at <paramref name="idx"/> in a Lua closure.</summary>
    private int WrapCallable(Lua L, int idx)
    {
        L.GetRef(_wrapperFactoryRef);
        L.PushValue(L.AbsIndex(idx));

        if (L.PCall(1, 1) != LuaStatus.Ok)
        {
            string message = L.ToStringValue(-1) ?? "unknown error";
            L.Pop();
            return L.RaiseError($"could not wrap the function: {message}");
        }

        return 1;
    }

    /// <summary>
    /// <c>hookfunction(target, replacement)</c>. Returns a callable original.
    /// </summary>
    private int HookFunction(Lua L, ExecutorContext context)
    {
        if (!L.IsFunction(1))
            return L.RaiseError("hookfunction expects a function as its first argument");

        if (!L.IsFunction(2))
            return L.RaiseError("hookfunction expects a function as its second argument");

        int result = PerformHook(L, 1, 2, context);
        return result != 0 ? result : 1;
    }

    private int PerformHook(Lua L, int targetArg, int replArg, ExecutorContext context)
    {
        targetArg = L.AbsIndex(targetArg);
        replArg = L.AbsIndex(replArg);

        // Snapshot the original first. It must be a distinct closure object, or the
        // "original" handed back would alias the closure whose body is about to change
        // and calling it would re-enter the hook.
        if (!L.CloneAnyFunction(targetArg))
            return L.RaiseError("hookfunction: the target could not be copied");

        int originalIndex = L.Top;

        int needed = L.UpvalueCount(replArg);
        HookResult outcome = L.HookFunction(targetArg, replArg);

        if (outcome == HookResult.NeedsLuaWrapper)
        {
            // Lua target, C replacement: a Lua closure cannot take a C body in place, so
            // wrap the replacement and retry as Lua over Lua.
            L.PushValue(replArg);

            if (WrapCallableRaw(L) != 0)
                return L.RaiseError("hookfunction: the replacement could not be wrapped");

            // The wrapper's count, not the replacement's: it is what has to fit.
            needed = L.UpvalueCount(L.Top);
            outcome = L.HookFunction(targetArg, L.Top);
            L.Pop();
        }

        if (outcome != HookResult.Ok)
        {
            string reason = outcome switch
            {
                HookResult.TooManyUpvalues =>
                    $"the replacement needs {needed} upvalue(s) but the target was allocated with " +
                    $"{L.UpvalueCount(targetArg)}. A Luau closure's upvalue array is fixed when it is created, so a " +
                    "body needing more has nowhere to store them. Wrap the replacement in a function that captures less.",
                HookResult.NoUpvalueSlot =>
                    "the target is a C closure with no upvalue slots, so there is nowhere to store the replacement.",
                HookResult.NotAFunction => "one of the arguments is not a function.",
                _ => $"unexpected result {outcome}.",
            };

            context.Console.Warning($"hookfunction failed: {reason}");
            return L.RaiseError($"hookfunction: {reason}");
        }

        RememberOriginal(L, targetArg, originalIndex);

        L.PushValue(originalIndex);
        return 0;
    }

    /// <summary>
    /// Records the first original for a target, so <c>restorefunction</c> can get back to
    /// it however many times the function is hooked afterwards.
    /// </summary>
    /// <remarks>
    /// Only the first is kept. sUNC specifies restorefunction as restoring "the very
    /// first original function, even if it has been hooked multiple times", and the
    /// clone taken before a second hook is already the first hook's replacement.
    /// </remarks>
    private void RememberOriginal(Lua L, int targetIdx, int originalIdx)
    {
        targetIdx = L.AbsIndex(targetIdx);
        originalIdx = L.AbsIndex(originalIdx);

        int baseTop = L.Top;

        L.GetRef(_originalsRef);
        int tableIdx = L.AbsIndex(-1);

        L.PushValue(targetIdx);

        if (L.RawGet(tableIdx) == LuaType.Function)
        {
            L.Top = baseTop;
            return;
        }

        L.Pop();

        L.PushValue(targetIdx);
        L.PushValue(originalIdx);
        L.RawSet(tableIdx);

        L.Top = baseTop;
    }

    /// <summary><c>restorefunction(f)</c>. Returns nothing.</summary>
    private int RestoreFunction(Lua L)
    {
        if (!L.IsFunction(1))
            return L.RaiseError("restorefunction expects a function");

        L.GetRef(_originalsRef);
        int tableIdx = L.AbsIndex(-1);

        L.PushValue(1);

        if (L.RawGet(tableIdx) != LuaType.Function)
        {
            L.Pop(2);
            return L.RaiseError("restorefunction: function is not hooked");
        }

        int originalIdx = L.AbsIndex(-1);

        HookResult outcome = L.HookFunction(1, originalIdx);

        if (outcome != HookResult.Ok)
        {
            L.Pop(2);

            // A hook leaves the upvalue count alone, so the original always fits. Say so
            // rather than claiming the function was restored, should that ever change.
            return L.RaiseError(
                $"restorefunction: the original could not be put back ({outcome}). " +
                "A Luau closure's upvalue array is fixed when it is created, so an original " +
                "needing more upvalues than the hooked closure now reports has nowhere to store them.");
        }

        // The function is itself again, so it is no longer hooked.
        L.PushValue(1);
        L.PushNil();
        L.RawSet(tableIdx);

        L.Pop(2);
        return 0;
    }

    /// <summary>
    /// Whether the function at <paramref name="idx"/> is one the executor produced.
    /// </summary>
    /// <remarks>
    /// Two cases, neither of them a guess. A C closure is the emulator's if its body is
    /// the host trampoline or the newcclosure forwarder, which is a pointer comparison. A
    /// Lua closure is the emulator's if its chunk is one this VM compiled, and the VM
    /// records every chunk name it loads.
    /// </remarks>
    internal static bool IsExecutorClosure(Lua L, int idx, ExecutorContext context)
    {
        if (L.IsCClosure(idx))
            return L.IsExecutorCClosure(idx);

        // A negative level means "the function at this stack index" rather than a frame.
        if (!L.GetInfo(-(L.Top - L.AbsIndex(idx) + 1), out string source, out _, out _))
            return false;

        return context.Vm.WasChunkLoadedHere(source);
    }

    /// <summary>
    /// <c>getfunctionhash(f)</c>: the SHA-384 of the function's constants followed by its
    /// instructions, in lower-case hex.
    /// </summary>
    /// <remarks>
    /// Constants are part of the input because the instructions alone do not distinguish
    /// <c>return "a"</c> from <c>return "b"</c> - both compile to a load of constant 0
    /// and a return. sUNC requires those to hash differently and two identical functions
    /// to hash the same, which hashing the proto's own constants and code gives exactly.
    /// </remarks>
    private static int GetFunctionHash(Lua L)
    {
        if (!L.IsFunction(1))
            return L.RaiseError("getfunctionhash: lua function expected");

        byte[]? bytes = L.ProtoBytes(1);

        if (bytes is null)
        {
            // A C closure has no instructions or constants to hash; there is nothing to
            // return that would mean anything.
            return L.RaiseError("getfunctionhash: lua function expected, got a C closure");
        }

        L.PushString(Convert.ToHexStringLower(System.Security.Cryptography.SHA384.HashData(bytes)));
        return 1;
    }

    /// <summary>Wraps the value on top of the stack, replacing it with the wrapper.</summary>
    private int WrapCallableRaw(Lua L)
    {
        L.GetRef(_wrapperFactoryRef);
        L.Insert(-2); // factory below the function

        if (L.PCall(1, 1) != LuaStatus.Ok)
        {
            L.Pop();
            return -1;
        }

        return 0;
    }

    /// <summary>
    /// <c>hookmetamethod(object, name, replacement)</c>.
    /// </summary>
    /// <remarks>
    /// Resolves the metatable raw, temporarily lifts its read-only flag, and hooks the
    /// named metamethod. Works on emulated Roblox instances because their metatable is a
    /// real Luau table the emulator owns.
    /// </remarks>
    private int HookMetamethod(Lua L, ExecutorContext context)
    {
        string name = L.CheckString(2);

        if (!L.IsFunction(3))
            return L.RaiseError("hookmetamethod expects a function as its third argument");

        if (!L.GetMetatable(1))
            return L.RaiseError("hookmetamethod: the value has no metatable");

        int metatableIdx = L.AbsIndex(-1);

        bool wasReadOnly = L.GetReadOnly(metatableIdx);
        if (wasReadOnly)
            L.SetReadOnly(metatableIdx, false);

        try
        {
            if (L.RawGetField(metatableIdx, name) != LuaType.Function)
            {
                L.Pop();
                return L.RaiseError($"hookmetamethod: '{name}' is not a function on that metatable");
            }

            int existingIdx = L.AbsIndex(-1);

            // Replacing the metamethod's body keeps the metatable entry identical, so
            // anything already holding a reference to it sees the hook too.
            int result = PerformHook(L, existingIdx, 3, context);
            if (result != 0)
                return result;

            return 1;
        }
        finally
        {
            if (wasReadOnly)
                L.SetReadOnly(metatableIdx, true);
        }
    }
}

/// <summary>
/// Marks the Luau threads the emulator creates to run user scripts.
/// </summary>
/// <remarks>
/// A thread inherits the mark of the one that creates it, so a script's coroutines and
/// scheduled functions carry it too. The emulated engine has to set it by hand when it
/// calls a script's function back, since it does that from a thread of its own.
///
/// This is what gives <c>checkcaller</c> a real answer. A sentinel pointer is stored in
/// the thread's own data slot, so the check is a pointer comparison with no lookup.
/// </remarks>
public static class ThreadTagger
{
    // The whole tag lives in the pointer Luau copies to every thread a thread makes, so a
    // coroutine starts with its creator's origin and identity, and nothing has to be cleaned
    // up when one is collected. A table keyed by thread address did have to be: addresses are
    // reused, and a new coroutine could start with a dead one's identity.
    private const long Marker = 0x4558_4543; // "EXEC", so no other subsystem's tag is mistaken for one
    private const int MarkerShift = 16;
    private const long ExecutorBit = 1 << 8;
    private const long IdentityMask = 0xFF;

    public static void MarkExecutorThread(Lua L) => L.SetThreadData(Tag(true, ThreadIdentity.Default));

    public static bool IsExecutorThread(Lua L) => IsExecutorTag(L.GetThreadData());

    public static bool IsExecutorTag(IntPtr tag) => IsTag(tag) && (tag & ExecutorBit) != 0;

    /// <summary>
    /// The thread's identity. A thread with no tag is the emulated engine's own, which nothing
    /// is kept from.
    /// </summary>
    public static int IdentityOf(Lua L)
    {
        IntPtr tag = L.GetThreadData();
        return IsTag(tag) ? (int)(tag & IdentityMask) : ThreadIdentity.Default;
    }

    public static void SetIdentity(Lua L, int identity) =>
        L.SetThreadData(Tag(IsExecutorThread(L), identity));

    private static bool IsTag(IntPtr tag) => (long)tag >> MarkerShift == Marker;

    private static IntPtr Tag(bool executor, int identity) =>
        (IntPtr)((Marker << MarkerShift) | (executor ? ExecutorBit : 0) | (long)identity);
}
