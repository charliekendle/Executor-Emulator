using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Emulator.Luau;

/// <summary>
/// A function implemented in C# and callable from Luau.
/// </summary>
/// <remarks>
/// Return the number of results pushed, or call <see cref="Lua.RaiseError"/> and return
/// its value (-1) to raise a Luau error. Throwing is also supported - the dispatcher
/// converts an exception into a Luau error - but returning is cheaper and is what the
/// built-in APIs do for expected failures.
/// </remarks>
public delegate int HostFunction(Lua L);

/// <summary>
/// Routes Luau calls into managed code.
/// </summary>
/// <remarks>
/// The VM is given one native trampoline (see luauhost.cpp) rather than per-function
/// managed pointers, because a managed exception must not unwind through the VM's own
/// error handling. The trampoline passes back an integer id, which this registry maps
/// to the delegate. Ids are registered against the state that owns them so closing a
/// VM can release its entries.
/// </remarks>
internal static unsafe class HostFunctionRegistry
{
    /// <param name="Name">
    /// The name the function is registered and pushed under, which is also its Luau debug
    /// name - bare, as a real client's is: <c>Instance.new</c> answers "new".
    /// </param>
    /// <param name="LogName">
    /// How the environment log writes it, qualified by the table it lives in. The two
    /// differ because the log's script view has to produce a line that would run, and
    /// <c>new("Part")</c> would not.
    /// </param>
    private sealed record Entry(
        IntPtr Owner, string Name, string LogName, HostFunction Function, bool IsExecutorApi);

    private static readonly ConcurrentDictionary<int, Entry> Entries = new();

    /// <summary>
    /// Whether the functions a state is currently registering belong to the executor.
    /// </summary>
    /// <remarks>
    /// Per state rather than one global flag because several VMs exist at once - each
    /// test fixture builds its own on its own thread - and they install their modules
    /// independently.
    /// </remarks>
    private static readonly ConcurrentDictionary<IntPtr, bool> Origins = new();

    /// <summary>
    /// The table the functions a state is currently registering live in, if any. Per
    /// state for the same reason <see cref="Origins"/> is.
    /// </summary>
    private static readonly ConcurrentDictionary<IntPtr, string> Scopes = new();

    /// <summary>
    /// The tracer watching each state, for the states that have one.
    /// </summary>
    /// <remarks>
    /// Per state for the same reason <see cref="Origins"/> is, and absent rather than
    /// disabled when nothing is watching: <see cref="Dispatch"/> runs on every call a
    /// script makes, and an empty dictionary costs it one check.
    /// </remarks>
    private static readonly ConcurrentDictionary<IntPtr, IEnvironmentTracer> Tracers = new();

    private static int _nextId;
    private static int _dispatchInstalled;

    /// <summary>
    /// How many host frames deep this thread is, so a tracer can show that one call
    /// happened inside another.
    /// </summary>
    /// <remarks>
    /// Per thread, not per state: each VM has its own thread, and a coroutine runs on the
    /// same one. Maintained whether or not anything is watching, which costs an increment
    /// on a field already in cache - cheaper than branching on the tracer twice.
    /// </remarks>
    [ThreadStatic]
    private static int _depth;

    internal static void SetTracer(IntPtr state, IEnvironmentTracer? tracer)
    {
        IntPtr owner = OwnerOf(state);

        if (tracer is null)
            Tracers.TryRemove(owner, out _);
        else
            Tracers[owner] = tracer;
    }

    /// <summary>
    /// Resumes <paramref name="thread"/> and tells the tracer, if one is watching, when it
    /// starts and when it hands control back. See <see cref="Lua.Resume(Lua, int, string)"/>.
    /// </summary>
    internal static LuaStatus TracedResume(Lua thread, Lua from, int nargs, string reason)
    {
        // Counted rather than a set, because a thread can be resumed by the emulator from
        // inside its own earlier resume only after yielding, and the count stays honest.
        ResumedByHost.TryGetValue(thread.State, out int nested);
        ResumedByHost[thread.State] = nested + 1;

        try
        {
            return TracedResumeCore(thread, from, nargs, reason);
        }
        finally
        {
            if (nested == 0)
                ResumedByHost.Remove(thread.State);
            else
                ResumedByHost[thread.State] = nested;
        }
    }

