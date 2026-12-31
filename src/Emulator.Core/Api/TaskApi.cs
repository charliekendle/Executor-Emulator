using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// The <c>task</c> library plus the legacy <c>wait</c>/<c>spawn</c>/<c>delay</c> globals.
/// </summary>
/// <remarks>
/// Roblox runs these on the engine's task scheduler, interleaved with rendering and
/// physics across frames. There is no frame loop here, so this provides a real but
/// simpler scheduler:
///
/// * <c>task.wait</c> genuinely sleeps the script thread for the requested time and
///   returns the elapsed seconds. Because a script owns its thread for the duration of
///   a run, a blocking sleep is observationally the same as yielding to a scheduler
///   that has nothing else to run.
/// * <c>task.spawn</c> resumes a thread immediately, which is what Roblox does - the body
///   runs until its first yield before the caller continues.
/// * <c>task.defer</c> and <c>task.delay</c> queue a thread that <see cref="Drain"/>
///   resumes when it is due: during a <c>task.wait</c>, or after the main chunk returns.
///   The queue is owned by the emulator rather than the VM, so a deferred callback cannot
///   run while the main body is mid-statement.
///
/// * Inside a coroutine the script made and resumed itself, <c>task.wait</c> yields, as a
///   real client's does: <c>coroutine.resume</c> returns at once, <c>coroutine.status</c>
///   says "suspended", and the thread is queued to be woken with the elapsed time. Luraph
///   v15.2 checks exactly that and spins in its detection loop when the status is "dead".
///   A thread the emulator is resuming itself still sleeps (see <see cref="CanYield"/>).
///
/// What this does not reproduce: true parallelism, frame-accurate ordering, and a
/// <c>task.wait</c> that hands control back on the main chunk, a handler or a spawned
/// thread. Those are blocked rather than suspended, so they are still running as far as
/// <c>task.cancel</c> is concerned.
/// </remarks>
public sealed class TaskApi : IApiModule
{
    /// <param name="ArgumentRefs">
    /// Held here rather than pushed onto the thread when it is queued, because a suspended
    /// coroutine can be resumed by something else first and would receive them.
    /// </param>
    /// <param name="Reason">What queued it, for the environment log: <c>task.defer</c>, <c>task.delay</c>.</param>
    /// <param name="WaitStarted">
    /// Set for a thread parked in <c>task.wait</c>: when the wait began, so that it wakes with
    /// the elapsed time, which is only known when it wakes.
    /// </param>
    /// <param name="Parked">
    /// A thread that yielded in a wait of another module's (<c>Signal:Wait</c>) and is being woken
    /// with its results. Like a <see cref="WaitStarted"/> one, it has nothing to say if it was closed.
    /// </param>
    private sealed record ScheduledCall(
        int ThreadRef, IntPtr Thread, double DueAt, int[] ArgumentRefs, string Reason, double? WaitStarted = null,
        bool Parked = false);

    /// <summary>
    /// Threads this library is resuming right now: a <c>task.spawn</c> body, a deferred or
    /// delayed callback, a waiter being woken. The emulator resumes them, so
    /// <see cref="Lua.IsResumedByHost"/> says true, but a wait in them must yield: each of
    /// those callers handles a yield, and in a real client <c>task.spawn</c> returns at the
    /// body's first wait. Luraph v15.2 spawns a thread that waits and then spins until the
    /// spawning thread has moved on, which never happened while the wait slept.
    /// </summary>
    private readonly HashSet<IntPtr> _owned = [];

    private readonly List<ScheduledCall> _queue = [];
    private LuauVm? _vm;

    public string Name => "task";

    /// <summary>False: the <c>task</c> library and the legacy globals are Roblox's own.</summary>
    public bool IsExecutorApi => false;

    /// <summary>Roblox clamps a wait of less than one frame up to roughly one frame.</summary>
    private const double MinimumWait = 1.0 / 60.0;

