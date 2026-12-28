using Xunit;

namespace Emulator.Tests;

/// <summary>
/// <c>require</c> on a ModuleScript, with the loadstring gate open.
/// </summary>
/// <remarks>
/// Its own fixture for the same reason <see cref="LoadStringTests"/> has one: require is
/// behind <c>AllowLoadstring</c>, and the refusal with the gate shut is asserted in
/// <see cref="SandboxTests.NoCodeLoadingPrimitivesAreExposed"/> on a fixture that leaves
/// the default alone.
///
/// The fixture is shared across this class, so a module required by one test is still
/// loaded in the next and <c>getloadedmodules</c> accumulates. Tests here therefore assert
/// membership rather than the whole list, and every module gets a name of its own.
/// </remarks>
public sealed class RequireTests : IClassFixture<EmulatorFixture>
{
    private readonly EmulatorFixture _fixture;

    public RequireTests(EmulatorFixture fixture)
    {
        _fixture = fixture;
        _fixture.Settings.AllowLoadstring = true;
    }

    [Fact]
    public void RequiringAModuleReturnsTheValueItReturned()
    {
        Assert.Equal("table 42 hello", _fixture.Single("""
            local module = Instance.new("ModuleScript")
            module.Name = "Returns"
            module.Source = "return { answer = 42, greeting = 'hello' }"

            local value = require(module)
            print(typeof(value), value.answer, value.greeting)
            """));
    }

    [Fact]
    public void AModuleRunsOnceHoweverOftenItIsRequired()
    {
        // Both halves matter. The count proves the body did not run again; the identity
        // comparison proves the second require handed back the same table rather than an
        // equal one, which is what scripts that stash state in a module depend on.
        Assert.Equal("1 true", _fixture.Single("""
            RequireRunCount = 0

            local module = Instance.new("ModuleScript")
            module.Name = "RunsOnce"
            module.Source = "RequireRunCount = RequireRunCount + 1 return {}"

            local first = require(module)
            local second = require(module)

            print(RequireRunCount, first == second)
            """));
    }

    [Fact]
    public void ScriptInsideAModuleIsTheModule()
    {
        // The reason a module cannot simply share the executor environment: reading
        // script.Parent to find a sibling is the commonest thing a module does, and the
        // editor's own detached `script` would answer silently and wrongly.
        Assert.Equal("true true", _fixture.Single("""
            local folder = Instance.new("Folder")
            folder.Name = "RequireScriptIdentity"
            folder.Parent = workspace

            local sibling = Instance.new("Part")
            sibling.Name = "Sibling"
            sibling.Parent = folder

            local module = Instance.new("ModuleScript")
            module.Name = "SeesItself"
            module.Parent = folder
            module.Source = "return { me = script, sibling = script.Parent.Sibling }"

            local value = require(module)
            print(value.me == module, value.sibling == sibling)
            """));
    }

    [Fact]
    public void AModuleSharesTheCallersGlobals()
    {
        // Everything but `script` falls through to the shared executor environment, writes
        // included, so a bare global assigned in a module is visible afterwards exactly as
        // it is from loadstring.
        // The second half is the other side of it: shadowing `script` for the module must
        // not change what the calling script sees.
        Assert.Equal("set EmulatedScript", _fixture.Single("""
            local module = Instance.new("ModuleScript")
            module.Name = "WritesAGlobal"
            module.Source = "SetByAModule = 'set' return 1"

            require(module)
            print(SetByAModule, script.Name)
            """));
    }

    [Fact]
    public void AModuleMustReturnExactlyOneValue()
    {
        string none = _fixture.Error("""
            local module = Instance.new("ModuleScript")
            module.Name = "ReturnsNothing"
            module.Source = "local x = 1"
            require(module)
            """);

        Assert.Contains("did not return exactly one value", none);
        Assert.Contains("returned 0", none);

        string two = _fixture.Error("""
            local module = Instance.new("ModuleScript")
            module.Name = "ReturnsTwo"
            module.Source = "return 1, 2"
            require(module)
            """);

        Assert.Contains("returned 2", two);
    }

    [Fact]
    public void AnEmptyModuleFailsForReturningNothingRatherThanForHavingNoSource()
    {
        // Instance.new("ModuleScript") has no Source stored, and the database's default for
        // it is the empty string, so the honest report is the one a module with an empty
        // body would get. "Source is not a valid member" would send the reader elsewhere.
        Assert.Contains("did not return exactly one value", _fixture.Error("""
            require(Instance.new("ModuleScript"))
            """));
    }

    [Fact]
    public void ACyclicRequireIsReportedRatherThanRecursingForever()
    {
        // Luau cannot catch this for us: each require compiles a fresh chunk, so a cycle is
        // unbounded recursion through the host function and would exhaust the C stack.
        Assert.Contains("required recursively", _fixture.Error("""
            local folder = Instance.new("Folder")
            folder.Name = "RequireCycle"
            folder.Parent = workspace

            local a = Instance.new("ModuleScript")
            a.Name = "CycleA"
            a.Parent = folder
            a.Source = "return require(script.Parent.CycleB)"

            local b = Instance.new("ModuleScript")
            b.Name = "CycleB"
            b.Parent = folder
            b.Source = "return require(script.Parent.CycleA)"

            require(a)
            """));
    }