    /// <summary>
    /// Whether the emulator itself is resuming <paramref name="thread"/> right now, through
    /// <see cref="Lua.Resume(Lua, int, string)"/>: the main chunk, a handler, a spawned or
    /// scheduled thread. False for a coroutine a script made and resumed itself.
    /// </summary>
    /// <remarks>
    /// This is what lets <c>task.wait</c> yield where a real client's would without
    /// disturbing the callers that expect a resumed thread to finish before they go on.
    /// Per OS thread, as <see cref="_depth"/> is: each VM has its own.
    /// </remarks>
    internal static bool IsResumedByHost(Lua thread) =>
        ResumedByHost is { Count: > 0 } resumed && resumed.ContainsKey(thread.State);

    [ThreadStatic]
    private static Dictionary<IntPtr, int>? _resumedByHost;

    private static Dictionary<IntPtr, int> ResumedByHost => _resumedByHost ??= [];

    private static LuaStatus TracedResumeCore(Lua thread, Lua from, int nargs, string reason)
    {
        IEnvironmentTracer? tracer = TracerFor(from.State);

        if (tracer is null)
            return (LuaStatus)LuauNative.Resume(thread.State, from.State, nargs);

        int depth = _depth;
        int top = thread.Top;

        try
        {
            tracer.ThreadResuming(thread, reason, nargs, depth);
        }
        catch (Exception ex)
        {
            tracer.Failed(reason, $"{ex.GetType().Name}: {ex.Message}");
        }

        CheckThreadBalance(tracer, thread, reason, top);

        var status = (LuaStatus)LuauNative.Resume(thread.State, from.State, nargs);

        top = thread.Top;

        try
        {
            tracer.ThreadSuspended(thread, status, depth);
        }
        catch (Exception ex)
        {
            tracer.Failed(reason, $"{ex.GetType().Name}: {ex.Message}");
        }

        CheckThreadBalance(tracer, thread, reason, top);
        return status;
    }

    private static void CheckThreadBalance(IEnvironmentTracer tracer, Lua thread, string reason, int expected)
    {
        if (thread.Top == expected)
            return;

        tracer.Failed(reason, $"the tracer left the thread's stack at {thread.Top} where it was {expected}");
        thread.Top = expected;
    }

    internal static IEnvironmentTracer? TracerFor(IntPtr state) =>
        Tracers.IsEmpty ? null : Tracers.GetValueOrDefault(OwnerOf(state));

    /// <summary>
    /// Declares whether the host functions registered next are the executor's own or the
    /// emulated engine's. <c>isexecutorclosure</c> is the only thing that reads it.
    /// </summary>
    internal static void SetOrigin(IntPtr state, bool isExecutorApi) =>
        Origins[OwnerOf(state)] = isExecutorApi;

    /// <summary>
    /// Declares the table the host functions registered next live in, so the environment
    /// log can write <c>Instance.new(…)</c> where the function itself is called "new".
    /// Null for the globals.
    /// </summary>
    internal static void SetScope(IntPtr state, string? scope)
    {
        IntPtr owner = OwnerOf(state);

        if (scope is null)
            Scopes.TryRemove(owner, out _);
        else
            Scopes[owner] = scope;
    }

    internal static int Register(IntPtr state, string name, HostFunction function)
    {
        EnsureDispatchInstalled();

        IntPtr owner = OwnerOf(state);

        string logName = Scopes.TryGetValue(owner, out string? scope) ? $"{scope}.{name}" : name;

        int id = Interlocked.Increment(ref _nextId);

        Entries[id] = new Entry(
            owner, name, logName, function, Origins.GetValueOrDefault(owner, true));

        return id;
    }

    /// <summary>
    /// True if host function <paramref name="id"/> is one of the executor's own rather
    /// than a stand-in for something the Roblox engine provides.
    /// </summary>
    internal static bool IsExecutorApi(int id) =>
        Entries.TryGetValue(id, out Entry? entry) && entry.IsExecutorApi;

