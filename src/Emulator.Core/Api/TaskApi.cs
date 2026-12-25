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
/// * <c>task.spawn</c> creates a Luau thread and resumes it immediately, which is what
///   Roblox does - the body runs until its first yield before the caller continues.
/// * <c>task.defer</c> and <c>task.delay</c> queue work that <see cref="Drain"/> runs
///   after the main chunk returns. The queue is owned by the emulator rather than the
///   VM, so a deferred callback cannot run while the main body is mid-statement.
///
/// What this does not reproduce: true parallelism, frame-accurate ordering, and
/// resumption of a thread that yielded on something other than task.wait.
/// </remarks>
public sealed class TaskApi : IApiModule
{
    private sealed record ScheduledCall(int FunctionRef, double DueAt, int[] ArgumentRefs);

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
            Enqueue(lua, dueAt: 0, functionArg, firstExtraArg);

        L.CreateTable(0, 5);
        int taskIdx = L.AbsIndex(-1);

        L.SetHostFunction(taskIdx, "wait", lua => Wait(lua, context));
        L.SetHostFunction(taskIdx, "spawn", lua => Spawn(lua, context));
        L.SetHostFunction(taskIdx, "defer", lua => Defer(lua, context, immediate: true));
        L.SetHostFunction(taskIdx, "delay", lua => Delay(lua, context));
        L.SetHostFunction(taskIdx, "cancel", lua => Cancel(lua, context));
        L.SetHostFunction(taskIdx, "desynchronize", _ => 0);
        L.SetHostFunction(taskIdx, "synchronize", _ => 0);

        L.SetGlobal("task");