    public void Install(Lua L, ExecutorContext context)
    {
        _vm = context.Vm;
        context.DeferCall = (lua, functionArg, firstExtraArg) =>
        {
            Schedule(lua, dueAt: 0, functionArg, firstExtraArg, "deferred");
            lua.Pop();
        };

        context.BlockUntil = (lua, finished) => PassTime(lua, context, double.PositiveInfinity, finished);
        context.CanYield = CanYield;
        context.ResumeParked = (threadRef, thread, argumentRefs, reason) =>
        {
            lock (_queue)
            {
                _queue.Add(new ScheduledCall(threadRef, thread, 0, argumentRefs, reason, Parked: true));
            }
        };

        // Not while draining: the queue is not re-entered, so nothing in it can run until
        // whoever is asking has returned.
        context.HasRunnableTasks = () => !_draining && PendingCount > 0;

        L.CreateTable(0, 5);
        int taskIdx = L.AbsIndex(-1);

        context.Vm.HostFunctionScope = "task";

        L.SetHostFunction(taskIdx, "wait", lua => Wait(lua, context));
        L.SetHostFunction(taskIdx, "spawn", lua => Spawn(lua, context));
        L.SetHostFunction(taskIdx, "defer", Defer);
        L.SetHostFunction(taskIdx, "delay", Delay);
        L.SetHostFunction(taskIdx, "cancel", Cancel);
        L.SetHostFunction(taskIdx, "desynchronize", _ => 0);
        L.SetHostFunction(taskIdx, "synchronize", _ => 0);

        context.Vm.HostFunctionScope = null;

        L.SetGlobal("task");

        // Legacy globals. Roblox deprecated these but a great deal of published script
        // code still uses them, and they are trivially expressible in terms of the above.
        L.SetGlobalHostFunction("wait", lua => Wait(lua, context));
        L.SetGlobalHostFunction("spawn", lua => Spawn(lua, context));
        L.SetGlobalHostFunction("delay", Delay);
    }

    private int Wait(Lua L, ExecutorContext context)
    {
        double requested = L.OptNumber(1, 0);
        double started = Lua.Clock();

        if (CanYield(L))
        {
            Waits++;

            L.PushThread();
            int threadRef = L.Ref(-1);
            L.Pop(1);

            lock (_queue)
            {
                _queue.Add(new ScheduledCall(
                    threadRef, L.State, started + Math.Max(requested, MinimumWait), [], "task.wait", started));
            }

            return Lua.YieldReturn;
        }

        if (PassTime(L, context, started + Math.Max(requested, MinimumWait)) is { } interrupted)
            return L.RaiseError(interrupted);

        L.PushNumber(Lua.Clock() - started);
        return 1;
    }

    /// <summary>
    /// Whether a <c>task.wait</c> on <paramref name="L"/> should yield rather than sleep.
    /// </summary>
    /// <remarks>
    /// Only where Luau allows it (no C call in between, so not inside a metamethod or a host
    /// function's callback) and only on a thread nobody is waiting on to finish: one a script
    /// resumed itself, or one this library is running (<see cref="_owned"/>). The main chunk
    /// and an event handler keep sleeping as they always have: the run's outcome is read from
    /// the first, and the input rules (landmine 19) are built on the second.
    /// </remarks>
    private bool CanYield(Lua L) =>
        L.IsYieldable && (!L.IsResumedByHost || _owned.Contains(L.State));

    /// <summary>
    /// Blocks the script while the emulator's clock runs, until <paramref name="until"/>
    /// or until <paramref name="finished"/> says so.
    /// </summary>
    /// <returns>
    /// Null, or the message to raise if the run was stopped or ran out of time first. It
    /// has to be raised rather than returned from quietly: nothing here is a VM safepoint,
    /// so a script that waits in a loop would otherwise only find out between waits.
    /// </returns>
    /// <summary>
    /// How many times this run let time pass - a <c>task.wait</c>, or a block on a signal.
    /// </summary>
    /// <remarks>
    /// A script that goes quiet gives a reader nothing to go on: no output, no request, no
    /// error, and a run that ends only when Stop is pressed. The count separates the two
    /// shapes that produces. Thousands of waits is a poll loop turning over, waiting for a
    /// condition that never comes true; none at all is a run blocked somewhere that never
    /// reaches a wait. Reported on the run summary, so it costs nothing to look at.
    /// </remarks>
    public int Waits { get; private set; }

    /// <summary>
    /// Clears the wait count for a new run. Deliberately not part of <see cref="Reset"/>,
    /// which also runs in <c>Execute</c>'s finally - zeroing it there would wipe the count
    /// before anything could read it, which is what the test caught.
    /// </summary>
    public void BeginRun() => Waits = 0;

    private string? PassTime(Lua L, ExecutorContext context, double until, Func<bool>? finished = null)
    {
        Waits++;

        // Slept in slices so that Stop takes effect promptly. A single long sleep would
        // keep the script thread parked past a stop request, making the Stop button feel
        // broken on a script that waits for minutes.
        const int SliceMs = 25;

        while (finished is null || !finished())
        {
            double remaining = until - Lua.Clock();
            if (remaining <= 0)
                break;

            int sliceMs = (int)Math.Min(SliceMs, remaining * 1000);
            Thread.Sleep(Math.Max(sliceMs, 1));

            // A wait is a frame boundary: in Roblox, work queued before it has run by
            // the time it returns, and so have the handlers of anything that fired. Both
            // are therefore advanced per slice rather than only after the chunk returns,
            // which is also what makes Debris:AddItem and a tween's Completed observable
            // to the script that set them up.
            // Bounded to about a slice, so a callback that keeps deferring itself cannot
            // hold up the frames.
            Drain(context, Math.Min(until, Lua.Clock() + (SliceMs / 1000.0)));
            context.StepFrame?.Invoke(L);

            RunLimit limit = context.Vm.Limit;
            if (limit != RunLimit.None)
                return LuauVm.DescribeLimit(limit);
        }

        return null;
    }

