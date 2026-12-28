using Emulator.Core;
using Emulator.Core.Logging;
using Emulator.Luau;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The Environment Log records what a script asks of the emulated environment: the calls
/// it makes, what they answered, and the globals it reads and writes.
/// </summary>
/// <remarks>
/// The hard requirement these tests exist for is that watching must not change what is
/// being watched. The tracer runs inside host frames, so it must not run a script's
/// metamethods (landmine 1), must not coerce an argument it describes, and must leave the
/// stack where it found it - and all three are silent failures if they are wrong.
/// </remarks>
public sealed class EnvironmentLogTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    /// <summary>Runs a script with the log attached and returns everything it recorded.</summary>
    private async Task<List<EnvEvent>> Record(string source, Action<EnvironmentLog>? configure = null)
    {
        EnvironmentLog log = fixture.Host.Log!;

        log.Clear();
        log.RecordReturns = true;
        log.RecordDefinedGlobalReads = false;
        configure?.Invoke(log);

        await fixture.Host.SetEnvironmentLogging(true);

        ScriptRunCompleted completed;

        try
        {
            completed = await fixture.Host.ExecuteAsync(source, "Test");
        }
        finally
        {
            await fixture.Host.SetEnvironmentLogging(false);
        }

        // Every script here is meant to complete, and several of them check what the
        // environment did with a value by failing if it is wrong. Without this the log
        // assertions would pass while the script underneath them died.
        Assert.Equal(
            $"{ScriptOutcome.Completed}",
            $"{completed.Result.Outcome} {completed.Result.Error}".TrimEnd());

        var recorded = new List<EnvEvent>();

        for (List<EnvEvent> batch = log.Drain(); batch.Count > 0; batch = log.Drain())
            recorded.AddRange(batch);

        return recorded;
    }

    private static string[] Lines(IEnumerable<EnvEvent> events, EnvEventKind kind) =>
        [.. events.Where(e => e.Kind == kind).Select(e => e.Line)];

    [Fact]
    public void NothingIsRecordedUntilTheLogIsAttached()
    {
        EnvironmentLog log = fixture.Host.Log!;
        log.Clear();

        fixture.Run("""local _ = getgenv(), identifyexecutor()""");

        Assert.Empty(log.Drain());
        Assert.Equal(0, log.Recorded);
    }

    [Fact]
    public async Task ACallIsRecordedWithItsArgumentsAndWhatItAnswered()
    {
        List<EnvEvent> events = await Record("""setthreadidentity(5)""");

        Assert.Contains("setthreadidentity(5)", Lines(events, EnvEventKind.Call));
    }

    [Fact]
    public async Task ACallIsMarkedAsTheExecutorsOwnOrTheEnginesStandIn()
    {
        List<EnvEvent> events = await Record("""local _ = identifyexecutor(); Instance.new("Part")""");

        EnvEvent executor = Assert.Single(events, e => e.Line.StartsWith("identifyexecutor("));
        EnvEvent engine = Assert.Single(events, e => e.Line.StartsWith("Instance.new(\"Part\")"));

        Assert.True(executor.IsExecutorApi);
        Assert.False(engine.IsExecutorApi);

        // Qualified by the table it lives in, because the script view has to produce a
        // line that would run - new("Part") would not. The name the function is pushed
        // under is still bare, as a real client's is.
        Assert.Equal("Instance.new", engine.Name);
    }

    [Fact]
    public async Task AnInstanceMethodIsNamedByItsReceiverAndMethodRatherThanByNamecall()
    {
        // Every method on every instance arrives as one host function called __namecall,
        // so a log that used the function's name would file the whole run under it.
        List<EnvEvent> events = await Record("""
            local part = Instance.new("Part")
            part.Name = "Hatch"
            local _ = part.Name
            part:Destroy()
            """);

        string[] calls = Lines(events, EnvEventKind.Call);

        Assert.Contains("Hatch (Part):Destroy()", calls);
        Assert.Contains("Part.Name = \"Hatch\"", calls);
        Assert.Contains("Hatch (Part).Name", calls);

        // The host function behind it is still recorded, so the log does not pretend the
        // boundary is somewhere it is not.
        Assert.Equal("__namecall", Assert.Single(events, e => e.Line.EndsWith(":Destroy()")).Name);
    }

    [Fact]
    public async Task AGlobalTheEmulatorDoesNotDefineIsRecordedWithWhereItWasRead()
    {
        List<EnvEvent> events = await Record("""local _ = NotARealLibrary""");

        EnvEvent read = Assert.Single(events, e => e.Kind == EnvEventKind.GlobalRead);

        Assert.Equal("NotARealLibrary", read.Name);
        Assert.Equal("read NotARealLibrary = nil (not defined here)", read.Line);
        Assert.Equal("Test:1", read.Where);
    }

    [Fact]
    public async Task AReadOfADefinedGlobalIsRecordedOnlyWhenAskedFor()
    {
        List<EnvEvent> quiet = await Record("""local _ = print""");
        Assert.Empty(Lines(quiet, EnvEventKind.GlobalRead));

        List<EnvEvent> loud = await Record("""local _ = print""", log => log.RecordDefinedGlobalReads = true);
        Assert.Single(Lines(loud, EnvEventKind.GlobalRead), line => line.StartsWith("read print = function:"));
    }

    [Fact]
    public async Task AReturnIsRecordedOnlyWhenAskedFor()
    {
        List<EnvEvent> loud = await Record("""local _ = identifyexecutor()""");
        Assert.Contains(Lines(loud, EnvEventKind.Return), line => line.StartsWith("identifyexecutor → "));

        List<EnvEvent> quiet = await Record("""local _ = identifyexecutor()""", log => log.RecordReturns = false);
        Assert.Empty(Lines(quiet, EnvEventKind.Return));
    }

    [Fact]
    public async Task AGlobalAScriptSetsIsRecordedAndStillLands()
    {
        // The write hook is a __newindex that rawsets. If it stopped rawsetting, the
        // value would vanish and every script relying on getgenv() persistence would
        // break quietly, so assert the value as well as the record.
        List<EnvEvent> events = await Record("""
            TheAnswer = 42
            if getgenv().TheAnswer ~= 42 then error("the write did not land") end
            """);

        EnvEvent write = Assert.Single(events, e => e.Kind == EnvEventKind.GlobalWrite);

        Assert.Equal("set TheAnswer = 42", write.Line);
        Assert.Equal("Test:1", write.Where);
    }

    [Fact]
    public async Task OnlyTheFirstWriteOfAGlobalIsSeen()
    {
        // Lua's own rule, not a gap: __newindex runs when the key is absent, and the
        // second assignment finds it present. Written down because a reader of the log
        // would otherwise take the missing lines for a bug.
        List<EnvEvent> events = await Record("""
            WrittenTwice = 1
            WrittenTwice = 2
            """);

        Assert.Single(events, e => e.Kind == EnvEventKind.GlobalWrite && e.Name == "WrittenTwice");
    }

    [Fact]
    public async Task AnErrorRaisedByACallIsRecordedWhicheverWayItIsRaised()
    {
        // Two paths, and the first is the one that matters: nearly every emulated API
        // signals an expected failure by returning -1 for the trampoline to raise
        // (landmine 8), so a tracer watching only thrown exceptions would see almost no
        // errors at all. The second is an argument check, which does throw.
        List<EnvEvent> returned = await Record("""pcall(readfile, "nothing-here.txt")""");
        List<EnvEvent> thrown = await Record("""pcall(setthreadidentity, "not a number")""");

        Assert.Contains(
            Lines(returned, EnvEventKind.Error),
            line => line.StartsWith("readfile raised:"));

        Assert.Contains(
            Lines(thrown, EnvEventKind.Error),
            line => line.Contains("invalid argument #1 to 'setthreadidentity'"));
    }

    [Fact]
    public async Task DescribingAValueNeverRunsTheScriptsOwnCode()
    {
        // A table whose __tostring and __index both raise, handed to the environment.
        // Anything in the capture that reached for tostring() would unwind a Luau error
        // through the managed frame it is called from, and the script would fail here
        // rather than complete - which Record asserts.
        //
        // The contents matter as much as the survival now that the log captures them: the
        // traversal is lua_rawiter, which runs no metamethod, so the entry comes back and
        // the __index that would have raised was never consulted. Reading it with next()
        // or through the metatable would have failed instead.
        List<EnvEvent> events = await Record("""
            local hostile = setmetatable({ seen = "raw" }, {
                __tostring = function() error("the log must not call this") end,
                __index = function() error("nor this") end,
            })

            getgenv().Hostile = hostile
            """);

        EnvEvent write = Assert.Single(events, e => e.Kind == EnvEventKind.GlobalWrite);

        Assert.Equal("set Hostile = { 1 entry }", write.Line);
        Assert.Contains("seen = \"raw\"", write.Value!.Luau);
    }


    [Fact]
    public async Task DescribingANumberLeavesItANumber()
    {
        // lua_tolstring coerces the stack slot in place, so describing a number with it
        // rewrites the value being described. A global write is where that is visible
        // rather than hidden: the describer reads the value and the metamethod then
        // rawsets the same slot, so a coerced 42 would be stored as "42".
        //
        // Measured, not assumed: with ToStringValue describing the value, the global
        // comes back as a string. A test written on setthreadidentity instead would pass
        // either way, because Lua converts a numeric string back on the way in and the
        // mangling never shows.
        List<EnvEvent> events = await Record("""
            NumericGlobal = 42
            if type(getgenv().NumericGlobal) ~= "number" then error("the value was coerced") end
            """);

        Assert.Contains("set NumericGlobal = 42", Lines(events, EnvEventKind.GlobalWrite));
    }

    [Fact]
    public async Task WatchingAScriptLeavesTheStackBalanced()
    {
        // The dispatcher checks the tracer's stack use and reports a violation as a Note,
        // so a run over a spread of the APIs with nothing noted is the assertion.
        List<EnvEvent> events = await Record("""
            local part = Instance.new("Part")
            part.Parent = workspace
            local _ = part:GetFullName(), part:IsA("BasePart"), part.Size
            local _ = getgenv(), getrawmetatable(part), typeof(part)
            local _ = game:GetService("Players"), game.PlaceId
            local _ = getgenv(), gethwid(), identifyexecutor()
            """);

        Assert.Empty(Lines(events, EnvEventKind.Note));
        Assert.NotEmpty(Lines(events, EnvEventKind.Call));
    }

    [Fact]
    public void TheLogDropsItsOldestEventsRatherThanGrowing()
    {
        var log = new EnvironmentLog(maxPending: 4);

        for (int i = 0; i < 10; i++)
            log.HostError($"call{i}", "boom", 0);

        List<EnvEvent> drained = log.Drain();

        // Four events, plus the note saying six went.
        Assert.Equal(5, drained.Count);
        Assert.Contains("6 event(s) dropped", drained[0].Line);

        Assert.Equal("call9", drained[^1].Name);
    }

    [Fact]
    public async Task TheSnapshotSeparatesWhatAScriptSetFromWhatTheEmulatorDefines()
    {
        fixture.Run("""SnapshotMarker = "here" """);

        string snapshot = await fixture.Host.QueryAsync(EnvironmentSnapshot.Build);

        string[] lines = snapshot.Split('\n');
        int shared = Array.FindIndex(lines, l => l.StartsWith("SET BY A SCRIPT"));
        int defined = Array.FindIndex(lines, l => l.StartsWith("DEFINED BY THE EMULATOR"));

        Assert.True(shared >= 0 && defined > shared);

        int marker = Array.FindIndex(lines, l => l.Contains("SnapshotMarker"));
        int print = Array.FindIndex(lines, l => l.Contains("  print "));

        Assert.InRange(marker, shared, defined);
        Assert.True(print > defined);

        // The origin is the distinction isexecutorclosure answers from, and the point of
        // the column: identifyexecutor is the executor's, Instance is the engine's.
        Assert.Contains(lines, l => l.Contains("identifyexecutor") && l.Contains("(executor)"));
        Assert.Contains("EMULATED CLIENT", snapshot);
    }

    // ------------------------------------------------- the reconstructed script

    /// <summary>
    /// A wrapper a script installs comes back out as a function with its body in it, and
    /// the call it made inside is not also at the top level.
    /// </summary>
    /// <remarks>
    /// This is the attribution the <c>Owner</c> field exists for. Host-frame depth cannot
    /// do it: the wrapper is a Lua frame, so the call it makes arrives at depth 0 like any
    /// other, and ordering alone would put it before the write that installs the wrapper -
    /// the function is called here before it is assigned, on purpose, so that an emitter
    /// relying on arrival order fails this test.
    /// </remarks>
    [Fact]
    public async Task AnInstalledWrapperIsWrittenBackOutWithItsBody()
    {
        List<EnvEvent> events = await Record("""
            local function wrapper(name, extra)
                isfile(name)
            end

            wrapper("first.txt", nil)
            getgenv().checkfile = wrapper
            """);

        string script = EnvironmentScript.Write(events);

        Assert.Contains("getgenv().checkfile = function(arg1, arg2)", script);
        Assert.Contains("    isfile(\"first.txt\")", script);
        Assert.Contains("end", script);

        // Not at the top level as well: the only isfile line is the indented one.
        Assert.DoesNotContain("\nisfile(", script);

    }

    /// <summary>
    /// An instance gets a local, and later references to the same instance use it rather
    /// than naming it again.
    /// </summary>
    [Fact]
    public async Task AnInstanceBecomesALocalThatLaterLinesReuse()
    {
        List<EnvEvent> events = await Record("""
            local value = Instance.new("IntValue")
            value.Name = "Counter"
            value:Destroy()
            """);

        string script = EnvironmentScript.Write(events);

        Assert.Contains("local IntValue = Instance.new(\"IntValue\")", script);
        Assert.Contains("IntValue.Name = \"Counter\"", script);
        Assert.Contains("IntValue:Destroy()", script);
    }

    /// <summary>
    /// A table argument comes back as a Luau constructor, and a request is preceded by the
    /// one-line JSON of what was sent.
    /// </summary>
    /// <remarks>
    /// The table is the reason the log captures structure rather than text: "table: 0x…"
    /// is unusable here, and the value is gone by the time the pane is drawn.
    /// </remarks>
    [Fact]
    public async Task ARequestIsWrittenWithItsTableAndItsJson()
    {
        List<EnvEvent> events = await Record("""
            pcall(request, {
                Url = "http://127.0.0.1:1/never",
                Method = "GET",
                Headers = { ["X-Nonce"] = "abc" },
            })
            """);

        string script = EnvironmentScript.Write(events);

        Assert.Contains("-- HTTPREQ {", script);
        Assert.Contains("\"X-Nonce\":\"abc\"", script);
        Assert.Contains("Url = \"http://127.0.0.1:1/never\"", script);
        Assert.Contains("Headers = {", script);
        Assert.Contains("[\"X-Nonce\"] = \"abc\"", script);
    }

    /// <summary>
    /// A global set to something that is not a function is written as the value it was.
    /// </summary>
    [Fact]
    public async Task AGlobalSetToAPlainValueIsWrittenAsThatValue()
    {
        List<EnvEvent> events = await Record("""
            getgenv().Answer = 42
            getgenv().Flag = true
            getgenv().Name = "loader"
            """);

        string script = EnvironmentScript.Write(events);

        Assert.Contains("getgenv().Answer = 42", script);
        Assert.Contains("getgenv().Flag = true", script);
        Assert.Contains("getgenv().Name = \"loader\"", script);
    }

    [Fact]
    public void AnEmptyLogSaysSoRatherThanProducingAnEmptyScript() =>
        Assert.Contains("Nothing recorded", EnvironmentScript.Write([]));
}

