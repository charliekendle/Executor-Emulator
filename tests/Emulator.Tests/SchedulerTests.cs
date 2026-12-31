using Emulator.Luau;
using Xunit;

namespace Emulator.Tests;

/// <summary>The task library: threads, cancellation, ordering and who counts as the caller.</summary>
public sealed class SchedulerTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void APendingDelayDoesNotHoldUpFrames()
    {
        int beats = int.Parse(fixture.Single(
            """
            local beats = 0
            game:GetService("RunService").Heartbeat:Connect(function() beats += 1 end)
            task.delay(0.5, function() print(beats) end)
            """));

        // Once in the whole half second is what it used to be.
        Assert.True(beats >= 8, $"only {beats} heartbeats");
    }

    /// <summary>
    /// A wait yields where a client's does - in a coroutine the script resumed, and in a
    /// spawned body - and is woken later with the time that passed. It slept in all of them
    /// before, so `coroutine.status` said "dead" and `task.spawn` did not return until the
    /// body finished, both of which Luraph v15.2 checks.
    /// </summary>
    [Fact]
    public void AWaitInsideACoroutineOrASpawnedBodyYields()
    {
        Assert.Equal(
            ["resume true", "status suspended", "wrap returned", "spawned,main", "woke true",
             "spawned,main,spawned after wait", "status dead", "parked suspended"],
            fixture.Output("""
                local co = coroutine.create(function() local dt = task.wait(0.05); print("woke", dt > 0) end)
                print("resume", coroutine.resume(co))
                print("status", coroutine.status(co))
                coroutine.wrap(function() task.wait(0.02) end)()
                print("wrap returned")

                local order = {}
                task.spawn(function()
                    table.insert(order, "spawned")
                    task.wait()
                    table.insert(order, "spawned after wait")
                end)
                table.insert(order, "main")
                print(table.concat(order, ","))

                local parked = coroutine.create(function() task.wait(0.02) print("cancelled, never runs") end)
                coroutine.resume(parked)
                local closed = coroutine.create(function() task.wait(0.02) print("closed, never runs") end)
                coroutine.resume(closed)
                coroutine.close(closed)
                local status = coroutine.status(parked)
                task.cancel(parked)

                task.wait(0.15)
                print(table.concat(order, ","))
                print("status", coroutine.status(co))
                print("parked", status)
                """));

        Assert.DoesNotContain(fixture.Diagnostics, entry => entry.Text.Contains("cannot resume"));
    }

    [Fact]
    public void DeferAndDelayReturnAThread()
    {
        Assert.Equal("thread thread", fixture.Single(
            "print(type(task.defer(function() end)) .. ' ' .. type(task.delay(0, function() end)))"));
    }

    [Fact]
    public void CancelStopsScheduledWork()
    {
        Assert.Equal(["kept"], fixture.Output(
            """
            task.cancel(task.delay(0.05, function() print("delayed") end))
            task.cancel(task.defer(function() print("deferred") end))
            task.delay(0.1, print, "kept")
            """));
    }

    [Fact]
    public void CancelClosesASuspendedCoroutine()
    {
        Assert.Equal("dead false", fixture.Single(
            """
            local thread = task.spawn(function() coroutine.yield() end)
            task.cancel(thread)
            print(coroutine.status(thread) .. " " .. tostring((coroutine.resume(thread))))
            """));
    }

    [Fact]
    public void CancelRefusesARunningThreadAndSaysWhy()
    {
        Assert.Contains("task.wait", fixture.Error("task.cancel(coroutine.running())"));
    }

    [Theory]
    [InlineData("spawn(thread, 'a')")]
    [InlineData("defer(thread, 'a')")]
    [InlineData("delay(0, thread, 'a')")]
    public void EachSchedulingFunctionAcceptsAThread(string call)
    {
        Assert.Equal("got a", fixture.Single(
            $$"""
            local thread = coroutine.create(function(value) print("got " .. value) end)
            task.{{call}}
            """));
    }

    [Fact]
    public void AThreadCanScheduleItsOwnResumption()
    {
        Assert.Equal(["before", "after x"], fixture.Output(
            """
            task.spawn(function()
                print("before")
                task.defer(coroutine.running(), "x")
                print("after " .. coroutine.yield())
            end)
            """));
    }

    [Fact]
    public void TheMainChunkCanScheduleItsOwnResumption()
    {
        Assert.Equal(["resumed"], fixture.Output(
            "task.delay(0.02, coroutine.running(), 'resumed') print(coroutine.yield())"));
    }

    [Fact]
    public void DelayedWorkRunsInOrderOfWhenItIsDue()
    {
        Assert.Equal(["first", "second", "third"], fixture.Output(
            """
            task.delay(0.09, print, "third")
            task.delay(0.03, print, "first")
            task.delay(0.06, print, "second")
            """));
    }

    [Theory]
    [InlineData("task.spawn(check)")]
    [InlineData("task.defer(check)")]
    [InlineData("task.delay(0, check)")]
    [InlineData("coroutine.wrap(check)()")]
    [InlineData("coroutine.resume(coroutine.create(check))")]
    [InlineData("local p = Instance.new('Part') p.Changed:Connect(check) p.Transparency = 0.5")]
    [InlineData("game:GetService('RunService').Heartbeat:Once(check) task.wait(0.1)")]
    [InlineData("local e = Instance.new('BindableEvent') e.Event:Connect(check) e:Fire()")]
    public void CheckCallerIsTrueInWhateverTheScriptStarted(string start)
    {
        Assert.Equal("true", fixture.Single($"local function check() print(checkcaller()) end {start}"));
    }

    [Fact]
    public void AnUnresumedMainChunkIsReported()
    {
        ScriptResult result = fixture.Run("coroutine.yield()");

        Assert.Contains("yielded", result.Error);
    }
}