    /// <summary>
    /// The main thread of a state, so that coroutines created from it share one owner and
    /// closing the VM releases everything it registered.
    /// </summary>
    private static IntPtr OwnerOf(IntPtr state)
    {
        IntPtr owner = LuauNative.MainThread(state);
        return owner == IntPtr.Zero ? state : owner;
    }

    /// <summary>Drops every function registered against a state that is being closed.</summary>
    internal static void ReleaseAll(IntPtr owner)
    {
        foreach (KeyValuePair<int, Entry> kvp in Entries)
        {
            if (kvp.Value.Owner == owner)
                Entries.TryRemove(kvp.Key, out _);
        }

        Origins.TryRemove(owner, out _);
        Tracers.TryRemove(owner, out _);
    }

    internal static int Count => Entries.Count;

    private static void EnsureDispatchInstalled()
    {
        if (Interlocked.Exchange(ref _dispatchInstalled, 1) == 1)
            return;

        LuauNative.SetHostDispatch(&Dispatch);
    }

    /// <summary>
    /// The single entry point the native trampoline calls.
    /// </summary>
    /// <remarks>
    /// Nothing may escape this frame as a managed exception: the caller is C++ and will
    /// raise a Luau error on a -1 return, which is the only legal way back into the VM.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Dispatch(IntPtr state, int id)
    {
        var L = new Lua(state);

        if (!Entries.TryGetValue(id, out Entry? entry))
            return L.RaiseError($"host function #{id} is no longer registered");

        IEnvironmentTracer? tracer = TracerFor(state);
        int depth = _depth++;

        try
        {
            if (tracer is not null)
                TraceCall(tracer, L, entry, depth);

            int results = entry.Function(L);

            if (tracer is not null)
            {
                // -1 is the error return: the error object is on the stack in place of
                // results, and this frame is about to raise it natively rather than
                // throw. It is the path most of the emulated APIs take for an expected
                // failure (landmine 8), so a tracer that only watched the catch blocks
                // below would miss nearly every error a script actually sees.
                // A yield is not an error and returns nothing yet: the call is reported as
                // returning no values, and what the thread is woken with arrives later.
                if (results == Lua.YieldReturn)
                    TraceReturn(tracer, L, entry, 0, depth);
                else if (results < 0)
                    TraceRaise(tracer, L, entry, depth);
                else
                    TraceReturn(tracer, L, entry, results, depth);
            }

            return results;
        }
        catch (LuauArgumentException ex)
        {
            // luaL_typeerrorL's two forms: an argument that is absent is "missing", not "no value".
            string message = ex.Actual switch
            {
                null => $"invalid argument #{ex.Argument} to '{entry.Name}' ({ex.Expected})",
                "no value" => $"missing argument #{ex.Argument} to '{entry.Name}' ({ex.Expected} expected)",
                _ => $"invalid argument #{ex.Argument} to '{entry.Name}' ({ex.Expected} expected, got {ex.Actual})",
            };
            TraceError(tracer, entry, message, depth);
            return L.RaiseError(message);
        }
        catch (LuauRaisedException ex)
        {
            TraceError(tracer, entry, ex.Message, depth);
            return ex.PushError(L);
        }
        catch (NotSupportedException ex)
        {
            // A refusal, and its message already names what is refused and why.
            TraceError(tracer, entry, ex.Message, depth);
            return L.RaiseError(ex.Message);
        }
        catch (Exception ex)
        {
            // A managed bug in an emulated API must surface as a script-visible error
            // rather than tearing down the process.
            string message = $"{entry.Name}: {ex.GetType().Name}: {ex.Message}";
            TraceError(tracer, entry, message, depth);
            return L.RaiseError(message);
        }
        finally
        {
            _depth = depth;
        }
    }

    // --------------------------------------------------------------- tracing

    /// <summary>
    /// Reports a call to the tracer, leaving the script unaffected by anything the
    /// tracer gets wrong.
    /// </summary>
    /// <remarks>
    /// The two guards here are not defensive habit. A tracer that threw would be turned
    /// into a Luau error by the catch blocks above and so would break the script it is
    /// watching, and a tracer that left a value on the stack would shift the arguments
    /// the host function is about to read - or, worse, the results it has already
    /// counted. Both are reported through <see cref="IEnvironmentTracer.Failed"/>, which
    /// is loud, rather than passed on to the script, which would be wrong.
    /// </remarks>
    private static void TraceCall(IEnvironmentTracer tracer, Lua L, Entry entry, int depth)
    {
        int top = L.Top;

        try
        {
            tracer.HostCall(L, entry.LogName, entry.IsExecutorApi, depth);
        }
        catch (Exception ex)
        {
            tracer.Failed(entry.LogName, $"{ex.GetType().Name}: {ex.Message}");
        }


        CheckBalance(tracer, L, entry, top);
    }

