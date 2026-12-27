using Xunit;

namespace Emulator.Tests;

/// <summary>
/// `Path2DControlPoint`, the datatype a real downloaded script tripped over. Roblox's
/// page gives three constructor overloads and three UDim2 properties and is silent on
/// defaults, mutability and operators; the decisions behind the rest are in the Prelude
/// comment and in HANDOFF.
/// </summary>
public sealed class Path2DControlPointTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void ItExistsAndIsNotReportedAsUndefined()
    {
        Assert.Equal("table function", fixture.Single("""
            print(type(Path2DControlPoint), type(Path2DControlPoint.new))
            """));

        Assert.DoesNotContain(fixture.Diagnostics, e => e.Text.Contains("Path2DControlPoint"));
    }

    [Fact]
    public void TypeofNamesIt()
    {
        Assert.Equal("Path2DControlPoint", fixture.Single("""
            print(typeof(Path2DControlPoint.new()))
            """));
    }

    [Fact]
    public void TheNoArgumentFormGivesThreeZeroUDim2s()
    {
        // Not nil: Roblox's no-argument overload has to produce a usable point, and a
        // nil tangent fails later and somewhere unrelated.
        Assert.Equal("UDim2 UDim2 UDim2 0, 0, 0, 0", fixture.Single("""
            local p = Path2DControlPoint.new()
            print(typeof(p.Position), typeof(p.LeftTangent), typeof(p.RightTangent), tostring(p.Position))
            """));
    }

    [Fact]
    public void ThePositionOnlyFormLeavesTheTangentsZero()
    {
        Assert.Equal("0.5, 10, 0.25, 4 | 0, 0, 0, 0 | 0, 0, 0, 0", fixture.Single("""
            local p = Path2DControlPoint.new(UDim2.new(0.5, 10, 0.25, 4))
            print(tostring(p.Position) .. " | " .. tostring(p.LeftTangent) .. " | " .. tostring(p.RightTangent))
            """));
    }

    [Fact]
    public void TheThreeArgumentFormKeepsAllThree()
    {
        Assert.Equal("1, 0, 1, 0 | 0, -5, 0, 0 | 0, 5, 0, 0", fixture.Single("""
            local p = Path2DControlPoint.new(
                UDim2.new(1, 0, 1, 0),
                UDim2.new(0, -5, 0, 0),
                UDim2.new(0, 5, 0, 0)
            )
            print(tostring(p.Position) .. " | " .. tostring(p.LeftTangent) .. " | " .. tostring(p.RightTangent))
            """));
    }

    [Fact]
    public void EqualityComparesAllThreeComponents()
    {
        Assert.Equal("true false false", fixture.Single("""
            local a = UDim2.new(1, 0, 1, 0)
            local b = UDim2.new(0, 2, 0, 2)
            local zero = UDim2.new(0, 0, 0, 0)

            print(
                Path2DControlPoint.new(a, b, zero) == Path2DControlPoint.new(a, b, zero),
                Path2DControlPoint.new(a, b, zero) == Path2DControlPoint.new(a, zero, zero),
                Path2DControlPoint.new(a) == Path2DControlPoint.new(b)
            )
            """));
    }

    [Fact]
    public void ItIsNotAnExecutorAddition()
    {
        // Roblox defines this datatype, so isexecutorclosure must say no about its
        // constructor, the same as UDim2.new and CFrame.new.
        //
        // This failed when first written: the prelude was loaded with registerChunk
        // defaulting to true, so every value-type constructor in it reported as the
        // executor's own. That was landmine 12 sitting in the one place the landmine
        // list does not mention, and the fix is at the prelude's TryLoad call.
        Assert.Equal("false false false", fixture.Single("""
            print(
                isexecutorclosure(Path2DControlPoint.new),
                isexecutorclosure(UDim2.new),
                isexecutorclosure(CFrame.new))
            """));
    }
}
