using Emulator.Core;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// <c>loadstring</c> with the setting turned on.
/// </summary>
/// <remarks>
/// Its own fixture, because xUnit gives one fixture instance per test class and this one
/// needs the gate open. The refusal when it is shut is asserted in
/// <see cref="SandboxTests.NoCodeLoadingPrimitivesAreExposed"/>, on a fixture that leaves
/// the default alone.
/// </remarks>
public sealed class LoadStringTests : IClassFixture<EmulatorFixture>
{
    private readonly EmulatorFixture _fixture;

    public LoadStringTests(EmulatorFixture fixture)
    {
        _fixture = fixture;
        _fixture.Settings.AllowLoadstring = true;
    }

    [Fact]
    public void CompilesAndRunsAString()
    {
        Assert.Equal("7 compiled", _fixture.Single("""
            local chunk = loadstring("return 3 + 4, 'compiled'")
            print(chunk())
            """));
    }

    [Fact]
    public void TheLoadedChunkSharesTheCallersGlobals()
    {
        // sUNC's own example. It only works if the chunk's environment is the executor
        // environment rather than the raw Luau globals, because that is where a bare
        // global assignment from a script lands.
        Assert.Equal("Example", _fixture.Single("""
            loadstring([[
                placeholder = {"Example"}
            ]])()
            print(placeholder[1])
            """));
    }

    [Fact]
    public void TheLoadedChunkCanSeeExecutorAndRobloxGlobals()
    {
        Assert.Equal("Workspace true", _fixture.Single("""
            local chunk = loadstring("return workspace.Name, type(getgenv()) == 'table'")
            print(chunk())
            """));
    }

    [Fact]
    public void TheLoadedChunkTakesArguments()
    {
        // A main chunk is vararg, so the arguments arrive as `...`.
        Assert.Equal("2 a b", _fixture.Single("""
            local chunk = loadstring("return select('#', ...), ...")
            print(chunk("a", "b"))
            """));
    }

    [Fact]
    public void ASyntaxErrorIsReturnedRatherThanRaised()
    {
        // The documented contract, and the thing most worth testing: invalid code must
        // come back as nil plus a message, not blow up the calling script.
        Assert.Equal("nil string true", _fixture.Single("""
            local chunk, err = loadstring("Example = ", "CustomChunk")
            print(typeof(chunk), typeof(err), err:find('%[string "CustomChunk"%]:1:') ~= nil)
            """));
    }

    [Fact]
    public void AnUnnamedChunkIsNamedAfterItsSource()
    {
        // Lua's default, which is what keeps an unnamed chunk's errors legible.
        Assert.Equal("true", _fixture.Single("""
            local _, err = loadstring("Example = ")
            print(err:find('%[string "Example = "%]') ~= nil)
            """));
    }

    [Fact]
    public void LoadFileCompilesAFileFromTheWorkspace()
    {
        Assert.Equal("9 from a file", _fixture.Single("""
            writefile("loadfile_target.luau", "return 4 + 5, 'from a file'")
            local chunk = loadfile("loadfile_target.luau")
            print(chunk())
            """));
    }

    [Fact]
    public void LoadFileReturnsTheErrorForAMissingFile()
    {
        // Returned rather than raised, like a syntax error: a script asking for a file
        // that is not there is a result valid code can get.
        Assert.Equal("nil string true", _fixture.Single("""
            local chunk, err = loadfile("loadfile_absent.luau")
            print(typeof(chunk), typeof(err), err:find("loadfile_absent.luau") ~= nil)
            """));
    }

    [Fact]
    public void LoadFileReportsASyntaxErrorAgainstTheFilesName()
    {
        Assert.Equal("nil true", _fixture.Single("""
            writefile("loadfile_broken.luau", "Example = ")
            local chunk, err = loadfile("loadfile_broken.luau")
            print(typeof(chunk), err:find('%[string "loadfile_broken.luau"%]:1:') ~= nil)
            """));
    }

    [Fact]
    public void LoadFileCannotReachOutsideTheWorkspace()
    {
        // The path check is the filesystem API's, so this asserts loadfile goes through
        // it rather than opening what it was handed.
        Assert.Equal("false true", _fixture.Single("""
            local ok, err = pcall(loadfile, "../../../outside.luau")
            print(ok, err ~= nil)
            """));
    }