    /// <summary>
    /// Resumes <paramref name="L"/>'s first argument immediately, on a new thread if it is
    /// a function.
    /// </summary>
    private int Spawn(Lua L, ExecutorContext context)
    {
        CheckCallee(L, 1);

        int argumentCount = L.Top - 1;
        Lua thread = PushThreadFor(L, 1);

        if (L.CoStatus(thread) is var state and not LuaCoStatus.Suspended)
            return L.RaiseError($"task.spawn: cannot resume a {Describe(state)} coroutine");

        thread.RawCheckStack(argumentCount);

        for (int i = 0; i < argumentCount; i++)
            L.XPush(thread, 2 + i);

        bool owned = _owned.Add(thread.State);
        LuaStatus status;

        try
        {
            status = thread.Resume(L, argumentCount, "task.spawn");
        }
        finally
        {
            if (owned)
                _owned.Remove(thread.State);
        }

        if (status is not (LuaStatus.Ok or LuaStatus.Yield))
        {
            string error = thread.ToStringValue(-1) ?? "unknown error";
            context.Console.Error($"task.spawn: {error}");
            context.Console.Error(thread.DebugTrace());
        }

        // Roblox returns the thread so it can be passed to task.cancel.
        return 1;
    }

    private int Defer(Lua L)
    {
        CheckCallee(L, 1);
        Schedule(L, dueAt: 0, calleeArg: 1, firstExtraArg: 2, "task.defer");
        return 1;
    }

    private int Delay(Lua L)
    {
        // Roblox's signature is delay(duration, callback); task.delay matches it. The duration
        // is optional there: delay() complains about argument #2, not #1.
        double seconds = L.OptNumber(1, 0);

        CheckCallee(L, 2);
        Schedule(L, dueAt: Lua.Clock() + seconds, calleeArg: 2, firstExtraArg: 3, "task.delay");
        return 1;
    }

    // luaL_argerror's form, naming no actual type, missing or not: Luraph's anti-tamper
    // expects "invalid argument #1 to 'spawn' (function or thread expected)" for spawn().
    private static void CheckCallee(Lua L, int arg)
    {
        if (L.TypeOf(arg) is not (LuaType.Function or LuaType.Thread))
            throw LuauArgumentException.Plain(arg, "function or thread expected");
    }

    /// <summary>
    /// Pushes the thread that will run the value at <paramref name="calleeArg"/>: that
    /// value if it is a thread, or a new one with the function loaded and not yet started.
    /// </summary>
    private static Lua PushThreadFor(Lua L, int calleeArg)
    {
        if (L.TypeOf(calleeArg) == LuaType.Thread)
        {
            L.PushValue(calleeArg);
            return L.ToThread(-1);
        }

        Lua thread = L.NewThread();
        L.XPush(thread, calleeArg);
        return thread;
    }

    private static string Describe(LuaCoStatus state) =>
        state is LuaCoStatus.Running or LuaCoStatus.Normal ? "running" : "dead";

