using Emulator.Core;
using Emulator.Luau;
using Xunit;

namespace Emulator.Tests;

/// <summary>The emulated filesystem and the containment of the workspace sandbox.</summary>
public sealed class SandboxTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void WriteThenReadRoundTrips()
    {
        Assert.Equal("hello from a script", fixture.Single("""
            writefile("note.txt", "hello from a script")
            print(readfile("note.txt"))
            """));
    }

    [Fact]
    public void AppendAccumulates()
    {
        Assert.Equal("abc", fixture.Single("""
            writefile("acc.txt", "a")
            appendfile("acc.txt", "b")
            appendfile("acc.txt", "c")
            print(readfile("acc.txt"))
            """));
    }

    [Fact]
    public void IsFileAndIsFolder()
    {
        Assert.Equal("true false false true", fixture.Single("""
            writefile("exists.txt", "x")
            makefolder("adir")
            print(isfile("exists.txt"), isfolder("exists.txt"), isfile("adir"), isfolder("adir"))
            """));
    }

    [Fact]
    public void ListFilesReturnsWorkspaceRelativePaths()
    {
        // The paths must feed straight back into readfile.
        Assert.Equal("ok", fixture.Single("""
            makefolder("listing")
            writefile("listing/one.txt", "1")
            writefile("listing/two.txt", "2")
            local entries = listfiles("listing")
            assert(#entries == 2, "expected two entries, got " .. #entries)
            for _, path in ipairs(entries) do
                assert(not path:match("^%a:"), "path is absolute: " .. path)
                assert(isfile(path), "listfiles returned a path readfile cannot use: " .. path)
            end
            print("ok")
            """));
    }

    [Fact]
    public void DeleteFileAndFolder()
    {
        Assert.Equal("false false", fixture.Single("""
            writefile("gone.txt", "x")
            makefolder("gonedir")
            delfile("gone.txt")
            delfolder("gonedir")
            print(isfile("gone.txt"), isfolder("gonedir"))
            """));
    }

    [Fact]
    public void ReadingAMissingFileNamesIt()
    {
        Assert.Contains("does not exist", fixture.Error("readfile('nope.txt')"));
    }

    // ------------------------------------------------------- containment

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("../../escaped.txt")]
    [InlineData("subdir/../../escaped.txt")]
    [InlineData("C:/Windows/System32/drivers/etc/hosts")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("..\\..\\..\\escaped.txt")]
    public void PathsCannotEscapeTheWorkspace(string path)
    {
        // Either the sandbox refuses it, or it was flattened to somewhere inside the
        // workspace. What must never happen is a write landing outside the root.
        ScriptResult result = fixture.Run($"writefile([[{path}]], 'escaped')");

        if (result.Outcome == ScriptOutcome.Completed)
        {
            string[] escaped = Directory.GetFiles(
                Directory.GetParent(fixture.Workspace.RootPath)!.FullName,
                "escaped.txt",
                SearchOption.TopDirectoryOnly);

            Assert.Empty(escaped);
        }
        else
        {
            Assert.Contains("sandbox", result.Error);
        }
    }

    [Fact]
    public void ReservedDeviceNamesAreRefused()
    {
        Assert.Contains("reserved device name", fixture.Error("writefile('CON', 'x')"));
    }

    [Fact]
    public void IsFileOutsideTheWorkspaceAnswersFalseRatherThanErroring()
    {
        // A predicate should answer, not throw: scripts test for files they do not own.
        Assert.Equal("false", fixture.Single("print(isfile('C:/Windows/System32/notepad.exe'))"));
    }

    [Fact]
    public void TheWorkspaceRootCannotBeDeleted()
    {
        ScriptResult result = fixture.Run("delfolder('.')");

        Assert.NotEqual(ScriptOutcome.Completed, result.Outcome);
        Assert.True(Directory.Exists(fixture.Workspace.RootPath), "the workspace root was deleted");
    }

    [Fact]
    public void OversizedWritesAreRefused()
    {
        fixture.Settings.MaxFileBytes = 1024;

        try
        {
            Assert.Contains("exceeds", fixture.Error("writefile('big.bin', string.rep('x', 2048))"));
        }
        finally
        {
            fixture.Settings.MaxFileBytes = 64 * 1024 * 1024;
        }
    }

    [Fact]
    public void NoCodeLoadingPrimitivesAreExposed()
    {
        // dofile is not provided at all. loadstring and loadfile are provided but gated -
        // see LoadStringTests - so what is asserted for those is that they refuse by
        // default, not that they are missing: a script calling one should get a reason
        // rather than "attempt to call a nil value".
        Assert.Equal("nil", fixture.Single("""
            print(tostring(rawget(getrenv(), "dofile")))
            """));

        Assert.False(fixture.Settings.AllowLoadstring, "loadstring must be off by default");

        string error = fixture.Error("""loadstring("return 1")""");

        Assert.Contains("loadstring is disabled", error);

        // The same gate, because writefile plus loadfile is the same step in two calls.
        string fileError = fixture.Error("""
            writefile("gated.luau", "return 1")
            loadfile("gated.luau")
            """);

        Assert.Contains("loadfile is disabled", fileError);

        // And the same gate again, because assigning a downloaded string to a module's
        // Source and requiring it is loadstring in two calls. See RequireTests for the
        // behaviour with the gate open.
        string moduleError = fixture.Error("""
            local module = Instance.new("ModuleScript")
            module.Source = "return 1"
            require(module)
            """);

        Assert.Contains("require is disabled", moduleError);

        // And once more for the same reason, with the call left to the caller: a closure
        // over a module's compiled Source is the same act one step earlier.
        string loadModuleError = fixture.Error("""
            local module = Instance.new("ModuleScript")
            module.Source = "return 1"
            debug.loadmodule(module)
            """);

        Assert.Contains("debug.loadmodule is disabled", loadModuleError);
    }

    [Fact]
    public void BinaryContentSurvivesARoundTrip()
    {
        Assert.Equal("true", fixture.Single("""
            local bytes = string.char(0, 1, 2, 255, 128, 0, 77)
            writefile("binary.bin", bytes)
            print(readfile("binary.bin") == bytes)
            """));
    }
}