    [Fact]
    public void ARuntimeErrorInTheChunkPropagatesToTheCaller()
    {
        // Distinct from a syntax error: this one is raised, because by then the chunk is
        // an ordinary function being called.
        Assert.Equal("false true", _fixture.Single("""
            local chunk = loadstring("error('from inside the chunk')")
            local ok, err = pcall(chunk)
            print(ok, err:find("from inside the chunk") ~= nil)
            """));
    }

    [Fact]
    public void TheLoadedChunkIsAnExecutorClosure()
    {
        // sUNC requires this: a loadstring result is the executor's code, and it is
        // caught by the same chunk-name mechanism the editor's own scripts are.
        Assert.Equal("true", _fixture.Single("""
            print(isexecutorclosure(loadstring("return 1")))
            """));
    }

    [Fact]
    public void EveryCallIsLogged()
    {
        _fixture.Output("""loadstring("return 1")""");

        Assert.Contains(
            _fixture.Diagnostics,
            e => e.Severity == ConsoleSeverity.Security && e.Text.Contains("loadstring"));
    }

    [Fact]
    public void ARefusedCallIsAlsoLogged()
    {
        _fixture.Settings.AllowLoadstring = false;

        try
        {
            string error = _fixture.Error("""loadstring("return 1")""");

            Assert.Contains("loadstring is disabled", error);
            Assert.Contains(
                _fixture.Diagnostics,
                e => e.Severity == ConsoleSeverity.Security && e.Text.Contains("refused"));
        }
        finally
        {
            _fixture.Settings.AllowLoadstring = true;
        }
    }

    [Fact]
    public void LoadStringRejectsANonString()
    {
        Assert.Contains("loadstring", _fixture.Error("loadstring(42)"));
    }

    [Fact]
    public void APayloadCarryingItsOwnInterpreterRuns()
    {
        // The shape obfuscators like Luraph produce: an encoded instruction stream, a
        // decoder, a constant pool, and a table-driven dispatch loop that interprets its
        // own instruction set. Nothing about it needs a special API - it is ordinary Luau
        // source - so it runs here because this is the real Luau VM.
        //
        // It is worth a test because it is the realistic input: the payload reaches an
        // executor global (base64encode) by dynamic lookup through getfenv rather than by
        // naming it, which is exactly how such code hides what it touches.
        Assert.Equal("aGlkZGVu", _fixture.Single("""
            local payload = loadstring([==[
                local KEY = 0x5A
                local STREAM = "\89\91\91\91\88\88\94\91\88\95\91"
                local K = {"base64encode", "hidden"}

                local code = {}
                for i = 1, #STREAM do
                    code[i] = bit32.bxor(string.byte(STREAM, i), KEY)
                end

                local env = getfenv()
                local R, pc, out = {}, 1, nil

                local ops = {
                    [1] = function() R[code[pc + 1]] = K[code[pc + 2]]; pc = pc + 3 end,
                    [3] = function() R[code[pc + 1]] = env[K[code[pc + 2]]]; pc = pc + 3 end,
                    [4] = function() R[code[pc + 1]] = R[code[pc + 1]](R[code[pc + 2]]); pc = pc + 3 end,
                    [5] = function() out = R[code[pc + 1]]; pc = -1 end,
                }

                while pc > 0 do
                    ops[code[pc]]()
                end

                return out
            ]==])

            print(payload())
            """));
    }

    [Fact]
    public void LoadStringWillNotAcceptCompiledBytecode()
    {
        // The other family of obfuscated payload ships Luau bytecode rather than source.
        // loadstring compiles source, so bytecode is a syntax error - which it must
        // report as nil plus a message rather than feeding garbage to luau_load.
        Assert.Equal("nil string", _fixture.Single("""
            local bytecode = string.char(5, 0, 1, 2, 3, 250, 255, 0, 17)
            local chunk, err = loadstring(bytecode)
            print(typeof(chunk), typeof(err))
            """));
    }
}
