using Emulator.Core;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// Reading an undefined global is reported by name. Lua answers nil and says nothing,
/// which leaves the real failure a line later as "attempt to index nil with 'new'" -
/// naming the member, never the global, and at line 1 of a minified chunk naming no
/// useful place either.
/// </summary>
public sealed class UndefinedGlobalTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    private static bool Reported(EmulatorFixture fixture, string name) =>
        fixture.Diagnostics.Any(e => e.Text.Contains($"'{name}'"));

    [Fact]
    public void TheReportNamesTheGlobalTheIndexErrorDoesNot()
    {
        // The exact shape that sent this round off: the error names 'new' and the
        // report names what was nil. Together they are a diagnosis; apart, neither is.
        string error = fixture.Error("""local p = NotARealLibrary.new()""");

        Assert.Contains("attempt to index nil", error);
        Assert.True(Reported(fixture, "NotARealLibrary"));
    }

    [Fact]
    public void TheReportNamesWhereTheReadHappened()
    {
        // A name with no place is what made 'scratch' unreadable in a 731 KB chunk. The
        // read is on line 3, and the line is what tells a reader where to look.
        fixture.Run("""
            local a = 1
            local b = 2
            local c = NotARealLibrary
            """);

        string note = fixture.Diagnostics.Last(e => e.Text.Contains("NotARealLibrary")).Text;

        Assert.Equal(
            "script read the global 'NotARealLibrary' at Test:3, which this emulator does not define",
            note);
    }

    [Fact]
    public void ADefinedGlobalIsNotReported()
    {
        fixture.Run("""local _ = print, task, game, Instance, Drawing""");

        Assert.DoesNotContain(fixture.Diagnostics, e => e.Text.Contains("does not define"));
    }

    [Fact]
    public void AGlobalWrittenByAnEarlierScriptIsNotReported()
    {
        // getgenv() persistence: a bare assignment lands in the shared table, so the
        // next script's read is a hit and must not be reported as undefined.
        fixture.Run("""MyOwnGlobal = 1""");
        fixture.Run("""local _ = MyOwnGlobal""");

        Assert.DoesNotContain(fixture.Diagnostics, e => e.Text.Contains("MyOwnGlobal"));
    }

    [Fact]
    public void TheSameGlobalIsReportedOncePerRunRatherThanOncePerRead()
    {
        fixture.Run("""
            for _ = 1, 50 do
                local _ = RepeatedlyMissingGlobal
            end
            """);

        Assert.Single(fixture.Diagnostics, e => e.Text.Contains("RepeatedlyMissingGlobal"));
    }

    [Fact]
    public void TheSameGlobalIsReportedAgainOnTheNextRun()
    {
        // Per run, not per VM. The reader is diagnosing this run, and a report withheld
        // because a previous run already made it is a report that is simply missing.
        fixture.Run("""local _ = MissingAcrossRuns""");
        Assert.Single(fixture.Diagnostics, e => e.Text.Contains("MissingAcrossRuns"));

        fixture.Run("""local _ = MissingAcrossRuns""");
        Assert.Single(fixture.Diagnostics, e => e.Text.Contains("MissingAcrossRuns"));
    }

    [Fact]
    public void TheReportIsANoteRatherThanAnError()
    {
        // An undefined global is legal Lua. Reporting it as an error would make the
        // console lie about a script that goes on to work.
        fixture.Run("""local _ = HarmlesslyAbsent""");

        ConsoleEntry entry = Assert.Single(fixture.Diagnostics, e => e.Text.Contains("HarmlesslyAbsent"));
        Assert.Equal(ConsoleSeverity.Info, entry.Severity);
    }

    [Fact]
    public void AnUndefinedGlobalStillReadsAsNilRatherThanRaising()
    {
        // The report must not change the semantics. Feature detection is the common
        // reason a script reads a global that is not there, and it must keep working.
        Assert.Equal("nil false", fixture.Single("""
            print(typeof(NoSuchExecutorGlobal), NoSuchExecutorGlobal ~= nil)
            """));
    }

    [Fact]
    public void ANonStringKeyOnTheEnvironmentReadsAsNilWithoutReporting()
    {
        Assert.Equal("nil", fixture.Single("""
            print(typeof(getgenv()[1]))
            """));
    }
}
