using Emulator.Core.Logging;
using Emulator.Core.Api;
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
    internal const int DrawingTag = 4;

    private readonly List<RobloxInstance> _instances = [];
    private readonly Dictionary<RobloxInstance, int> _instanceHandles = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, int> _instanceUserdataRefs = [];

    private readonly List<RobloxSignal> _signals = [];
    private readonly Dictionary<RobloxSignal, int> _signalHandles = new(ReferenceEqualityComparer.Instance);

    private readonly List<RobloxSignal.Connection> _connections = [];

    private readonly ExecutorContext _context;

    /// <summary>
    /// Pushes an EnumItem by type and item name. Set by the Roblox module, which owns the
    /// enum tables, for the same reason as <see cref="ExecutorContext.ResolveInstance"/>.
    /// </summary>
    public Action<Lua, string, string>? EnumItemPusher { get; set; }

    /// <summary>
    /// Builds a prelude value type from components the emulator holds, rather than from a
    /// registry reference.
    /// </summary>
    /// <remarks>
    /// The <see cref="LuaValueRef"/> path exists for a value a <em>script</em> assigned,
    /// which has no managed form and so has to be held and replayed. A value the emulator
    /// itself produces - an InputObject's Position, say - does have one: it is three
    /// numbers. Taking a registry reference for it would mean every emitted input event
    /// held a reference for the life of the VM, which is the leak
    /// <see cref="StoreValue"/> was written to stop, arriving by a different route.
    /// </remarks>
    public Action<Lua, RobloxConstructedValue>? ConstructedValuePusher { get; set; }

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
    /// Whether any thread has an identity that is kept from something.
    /// </summary>
    /// <remarks>
    /// Set by the first <c>setthreadidentity</c> that lowers one and never cleared. Until then
    /// every thread may do everything, so no check has to ask which thread it is on: most
    /// scripts never change their identity, and these checks are on every member they touch.
    /// </remarks>
    internal bool IdentitiesDiffer { get; set; }

    /// <summary>The capability this thread lacks out of those needed, or None.</summary>
    internal ThreadCapabilities Missing(Lua L, ThreadCapabilities required) =>
        !IdentitiesDiffer || required == ThreadCapabilities.None
            ? ThreadCapabilities.None
            : required & ~ThreadIdentity.CapabilitiesOf(ThreadTagger.IdentityOf(L));

    /// <summary>
    /// The capability this thread lacks to see <paramref name="instance"/>, or None if it can.
    /// </summary>
    internal ThreadCapabilities MissingToSee(Lua L, RobloxInstance? instance) =>
        !IdentitiesDiffer || instance is null
            ? ThreadCapabilities.None
            : Missing(L, ThreadIdentity.RequiredToSee(instance));

    /// <summary>
    /// Raises Roblox's error if this thread holds a reference to an instance it cannot see.
    /// </summary>
    internal void CheckAccess(Lua L, RobloxInstance? instance)
    {
        ThreadCapabilities missing = MissingToSee(L, instance);

        if (missing != ThreadCapabilities.None)
            throw new ThreadCapabilityException(ThreadIdentity.Refusal("access", "Instance", missing));
    }

    /// <summary>
    /// Pushes the Luau value for an instance, or nil if this thread's identity cannot see it.
    /// </summary>
    /// <remarks>
    /// nil and not an error, as measured: at identity 2 <c>game:GetService("CoreGui")</c>,
    /// <c>game.CoreGui</c> and an ObjectValue holding it all answer nil. Using a reference that
    /// a thread already had is what raises (<see cref="CheckAccess"/>).
    /// </remarks>
    public void PushInstance(Lua L, RobloxInstance? instance)
    {
        if (MissingToSee(L, instance) != ThreadCapabilities.None)
            L.PushNil();
        else
            PushInstanceForAnyThread(L, instance);
    }

    /// <summary>Pushes a list of instances, leaving out those this thread cannot see.</summary>
    public void PushInstanceList(Lua L, IEnumerable<RobloxInstance> instances)
    {
        L.CreateTable(instances.TryGetNonEnumeratedCount(out int count) ? count : 16, 0);
        int index = 0;

        foreach (RobloxInstance instance in instances)
        {
            if (MissingToSee(L, instance) != ThreadCapabilities.None)
                continue;

            PushInstanceForAnyThread(L, instance);
            L.RawSetI(-2, ++index);
        }
    }

    /// <summary>
    /// Pushes the Luau value for an instance whatever the thread's identity, reusing the same
    /// userdata each time.
    /// </summary>
    private unsafe void PushInstanceForAnyThread(Lua L, RobloxInstance? instance)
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

    /// <summary>Pushes a new userdata for the signal, every time.</summary>
    /// <remarks>
    /// A client hands out a new RBXScriptSignal object per read: two reads are <c>==</c> and not
    /// <c>rawequal</c> (measured in Studio), and Luraph v15.2 checks it. This used to cache one
    /// userdata per signal in the registry, which made them rawequal. The new one holds only the
    /// signal's handle and is collected like any value, so a read costs no registry slot (landmine
    /// 10 is about the slot, and the handle is still one per signal, not per read).
    /// </remarks>
    public unsafe void PushSignal(Lua L, RobloxSignal signal)
    {
        int handle = HandleFor(signal);
        IntPtr block = L.NewUserdataWithMetatable(sizeof(int), SignalTag);
        *(int*)block = handle;
    }

    /// <summary>The handle behind a signal userdata, or -1 for anything else.</summary>
    internal unsafe int SignalHandleAt(Lua L, int idx)
    {
        IntPtr block = L.ToUserdataTagged(idx, SignalTag);
        return block == IntPtr.Zero ? -1 : *(int*)block;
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

    /// <summary>
    /// Names a userdata for the environment log, or returns null for one this bridge did
    /// not make.
    /// </summary>
    /// <remarks>
    /// Raw throughout - the tag and the handle in the userdata block, and nothing else.
    /// This is called from inside host frames where running a metamethod would unwind a
    /// Luau error through managed code, and a script's own userdata can carry an
    /// <c>__index</c> of its own (the reasoning on landmine 17 applies here too).
    /// </remarks>
    public LuaValueText.UserdataInfo? DescribeUserdata(Lua L, int idx) => L.UserdataTag(idx) switch
    {
        InstanceTag => ToInstance(L, idx) is { } instance
            ? new LuaValueText.UserdataInfo(NameInstance(instance), instance.ClassName, ScriptPath(instance))
            : new LuaValueText.UserdataInfo("Instance (released)", null),
        SignalTag => new LuaValueText.UserdataInfo(
            "RBXScriptSignal", "RBXScriptSignal", ToSignal(L, idx) is { } signal ? SignalPath(signal) : null),
        ConnectionTag => new LuaValueText.UserdataInfo("RBXScriptConnection", "RBXScriptConnection"),
        DrawingTag => new LuaValueText.UserdataInfo("Drawing", "Drawing"),
        _ => null,
    };


    /// <summary>
    /// An instance as a log line names it: its path, and its class only where the name
    /// does not already give it away.
    /// </summary>
    /// <remarks>
    /// Roblox leaves the DataModel out of <c>GetFullName</c>, so the DataModel itself has
    /// no path at all and falls back to its name.
    /// </remarks>
    private static string NameInstance(RobloxInstance instance)
    {
        string path = instance.GetFullName();

        if (path.Length == 0)
            path = instance.Name;

        return instance.Name == instance.ClassName ? path : $"{path} ({instance.ClassName})";
    }

    /// <summary>
    /// An instance as a script would write the way to it: <c>game.ReplicatedStorage.Remote</c>,
    /// <c>workspace.Model["Part 2"]</c>, and plain <c>game</c> for the DataModel.
    /// </summary>
    /// <remarks>
    /// <c>workspace</c> stands for the DataModel's Workspace, as the global does in a
    /// script. An instance outside the DataModel starts from its root's name, since nothing
    /// a script could write reaches it. Names come from <c>Instance.Name</c> and nothing
    /// else, so this runs none of the script's code (landmine 22).
    /// </remarks>
    internal static string ScriptPath(RobloxInstance instance)
    {
        var chain = new List<RobloxInstance>();
        for (RobloxInstance? current = instance; current is not null && chain.Count < 64; current = current.Parent)
            chain.Add(current);

        chain.Reverse();

        var path = new System.Text.StringBuilder();
        int first = 1;

        if (chain[0].ClassName == "DataModel")
        {
            if (chain.Count > 1 && chain[1].ClassName == "Workspace")
            {
                path.Append("workspace");
                first = 2;
            }
            else
            {
                path.Append("game");
            }
        }
        else
        {
            path.Append(chain[0].Name);
        }

        for (int i = first; i < chain.Count; i++)
            AppendSegment(path, chain[i].Name);

        return path.ToString();
    }

    /// <summary>
    /// A signal as a script would reach it: <c>game.Players.PlayerAdded</c>, or
    /// <c>x:GetPropertyChangedSignal("Health")</c> for the per-property kind.
    /// </summary>
    internal static string SignalPath(RobloxSignal signal)
    {
        if (signal.Owner is null)
            return signal.Name;

        string owner = ScriptPath(signal.Owner);
        string name = signal.EventName;
        int colon = name.IndexOf(':');

        if (colon < 0)
        {
            var path = new System.Text.StringBuilder(owner);
            AppendSegment(path, name);
            return path.ToString();
        }

        string method = name[..colon] == "AttributeChanged" ? "GetAttributeChangedSignal" : "GetPropertyChangedSignal";
        return $"{owner}:{method}({EnvValue.Str.Quote(name[(colon + 1)..])})";
    }

    private static void AppendSegment(System.Text.StringBuilder path, string name)
    {
        bool identifier = name.Length > 0 && !char.IsAsciiDigit(name[0])
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        if (identifier)
            path.Append('.').Append(name);
        else
            path.Append('[').Append(EnvValue.Str.Quote(name)).Append(']');
    }

    /// <summary>Reads an instance argument, raising a Luau argument error if absent.</summary>
    public RobloxInstance CheckInstance(Lua L, int idx)
    {
        RobloxInstance? instance = ToInstance(L, idx);
        if (instance is null)
            throw new LuauArgumentException(idx, "Instance", L.TypeName(idx));

        CheckAccess(L, instance);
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
        // Dispatch is re-entrant now that it also happens inside task.wait: a handler
        // that waits would otherwise re-enter here and could recurse without bound,
        // because a handler writing a property queues the Changed that brought it. The
        // outer dispatch picks up whatever the inner one would have.
        if (_dispatching)
            return 0;

        RobloxSignal[] dirty;

        lock (_dirtySignals)
        {
            if (_dirtySignals.Count == 0)
                return 0;

            dirty = [.. _dirtySignals];
            _dirtySignals.Clear();
        }

        int dispatched = 0;
        _dispatching = true;

        try
        {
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
        }
        finally
        {
            _dispatching = false;
        }

        return dispatched;
    }

    private bool _dispatching;

    /// <summary>Whether a queued event could be dispatched if the caller let time pass.</summary>
    internal bool HasDispatchableEvents
    {
        get
        {
            lock (_dirtySignals)
            {
                return !_dispatching && _dirtySignals.Count > 0;
            }
        }
    }

    /// <summary>Drops everything queued, for a run that ended before it was dispatched.</summary>
    public void DiscardPendingEvents(Lua L)
    {
        lock (_dirtySignals)
        {
            foreach (RobloxSignal signal in _dirtySignals)
            {
                foreach (RobloxSignal.PendingFire fire in signal.TakePending())
                {
                    if (fire.Connection.Once)
                        fire.Connection.Release(L);
                }
            }

            _dirtySignals.Clear();
        }
    }

    private void InvokeHandler(Lua L, RobloxSignal signal, RobloxSignal.PendingFire fire)
    {
        if (!fire.Connection.Enabled)
            return;

        int baseTop = L.Top;

        L.RawCheckStack(fire.Arguments.Count);

        // Whichever thread is pumping, its identity is not the handler's. StartCallback asks
        // about the handler's.
        foreach (object? argument in fire.Arguments)
        {
            if (argument is RobloxInstance instance)
                PushInstanceForAnyThread(L, instance);
            else
                PushValue(L, argument);
        }

        CallHandler(L, signal, fire.Connection, baseTop + 1, fire.Arguments.Count);

        L.Top = baseTop;

        if (fire.Connection.Once)
            fire.Connection.Release(L);
    }

    /// <summary>
    /// Calls one connection's handler with <paramref name="count"/> arguments taken from
    /// the stack at <paramref name="firstArgument"/>.
    /// </summary>
    /// <remarks>
    /// A failure is reported rather than raised: Roblox runs each connection on a thread of
    /// its own, so one handler erroring does not stop the others or fail the caller.
    /// </remarks>
    internal void CallHandler(
        Lua L, RobloxSignal signal, RobloxSignal.Connection connection, int firstArgument, int count)
    {
        if (connection.Waiter is { } waiter)
        {
            waiter(L, firstArgument, count);
            return;
        }

        int baseTop = L.Top;

        StartCallback(
            L, connection.HandlerRef, connection.ThreadTag, firstArgument, count, $"{signal.Name} handler",
            SignalPath(signal));

        L.Top = baseTop;
    }

    /// <summary>
    /// Runs a script function the emulated engine is calling back, on a thread of its own.
    /// </summary>
    /// <param name="threadTag">
    /// The tag of the thread the function came from. The new thread would otherwise take
    /// after whichever one happens to be pumping events, which is not the one that supplied
    /// the function.
    /// </param>
    /// <returns>
    /// The thread, left on top of the stack with any results on its own, or null if the
    /// function has been released or raised an error, which is logged.
    /// </returns>
    /// <param name="traceAs">
    /// How the environment log names what ran the handler; <paramref name="description"/>
    /// where not given.
    /// </param>
    internal Lua? StartCallback(
        Lua L, int functionRef, IntPtr threadTag, int firstArgument, int count, string description,
        string? traceAs = null)
    {
        L.RawCheckStack(2);

        if (L.GetRef(functionRef) != LuaType.Function)
            return null;

        int function = L.Top;
        Lua thread = L.NewThread();
        thread.SetThreadData(threadTag);

        thread.RawCheckStack(count + 1);
        L.XPush(thread, function);

        for (int i = 0; i < count; i++)
        {
            if (IdentitiesDiffer
                && MissingToSee(thread, ToInstance(L, firstArgument + i)) != ThreadCapabilities.None)
            {
                thread.PushNil();
            }
            else
            {
                L.XPush(thread, firstArgument + i);
            }
        }

        LuaStatus status = thread.Resume(L, count, traceAs ?? description);

        if (status is LuaStatus.Ok or LuaStatus.Yield)
            return thread;

        string error = thread.ToStringValue(-1) ?? "unknown error";
        _context.Console.Error($"{description} failed: {error}");
        return null;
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
            case RobloxEnumValue enumValue when EnumItemPusher is not null:
                EnumItemPusher(L, enumValue.EnumType, enumValue.ItemName);
                break;
            case RobloxConstructedValue constructed when ConstructedValuePusher is not null:
                ConstructedValuePusher(L, constructed);
                break;
            default:
                L.PushString(value.ToString() ?? "");
                break;
        }
    }

    /// <summary>
    /// Captures the value at <paramref name="idx"/> into <paramref name="target"/>,
    /// releasing the registry reference that key held before.
    /// </summary>
    /// <remarks>
    /// Every write of a Roblox value type takes a registry reference, and nothing else
    /// ever gives it back: without this, <c>part.Size = Vector3.new(i, i, i)</c> in a loop
    /// accumulates one reference per iteration for the life of the VM. The release has to
    /// happen here rather than in <see cref="CaptureValue"/>, which does not know where its
    /// result is going.
    /// <para>
    /// A reference copied by <see cref="RobloxInstance.Clone"/> is a second reference to
    /// the same value - see <see cref="DuplicateValue"/> - so releasing this one cannot
    /// strand a clone.
    /// </para>
    /// <para>
    /// The comparison has to happen in here too, and before the release. The new reference
    /// usually takes the slot the old one gave up, so comparing the two afterwards finds
    /// the same number and reports that a changed value was not.
    /// </para>
    /// </remarks>
    /// <returns>True if the new value differs from the old one.</returns>
    public bool StoreValue(Lua L, Dictionary<string, object?> target, string key, int idx)
    {
        target.TryGetValue(key, out object? previous);
        bool changed = !HoldsValueAt(L, previous, idx);

        // Released before the capture, so the freed registry slot is the one the new
        // reference takes and a loop reassigning a property stays flat rather than
        // peaking at two references per write. The incoming value is on the stack
        // throughout, so it is rooted whatever the release collects.
        if (previous is LuaValueRef stale)
            L.Unref(stale.Reference);

        target[key] = CaptureValue(L, idx);
        return changed;
    }

    /// <summary>
    /// Whether a stored value equals the one at <paramref name="idx"/>, as <c>==</c> has
    /// it: two Vector3s with the same components are the same value.
    /// </summary>
    private bool HoldsValueAt(Lua L, object? stored, int idx)
    {
        // By identity rather than by userdata, since cloneref makes a second userdata for
        // the same instance.
        if (stored is RobloxInstance instance)
            return ReferenceEquals(instance, ToInstance(L, idx));

        if (stored is null)
            return L.IsNoneOrNil(idx);

        int value = L.AbsIndex(idx);

        PushValue(L, stored);
        bool same = L.Equal(-1, value);
        L.Pop();

        return same;
    }

    /// <summary>
    /// Copies a stored property value, taking a reference of its own where it is one.
    /// </summary>
    /// <remarks>
    /// <c>Clone</c> would otherwise hand the copy the original's registry reference, and
    /// the next write to the original would release a reference the copy still reads
    /// through. Everything that is not a reference is a value and is copied as it stands.
    /// </remarks>
    public object? DuplicateValue(Lua L, object? value)
    {
        if (value is not LuaValueRef reference)
            return value;

        L.GetRef(reference.Reference);
        int copy = L.Ref(-1);
        L.Pop();

        return new LuaValueRef(copy);
    }

    /// <summary>
    /// Captures the Luau value at <paramref name="idx"/> so it can be stored as a
    /// managed property value and pushed back later unchanged.
    /// </summary>
    /// <remarks>
    /// Needed because properties hold Roblox value types - a CFrame is a Luau table
    /// from the prelude, with no managed representation. Rather than converting it (and
    /// losing its metatable), the reference is held and replayed.
    /// </remarks>
    public object? CaptureValue(Lua L, int idx)
    {
        switch (L.TypeOf(idx))
        {
            case LuaType.Nil or LuaType.None:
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
                return new LuaValueRef(L.Ref(idx));
        }
    }

    /// <summary>
    /// Reads a captured Roblox value type back out of the registry as its components.
    /// </summary>
    /// <remarks>
    /// Written for <c>saveinstance</c>, which has to put a Vector3 in the file as three
    /// numbers rather than as whatever the managed placeholder stringifies to.
    /// <para>
    /// The components are read <em>raw</em>. Every one of these types stores its
    /// components as plain fields, so a raw read gets them all; going through
    /// <c>__index</c> would instead call a Luau function from managed code for every miss,
    /// which is the unwinding hazard the trampoline exists to avoid.
    /// </para>
    /// <para>
    /// Returns null for a value type whose shape is not recognised rather than guessing.
    /// The caller decides what to do about it; nothing here invents components.
    /// </para>
    /// </remarks>
    public RobloxValue? ReadValue(Lua L, LuaValueRef reference)
    {
        int baseTop = L.Top;

        try
        {
            L.GetRef(reference.Reference);
            return ReadValueAtIndex(L, -1);
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    /// <summary>
    /// Reads the Roblox value type at <paramref name="idx"/> as its components, or null
    /// if the value is not one this emulator recognises.
    /// </summary>
    /// <remarks>
    /// Leaves the stack as it found it. The same reader as
    /// <see cref="ReadValue(Lua, LuaValueRef)"/>, for a value that is on the stack rather
    /// than in the registry - a tween's goal, read out of the property table it was given.
    /// </remarks>
    public RobloxValue? ReadValueAt(Lua L, int idx) => ReadValueAtIndex(L, idx);

    private static RobloxValue? ReadValueAtIndex(Lua L, int idx)
    {
        if (L.TryToVector(idx, out float x, out float y, out float z))
            return new RobloxValue("Vector3", [x, y, z]);

        if (!L.IsTable(idx))
            return null;

        int table = L.AbsIndex(idx);

        // CFrame before Vector2: a CFrame carries X and Y as well.
        if (TryComponents(L, table, out double[] components,
                "X", "Y", "Z", "R00", "R01", "R02", "R10", "R11", "R12", "R20", "R21", "R22"))
            return new RobloxValue("CFrame", components);

        if (TryComponents(L, table, out components, "R", "G", "B"))
            return new RobloxValue("Color3", components);

        if (TryComponents(L, table, out components, "Scale", "Offset"))
            return new RobloxValue("UDim", components);

        if (TryComponents(L, table, out components, "X", "Y"))
            return new RobloxValue("Vector2", components);

        if (TryComponents(L, table, out components, "Min", "Max"))
            return new RobloxValue("NumberRange", components);

        // A UDim2 is two UDims, so it fails every scalar shape above.
        if (TryUDim2(L, table, out components))
            return new RobloxValue("UDim2", components);

        return ReadSequence(L, table);
    }

    private static bool TryComponents(Lua L, int table, out double[] components, params string[] fields)
    {
        components = new double[fields.Length];

        for (int i = 0; i < fields.Length; i++)
        {
            bool number = L.RawGetField(table, fields[i]) == LuaType.Number;

            if (number)
                components[i] = L.ToNumber(-1);

            L.Pop();

            if (!number)
                return false;
        }

        return true;
    }

    private static bool TryUDim2(Lua L, int table, out double[] components)
    {
        components = new double[4];

        foreach ((string axis, int offset) in new[] { ("X", 0), ("Y", 2) })
        {
            if (L.RawGetField(table, axis) != LuaType.Table)
            {
                L.Pop();
                return false;
            }

            bool read = TryComponents(L, L.AbsIndex(-1), out double[] udim, "Scale", "Offset");

            if (read)
            {
                components[offset] = udim[0];
                components[offset + 1] = udim[1];
            }

            L.Pop();

            if (!read)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Reads a NumberSequence or a ColorSequence, which are keypoint lists rather than a
    /// fixed set of components.
    /// </summary>
    /// <remarks>
    /// The two are told apart by what a keypoint's <c>Value</c> is: a number for one, a
    /// Color3 for the other. The envelope is flattened in alongside, since that is the
    /// order the XML format wants; a ColorSequenceKeypoint has none, and Roblox's format
    /// requires the slot to be present and zero.
    /// </remarks>
    private static RobloxValue? ReadSequence(Lua L, int table)
    {
        if (L.RawGetField(table, "Keypoints") != LuaType.Table)
        {
            L.Pop();
            return null;
        }

        int keypoints = L.AbsIndex(-1);
        int count = L.ObjLen(keypoints);
        var flattened = new List<double>();
        string? typeName = null;

        for (int i = 1; i <= count; i++)
        {
            if (L.RawGetI(keypoints, i) != LuaType.Table)
            {
                L.Pop(2);
                return null;
            }

            int keypoint = L.AbsIndex(-1);

            if (!TryComponents(L, keypoint, out double[] time, "Time"))
            {
                L.Pop(2);
                return null;
            }

            if (TryComponents(L, keypoint, out double[] number, "Value"))
            {
                if (typeName is not null and not "NumberSequence")
                {
                    L.Pop(2);
                    return null;
                }

                // A keypoint written by hand may carry no envelope; Roblox's own
                // constructor defaults it to zero, and so does TryComponents.
                TryComponents(L, keypoint, out double[] envelope, "Envelope");

                typeName = "NumberSequence";
                flattened.AddRange([time[0], number[0], envelope[0]]);
            }
            else if (L.RawGetField(keypoint, "Value") == LuaType.Table &&
                     TryComponents(L, L.AbsIndex(-1), out double[] colour, "R", "G", "B"))
            {
                L.Pop();

                if (typeName is not null and not "ColorSequence")
                {
                    L.Pop(2);
                    return null;
                }

                typeName = "ColorSequence";
                flattened.AddRange([time[0], colour[0], colour[1], colour[2], 0]);
            }
            else
            {
                L.Pop(3);
                return null;
            }

            L.Pop();
        }

        L.Pop();

        return typeName is null ? null : new RobloxValue(typeName, [.. flattened]);
    }

    public void ReleaseAllReferences(Lua L)
    {
        foreach (int reference in _instanceUserdataRefs.Values)
            L.Unref(reference);

        _instanceUserdataRefs.Clear();
    }

    internal int RegisterConnection(RobloxSignal.Connection connection)
    {
        _connections.Add(connection);
        return _connections.Count - 1;
    }

    internal RobloxSignal.Connection? ConnectionAt(int handle) =>
        handle >= 0 && handle < _connections.Count ? _connections[handle] : null;
}

/// <summary>
/// An EnumItem named rather than held, so managed code can hand one to a signal.
/// </summary>
/// <remarks>
/// A tween's <c>Completed</c> carries an <c>Enum.PlaybackState</c>, and a queued event's
/// arguments are managed values pushed when it is dispatched, by which time the enum
/// tables are installed. Naming the item rather than taking a registry reference to it
/// keeps the queue free of references that would have to be released.
/// </remarks>
public sealed record RobloxEnumValue(string EnumType, string ItemName);

/// <summary>
/// A prelude value type the emulator can rebuild from numbers, as the global and
/// constructor that makes it - <c>Vector3</c>, <c>new</c>, three components.
/// </summary>
public sealed record RobloxConstructedValue(string Global, string Member, double[] Arguments);

/// <summary>A Luau value held in the registry so managed code can store and replay it.</summary>
public sealed record LuaValueRef(int Reference);

/// <summary>
/// A Roblox value type read out of Luau as its components, named by its Roblox type.
/// </summary>
/// <remarks>
/// Deliberately not a replacement for <see cref="LuaValueRef"/>: a property still holds
/// the live Luau value, so reading it back gives a script the same table with the same
/// metatable and methods. This is a one-way snapshot for code that has to write the value
/// out, which so far is only the XML serialiser.
/// <para>
/// The components are in the order Roblox's own XML format lists them, which for the
/// sequence types means every keypoint's fields flattened end to end.
/// </para>
/// </remarks>
public sealed record RobloxValue(string TypeName, IReadOnlyList<double> Components);
