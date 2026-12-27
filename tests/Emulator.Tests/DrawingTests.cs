using Emulator.Core;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The Drawing group refuses, and the refusal names the library and the reason. The
/// point of these tests is the message, not the failure: an absent global already
/// failed, opaquely, which is what this replaced.
/// </summary>
public sealed class DrawingTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void DrawingExistsSoIndexingItIsNotAnIndexOfNil()
    {
        Assert.Equal("table function", fixture.Single("""
            print(type(Drawing), type(Drawing.new))
            """));
    }

    [Fact]
    public void DrawingNewRefusesAndNamesTheReason()
    {
        string error = fixture.Error("""local c = Drawing.new("Circle")""");

        Assert.Contains("Drawing.new", error);
        Assert.Contains("renderer", error);
        Assert.Contains("viewport", error);

        // The failure must not be the one this module exists to replace.
        Assert.DoesNotContain("index nil", error);
    }

    [Fact]
    public void DrawingNewReportsABadTypeAsABadTypeRatherThanAsUnsupported()
    {
        // A typo is the script's bug whether or not the library works, and reporting it
        // as "unsupported" would send the reader after the wrong thing.
        string error = fixture.Error("""local c = Drawing.new("Sqaure")""");

        Assert.Contains("Sqaure", error);
        Assert.Contains("not a Drawing type", error);
        Assert.DoesNotContain("renderer", error);
    }

    [Theory]
    [InlineData("Line")]
    [InlineData("Text")]
    [InlineData("Image")]
    [InlineData("Circle")]
    [InlineData("Square")]
    [InlineData("Quad")]
    [InlineData("Triangle")]
    public void EveryDocumentedTypeReachesTheUnsupportedRefusal(string kind)
    {
        string error = fixture.Error($"""local c = Drawing.new("{kind}")""");

        Assert.Contains("renderer", error);
        Assert.DoesNotContain("not a Drawing type", error);
    }

    [Fact]
    public void IsRenderObjIsFalseOfEveryValue()
    {
        // True of nothing, because nothing here can be a Drawing object. This is an
        // answer rather than a refusal, and a correct one.
        Assert.Equal("false false false false", fixture.Single("""
            print(isrenderobj(workspace), isrenderobj("not a draw"), isrenderobj(nil), isrenderobj({}))
            """));
    }

    [Fact]
    public void GetRenderPropertyRefusesAndNamesTheReason()
    {
        string error = fixture.Error("""getrenderproperty({}, "Radius")""");

        Assert.Contains("getrenderproperty", error);
        Assert.Contains("renderer", error);
    }

    [Fact]
    public void SetRenderPropertyRefusesAndNamesTheReason()
    {
        string error = fixture.Error("""setrenderproperty({}, "Radius", 50)""");

        Assert.Contains("setrenderproperty", error);
        Assert.Contains("renderer", error);
    }

    [Fact]
    public void ClearDrawCacheClearsTheNothingThereIs()
    {
        // Not a stub: with no Drawing object in existence the call has nothing to do and
        // does it. Refusing would fail a script in its cleanup over a library it never
        // managed to use.
        Assert.Equal("ok", fixture.Single("""
            cleardrawcache()
            print("ok")
            """));
    }

    [Fact]
    public void TheDrawingGroupIsTheExecutorsOwn()
    {
        // Roblox has no Drawing library, so isexecutorclosure must say yes about these.
        Assert.Equal("true true true", fixture.Single("""
            print(isexecutorclosure(Drawing.new), isexecutorclosure(isrenderobj), isexecutorclosure(cleardrawcache))
            """));
    }
}
