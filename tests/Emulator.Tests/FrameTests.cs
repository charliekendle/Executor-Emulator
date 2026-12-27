using Xunit;

namespace Emulator.Tests;

/// <summary>
/// RunService's per-frame signals and <c>BindToRenderStep</c>.
/// </summary>
/// <remarks>
/// These are real-time tests, so they assert <em>bands</em> rather than exact counts: the
/// frame rate is paced by the clock and a loaded machine will produce fewer frames than an
/// idle one. The bands are wide enough that only a broken implementation falls outside them
/// and narrow enough that "fires once" or "fires per pump iteration" both fail.
///
/// Every test disconnects what it connected, for the reason <c>InputTests</c> explains at
/// length: RunService is a service, so it is never destroyed, and a handler left connected
/// would run in every later test and break it on the extra output.
/// </remarks>
public sealed class FrameTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    private const string Setup = """
        local run = game:GetService("RunService")

        local connections = {}
        local function listen(signal, handler)
            table.insert(connections, signal:Connect(handler))
        end
        """;

    private const string Teardown = """
        for _, connection in ipairs(connections) do
            connection:Disconnect()
        end
        """;

    private string Run(string body) => fixture.Single($"{Setup}\n{body}\n{Teardown}");

    // ------------------------------------------------------- they fire at all

    [Fact]
    public void HeartbeatFiresRepeatedlyAcrossAWait()
    {
        // The regression this whole file exists for: this signal was created, handed out
        // and never fired, so the count was 0 however long the script waited. A band rather
        // than a number because the rate is real: 0.2 s at 60 Hz is about 12 frames, and
        // anything from 4 to 40 means it is being paced by the clock rather than by the
        // pump's loop or by nothing.
        Assert.Equal("true", Run("""
            local frames = 0
            listen(run.Heartbeat, function() frames = frames + 1 end)

            task.wait(0.2)

            print(frames >= 4 and frames <= 40)
            """));
    }

    [Fact]
    public void AllThreeFrameSignalsFire()
    {
        Assert.Equal("true true true", Run("""
            local render, stepped, heart = 0, 0, 0

            listen(run.RenderStepped, function() render = render + 1 end)
            listen(run.Stepped, function() stepped = stepped + 1 end)
            listen(run.Heartbeat, function() heart = heart + 1 end)

            task.wait(0.15)

            print(render > 0, stepped > 0, heart > 0)
            """));
    }

    [Fact]
    public void DeltaTimeIsAPlausibleFrameDuration()
    {
        // It must be the real elapsed time, not the nominal interval and not zero. A frame
        // at 60 Hz is about 0.0167 s; the band allows a slow machine without allowing
        // "the whole wait" or "nothing".
        Assert.Equal("true", Run("""
            local worst = 0
            listen(run.Heartbeat, function(delta)
                if delta > worst then worst = delta end
            end)

            task.wait(0.15)

            print(worst > 0 and worst < 0.2)
            """));
    }

    [Fact]
    public void DeltaTimeSumsToRoughlyTheTimeWaited()
    {
        // The stronger statement: the deltas are a partition of the elapsed time, not
        // arbitrary plausible-looking numbers. A nominal 1/60 reported every frame would
        // also pass the band above; it fails here as soon as the real rate differs.
        Assert.Equal("true", Run("""
            local total = 0
            listen(run.Heartbeat, function(delta) total = total + delta end)

            local waited = task.wait(0.3)

            print(total > waited * 0.5 and total <= waited + 0.05)
            """));
    }

    [Fact]
    public void SteppedPassesTheRunningTimeAsWellAsTheStep()
    {
        // Stepped is the one with two arguments, and the difference is easy to miss. The
        // first is the time the game has been running, reported as time() reports it, so
        // the two cannot disagree; the second is the step.
        Assert.Equal("true true", Run("""
            local gameTime, step

            listen(run.Stepped, function(t, delta)
                gameTime, step = t, delta
            end)

            task.wait(0.1)

            print(math.abs(gameTime - time()) < 1, step > 0 and step < 0.2)
            """));
    }

    [Fact]
    public void TheThreeFireInRobloxsOrderWithinAFrame()
    {
        // RenderStepped before the frame is drawn, Stepped as the physics step begins,
        // Heartbeat after it. A script reading a property in Heartbeat expecting the
        // frame's work to have happened depends on this, which is why the signals are fired
        // directly rather than queued - the dispatcher's order is not a guarantee.
        Assert.Equal("render stepped heart", Run("""
            local order = {}
            local done = false

            listen(run.RenderStepped, function()
                if not done then table.insert(order, "render") end
            end)
            listen(run.Stepped, function()
                if not done then table.insert(order, "stepped") end
            end)
            listen(run.Heartbeat, function()
                if not done then table.insert(order, "heart") done = true end
            end)

            task.wait(0.1)

            print(table.concat(order, " "))
            """));
    }

    [Fact]
    public void TheFrameRateCannotOutrunTheClock()
    {
        // A ceiling, which is all the 60 Hz gate is. Note what this does *not* prove:
        // removing the gate entirely still passes, because the 25 ms wait slice already
        // holds a waiting script to about 40 Hz. The gate earns its place against the
        // pump's loop, which spins as fast as its work allows - not against this. Checked
        // both ways rather than assumed, because the comment here previously claimed
        // otherwise and was wrong.
        Assert.Equal("true", Run("""
            local frames = 0
            listen(run.Heartbeat, function() frames = frames + 1 end)

            local waited = task.wait(0.25)

            print(frames <= waited * 120)
            """));
    }

    [Fact]
    public void AScriptThatNeverWaitsSeesNoFrames()
    {
        // The documented limit, pinned rather than left to be rediscovered: a frame happens
        // where the emulator lets time pass, and a script that busy-loops hands nothing
        // back. The same sentence docs/api.md already applies to tweens.
        Assert.Equal("0", Run("""
            local frames = 0
            listen(run.Heartbeat, function() frames = frames + 1 end)

            local spin = 0
            for i = 1, 200000 do spin = spin + i end

            print(frames)
            """));
    }

    // ------------------------------------------------------- BindToRenderStep

    [Fact]
    public void ABoundRenderStepRunsAndReceivesDeltaTime()
    {
        Assert.Equal("true true", Run("""
            local calls, step = 0, nil

            run:BindToRenderStep("probe", Enum.RenderPriority.Camera.Value, function(delta)
                calls = calls + 1
                step = delta
            end)

            task.wait(0.15)
            run:UnbindFromRenderStep("probe")

            print(calls > 0, step > 0 and step < 0.2)
            """));
    }

    [Fact]
    public void RenderStepBindingsRunInAscendingPriorityOrder()
    {
        // Ascending, because that is the order Enum.RenderPriority is numbered for: First
        // is 0 and Last is 2000. Sorting the other way would run Last first, and a camera
        // script would run before the input it reads was handled. Bound in the wrong order
        // deliberately, so the sort is what produces the result rather than the insertion.
        Assert.Equal("first input camera last", Run("""
            local order = {}
            local done = false

            local function record(name)
                return function()
                    if not done then table.insert(order, name) end
                end
            end

            run:BindToRenderStep("d", Enum.RenderPriority.Last.Value, function()
                if not done then
                    table.insert(order, "last")
                    -- Only the first frame is recorded, and the lowest-priority binding is
                    -- where that is decided: it runs last, so the frame is complete by the
                    -- time it closes recording. Closing it after the wait instead would
                    -- record every frame of the wait.
                    done = true
                end
            end)

            run:BindToRenderStep("b", Enum.RenderPriority.Input.Value, record("input"))
            run:BindToRenderStep("a", Enum.RenderPriority.First.Value, record("first"))
            run:BindToRenderStep("c", Enum.RenderPriority.Camera.Value, record("camera"))

            task.wait(0.1)

            for _, name in ipairs({"a", "b", "c", "d"}) do
                run:UnbindFromRenderStep(name)
            end

            print(table.concat(order, " "))
            """));
    }

    [Fact]
    public void UnbindFromRenderStepStopsIt()
    {
        Assert.Equal("true true", Run("""
            local calls = 0

            run:BindToRenderStep("counted", 100, function() calls = calls + 1 end)
            task.wait(0.1)

            local whileBound = calls
            run:UnbindFromRenderStep("counted")
            task.wait(0.1)

            print(whileBound > 0, calls == whileBound)
            """));
    }

    [Fact]
    public void RebindingANameReplacesTheBinding()
    {
        Assert.Equal("true", Run("""
            local first, second = 0, 0

            run:BindToRenderStep("same", 100, function() first = first + 1 end)
            run:BindToRenderStep("same", 100, function() second = second + 1 end)

            task.wait(0.1)
            run:UnbindFromRenderStep("same")

            print(first == 0 and second > 0)
            """));
    }

    [Fact]
    public void AFailingRenderStepDoesNotStopTheScript()
    {
        // Protected, like every other handler here: a broken binding must not fail the wait
        // that drove the frame.
        Assert.Equal("still here", Run("""
            run:BindToRenderStep("broken", 100, function() error("deliberate") end)
            task.wait(0.1)
            run:UnbindFromRenderStep("broken")
            print("still here")
            """));
    }

    [Fact]
    public void BindAndUnbindInALoopLeavesTheRegistryFlat()
    {
        // Each binding holds its handler as a registry reference, and nothing else gives it
        // back: an unbind that forgot to release would accumulate one per cycle for the
        // life of the VM. The same leak the value-type property fix closed.
        Assert.Equal("true", Run("""
            local before = #getreg()

            for i = 1, 500 do
                run:BindToRenderStep("churn", 100, function() end)
                run:UnbindFromRenderStep("churn")
            end

            print(#getreg() - before < 50)
            """));
    }

    // ------------------------------------------------------- the refusals

    [Fact]
    public void BindToRenderStepRefusesAnEnumItemForThePriority()
    {
        // Roblox's own examples pass Enum.RenderPriority.Camera.Value, with the .Value.
        // Passing the item is a mistake worth naming, and the message says where the number
        // lives rather than only that a number was wanted.
        Assert.Contains(
            "Enum.RenderPriority items carry it in their Value",
            fixture.Error("""
                game:GetService("RunService")
                    :BindToRenderStep("bad", Enum.RenderPriority.Camera, function() end)
                """));
    }

    [Fact]
    public void BindToRenderStepRefusesAHandlerThatIsNotAFunction()
    {
        Assert.Contains(
            "BindToRenderStep expects a function for 'notafunction'",
            fixture.Error("""
                game:GetService("RunService"):BindToRenderStep("notafunction", 100, "nope")
                """));
    }

    [Fact]
    public void RenderStepWasNotAValidMemberBefore()
    {
        // RunService has other members wired on, so before this round reading
        // BindToRenderStep gave "is not a valid member of RunService" - which reads as a
        // typo when the truth was that it had not been written. Both now resolve.
        Assert.Equal("function function", fixture.Single("""
            local run = game:GetService("RunService")
            print(type(run.BindToRenderStep), type(run.UnbindFromRenderStep))
            """));
    }
}