    private int Cancel(Lua L)
    {
        if (L.TypeOf(1) != LuaType.Thread)
            throw new LuauArgumentException(1, "thread", L.TypeName(1));

        Lua thread = L.ToThread(1);
        LuaCoStatus state = L.CoStatus(thread);

        // Roblox raises for these too. What differs is that a thread inside task.wait is
        // one of them here, which is worth saying because it is not one there.
        if (state is LuaCoStatus.Running or LuaCoStatus.Normal)
        {
            return L.RaiseError(
                "task.cancel: cannot cancel a running thread. A thread inside task.wait counts " +
                "as running in this emulator, because the wait blocks instead of yielding");
        }

        lock (_queue)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (_queue[i].Thread != thread.State)
                    continue;

                Release(L, _queue[i]);
                _queue.RemoveAt(i);
            }
        }

        if (state == LuaCoStatus.Suspended)
            thread.ResetThread();

        return 0;
    }

    /// <summary>Queues a thread to be resumed at <paramref name="dueAt"/>, and pushes it.</summary>
    private void Schedule(Lua L, double dueAt, int calleeArg, int firstExtraArg, string reason)
    {
        int extra = Math.Max(0, L.Top - firstExtraArg + 1);
        var argumentRefs = new int[extra];

        for (int i = 0; i < extra; i++)
            argumentRefs[i] = L.Ref(firstExtraArg + i);

        Lua thread = PushThreadFor(L, calleeArg);
        int threadRef = L.Ref(-1);

        lock (_queue)
        {
            _queue.Add(new ScheduledCall(threadRef, thread.State, dueAt, argumentRefs, reason));
        }
    }

    /// <summary>
    /// Resumes the queued threads that are due, including any that those queue in turn.
    /// </summary>
    /// <param name="deadline">
    /// When to stop taking on more, on <see cref="Lua.Clock"/>. Whatever was already due on
    /// entry runs regardless, or the last slice of a wait, which has no time left, would
    /// run nothing.
    /// </param>
    /// <remarks>
    /// Returns as soon as nothing is due, leaving later work queued. It must not sleep
    /// until that is due: the callers are what advance frames and tweens, and a pending
    /// <c>task.delay</c> would hold them all still until it fired.
    /// </remarks>
    /// <returns>The number of threads resumed.</returns>
    public int Drain(ExecutorContext context, double deadline)
    {
        if (_vm is null)
            return 0;

        // Re-entrant since task.wait drains too: a queued callback that waits would
        // otherwise re-enter here and could nest without bound. The outer drain picks up
        // whatever the inner one would have taken.
        if (_draining)
            return 0;

        Lua L = _vm.Main;
        int dueOnEntry = CountDue();
        int executed = 0;

        _draining = true;

        try
        {
            while (context.Vm.Limit == RunLimit.None &&
                   (executed < dueOnEntry || Lua.Clock() <= deadline) &&
                   TakeNextDue() is { } next)
            {
                RunScheduled(L, context, next);
                executed++;
            }
        }
        finally
        {
            _draining = false;
        }

        return executed;
    }

    private bool _draining;

    private int CountDue()
    {
        double now = Lua.Clock();

        lock (_queue)
        {
            return _queue.Count(call => call.DueAt <= now);
        }
    }

    /// <summary>Takes the call that has been due longest, oldest first among equals.</summary>
    private ScheduledCall? TakeNextDue()
    {
        double now = Lua.Clock();

        lock (_queue)
        {
            ScheduledCall? next = _queue.Where(call => call.DueAt <= now).MinBy(call => call.DueAt);

            if (next is not null)
                _queue.Remove(next);

            return next;
        }
    }

    private void RunScheduled(Lua L, ExecutorContext context, ScheduledCall call)
    {
        int baseTop = L.Top;
        bool owned = false;

        try
        {
            L.GetRef(call.ThreadRef);
            Lua thread = L.ToThread(-1);

            if (L.CoStatus(thread) is var state and not LuaCoStatus.Suspended)
            {
                // A parked waiter that was closed, or resumed by the script and finished, has
                // nothing to wake, and a real client says nothing about it either.
                if (call.WaitStarted is null && !call.Parked)
                    context.Console.Error($"scheduled callback failed: cannot resume a {Describe(state)} coroutine");
                return;
            }

            int argumentCount = call.WaitStarted is null ? call.ArgumentRefs.Length : 1;
            thread.RawCheckStack(argumentCount);

            if (call.WaitStarted is { } started)
                thread.PushNumber(Lua.Clock() - started);

            owned = _owned.Add(thread.State);

            foreach (int argumentRef in call.ArgumentRefs)
            {
                L.GetRef(argumentRef);
                L.XMove(thread, 1);
            }

            LuaStatus status = thread.Resume(L, argumentCount, call.Reason);

            if (status is not (LuaStatus.Ok or LuaStatus.Yield))
            {
                string error = thread.ToStringValue(-1) ?? "unknown error";
                context.Console.Error($"scheduled callback failed: {error}");
            }
        }
        finally
        {
            if (owned)
                _owned.Remove(call.Thread);

            Release(L, call);
            L.Top = baseTop;
        }
    }

    private static void Release(Lua L, ScheduledCall call)
    {
        L.Unref(call.ThreadRef);
        foreach (int argumentRef in call.ArgumentRefs)
            L.Unref(argumentRef);
    }

    /// <summary>Drops every queued callback, releasing their registry references.</summary>
    public void Reset()
    {

        if (_vm is null)
            return;

        Lua L = _vm.Main;

        lock (_queue)
        {
            foreach (ScheduledCall call in _queue)
                Release(L, call);

            _queue.Clear();
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_queue)
            {
                return _queue.Count;
            }
        }
    }
}
