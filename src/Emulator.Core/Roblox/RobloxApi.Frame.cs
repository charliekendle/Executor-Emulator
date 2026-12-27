using Emulator.Core.Api;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// RunService's per-frame signals - <c>RenderStepped</c>, <c>Stepped</c> and
/// <c>Heartbeat</c> - and <c>BindToRenderStep</c>.
/// </summary>
/// <remarks>
/// <para>These three signals existed and were never fired. A script could connect to one,
/// get a real connection back, and wait forever: the connection was accepted so that
/// initialisation code reached the logic worth inspecting, which was defensible only while
/// nothing in the emulator advanced with the clock. The tween work built a frame boundary,
/// so now something does, and an accepted-but-dead connection is the kind of
/// plausible-looking success this project forbids everywhere else.</para>
///
/// <para><strong>A frame cannot outrun the clock.</strong> <c>StepFrame</c> is called per
/// 25 ms slice of a <c>task.wait</c> and repeatedly inside the pump, and the pump loops
/// until its work settles - so firing once per call would fire as fast as that loop spins,
/// and a handler that queued anything would keep the loop alive to fire again. The 60 Hz
/// gate below is what stops that. It is a ceiling rather than a target: the real rate of a
/// waiting script is the wait slice's, about 40 Hz. deltaTime is the true elapsed time in
/// either case, which is what a handler needs to be able to integrate with it.</para>
///
/// <para><strong>What a script sees.</strong> Frames happen wherever the emulator lets time
/// pass, which is the same place tweens advance: inside <c>task.wait</c>, and in the pump
/// after the chunk while there is still work. A script that connects <c>Heartbeat</c> and
/// then busy-loops without waiting sees no frames, because nothing hands control back -
/// exactly as docs/api.md already says of tweens. A script that connects and waits sees
/// about sixty frames a second of waiting.</para>
///
/// <para>What this deliberately does <em>not</em> do is keep the pump alive because a frame
/// signal has a listener. Roblox runs until the player leaves; this emulator runs a script
/// to completion, and a connected <c>Heartbeat</c> making every such script pump until its
/// budget expired would be a timeout dressed up as fidelity.</para>
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>
    /// The shortest interval between frames: a ceiling of 60 Hz, not a target.
    /// </summary>
    /// <remarks>
    /// This is a <em>ceiling</em> and it is worth being exact about which, because the two
    /// read the same in code and mean different things to anyone reading deltaTime.
    /// <para>
    /// What actually paces a frame is where the emulator lets time pass, and during a
    /// <c>task.wait</c> that is the 25 ms slice <c>TaskApi</c> sleeps in - so the real rate
    /// of a waiting script is about 40 Hz, not 60. The gate below does not raise it; what
    /// it stops is the pump's loop, which spins as fast as its work allows and would
    /// otherwise fire a frame per iteration.
    /// </para>
    /// <para>
    /// Coupling the rate to the wait slice instead - shortening it until the gate became
    /// the pacer - was considered and rejected: it would make every waiting script wake
    /// more often to buy a frame rate that is nominal anyway, and deltaTime is the real
    /// elapsed time either way, so a handler that integrates with it is correct at 40 Hz
    /// and at 60. What a script must not see is a frame rate that outruns the clock, and
    /// that is what this bounds.
    /// </para>
    /// </remarks>
    private const double FrameInterval = 1.0 / 60.0;

    private double _lastFrameAt;

    /// <summary>
    /// False until the first step of a run anchors the frame clock.
    /// </summary>
    /// <remarks>
    /// The first step of a run records the time and fires nothing. Without this the first
    /// frame's deltaTime would be the gap since the <em>previous</em> run - minutes, if the
    /// app has been sitting open - which is not a frame duration and would be handed to a
    /// handler as though it were. No frame is reported with a made-up delta; the first one
    /// is simply skipped.
    /// </remarks>
    private bool _frameClockAnchored;

    /// <summary>One <c>BindToRenderStep</c>.</summary>
    private sealed record RenderStepBinding(string Name, int Priority, int HandlerRef, bool OnExecutorThread);

    private readonly List<RenderStepBinding> _renderStepBindings = [];

    /// <summary>Whether anything a script supplied runs on each frame.</summary>
    private bool HasFrameListeners
    {
        get
        {
            RobloxInstance runService = DataModel.FindFirstChildOfClass("RunService")!;

            return _renderStepBindings.Count > 0 ||
                FrameSignalNames.Any(name =>
                    runService.Signals.GetValueOrDefault(name) is { ConnectionCount: > 0 });
        }
    }

    private static readonly string[] FrameSignalNames = ["RenderStepped", "Stepped", "Heartbeat"];

    /// <summary>Re-anchors the frame clock, called at the start of every run.</summary>
    private void ResetFrameClock() => _frameClockAnchored = false;

    /// <summary>
    /// Fires one frame if enough real time has passed since the last.
    /// </summary>
    /// <remarks>
    /// <para>The order is Roblox's: <c>RenderStepped</c> and the render-step bindings
    /// first, because they run before the frame is drawn, then <c>Stepped</c> as the
    /// physics step begins, then <c>Heartbeat</c> after it. A script that reads a property
    /// in <c>Heartbeat</c> expecting the frame's physics to have happened depends on that
    /// ordering, which is why these are fired directly rather than queued: the dispatcher
    /// visits dirty signals in its own order, and that is not a guarantee this contract can
    /// be built on.</para>
    ///
    /// <para>Firing directly is safe here for the same reason the input pipeline and the
    /// <c>fire*</c> functions are: the hazard of landmine 1 is re-entering Luau from inside
    /// a property setter mid-walk, and a frame boundary is a host function at a balanced
    /// stack.</para>
    ///
    /// <para>The arguments are not uniform and the difference is easy to miss:
    /// <c>Stepped</c> passes <em>two</em> - the time the game has been running and the step
    /// - while <c>RenderStepped</c> and <c>Heartbeat</c> pass only the step.</para>
    /// </remarks>
    private void StepFrameSignals(Lua L)
    {
        double now = Lua.Clock();

        if (!_frameClockAnchored)
        {
            _lastFrameAt = now;
            _frameClockAnchored = true;
            return;
        }

        double delta = now - _lastFrameAt;

        if (delta < FrameInterval)
            return;

        _lastFrameAt = now;

        RobloxInstance runService = DataModel.FindFirstChildOfClass("RunService")!;

        // Before the frame is drawn.
        FireFrameSignal(L, runService.GetOrCreateSignal("RenderStepped"), delta);
        RunRenderStepBindings(L, delta);

        // The physics step begins. Stepped is the one that also reports the running time,
        // and it reports it as time() does, so the two cannot disagree.
        RobloxSignal stepped = runService.GetOrCreateSignal("Stepped");

        if (stepped.ConnectionCount > 0)
        {
            L.PushNumber(now);
            L.PushNumber(delta);
            FireInline(L, stepped, L.Top - 1, 2);
            L.Pop(2);
        }

        // After it.
        FireFrameSignal(L, runService.GetOrCreateSignal("Heartbeat"), delta);
    }

    /// <summary>Fires a frame signal that takes deltaTime alone.</summary>
    /// <remarks>
    /// Skipped entirely when nothing is connected. Not an optimisation: the push and pop
    /// would be wasted work sixty times a second for the whole of every wait in every
    /// script, and most scripts connect none of these.
    /// </remarks>
    private void FireFrameSignal(Lua L, RobloxSignal signal, double delta)
    {
        if (signal.ConnectionCount == 0)
            return;

        L.PushNumber(delta);
        FireInline(L, signal, L.Top, 1);
        L.Pop();
    }

    /// <summary>
    /// Runs the render-step bindings for this frame, lowest priority number first.
    /// </summary>
    /// <remarks>
    /// Ascending, because that is what <c>Enum.RenderPriority</c> is ordered for:
    /// <c>First</c> is 0 and <c>Last</c> is 2000, so a smaller number runs earlier. Sorting
    /// the other way would put <c>Last</c> first, and a camera script bound at
    /// <c>Camera</c> (200) would run before the input it reads was handled.
    ///
    /// Snapshotted before any of them runs, because a binding is free to bind or unbind
    /// and iterating the live list while it did would throw. Each is then re-checked
    /// against the live list, so one unbound by an earlier binding does not still run.
    /// </remarks>
    private void RunRenderStepBindings(Lua L, double delta)
    {
        if (_renderStepBindings.Count == 0)
            return;

        RenderStepBinding[] ordered = [.. _renderStepBindings.OrderBy(binding => binding.Priority)];

        foreach (RenderStepBinding binding in ordered)
        {
            if (!_renderStepBindings.Contains(binding))
                continue;

            int baseTop = L.Top;

            L.PushNumber(delta);
            _bridge.StartCallback(
                L, binding.HandlerRef, binding.OnExecutorThread, L.Top, 1, $"render step '{binding.Name}'");

            L.Top = baseTop;
        }
    }

    /// <summary>
    /// <c>BindToRenderStep</c> and <c>UnbindFromRenderStep</c>.
    /// </summary>
    /// <remarks>
    /// These were absent, and because RunService has other members wired on, reading one
    /// gave "is not a valid member of RunService" - which reads as a typo rather than as
    /// something unimplemented. They are real now; the honest gap that remains is the one
    /// the whole file carries, that a frame happens where the emulator lets time pass
    /// rather than on a display's schedule.
    /// </remarks>
    private void ConfigureRenderStep(RobloxInstance runService)
    {
        CustomMethod(runService, "BindToRenderStep", lua =>
        {
            string name = lua.CheckString(2);

            // The priority arrives as a plain number, not an Enum.RenderPriority item:
            // Roblox's own examples pass Enum.RenderPriority.Camera.Value, with the .Value.
            // An item would be a mistake worth naming rather than taking the table's
            // address as a number.
            if (lua.TypeOf(3) != LuaType.Number)
            {
                return lua.RaiseError(
                    "BindToRenderStep expects a number for priority. Enum.RenderPriority " +
                    "items carry it in their Value, as Enum.RenderPriority.Camera.Value");
            }

            int priority = (int)lua.CheckNumber(3);

            if (lua.TypeOf(4) != LuaType.Function)
                return lua.RaiseError($"BindToRenderStep expects a function for '{name}'");

            lua.PushValue(4);
            int handlerRef = lua.Ref(-1);
            lua.Pop();

            // Rebinding a name replaces the binding, so the reference the old one held has
            // to go back - it is the last thing keeping that handler alive.
            RemoveRenderStepBinding(lua, name);

            _renderStepBindings.Add(new RenderStepBinding(
                name, priority, handlerRef, ThreadTagger.IsExecutorThread(lua)));
            return 0;
        });

        CustomMethod(runService, "UnbindFromRenderStep", lua =>
        {
            RemoveRenderStepBinding(lua, lua.CheckString(2));
            return 0;
        });
    }

    private void RemoveRenderStepBinding(Lua L, string name)
    {
        for (int i = _renderStepBindings.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(_renderStepBindings[i].Name, name, StringComparison.Ordinal))
                continue;

            L.Unref(_renderStepBindings[i].HandlerRef);
            _renderStepBindings.RemoveAt(i);
        }
    }
}