    [Fact]
    public void AModuleThatErroredIsNotRunAgain()
    {
        Assert.Equal("1 true", _fixture.Single("""
            ErroringModuleRunCount = 0

            local module = Instance.new("ModuleScript")
            module.Name = "Errors"
            module.Source = "ErroringModuleRunCount = ErroringModuleRunCount + 1 error('boom')"

            local firstOk, firstError = pcall(require, module)
            local secondOk, secondError = pcall(require, module)

            print(ErroringModuleRunCount,
                  not firstOk and not secondOk
                  and tostring(firstError):find("boom") ~= nil
                  and tostring(secondError):find("experienced an error while loading") ~= nil)
            """));
    }

    [Fact]
    public void ASyntaxErrorInAModuleIsRaisedNotReturned()
    {
        // loadstring returns a syntax error because its caller asked for a function and can
        // handle not getting one. require's caller asked for a value, and there is none.
        string error = _fixture.Error("""
            local module = Instance.new("ModuleScript")
            module.Name = "DoesNotCompile"
            module.Source = "local x ="
            require(module)
            """);

        Assert.Contains("DoesNotCompile", error);
        Assert.Contains("Expected identifier", error);
    }

    [Fact]
    public void AModuleErrorNamesTheModuleRatherThanTheCallingScript()
    {
        // The chunk is named for the module and left unquoted, so diagnostics read
        // "Workspace.Named:1:" the way Roblox's do.
        Assert.Contains("RequireNamedChunk.Named:1:", _fixture.Error("""
            local folder = Instance.new("Folder")
            folder.Name = "RequireNamedChunk"
            folder.Parent = workspace

            local module = Instance.new("ModuleScript")
            module.Name = "Named"
            module.Parent = folder
            module.Source = "error('from inside')"

            require(module)
            """));
    }

    [Fact]
    public void AFunctionFromAModuleIsNotAnExecutorClosure()
    {
        // A module is the emulated client's code. A real executor hands the compilation to
        // Roblox's own loader, so reporting the emulator's own loader here would be the
        // emulator flattering itself. The loadstring line is the contrast: that one is the
        // executor's, and does report true.
        Assert.Equal("false true", _fixture.Single("""
            local module = Instance.new("ModuleScript")
            module.Name = "ProvidesAFunction"
            module.Source = "return function() return 1 end"

            print(isexecutorclosure(require(module)),
                  isexecutorclosure(loadstring("return 1")))
            """));
    }

    [Fact]
    public void RequireRefusesTheFormsItCannotAnswer()
    {
        Assert.Contains("nothing here delivers assets", _fixture.Error("require(1234567)"));
        Assert.Contains("require-by-string", _fixture.Error("""require("./Sibling")"""));
        Assert.Contains("not a ModuleScript", _fixture.Error("""require(Instance.new("Part"))"""));
        Assert.Contains("require expects a ModuleScript", _fixture.Error("require({})"));
    }

    [Fact]
    public void GetLoadedModulesListsWhatFinishedLoadingAndNothingElse()
    {
        // sUNC's whole contract for it: modules that have finished loading, excluding any
        // that errored or were never required.
        Assert.Equal("true false false", _fixture.Single("""
            local loaded = Instance.new("ModuleScript")
            loaded.Name = "ListedModule"
            loaded.Source = "return {}"
            require(loaded)

            local failed = Instance.new("ModuleScript")
            failed.Name = "UnlistedBecauseItErrored"
            failed.Source = "error('no')"
            pcall(require, failed)

            local never = Instance.new("ModuleScript")
            never.Name = "UnlistedBecauseItWasNeverRequired"
            never.Source = "return {}"

            local sawLoaded, sawFailed, sawNever = false, false, false

            for _, module in ipairs(getloadedmodules()) do
                if module == loaded then sawLoaded = true end
                if module == failed then sawFailed = true end
                if module == never then sawNever = true end
            end

            print(sawLoaded, sawFailed, sawNever)
            """));
    }

    /// <summary>
    /// <c>debug.loadmodule</c> hands back the closure <c>require</c> would have run,
    /// without running it and without touching the require cache.
    /// </summary>
    /// <remarks>
    /// Four things are asserted because each is a decision rather than a consequence: the
    /// body does not run until the closure is called; <c>script</c> inside it is still the
    /// module; the module is not recorded as loaded, since nothing of it has run; and
    /// calling the closure twice runs the body twice, because there is no cache in this
    /// path at all.
    /// </remarks>
    [Fact]
    public void LoadModuleHandsBackTheClosureWithoutRunningIt()
    {
        Assert.Equal("0 2 true false", _fixture.Single("""
            LoadModuleRunCount = 0

            local module = Instance.new("ModuleScript")
            module.Name = "LoadedNotRequired"
            module.Source = "LoadModuleRunCount = LoadModuleRunCount + 1 return script"

            local closure = debug.loadmodule(module)
            local beforeCall = LoadModuleRunCount

            local first = closure()
            closure()

            local listed = false
            for _, m in ipairs(getloadedmodules()) do
                if m == module then listed = true end
            end

            print(beforeCall, LoadModuleRunCount, first == module, listed)
            """));
    }

    [Fact]
    public void LoadModuleRefusesWhatIsNotAModuleScript()
    {
        Assert.Contains(
            "expects a ModuleScript", _fixture.Error("""debug.loadmodule(Instance.new("Part"))"""));

        Assert.Contains("expects a ModuleScript", _fixture.Error("debug.loadmodule(42)"));
    }
}
