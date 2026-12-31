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
    private async Task<List<EnvEvent>> Record(string source, Action<EnvironmentLog>? configure = null, ScriptKey? key = null)
    {
        EnvironmentLog log = fixture.Host.Log!;

        log.Clear();
        log.RecordReturns = true;
        log.RecordDefinedGlobalReads = false;
        log.RecordDecodedStrings = true;
        configure?.Invoke(log);

        await fixture.Host.SetEnvironmentLogging(true);

        ScriptRunCompleted completed;

        try
        {
            completed = await fixture.Host.ExecuteAsync(source, "Test", key);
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

    /// <summary>
    /// The line view names every kind of action from what the tracer already records, and
    /// writes an instance as the path a script would use to reach it.
    /// </summary>
    /// <remarks>
    /// One run covers every kind a script can produce here without a network. The paths are
    /// the point: before the line view, an instance read as "Report (Folder)" and a signal
    /// as "RBXScriptSignal", which named neither where the folder was nor which event.
    /// </remarks>
    [Fact]
    public async Task TheLineViewNamesEachActionAndWritesInstancesAsPaths()
    {
        List<EnvEvent> events = await Record("""
            local folder = Instance.new("Folder")
            folder.Name = "Report"
            folder.Parent = game:GetService("ReplicatedStorage")
            local part = Instance.new("Part")
            part.Name = "My Part"
            part.Parent = workspace
            part.Anchored = true
            local _ = folder.Parent
            local c = game:GetService("Players").PlayerAdded:Connect(function() end)
            c:Disconnect()
            local function f() end
            hookfunction(f, function() end)
            print("hello", 1)
            warn("careful")
            pcall(loadstring, "return 1") -- disabled in the fixture: the line is still a LOAD
            pcall(Instance.new, "NotAClass")
            pcall(function() game:GetService("NotAService") end)
            """);

        string[] lines = [.. EnvironmentLines.Build(events).Select(l => l.Text)];

        Assert.Contains("CALL Instance.new(\"Folder\") -> Folder", lines);
        Assert.Contains("SET Folder.Name = \"Report\"", lines);
        Assert.Contains("SET Report.Parent = game.ReplicatedStorage", lines);
        Assert.Contains("CALL game:GetService(\"ReplicatedStorage\") -> game.ReplicatedStorage", lines);
        Assert.Contains("SET workspace[\"My Part\"].Anchored = true", lines);
        Assert.Contains("GET game.ReplicatedStorage.Report.Parent -> game.ReplicatedStorage", lines);
        // A read whose answer is only its own path again is not written twice.
        Assert.Contains("GET game.Players.PlayerAdded", lines);
        Assert.Contains("CONNECT game.Players.PlayerAdded:Connect(fn) -> RBXScriptConnection", lines);
        Assert.Contains("DISCONNECT RBXScriptConnection", lines);
        Assert.Contains("HOOK hookfunction(fn, fn) -> fn", lines);
        Assert.Contains("PRINT hello 1", lines);
        Assert.Contains("WARN careful", lines);
        Assert.Contains("LOAD loadstring(\"return 1\")", lines);
        Assert.Contains(lines, l => l.StartsWith("ERROR ", StringComparison.Ordinal) && l.EndsWith(" in Instance.new", StringComparison.Ordinal));

        // game:GetService reaches the tracer as the namecall and again as the method it
        // dispatched to. The script wrote one call, so there is one line - and one error.
        Assert.DoesNotContain(lines, l => l.StartsWith("CALL GetService(", StringComparison.Ordinal));
        Assert.Single(lines, l => l.StartsWith("ERROR ", StringComparison.Ordinal) && l.EndsWith(" in game:GetService", StringComparison.Ordinal));

        // The text view puts the time first, LeakD-style, counted from the first event.
        string text = EnvironmentLines.Write(events);
        Assert.StartsWith("[0.000] ", text);

        // JSON Lines: one object per line, each parseable, the structure kept that the text
        // line shortens.
        string[] json = EnvironmentLines.WriteJsonLines(events).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(lines.Length, json.Length);

        using System.Text.Json.JsonDocument set = System.Text.Json.JsonDocument.Parse(
            json.Single(j => j.Contains("\"SET Report.Parent = game.ReplicatedStorage\"", StringComparison.Ordinal)));
        System.Text.Json.JsonElement root = set.RootElement;
        Assert.Equal("SET", root.GetProperty("kind").GetString());
        Assert.Equal("Parent", root.GetProperty("member").GetString());
        Assert.Equal("game.ReplicatedStorage", root.GetProperty("value").GetProperty("path").GetString());
        Assert.Equal("ReplicatedStorage", root.GetProperty("value").GetProperty("class").GetString());
        Assert.Equal("engine", root.GetProperty("api").GetString());
    }

    /// <summary>
    /// Each run opens with a START line naming the chunk and its size and closes with an
    /// END line saying how it ended, and its times count from its own START.
    /// </summary>
    [Fact]
    public async Task EachRunIsBracketedByStartAndEnd()
    {
        EnvironmentLog log = fixture.Host.Log!;
        log.Clear();
        await fixture.Host.SetEnvironmentLogging(true);

        try
        {
            await fixture.Host.ExecuteAsync("print(1)\nprint(2)\n", "First");
            await Task.Delay(50);
            await fixture.Host.ExecuteAsync("error('nope', 0)", "Second");
        }
        finally
        {
            await fixture.Host.SetEnvironmentLogging(false);
        }

        var events = new List<EnvEvent>();
        for (List<EnvEvent> batch = log.Drain(); batch.Count > 0; batch = log.Drain())
            events.AddRange(batch);

        List<EnvLine> lines = EnvironmentLines.Build(events);

        Assert.Equal(
        [
            "START First 18 bytes, 2 lines",
            "PRINT 1",
            "PRINT 2",
            "END completed",
            "START Second 16 bytes, 1 line",
            "END error: nope",
        ], lines.Select(l => l.Text));

        // The second run's clock starts again at its own START, 50 ms after the first ended.
        Assert.Equal(0, lines[4].Time);

        string[] json = EnvironmentLines.WriteJsonLines(events).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("\"outcome\":\"RuntimeError\"", json[5]);
        Assert.Contains("\"error\":\"nope\"", json[5]);
        Assert.Contains("\"lines\":2", json[0]);
    }

    /// <summary>
    /// The user's script key is set before the run under every name and in every table a
    /// loader reads one from, taken out again when it goes, and never written by the log.
    /// </summary>
    [Fact]
    public async Task TheScriptKeyIsSetEverywhereALoaderLooksAndHiddenInTheLog()
    {
        const string secret = "k3y-ABCD 1234";
        var key = new ScriptKey(secret, ScriptKey.DefaultNames);

        List<EnvEvent> events = await Record($$"""
            local key = "{{secret}}"
            assert(script_key == key, "bare script_key")
            assert(getgenv().Key == key, "getgenv().Key")
            assert(_G.key == key, "_G.key")
            assert(shared.LicenseKey == key, "shared.LicenseKey")
            assert(getrenv().shared == shared, "shared is Roblox's global")
            print(script_key)
            getgenv().Sent = "https://x.test/check?k=" .. game:GetService("HttpService"):UrlEncode(script_key)
            """, key: key);

        string text = EnvironmentLines.Write(events, secret: secret);
        string json = EnvironmentLines.WriteJsonLines(events, secret);

        Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain(Uri.EscapeDataString(secret), text);
        Assert.DoesNotContain(secret, json);
        Assert.Contains("PRINT <script_key>", text);
        Assert.Contains("check?k=<script_key>", text);

        // Taken out when the key goes, so removing it in the window really removes it.
        await Record("""
            assert(script_key == nil and getgenv().Key == nil and _G.key == nil and shared.LicenseKey == nil, "still set")
            """);

        // A script that sets the name itself wins: its line runs after the key is put there.
        await Record("""
            script_key = "mine"
            assert(script_key == "mine", "the script's own value")
            """, key: key);
    }

    /// <summary>
    /// The text view folds what a loop says: one line said again and again, and a block of
    /// lines said again and again, with a count; JSON Lines keeps every event.
    /// </summary>
    [Fact]
    public async Task RepeatsAreFoldedInTheTextAndKeptInJson()
    {
        List<EnvEvent> events = await Record("""
            for _ = 1, 50 do
                identifyexecutor()
            end
            for i = 1, 4 do
                local v = Instance.new("IntValue")
                v.Value = i
            end
            setthreadidentity(2)
            setthreadidentity(3)
            """);

        string folded = EnvironmentLines.Write(events);
        string[] lines = [.. folded.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l[(l.IndexOf(']') + 2)..])];

        // A line said fifty times, the same each time.
        Assert.Contains(lines, l => l.StartsWith("CALL identifyexecutor() -> ", StringComparison.Ordinal) && l.EndsWith("  ×50", StringComparison.Ordinal));

        // A two-line body said four times, differing in the value it set.
        Assert.Contains("CALL Instance.new(\"IntValue\") -> Value", lines);
        Assert.Contains("SET Value.Value = 1", lines);
        Assert.Contains("REPEAT ×4: the 2 lines above with other numbers", lines);
        Assert.DoesNotContain("SET Value.Value = 2", lines);

        // Two lines that differ in a number are two things, not a loop.
        Assert.Contains("CALL setthreadidentity(2)", lines);
        Assert.Contains("CALL setthreadidentity(3)", lines);

        // Nothing is folded when asked not to, and the JSON is the record either way.
        Assert.Contains("SET Value.Value = 4", EnvironmentLines.Write(events, fold: false));
        string json = EnvironmentLines.WriteJsonLines(events);
        Assert.Equal(50, json.Split('\n').Count(l => l.Contains("\"subject\":\"identifyexecutor\"", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A string the run decoded at run time, which its source never holds, is listed at the
    /// end of the run - whole, once, and not buried under its own prefixes or a loop's
    /// numbered copies.
    /// </summary>
    /// <remarks>
    /// Built a character at a time from byte values, the way an obfuscator's decoder does,
    /// so the address is nowhere in the source and nothing hands it to the environment: the
    /// heap walk is the only way it can reach the log.
    /// </remarks>
    [Fact]
    public async Task StringsTheRunDecodedAreListedAtItsEnd()
    {
        List<EnvEvent> events = await Record("""
            local codes = { 104, 116, 116, 112, 115, 58, 47, 47, 101, 120, 97, 109, 112, 108, 101, 46, 116, 101, 115, 116, 47, 107, 101, 121 }
            local out = ""
            for _, c in codes do
                out ..= string.char(c)
            end
            getgenv().Decoded = out
            local parts = {}
            for i = 1, 20 do
                parts[i] = "Widget" .. i
            end
            getgenv().Parts = parts
            -- What the emulator makes for the script while it runs is not decoded: an error
            -- message, a class name handed back, a method alias interned on first use.
            pcall(Instance.new, "NotAClass")
            game:GetService("Players").PlayerAdded:Connect(function() end):Disconnect()
            identifyexecutor()
            print(true, 12.5)
            """);

        string[] lines = [.. EnvironmentLines.Build(events).Select(l => l.Text)];
        string[] strings = [.. lines.Where(l => l.StartsWith("STRING ", StringComparison.Ordinal))];

        Assert.Contains(strings, l => l.StartsWith("STRING \"https://example.test/key\"", StringComparison.Ordinal));
        Assert.DoesNotContain(strings, l => l.StartsWith("STRING \"https://example.test/ke\"", StringComparison.Ordinal));
        Assert.InRange(strings.Count(l => l.StartsWith("STRING \"Widget", StringComparison.Ordinal)), 1, 3);
        Assert.Contains("like these with other numbers", strings[^1]);

        // The address comes first, and the strings sit between the run's work and its END.
        Assert.StartsWith("STRING \"https://", strings[0]);
        Assert.Equal("END completed", lines[^1]);
        Assert.Equal(lines.Length - 1 - strings.Length, Array.IndexOf(lines, strings[0]));

        // Literals the source holds are not news, and neither is anything that was in the
        // heap before the run began.
        Assert.DoesNotContain(strings, l => l == "STRING \"Widget\"");

        // The first real run listed these four as decoded. Each is already in the log as an
        // ERROR line or a name.
        Assert.DoesNotContain(strings, l => l.Contains("NotAClass", StringComparison.Ordinal));
        Assert.DoesNotContain(strings, l => l.StartsWith("STRING \"RBXScriptConnection\"", StringComparison.Ordinal));
        Assert.DoesNotContain(strings, l => l.StartsWith("STRING \"disconnect\"", StringComparison.OrdinalIgnoreCase));

        // The second run listed what identifyexecutor returned and what print made of true.
        string[] executor = [.. events
            .Where(e => e.Kind == EnvEventKind.Return && e.Name == "identifyexecutor")
            .SelectMany(e => e.Args)
            .OfType<EnvValue.Str>()
            .Select(s => $"STRING {EnvValue.Str.Quote(s.Value)}")];
        Assert.NotEmpty(executor);
        Assert.DoesNotContain(strings, l => executor.Any(x => l.StartsWith(x, StringComparison.Ordinal)));
        Assert.DoesNotContain(strings, l => l.StartsWith("STRING \"true\"", StringComparison.Ordinal));
        Assert.DoesNotContain(strings, l => l.StartsWith("STRING \"12.5\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// Every handler and spawned thread the emulator runs gets a number, its lines carry it,
    /// and an ENTER and a LEAVE line mark where it starts and how it ended.
    /// </summary>
    /// <remarks>
    /// A handler's lines are indented from where it started, not from where the host
    /// happened to be when it ran: this one runs inside the chunk's <c>task.wait</c>, a host
    /// frame deeper than the chunk, and still reads flush.
    /// </remarks>
    [Fact]
    public async Task HandlersAndSpawnedThreadsAreNumberedAndBracketed()
    {
        List<EnvEvent> events = await Record("""
            local folder = Instance.new("Folder")
            folder.ChildAdded:Connect(function(child)
                print("added", child.Name)
            end)
            local value = Instance.new("IntValue")
            value.Parent = folder
            task.spawn(function(x) print("spawned", x) end, 7)
            task.delay(0, function() error("boom", 0) end)
            task.wait(0.1)
            """);

        List<EnvLine> lines = EnvironmentLines.Build(events);

        EnvLine added = Assert.Single(lines, l => l.Kind == EnvLineKind.Enter && l.Subject == "Folder.ChildAdded");
        Assert.Equal($"ENTER #{added.Scope} Folder.ChildAdded(Folder.Value)", added.Text);
        Assert.Contains(lines, l => l.Scope == added.Scope && l.Text == "PRINT added Value");
        Assert.Contains(lines, l => l.Kind == EnvLineKind.Leave && l.Text == $"LEAVE #{added.Scope}");

        EnvLine spawned = Assert.Single(lines, l => l.Kind == EnvLineKind.Enter && l.Subject == "task.spawn");
        Assert.Equal($"ENTER #{spawned.Scope} task.spawn(7)", spawned.Text);
        Assert.NotEqual(added.Scope, spawned.Scope);
        Assert.Contains(lines, l => l.Scope == spawned.Scope && l.Text == "PRINT spawned 7");

        EnvLine delayed = Assert.Single(lines, l => l.Kind == EnvLineKind.Enter && l.Subject == "task.delay");
        Assert.Contains(lines, l => l.Text == $"LEAVE #{delayed.Scope} error: boom");

        // The chunk's own lines are scope 0 and unmarked; the wait it is still inside when the
        // handlers run keeps its own line and gets no handler's results.
        EnvLine wait = Assert.Single(lines, l => l.Subject == "task.wait");
        Assert.Equal(0, wait.Scope);
        Assert.Matches(@"^CALL task\.wait\(0\.1\) -> 0\.\d{1,3}$", wait.Text);
        Assert.Equal(0, added.Depth);

        // A thread handed back is not written as its address, which changes every run.
        Assert.Contains("CALL task.spawn(fn, 7) -> thread", lines.Select(l => l.Text));

        string text = EnvironmentLines.Write(events);
        Assert.Contains($"#{added.Scope} PRINT added Value", text);
        Assert.Contains("\"scope\":" + added.Scope, EnvironmentLines.WriteJsonLines(events));
    }

    /// <summary>
    /// A call and its return are one line, paired by depth, so a call made from inside
    /// another host function does not steal the outer one's results; HTTP reads its method
    /// and address from where each API keeps them.
    /// </summary>
    /// <remarks>
    /// Built from events rather than a run, because the pairing has to hold for orders a
    /// test script cannot easily force - a return that never came, a NaN in a result - and
    /// HTTP needs no server to be described.
    /// </remarks>
    [Fact]
    public void LinesPairCallsByDepthAndDescribeHttp()
    {
        DateTime t0 = new(2026, 12, 31, 0, 0, 0);
        var game = new EnvValue.Object(1, "game", "DataModel", "game");
        EnvValue.Str S(string s) => new(s);
        KeyValuePair<EnvValue, EnvValue> P(string k, EnvValue v) => new(S(k), v);

        EnvEvent[] events =
        [
            new(1, t0, EnvEventKind.Call, "__namecall", 0, EnvCallShape.Method, game, "HttpGet", [S("https://x.test/a.lua")]),
            new(2, t0, EnvEventKind.Call, "inner", 1, Arguments: []),
            new(3, t0, EnvEventKind.Return, "inner", 1, Arguments: [new EnvValue.Number(double.NaN)]),
            new(4, t0.AddSeconds(0.25), EnvEventKind.Return, "__namecall", 0, EnvCallShape.Method, game, "HttpGet", [new EnvValue.Str("abcd", 6)]),
            new(5, t0, EnvEventKind.Call, "request", 0, Arguments:
            [
                new EnvValue.Table([P("Url", S("https://x.test/p")), P("Method", S("post")), P("Body", S("{}"))], 9),
            ]),
            new(6, t0, EnvEventKind.Return, "request", 0, Arguments:
            [
                new EnvValue.Table([P("StatusCode", new EnvValue.Number(200)), P("Body", S("ok"))], 10),
            ]),
            new(7, t0.AddSeconds(1.5), EnvEventKind.Call, "task.wait", 0, Arguments: [new EnvValue.Number(5)]),

            // Two threads interleaved at the same depth: #1 calls and yields, the chunk
            // calls and returns, then #1 comes back. Keyed by depth alone, the chunk's
            // return would close #1's call and #1's return would find nothing.
            new(8, t0.AddSeconds(2), EnvEventKind.Enter, "task.spawn", 0, Arguments: [], Scope: 1),
            new(9, t0.AddSeconds(2), EnvEventKind.Call, "first", 0, Arguments: [], Scope: 1),
            new(10, t0.AddSeconds(2), EnvEventKind.Call, "second", 0, Arguments: []),
            new(11, t0.AddSeconds(2), EnvEventKind.Return, "second", 0, Arguments: [S("mine")]),
            new(12, t0.AddSeconds(2), EnvEventKind.Return, "first", 0, Arguments: [S("yours")], Scope: 1),
            new(13, t0.AddSeconds(2), EnvEventKind.Leave, "", 0, Message: "yielded", Scope: 1),
        ];

        string[] lines = [.. EnvironmentLines.Build(events).Select(l => l.Text)];

        Assert.Equal(
        [
            "HTTP GET \"https://x.test/a.lua\" via game:HttpGet -> 10 bytes",
            "CALL inner() -> 0/0",
            "HTTP POST \"https://x.test/p\" body \"{}\" via request -> 200",
            // Still waiting: no results, and nothing from a later call pinned on it.
            "CALL task.wait(5)",
            "ENTER #1 task.spawn()",
            "CALL first() -> \"yours\"",
            "CALL second() -> \"mine\"",
            "LEAVE #1 yielded",
        ], lines);

        string text = EnvironmentLines.Write(events);
        Assert.Contains("[0.000]   CALL inner()", text);
        Assert.Contains("[1.500] CALL task.wait(5)", text);
        Assert.Contains("[2.000] #1 CALL first()", text);

        // A NaN result cannot be a JSON number; it is written as a string instead of
        // making the line unparseable.
        string inner = EnvironmentLines.WriteJsonLines(events).Split('\n')[1];
        Assert.Contains("\"value\":\"nan\"", inner);
        System.Text.Json.JsonDocument.Parse(inner).Dispose();
    }
}

