using Emulator.Core;
using Emulator.Luau;
using Xunit;

namespace Emulator.Tests;

/// <summary>Core VM behaviour: compilation, errors, stopping and the shared environment.</summary>
public sealed class RuntimeTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void RunsRealLuau()
    {
        Assert.Equal("6", fixture.Single("print(1 + 2 + 3)"));
    }

    [Fact]
    public void SupportsLuauSpecificSyntax()
    {
        // Compound assignment, string interpolation, continue and type annotations are
        // Luau features that stock Lua 5.1 would reject. If these parse, the real Luau
        // compiler is in use rather than a Lua-compatible substitute.
        const string source = """
            local total: number = 0
            for i = 1, 10 do
                if i % 2 == 0 then continue end
                total += i
            end
            local label = `odd total is {total}`
            print(label)
            """;

        Assert.Equal("odd total is 25", fixture.Single(source));
    }

    [Fact]
    public void ReportsSyntaxErrorsWithLineNumbers()
    {
        string error = fixture.Error("local x = = 3");

        Assert.Contains("Test:1", error);
        Assert.Contains("Expected identifier", error);
    }

    [Fact]
    public void ReportsRuntimeErrorsWithLineNumbers()
    {
        string error = fixture.Error("""
            local t = nil
            print(t.field)
            """);

        Assert.Contains("Test:2", error);
        Assert.Contains("attempt to index nil", error);
    }

    [Fact]
    public void TimesOutRunawayScripts()
    {
        fixture.Settings.ScriptTimeout = TimeSpan.FromSeconds(1);

        try
        {
            ScriptResult result = fixture.Run("while true do end");

            Assert.Equal(ScriptOutcome.TimedOut, result.Outcome);
            Assert.True(result.ElapsedSeconds < 3, $"the timeout took {result.ElapsedSeconds:F2}s");
        }
        finally
        {
            fixture.Settings.ScriptTimeout = TimeSpan.FromSeconds(10);
        }
    }

    [Fact]
    public async Task StopInterruptsARunningScript()
    {
        Task<ScriptRunCompleted> run = fixture.Host.ExecuteAsync("while true do end", "Test");

        // Give the VM a moment to actually enter the loop before interrupting it.
        await Task.Delay(250);
        fixture.Host.Stop();

        ScriptRunCompleted completed = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ScriptOutcome.Stopped, completed.Result.Outcome);
    }

    [Fact]
    public void GlobalEnvironmentPersistsAcrossRuns()
    {
        fixture.Output("persisted_value = 'still here'");

        Assert.Equal("still here", fixture.Single("print(persisted_value)"));
        Assert.Equal("still here", fixture.Single("print(getgenv().persisted_value)"));
    }

    [Fact]
    public void ErrorsInsidePcallAreCatchable()
    {
        Assert.Equal("caught: boom", fixture.Single("""
            local ok, err = pcall(function() error("boom") end)
            print("caught: " .. tostring(err):match("boom"))
            """));
    }

    [Fact]
    public void StandardLibrariesAreAvailable()
    {
        Assert.Equal(
            "table string math os coroutine bit32 utf8 buffer",
            fixture.Single("""
                local names = {}
                for _, name in ipairs({"table","string","math","os","coroutine","bit32","utf8","buffer"}) do
                    if type(_G[name]) == "table" or type(getrenv()[name]) == "table" then
                        table.insert(names, name)
                    end
                end
                print(table.concat(names, " "))
                """));
    }

    [Fact]
    public void LargeScriptsCompile()
    {
        // 5000 statements; exercises the compiler and the bytecode path rather than a
        // trivial chunk.
        var lines = new List<string> { "local acc = 0" };
        for (int i = 1; i <= 5000; i++)
            lines.Add($"acc += {i}");

        lines.Add("print(acc)");

        Assert.Equal("12502500", fixture.Single(string.Join('\n', lines)));
    }
}