    private static void TraceReturn(IEnvironmentTracer tracer, Lua L, Entry entry, int results, int depth)
    {
        int top = L.Top;

        try
        {
            tracer.HostReturn(L, entry.LogName, results, depth);
        }
        catch (Exception ex)
        {
            tracer.Failed(entry.LogName, $"{ex.GetType().Name}: {ex.Message}");
        }

        CheckBalance(tracer, L, entry, top);
    }

    /// <summary>
    /// Reports the error object a host function left on the stack for this frame to
    /// raise.
    /// </summary>
    /// <remarks>
    /// Read raw: a script can raise any value, and <c>lua_tolstring</c> coerces a number
    /// in place, which would rewrite the error object on its way out.
    /// </remarks>
    private static void TraceRaise(IEnvironmentTracer tracer, Lua L, Entry entry, int depth)
    {
        string message = L.TypeOf(-1) == LuaType.String
            ? L.ToStringValue(-1) ?? ""
            : $"error object is a {L.TypeName(-1)} value";

        TraceError(tracer, entry, message, depth);
    }

    private static void TraceError(IEnvironmentTracer? tracer, Entry entry, string message, int depth)
    {
        if (tracer is null)
            return;

        try
        {
            tracer.HostError(entry.LogName, message, depth);
        }
        catch (Exception ex)
        {
            tracer.Failed(entry.LogName, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void CheckBalance(IEnvironmentTracer tracer, Lua L, Entry entry, int expected)
    {
        if (L.Top == expected)
            return;

        tracer.Failed(entry.LogName, $"the tracer left the stack at {L.Top} where it was {expected}");
        L.Top = expected;
    }
}

/// <summary>Raised by the Check* helpers; the dispatcher turns it into a Luau argument error.</summary>
public sealed class LuauArgumentException(int argument, string expected, string? actual)
    : Exception(actual is null
        ? $"invalid argument #{argument} ({expected})"
        : $"invalid argument #{argument} ({expected} expected, got {actual})")
{
    public int Argument { get; } = argument;

    /// <summary>A type name, or with <see cref="Actual"/> null the whole parenthesis.</summary>
    public string Expected { get; } = expected;

    /// <summary>
    /// What was passed, or null for <c>luaL_argerror</c>'s form, which names no actual type:
    /// <c>invalid argument #1 to 'spawn' (function or thread expected)</c>.
    /// </summary>
    public string? Actual { get; } = actual;

    /// <summary><c>luaL_argerror(L, argument, message)</c>.</summary>
    public static LuauArgumentException Plain(int argument, string message) => new(argument, message, null);
}

/// <summary>
/// A Luau error raised by an operation managed code asked for, on its way back to Luau.
/// </summary>
/// <remarks>
/// The error object is held in the registry rather than left on the stack: a script can
/// raise any value, and the managed frames between here and the dispatcher restore the
/// stack top in their finally blocks, which would drop it.
/// </remarks>
public sealed class LuauRaisedException : Exception
{
    private readonly int _errorRef;

    private LuauRaisedException(string message, int errorRef) : base(message) => _errorRef = errorRef;

    /// <summary>Pops the error object off the top of the stack.</summary>
    internal static LuauRaisedException Take(Lua L)
    {
        string message = L.TypeOf(-1) == LuaType.String
            ? L.ToStringValue(-1)!
            : $"error object is a {L.TypeName(-1)} value";

        int errorRef = L.Ref(-1);
        L.Pop();
        return new LuauRaisedException(message, errorRef);
    }

    /// <summary>Pushes the original error object and returns -1 for the trampoline to raise it.</summary>
    internal int PushError(Lua L)
    {
        L.GetRef(_errorRef);
        L.Unref(_errorRef);
        return -1;
    }
}
