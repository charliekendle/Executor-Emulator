using Emulator.Core;
using Emulator.Luau;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// That nothing a script does gets it past its timeout or the Stop button.
/// </summary>
/// <remarks>
/// Every wait here is bounded, because the failure being tested for is a run that never
/// ends. Each test has an environment of its own for the same reason: one that is stuck
/// must not take the others with it.
/// </remarks>
public sealed class RunLimitTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

    private static async Task<ScriptResult> RunLimited(string source, double seconds = 0.4)
    {
        var fixture = new EmulatorFixture();
        fixture.Settings.ScriptTimeout = TimeSpan.FromSeconds(seconds);

        ScriptRunCompleted completed = await fixture.Host.ExecuteAsync(source, "Test").WaitAsync(Patience);
        fixture.Dispose();
        return completed.Result;
    }

    [Theory]
    [InlineData("while true do pcall(function() while true do end end) end")]
    [InlineData("while true do xpcall(function() while true do end end, function() while true do end end) end")]
    [InlineData("task.defer(function() while true do end end) while true do end")]
    [InlineData("task.defer(function() while true do end end)")]
    [InlineData("local function again() task.defer(again) end again()")]
    [InlineData("task.wait(1e9)")]
    [InlineData("while true do pcall(task.wait, 1e9) end")]
    [InlineData("task.delay(1e9, function() end)")]
    [InlineData("game:GetService('RunService').Heartbeat:Connect(function() while true do end end) task.wait(5)")]
    public async Task ARunawayScriptTimesOut(string source)
    {
        ScriptResult result = await RunLimited(source);

        Assert.Equal(ScriptOutcome.TimedOut, result.Outcome);
    }

    [Theory]
    [InlineData("while true do pcall(function() while true do end end) end")]
    [InlineData("task.defer(function() while true do end end) while true do end")]
    [InlineData("while true do pcall(task.wait, 1e9) end")]
    [InlineData("task.delay(1e9, function() end)")]
    public async Task StopEndsAScriptThatCatchesErrors(string source)
    {
        var fixture = new EmulatorFixture();
        fixture.Settings.ScriptTimeout = TimeSpan.FromSeconds(60);

        Task<ScriptRunCompleted> run = fixture.Host.ExecuteAsync(source, "Test");
        await Task.Delay(300);
        fixture.Host.Stop();

        ScriptRunCompleted completed = await run.WaitAsync(Patience);
        fixture.Dispose();

        Assert.Equal(ScriptOutcome.Stopped, completed.Result.Outcome);
    }

    [Fact]
    public async Task ATimeoutTheScriptSwallowedIsStillReported()
    {
        ScriptResult result = await RunLimited("pcall(function() while true do end end)");

        Assert.Equal(ScriptOutcome.TimedOut, result.Outcome);
    }

    [Fact]
    public async Task WorkLeftByATimedOutRunDoesNotRunInTheNext()
    {
        using var fixture = new EmulatorFixture();
        fixture.Settings.ScriptTimeout = TimeSpan.FromSeconds(0.4);

        await fixture.Host.ExecuteAsync(
            """
            task.defer(function() print("leaked task") end)
            local part = Instance.new("Part")
            part.Changed:Connect(function() print("leaked event") end)
            part.Transparency = 0.5
            while true do end
            """, "Test").WaitAsync(Patience);

        Assert.Equal(["clean"], fixture.Output("print('clean')"));
    }

    [Fact]
    public async Task TheEnvironmentStillAnswersAfterATimeout()
    {
        using var fixture = new EmulatorFixture();
        fixture.Settings.ScriptTimeout = TimeSpan.FromSeconds(0.3);
        await fixture.Host.ExecuteAsync("while true do end", "Test").WaitAsync(Patience);

        // Work the emulator does between runs uses the VM too, and has no run to be limited by.
        LuauStatusProbe probe = await fixture.Host.QueryAsync(environment =>
        {
            Lua L = environment.Vm.Main;
            L.GetGlobal("tostring");
            L.PushNumber(5);
            LuaStatus status = L.PCall(1, 1);
            string? text = L.ToStringValue(-1);
            L.Pop();
            return new LuauStatusProbe(status, text);
        }).WaitAsync(Patience);

        Assert.Equal(new LuauStatusProbe(LuaStatus.Ok, "5"), probe);
        Assert.Equal(["ok"], fixture.Output("for i = 1, 1e5 do end print('ok')"));
    }

    [Fact]
    public async Task TheRunSummaryCountsWhatTheScriptWaitedOn()
    {
        // A script that goes quiet and only ends on Stop gives a reader nothing. The count
        // is what separates a poll loop turning over from a run parked without waiting.
        using var fixture = new EmulatorFixture();

        ScriptRunCompleted polled = await fixture.Host
            .ExecuteAsync("for i = 1, 5 do task.wait() end", "Test")
            .WaitAsync(Patience);

        ScriptRunCompleted busy = await fixture.Host
            .ExecuteAsync("local n = 0 for i = 1, 1e5 do n += i end", "Test")
            .WaitAsync(Patience);

        Assert.Equal(5, polled.Waits);
        Assert.Equal(0, busy.Waits);
    }

    private sealed record LuauStatusProbe(LuaStatus Status, string? Text);
}
