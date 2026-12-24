using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// Projects the managed Roblox object graph into Luau.
/// </summary>
/// <remarks>
/// Instances, signals and connections are tagged userdata holding a small integer handle
/// into a managed table, not Luau tables carrying their own state. Two reasons:
///
/// * Identity. Roblox code compares instances with <c>==</c> and uses them as table
///   keys, so the same instance must always be the same Luau value. Each handle caches
///   the userdata in the registry and returns it again, which gives reference equality
///   for free and keeps the object alive while Luau holds it.
/// * Opacity. A userdata cannot be walked or mutated by a script the way a table can, so
///   a script cannot reach into the emulator's bookkeeping - only the metatable's
///   <c>__index</c> and <c>__newindex</c> decide what is visible.
/// </remarks>
public sealed class RobloxBridge
{
    internal const int InstanceTag = 1;
    internal const int SignalTag = 2;
    internal const int ConnectionTag = 3;

    private readonly List<RobloxInstance> _instances = [];
    private readonly Dictionary<RobloxInstance, int> _instanceHandles = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, int> _instanceUserdataRefs = [];

    private readonly List<RobloxSignal> _signals = [];
    private readonly Dictionary<RobloxSignal, int> _signalHandles = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, int> _signalUserdataRefs = [];

    private readonly List<RobloxSignal.Connection> _connections = [];

    private readonly ExecutorContext _context;

    /// <summary>Signals that have had something queued and need dispatching.</summary>
    private readonly HashSet<RobloxSignal> _dirtySignals = new(ReferenceEqualityComparer.Instance);

    public RobloxBridge(ExecutorContext context)
    {
        _context = context;
    }

    public RobloxInstance? DataModel { get; internal set; }

    // ----------------------------------------------------------- handles

    internal int HandleFor(RobloxInstance instance)
    {
        if (_instanceHandles.TryGetValue(instance, out int existing))
            return existing;

        _instances.Add(instance);
        int handle = _instances.Count - 1;
        _instanceHandles[instance] = handle;
        return handle;
    }

    internal RobloxInstance? InstanceAt(int handle) =>
        handle >= 0 && handle < _instances.Count ? _instances[handle] : null;

    internal int HandleFor(RobloxSignal signal)
    {
        if (_signalHandles.TryGetValue(signal, out int existing))
            return existing;

        _signals.Add(signal);
        int handle = _signals.Count - 1;
        _signalHandles[signal] = handle;

        // From here on, anything queued on this signal marks it for the next pump.
        signal.Queued = MarkDirty;

        return handle;
    }

    internal RobloxSignal? SignalAt(int handle) =>
        handle >= 0 && handle < _signals.Count ? _signals[handle] : null;

    // -------------------------------------------------------------- push

    /// <summary>
    /// Pushes the Luau value for an instance, reusing the same userdata each time.
    /// </summary>
    public unsafe void PushInstance(Lua L, RobloxInstance? instance)
    {
        if (instance is null)
        {
            L.PushNil();
            return;
        }

        int handle = HandleFor(instance);

        if (_instanceUserdataRefs.TryGetValue(handle, out int cached))
        {
            if (L.GetRef(cached) == LuaType.Userdata)
                return;

            // The reference went stale (the VM was reset underneath us); fall through
            // and build a fresh userdata.
            L.Pop();
            _instanceUserdataRefs.Remove(handle);
        }

        IntPtr block = L.NewUserdataWithMetatable(sizeof(int), InstanceTag);
        *(int*)block = handle;

        L.PushValue(-1);
        _instanceUserdataRefs[handle] = L.Ref(-1);
        L.Pop();
    }

    /// <summary>
    /// Pushes a fresh userdata for an instance, bypassing the per-handle cache.
    /// </summary>
    /// <remarks>
    /// This is what <c>cloneref</c> needs: a value that resolves to the same instance but
    /// is a different Luau object, so <c>==</c> against the original is false. Everything
    /// else must keep going through <see cref="PushInstance"/>, whose caching is what
    /// makes instance identity and table keys work at all.
    /// </remarks>
    public unsafe void PushInstanceReference(Lua L, RobloxInstance instance)
    {
        int handle = HandleFor(instance);

        IntPtr block = L.NewUserdataWithMetatable(sizeof(int), InstanceTag);
        *(int*)block = handle;
    }

    /// <summary>Every instance Luau has been handed, in the order they were first seen.</summary>
    public IReadOnlyList<RobloxInstance> KnownInstances => _instances;

    public unsafe void PushSignal(Lua L, RobloxSignal signal)
    {
        int handle = HandleFor(signal);

        if (_signalUserdataRefs.TryGetValue(handle, out int cached))
        {
            if (L.GetRef(cached) == LuaType.Userdata)
                return;

            L.Pop();
            _signalUserdataRefs.Remove(handle);
        }

        IntPtr block = L.NewUserdataWithMetatable(sizeof(int), SignalTag);
        *(int*)block = handle;

        L.PushValue(-1);
        _signalUserdataRefs[handle] = L.Ref(-1);
        L.Pop();
    }

    // -------------------------------------------------------------- read

    /// <summary>Reads an instance from the stack, or null if the value is not one.</summary>
    public unsafe RobloxInstance? ToInstance(Lua L, int idx)
    {
        IntPtr block = L.ToUserdataTagged(idx, InstanceTag);
        return block == IntPtr.Zero ? null : InstanceAt(*(int*)block);
    }

