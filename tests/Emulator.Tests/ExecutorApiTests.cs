using Emulator.Luau;
using Emulator.Core;
using Xunit;

namespace Emulator.Tests;

/// <summary>Executor-specific globals: environment access, identity, task and the refusals.</summary>
public sealed class ExecutorApiTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // ------------------------------------------------------- environment

    [Fact]
    public void GetGenvIsSharedAndWritable()
    {
        Assert.Equal("from genv", fixture.Single("""
            getgenv().shared_marker = "from genv"
            print(shared_marker)
            """));
    }

    [Fact]
    public void BareGlobalsLandInGetGenv()
    {
        // In a real executor these are the same table; a script setting a bare global
        // must be able to find it through getgenv().
        Assert.Equal("true", fixture.Single("""
            bare_global = 99
            print(getgenv().bare_global == 99)
            """));
    }

    [Fact]
    public void GetRenvExposesTheStandardLibraries()
    {
        Assert.Equal("table function", fixture.Single("""
            local renv = getrenv()
            print(type(renv.string), type(renv.pairs))
            """));
    }

    [Fact]
    public void IdentifyExecutorReportsTheEmulatorHonestly()
    {
        // It must not claim to be a real executor: scripts branch on this.
        Assert.Equal(
            $"ExecutorEmulator {BuildInfo.Version}",
            fixture.Single("print(identifyexecutor())"));
    }

    [Fact]
    public void GetGcFindsFunctions()
    {
        Assert.Equal("true", fixture.Single("""
            getgenv().findable_function = function() return "marker" end
            local found = false
            for _, value in ipairs(getgc()) do
                if value == getgenv().findable_function then found = true break end
            end
            print(found)
            """));
    }

    [Fact]
    public void GetGcWithTablesIncludesTables()
    {
        Assert.Equal("true", fixture.Single("""
            local withTables = #getgc(true)
            local withoutTables = #getgc(false)
            print(withTables > withoutTables)
            """));
    }

    [Fact]
    public void GetGcWarnsThatItIsReachabilityBased()
    {
        // NoteApproximated reports each API once per session, so clear the record first:
        // another test in this class may already have called getgc.
        fixture.Host.InvokeAsync(env => env.Context.ApproximatedCalls.Clear())
            .GetAwaiter().GetResult();

        fixture.Run("getgc()");

        Assert.Contains(fixture.Diagnostics, e => e.Text.Contains("reachable"));
    }

    [Fact]
    public void RawMetatableAccessIsExact()
    {
        Assert.Equal("true true", fixture.Single("""
            local t = setmetatable({}, { __index = function() return "x" end })
            local mt = getrawmetatable(t)
            print(type(mt.__index) == "function", mt == getrawmetatable(t))
            """));
    }

    [Fact]
    public void ReadOnlyHelpersWork()
    {
        Assert.Equal("false true", fixture.Single("""
            local t = {}
            local before = isreadonly(t)
            setreadonly(t, true)
            print(before, isreadonly(t))
            """));
    }

    [Fact]
    public void WritingToAReadOnlyTableFails()
    {
        Assert.Contains("readonly", fixture.Error("""
            local t = {}
            setreadonly(t, true)
            t.x = 1
            """));
    }

    [Fact]
    public void InstanceMetatableIsHiddenButReachableRaw()
    {
        // Roblox locks the metatable; executors still reach it with getrawmetatable.
        Assert.Equal("The metatable is locked true", fixture.Single("""
            print(tostring(getmetatable(workspace)), getrawmetatable(workspace) ~= nil)
            """));
    }

    // -------------------------------------------------------------- task

    [Fact]
    public void TaskWaitReturnsElapsedTime()
    {
        Assert.Equal("true", fixture.Single("""
            local elapsed = task.wait(0.1)
            print(elapsed >= 0.09 and elapsed < 2)
            """));
    }

    [Fact]
    public void TaskSpawnRunsImmediately()
    {
        Assert.Equal(["inside spawn", "after spawn"], fixture.Output("""
            task.spawn(function() print("inside spawn") end)
            print("after spawn")
            """));
    }

    [Fact]
    public void TaskSpawnPassesArguments()
    {
        Assert.Equal(["got 1 two"], fixture.Output("""
            task.spawn(function(a, b) print("got", a, b) end, 1, "two")
            """));
    }

    [Fact]
    public void TaskDeferRunsAfterTheMainBody()
    {
        Assert.Equal(["main body", "deferred"], fixture.Output("""
            task.defer(function() print("deferred") end)
            print("main body")
            """));
    }

    [Fact]
    public void TaskDelayRunsAfterItsDelay()
    {
        Assert.Equal(["main body", "delayed"], fixture.Output("""
            task.delay(0.05, function() print("delayed") end)
            print("main body")
            """));
    }

    [Fact]
    public void ErrorsInsideSpawnedThreadsAreReportedNotSilent()
    {
        fixture.Run("task.spawn(function() error('spawn failure') end)");

        Assert.Contains(fixture.Diagnostics, e => e.Text.Contains("spawn failure"));
    }

    [Fact]
    public void LegacyWaitAndSpawnExist()
    {
        Assert.Equal("function function function", fixture.Single("print(type(wait), type(spawn), type(delay))"));
    }

    // ------------------------------------------------------- refusals

    [Fact]
    public void HookFunctionReplacesABodyForEveryExistingReference()
    {
        // The real test of a hook: a reference captured BEFORE hooking must also change,
        // which only works if the closure's body was replaced rather than a name rebound.
        Assert.Equal("hooked hooked original", fixture.Single("""
            local function target() return "original" end
            local captured = target

            local original = hookfunction(target, function() return "hooked" end)

            print(target(), captured(), original())
            """));
    }

    [Fact]
    public void HookFunctionWorksOnAHostFunction()
    {
        Assert.Equal("intercepted", fixture.Single("""
            local original
            original = hookfunction(identifyexecutor, function()
                return "intercepted"
            end)
            local result = identifyexecutor()
            hookfunction(identifyexecutor, original)
            print(result)
            """));
    }

    [Fact]
    public void HookFunctionExplainsAnUpvalueShapeMismatch()
    {
        // The upvalues must come from parameters: Luau constant-folds captured literals
        // away, so `local a = 1` inside the replacement would yield no upvalues at all.
        string error = fixture.Error("""
            local function makeReplacement(a, b, c)
                return function() return a + b + c end
            end

            local function target() return 1 end
            hookfunction(target, makeReplacement(1, 2, 3))
            """);

        // The limit is Luau's closure layout, not policy, so the message names the counts.
        Assert.Contains("upvalue", error);
        Assert.Contains("fixed when it is created", error);
    }

    [Fact]
    public void HookMetamethodInterceptsInstanceIndexing()
    {
        Assert.Equal("true", fixture.Single("""
            local old
            old = hookmetamethod(game, "__index", function(self, key)
                if key == "FakeProperty" then return "intercepted" end
                return old(self, key)
            end)

            local intercepted = workspace.FakeProperty == "intercepted"
            local normal = workspace.Name == "Workspace"

            hookmetamethod(game, "__index", old)
            print(intercepted and normal)
            """));
    }

    // ------------------------------------------------------ restorefunction

    [Fact]
    public void RestoreFunctionPutsTheBodyBackForEveryReference()
    {
        // Same standard as the hook test: the reference captured before hooking has to
        // come back too, which only happens if the body was restored in place.
        Assert.Equal("hooked original original", fixture.Single("""
            local function target() return "original" end
            local captured = target

            hookfunction(target, function() return "hooked" end)
            local whileHooked = target()

            restorefunction(target)

            print(whileHooked, target(), captured())
            """));
    }

    [Fact]
    public void RestoreFunctionGoesBackToTheFirstOriginalAfterSeveralHooks()
    {
        Assert.Equal("second original", fixture.Single("""
            local function target() return "original" end

            hookfunction(target, function() return "first" end)
            hookfunction(target, function() return "second" end)

            local whileHooked = target()
            restorefunction(target)

            print(whileHooked, target())
            """));
    }

    [Fact]
    public void RestoreFunctionRefusesAFunctionThatWasNeverHooked()
    {
        string error = fixture.Error("""
            local function untouched() end
            restorefunction(untouched)
            """);

        Assert.Contains("restorefunction", error);
        Assert.Contains("not hooked", error);
    }

    // ----------------------------------------------------- isexecutorclosure

    [Fact]
    public void IsExecutorClosureSeparatesEmulatorFunctionsFromLuausOwn()
    {
        // The four cases sUNC's page gives, in its order: a script's own function, a
        // newcclosure wrapper, an executor-provided global, and a Luau built-in.
        Assert.Equal("true true true false", fixture.Single("""
            local function mine() end

            print(
                isexecutorclosure(mine),
                isexecutorclosure(newcclosure(function() end)),
                isexecutorclosure(getgc),
                isexecutorclosure(print))
            """));
    }

    [Fact]
    public void IsExecutorClosureIsFalseForLuausLibraryFunctions()
    {
        // print is replaced by the emulator, so on its own it would not prove much.
        // These are untouched Luau closures.
        Assert.Equal("false false false", fixture.Single("""
            print(isexecutorclosure(string.format), isexecutorclosure(table.insert), isexecutorclosure(pcall))
            """));
    }

    [Fact]
    public void IsExecutorClosureSeparatesTheEmulatedClientFromTheExecutor()
    {
        // The emulator supplies both, so the only thing that can tell them apart is the
        // declaration each module makes about itself. This is the test that keeps that
        // honest: task.wait and typeof exist in a plain Roblox client, cloneref and
        // firesignal do not.
        Assert.Equal("false false true true", fixture.Single("""
            print(
                isexecutorclosure(task.wait),
                isexecutorclosure(typeof),
                isexecutorclosure(cloneref),
                isexecutorclosure(firesignal))
            """));
    }

    // ------------------------------------------------------- getfunctionhash

    [Fact]
    public void GetFunctionHashIsNinetySixHexCharacters()
    {
        Assert.Equal("96 true", fixture.Single("""
            local hash = getfunctionhash(function() return 1 end)
            print(#hash, hash:match("^[0-9a-fA-F]+$") ~= nil)
            """));
    }

    [Fact]
    public void GetFunctionHashMatchesForIdenticalFunctionsAndDiffersOtherwise()
    {
        // The three comparisons sUNC documents. The last pair is why constants have to be
        // part of the input: both compile to the same instructions.
        Assert.Equal("true false false", fixture.Single("""
            local sameA = function() end
            local sameB = function() end
            local vararg = function(...) end

            local constant = function() return "Constant" end
            local constant2 = function() return "Constant2" end

            print(
                getfunctionhash(sameA) == getfunctionhash(sameB),
                getfunctionhash(sameA) == getfunctionhash(vararg),
                getfunctionhash(constant) == getfunctionhash(constant2))
            """));
    }

    [Fact]
    public void GetFunctionHashRefusesACClosure()
    {
        string error = fixture.Error("getfunctionhash(print)");

        Assert.Contains("lua function expected", error);
    }

    // -------------------------------------------------------- newcclosure

    [Fact]
    public void NewCClosureProducesAGenuineCClosure()
    {
        Assert.Equal("true true false", fixture.Single("""
            local function target() end
            local wrapped = newcclosure(target)

            print(iscclosure(wrapped), islclosure(target), wrapped == target)
            """));
    }

    [Fact]
    public async Task NewCClosureHasNoUpvalues()
    {
        // sUNC requires the wrapper to carry no upvalues, which is why the target lives
        // in a side table. The script-visible debug library reports no upvalue count, so
        // the assertion reads it off the closure itself.
        fixture.Output("getgenv().upvalue_probe = newcclosure(function(a) return a end)");

        int upvalues = await fixture.Host.QueryAsync(env =>
        {
            Lua L = env.Vm.Main;
            int baseTop = L.Top;

            // getgenv's table is a ref of its own, not the real globals, so the probe
            // has to be read out of it rather than with GetGlobal.
            env.Vm.PushGlobalEnv(L);
            L.GetField(-1, "upvalue_probe");

            Assert.True(L.IsFunction(-1), "the probe closure was not found in getgenv()");
            int count = L.UpvalueCount(-1);

            L.Top = baseTop;
            return count;
        });

        Assert.Equal(0, upvalues);
    }

    [Fact]
    public void NewCClosureForwardsEveryArgumentAndResult()
    {
        // Both directions at once: the wrapper must pass every argument through and
        // return every result, including nils in the middle, which is why the counts are
        // taken with select("#") and table.pack rather than from the values themselves.
        // Both directions, including the nils in the middle and at the end: those are
        // what a forwarder built on a fixed argument count or on table.unpack loses.
        Assert.Equal("5 4 a nil c nil", fixture.Single("""
            local wrapped = newcclosure(function(...)
                return select("#", ...), ...
            end)

            local out = table.pack(wrapped("a", nil, "c", nil))

            print(out.n, out[1], tostring(out[2]), tostring(out[3]), tostring(out[4]), tostring(out[5]))
            """));
    }

    [Fact]
    public void NewCClosureIsYieldable()
    {
        // The requirement sUNC is strictest about. A wrapper that is not yieldable makes
        // this resume fail with "attempt to yield across metamethod/C-call boundary";
        // it works here because the closure carries a continuation, which is what makes
        // Luau treat the call it makes as yieldable.
        //
        // The yield has to be a real one. task.wait sleeps the script thread rather than
        // yielding, so it would pass this test without proving anything.
        Assert.Equal("true paused true resumed 42", fixture.Single("""
            local wrapped = newcclosure(function(value)
                coroutine.yield("paused")
                return "resumed", value
            end)

            local co = coroutine.create(wrapped)
            local ok1, paused = coroutine.resume(co, 42)
            local ok2, word, value = coroutine.resume(co)

            print(ok1, paused, ok2, word, value)
            """));
    }

    [Fact]
    public void NewCClosureRunsOnTheCallersThread()
    {
        // Proves the wrapper is not coroutine-based: a coroutine-backed implementation
        // would run the target on a thread of its own, which sUNC fails. The comparison
        // happens inside a coroutine because coroutine.running() reports nil on the main
        // thread, where it would compare equal to itself whatever the wrapper did.
        Assert.Equal("true true", fixture.Single("""
            local wrapped = newcclosure(function()
                return coroutine.running()
            end)

            local co = coroutine.create(function()
                local inside = wrapped()
                return inside ~= nil and inside == coroutine.running()
            end)

            print(coroutine.resume(co))
            """));
    }

    [Fact]
    public void NewCClosureRaisesTheWrappedFunctionsErrorUnchanged()
    {
        // The wrapper must be transparent: the message the target raised, not a report
        // of it, and not swallowed into a false return.
        Assert.Equal("false true", fixture.Single("""
            local wrapped = newcclosure(function()
                error("deliberate failure")
            end)

            local ok, err = pcall(wrapped)
            print(ok, err:find("deliberate failure") ~= nil)
            """));
    }

    [Fact]
    public void NewCClosureRaisesAnErrorThrownAfterAYield()
    {
        // After a yield the error reaches the continuation through resume_handle rather
        // than through lua_pcallyieldable's return, which is a separate path in Luau and
        // worth its own test.
        Assert.Equal("false true", fixture.Single("""
            local wrapped = newcclosure(function()
                coroutine.yield()
                error("failed after yielding")
            end)

            local co = coroutine.create(wrapped)
            coroutine.resume(co)
            local ok, err = coroutine.resume(co)

            print(ok, err:find("failed after yielding") ~= nil)
            """));
    }

    [Fact]
    public void NewCClosureCanBeNested()
    {
        Assert.Equal("true true 7", fixture.Single("""
            local inner = newcclosure(function(a, b) return a + b end)
            local outer = newcclosure(inner)

            print(iscclosure(inner), iscclosure(outer), outer(3, 4))
            """));
    }

    [Fact]
    public void CloneFunctionKeepsACClosureACClosure()
    {
        Assert.Equal("true true", fixture.Single("""
            local copy = clonefunction(identifyexecutor)
            print(iscclosure(copy), copy() == identifyexecutor())
            """));
    }

    [Fact]
    public void ACloneOfANewCClosureStillReachesItsTarget()
    {
        // The copy is a different closure object, so it needs its own entry in the
        // wrapper -> target table or calling it would find nothing to forward to.
        Assert.Equal("true 9", fixture.Single("""
            local wrapped = newcclosure(function(a) return a * 3 end)
            local copy = clonefunction(wrapped)

            print(iscclosure(copy), copy(3))
            """));
    }

    [Fact]
    public void CheckCallerIsTrueOnTheExecutorThread()
    {
        Assert.Equal("true", fixture.Single("print(checkcaller())"));
    }

    [Fact]
    public void GetNamecallMethodReportsTheMethodBeingCalled()
    {
        // Luau passes the method name out of band through __namecall; this proves the
        // emulator's instance metatable implements it rather than faking the name.
        Assert.Equal("GetChildren", fixture.Single("""
            local seen
            local old
            old = hookmetamethod(game, "__namecall", function(self, ...)
                seen = seen or getnamecallmethod()
                return old(self, ...)
            end)

            workspace:GetChildren()
            hookmetamethod(game, "__namecall", old)
            print(seen)
            """));
    }

    [Fact]
    public void GetCallingScriptReturnsTheRunningScript()
    {
        Assert.Equal("EmulatedScript", fixture.Single("print(getcallingscript().Name)"));
    }

    [Fact]
    public void IsCClosureDistinguishesHostFromLuaFunctions()
    {
        Assert.Equal("true true", fixture.Single("""
            local function luaFn() end
            print(iscclosure(identifyexecutor), islclosure(luaFn))
            """));
    }

    [Fact]
    public void SaveInstanceWritesRealRobloxXml()
    {
        Assert.Equal("true", fixture.Single("""
            local folder = Instance.new("Folder")
            folder.Name = "SavedFolder"
            folder.Parent = workspace

            local part = Instance.new("Part")
            part.Name = "SavedPart"
            part.Transparency = 0.25
            part.Parent = folder

            local path = saveinstance({ Object = folder, FileName = "tree.rbxmx" })
            local xml = readfile(path)

            print(xml:find("<roblox") ~= nil
                  and xml:find('class="Folder"') ~= nil
                  and xml:find("SavedPart") ~= nil
                  and xml:find("Transparency") ~= nil)
            """));
    }

    [Fact]
    public void SaveInstanceStaysInsideTheSandbox()
    {
        Assert.Contains("sandbox", fixture.Error("saveinstance({ FileName = '../escaped.rbxlx' })"));
    }

    [Fact]
    public void QueueOnTeleportStoresScriptsForTheNextPlace()
    {
        fixture.Run("queue_on_teleport('print(\"after teleport\")')");

        Assert.Equal("1 true", fixture.Single("""
            local queued = getqueuedscripts()
            print(#queued, queued[1]:find("after teleport") ~= nil)
            """));
    }

    // --------------------------------------------------------- console

    [Fact]
    public void PrintJoinsWithSpacesLikeRoblox()
    {
        // Roblox joins with a space; stock Lua uses a tab.
        Assert.Equal("a b c", fixture.Single("print('a', 'b', 'c')"));
    }

    [Fact]
    public void PrintUsesTostringMetamethods()
    {
        Assert.Equal("custom!", fixture.Single("""
            print(setmetatable({}, { __tostring = function() return "custom!" end }))
            """));
    }

    [Fact]
    public void WarnIsRoutedAsAWarning()
    {
        fixture.Run("warn('careful')");

        Assert.Contains(fixture.Diagnostics, e =>
            e.Severity == Emulator.Core.ConsoleSeverity.Warning && e.Text == "careful");
    }

    [Fact]
    public void ConsoleKeepsUpWithHighVolumeOutput()
    {
        IReadOnlyList<string> lines = fixture.Output("for i = 1, 5000 do print(i) end");

        Assert.Equal(5000, lines.Count);
        Assert.Equal("1", lines[0]);
        Assert.Equal("5000", lines[^1]);
    }
}