        // Legacy globals. Roblox deprecated these but a great deal of published script
        // code still uses them, and they are trivially expressible in terms of the above.
        L.SetGlobalHostFunction("wait", lua => Wait(lua, context));
        L.SetGlobalHostFunction("spawn", lua => Spawn(lua, context));
        L.SetGlobalHostFunction("delay", lua => Delay(lua, context));
    }

    private int Wait(Lua L, ExecutorContext context)
    {
        double requested = L.OptNumber(1, 0);
        double seconds = Math.Max(requested, MinimumWait);

        double started = Lua.Clock();

        // Sleep in slices so that Stop takes effect promptly. A single long sleep would
        // keep the script thread parked past a stop request, making the Stop button feel
        // broken on a script that waits for minutes.
        const int SliceMs = 25;
        while (true)
        {
            double remaining = seconds - (Lua.Clock() - started);
            if (remaining <= 0)
                break;

            int sliceMs = (int)Math.Min(SliceMs, remaining * 1000);
            Thread.Sleep(Math.Max(sliceMs, 1));

            // A wait is a frame boundary: in Roblox, work queued before it has run by
            // the time it returns, and so have the handlers of anything that fired. Both
            // are therefore advanced per slice rather than only after the chunk returns,
            // which is also what makes Debris:AddItem and a tween's Completed observable
            // to the script that set them up.
            Drain(context, TimeSpan.FromSeconds(Math.Max(0, seconds - (Lua.Clock() - started))));
            context.StepFrame?.Invoke(L);

            if (context.StopRequested)
                break;
        }

        L.PushNumber(Lua.Clock() - started);
        return 1;
    }

    /// <summary>
    /// Starts <paramref name="L"/>'s first argument on a new Luau thread immediately.
    /// </summary>
    private static int Spawn(Lua L, ExecutorContext context)
    {
        if (!L.IsFunction(1))
            return L.RaiseError("task.spawn expects a function as its first argument");

        int argumentCount = L.Top - 1;

        Lua thread = L.NewThread();          // pushes the thread
        L.PushValue(1);                       // the function
        L.XMove(thread, 1);                   // move it to the new thread

        for (int i = 0; i < argumentCount; i++)
        {
            L.PushValue(2 + i);
            L.XMove(thread, 1);
        }

        LuaStatus status = thread.Resume(L, argumentCount);

        if (status is not (LuaStatus.Ok or LuaStatus.Yield))
        {
            string error = thread.ToStringValue(-1) ?? "unknown error";
            context.Console.Error($"task.spawn: {error}");
            context.Console.Error(thread.DebugTrace());
        }

        // Roblox returns the thread so it can be passed to task.cancel.
        return 1;
    }

    private int Defer(Lua L, ExecutorContext context, bool immediate)
    {
        if (!L.IsFunction(1))
            return L.RaiseError("task.defer expects a function as its first argument");

        Enqueue(L, dueAt: 0, functionArg: 1, firstExtraArg: 2);
        L.PushNil();
        return 1;
    }

    private int Delay(Lua L, ExecutorContext context)
    {
        // Roblox's signature is delay(duration, callback); task.delay matches it.
        double seconds = L.CheckNumber(1);

        if (!L.IsFunction(2))
            return L.RaiseError("task.delay expects a function as its second argument");

        Enqueue(L, dueAt: Lua.Clock() + seconds, functionArg: 2, firstExtraArg: 3);
        L.PushNil();
        return 1;
    }

    private int Cancel(Lua L, ExecutorContext context)
    {
        // A queued call is identified by the function it holds, which is the only handle
        // the emulator hands out. Cancelling a running thread is not supported.
        if (!L.IsFunction(1) && L.TypeOf(1) != LuaType.Thread)
            return L.RaiseError("task.cancel expects a thread or function");

        if (L.TypeOf(1) == LuaType.Thread)
        {
            context.NoteApproximated(
                "task.cancel",
                "cancelling a running thread is not supported; only queued task.defer/task.delay callbacks can be cancelled");
            return 0;
        }

        IntPtr target = L.ToPointer(1);

        lock (_queue)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                L.GetRef(_queue[i].FunctionRef);
                bool match = L.ToPointer(-1) == target;
                L.Pop();

                if (match)
                {
                    Release(L, _queue[i]);
                    _queue.RemoveAt(i);
                }
            }
        }

        return 0;
    }

    private void Enqueue(Lua L, double dueAt, int functionArg, int firstExtraArg)
    {
        int extra = Math.Max(0, L.Top - firstExtraArg + 1);
        var argumentRefs = new int[extra];

        for (int i = 0; i < extra; i++)
        {
            L.PushValue(firstExtraArg + i);
            argumentRefs[i] = L.Ref(-1);
            L.Pop();
        }

        L.PushValue(functionArg);
        int functionRef = L.Ref(-1);
        L.Pop();

        lock (_queue)
        {
            _queue.Add(new ScheduledCall(functionRef, dueAt, argumentRefs));
        }
    }

    /// <summary>
    /// Runs queued <c>task.defer</c> and <c>task.delay</c> callbacks until the queue is
    /// empty. Called by the script host once the main chunk has returned.
    /// </summary>
    /// <returns>The number of callbacks that ran.</returns>
    public int Drain(ExecutorContext context, TimeSpan budget)
    {
        if (_vm is null)
            return 0;

        // Re-entrant since task.wait drains too: a queued callback that waits would
        // otherwise re-enter here and could nest without bound. The outer drain picks up
        // whatever the inner one would have taken.
        if (_draining)
            return 0;

        Lua L = _vm.Main;
        double deadline = Lua.Clock() + budget.TotalSeconds;
        int executed = 0;

        _draining = true;

        try
        {
            executed = DrainUntil(L, context, deadline);
        }
        finally
        {
            _draining = false;
        }

        return executed;
    }

    private bool _draining;

    private int DrainUntil(Lua L, ExecutorContext context, double deadline)
    {
        int executed = 0;

        while (true)
        {
            if (context.StopRequested || Lua.Clock() > deadline)
                break;

            ScheduledCall? next = TakeNextDue();
            if (next is null)
            {
                if (!HasPending())
                    break;

                // Only delayed work remains; wait for the soonest due time rather than
                // spinning on the clock.
                Thread.Sleep(5);
                continue;
            }

            RunScheduled(L, context, next);
            executed++;
        }

        return executed;
    }

    private bool HasPending()
    {
        lock (_queue)
        {
            return _queue.Count > 0;
        }
    }

    private ScheduledCall? TakeNextDue()
    {
        double now = Lua.Clock();

        lock (_queue)
        {
            for (int i = 0; i < _queue.Count; i++)
            {
                if (_queue[i].DueAt <= now)
                {
                    ScheduledCall call = _queue[i];
                    _queue.RemoveAt(i);
                    return call;
                }
            }
        }

        return null;
    }

    private void RunScheduled(Lua L, ExecutorContext context, ScheduledCall call)
    {
        int baseTop = L.Top;

        try
        {
            Lua thread = L.NewThread();

            L.GetRef(call.FunctionRef);
            L.XMove(thread, 1);

            foreach (int argumentRef in call.ArgumentRefs)
            {
                L.GetRef(argumentRef);
                L.XMove(thread, 1);
            }

            LuaStatus status = thread.Resume(L, call.ArgumentRefs.Length);

            if (status is not (LuaStatus.Ok or LuaStatus.Yield))
            {
                string error = thread.ToStringValue(-1) ?? "unknown error";
                context.Console.Error($"scheduled callback failed: {error}");
            }
        }
        finally
        {
            Release(L, call);
            L.Top = baseTop;
        }
    }

    private static void Release(Lua L, ScheduledCall call)
    {
        L.Unref(call.FunctionRef);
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