    public unsafe RobloxSignal? ToSignal(Lua L, int idx)
    {
        IntPtr block = L.ToUserdataTagged(idx, SignalTag);
        return block == IntPtr.Zero ? null : SignalAt(*(int*)block);
    }

    /// <summary>Reads an instance argument, raising a Luau argument error if absent.</summary>
    public RobloxInstance CheckInstance(Lua L, int idx)
    {
        RobloxInstance? instance = ToInstance(L, idx);
        if (instance is null)
            throw new LuauArgumentException(idx, "Instance", L.TypeName(idx));

        return instance;
    }

    // ------------------------------------------------------ event dispatch

    internal void MarkDirty(RobloxSignal signal)
    {
        lock (_dirtySignals)
        {
            _dirtySignals.Add(signal);
        }
    }

    /// <summary>
    /// Runs handlers for everything queued since the last call.
    /// </summary>
    /// <remarks>
    /// Called by the script host between steps rather than from the property setters
    /// that queue the events, so a handler cannot mutate the instance tree while the
    /// emulator is in the middle of walking it.
    /// </remarks>
    public int DispatchPendingEvents(Lua L, int maxHandlers = 10_000)
    {
        RobloxSignal[] dirty;

        lock (_dirtySignals)
        {
            if (_dirtySignals.Count == 0)
                return 0;

            dirty = [.. _dirtySignals];
            _dirtySignals.Clear();
        }

        int dispatched = 0;

        foreach (RobloxSignal signal in dirty)
        {
            foreach (RobloxSignal.PendingFire fire in signal.TakePending())
            {
                if (dispatched >= maxHandlers || _context.StopRequested)
                    return dispatched;

                InvokeHandler(L, signal, fire);
                dispatched++;
            }
        }

        return dispatched;
    }

    private void InvokeHandler(Lua L, RobloxSignal signal, RobloxSignal.PendingFire fire)
    {
        int baseTop = L.Top;

        try
        {
            Lua thread = L.NewThread();

            if (L.GetRef(fire.HandlerRef) != LuaType.Function)
            {
                L.Pop();
                return;
            }

            L.XMove(thread, 1);

            foreach (object? argument in fire.Arguments)
            {
                PushValue(L, argument);
                L.XMove(thread, 1);
            }

            LuaStatus status = thread.Resume(L, fire.Arguments.Count);

            if (status is not (LuaStatus.Ok or LuaStatus.Yield))
            {
                string error = thread.ToStringValue(-1) ?? "unknown error";
                _context.Console.Error($"{signal.Name} handler failed: {error}");
            }
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    /// <summary>Pushes an arbitrary managed value as its closest Luau equivalent.</summary>
    public void PushValue(Lua L, object? value)
    {
        switch (value)
        {
            case null:
                L.PushNil();
                break;
            case bool b:
                L.PushBoolean(b);
                break;
            case string s:
                L.PushString(s);
                break;
            case int i:
                L.PushInteger(i);
                break;
            case long l:
                L.PushNumber(l);
                break;
            case float f:
                L.PushNumber(f);
                break;
            case double d:
                L.PushNumber(d);
                break;
            case RobloxInstance instance:
                PushInstance(L, instance);
                break;
            case RobloxSignal signal:
                PushSignal(L, signal);
                break;
            case LuaValueRef reference:
                // A value captured from Luau earlier (a property set to a Vector3, say).
                L.GetRef(reference.Reference);
                break;
            default:
                L.PushString(value.ToString() ?? "");
                break;
        }
    }

    /// <summary>
    /// Captures the Luau value at <paramref name="idx"/> so it can be stored as a
    /// managed property value and pushed back later unchanged.
    /// </summary>
    /// <remarks>
    /// Needed because properties hold Roblox value types - a Vector3 is a Luau table
    /// from the prelude, with no managed representation. Rather than converting it (and
    /// losing its metatable), the reference is held and replayed.
    /// </remarks>
    public object? CaptureValue(Lua L, int idx)
    {
        switch (L.TypeOf(idx))
        {
            case LuaType.Nil:
                return null;
            case LuaType.Boolean:
                return L.ToBoolean(idx);
            case LuaType.Number:
                return L.ToNumber(idx);
            case LuaType.String:
                return L.ToStringValue(idx);
            case LuaType.Userdata:
            {
                RobloxInstance? instance = ToInstance(L, idx);
                if (instance is not null)
                    return instance;

                goto default;
            }
            default:
                L.PushValue(idx);
                return new LuaValueRef(L.Ref(-1));
        }
    }

    public void ReleaseAllReferences(Lua L)
    {
        foreach (int reference in _instanceUserdataRefs.Values)
            L.Unref(reference);

        foreach (int reference in _signalUserdataRefs.Values)
            L.Unref(reference);

        _instanceUserdataRefs.Clear();
        _signalUserdataRefs.Clear();
    }

    internal int RegisterConnection(RobloxSignal.Connection connection)
    {
        _connections.Add(connection);
        return _connections.Count - 1;
    }

    internal RobloxSignal.Connection? ConnectionAt(int handle) =>
        handle >= 0 && handle < _connections.Count ? _connections[handle] : null;
}

/// <summary>A Luau value held in the registry so managed code can store and replay it.</summary>
public sealed record LuaValueRef(int Reference);
