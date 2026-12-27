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
    private sealed record Entry(IntPtr Owner, string Name, HostFunction Function, bool IsExecutorApi);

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

    private static int _nextId;
    private static int _dispatchInstalled;

    /// <summary>
    /// Declares whether the host functions registered next are the executor's own or the
    /// emulated engine's. <c>isexecutorclosure</c> is the only thing that reads it.
    /// </summary>
    internal static void SetOrigin(IntPtr state, bool isExecutorApi) =>
        Origins[OwnerOf(state)] = isExecutorApi;

    internal static int Register(IntPtr state, string name, HostFunction function)
    {
        EnsureDispatchInstalled();

        IntPtr owner = OwnerOf(state);

        int id = Interlocked.Increment(ref _nextId);
        Entries[id] = new Entry(owner, name, function, Origins.GetValueOrDefault(owner, true));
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

        try
        {
            return entry.Function(L);
        }
        catch (LuauArgumentException ex)
        {
            return L.RaiseError($"invalid argument #{ex.Argument} to '{entry.Name}' ({ex.Expected} expected, got {ex.Actual})");
        }
        catch (LuauRaisedException ex)
        {
            return ex.PushError(L);
        }
        catch (Exception ex)
        {
            // A managed bug in an emulated API must surface as a script-visible error
            // rather than tearing down the process.
            return L.RaiseError($"{entry.Name}: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>Raised by the Check* helpers; the dispatcher turns it into a Luau argument error.</summary>
public sealed class LuauArgumentException(int argument, string expected, string actual)
    : Exception($"invalid argument #{argument} ({expected} expected, got {actual})")
{
    public int Argument { get; } = argument;

    public string Expected { get; } = expected;

    public string Actual { get; } = actual;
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
