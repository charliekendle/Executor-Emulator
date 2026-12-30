using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>The executor's Drawing library, by sUNC's page: https://docs.sunc.io/Drawing/.</summary>
public sealed class DrawingTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void EveryTypeHoldsItsPropertiesAndIsGoneOnceDestroyed()
    {
        Assert.Equal("ok", fixture.Single("""
            local v, c = Vector2.new(3, 4), Color3.new(1, 0, 0.5)
            local kinds = {
                Line = { From = v, To = v, Thickness = 2 },
                Text = { Text = "a\0b", Font = Drawing.Fonts.Plex, Size = 20, Position = v, Center = true, Outline = true, OutlineColor = c },
                Image = { Data = "x", Size = v, Position = v, Rounding = 3 },
                Circle = { NumSides = 16, Radius = 24, Position = v, Thickness = 2, Filled = true },
                Square = { Size = v, Position = v, Thickness = 2, Filled = true },
                Quad = { PointA = v, PointB = v, PointC = v, PointD = v, Thickness = 2, Filled = true },
                Triangle = { PointA = v, PointB = v, PointC = v, Thickness = 2, Filled = true },
            }

            for kind, properties in kinds do
                local object = Drawing.new(kind)
                assert(object.Visible == false and object.__OBJECT_EXISTS and isrenderobj(object), kind)
                properties.Visible, properties.ZIndex, properties.Transparency, properties.Color = true, 2, 0.5, c

                -- Both ways in, and each read back the other way.
                for name, value in properties do
                    object[name] = value
                    assert(getrenderproperty(object, name) == value, kind .. "." .. name)
                    setrenderproperty(object, name, value)
                    assert(object[name] == value, kind .. "." .. name)
                end

                local remove = if kind == "Line" then object.Remove else object.Destroy
                remove(object)
                assert(object.__OBJECT_EXISTS == false and not pcall(function() return object.Visible end), kind)
            end

            local left = Drawing.new("Line")
            cleardrawcache()
            print(left.__OBJECT_EXISTS and "still there" or "ok")
            """));
    }

    [Theory]
    [InlineData("""Drawing.new("Sqaure")""", "'Sqaure' is not a Drawing type")]
    [InlineData("""Drawing.new("Circle").Radius = "x" """, "number expected, got string")]
    [InlineData("""Drawing.new("Circle").From = Vector2.zero""", "From is not a valid member of a Circle Drawing object")]
    [InlineData("""Drawing.new("Text").TextBounds = Vector2.zero""", "TextBounds is a read-only property")]
    [InlineData("""getrenderproperty({}, "Radius")""", "Drawing")]
    public void AMistakeIsNamed(string source, string expected) =>
        Assert.Contains(expected, fixture.Error(source));

    [Fact]
    public void IsRenderObjIsFalseOfEveryOtherValue() =>
        Assert.Equal("false false false false", fixture.Single("""
            print(isrenderobj(workspace), isrenderobj("not a draw"), isrenderobj(nil), isrenderobj({}))
            """));

    [Fact]
    public void TheDrawingGroupIsTheExecutorsOwn() =>
        Assert.Equal("true true true", fixture.Single("""
            print(isexecutorclosure(Drawing.new), isexecutorclosure(isrenderobj), isexecutorclosure(cleardrawcache))
            """));

    private GuiScene Scene() => fixture.Host.QueryAsync(env => env.CaptureScene()).GetAwaiter().GetResult();

    [Fact]
    public void VisibleObjectsAreDrawnInZIndexOrder()
    {
        fixture.Output("""
            cleardrawcache()
            local function make(kind, properties)
                local object = Drawing.new(kind)
                for name, value in properties do object[name] = value end
            end
            make("Circle", { Visible = true, ZIndex = 3, Radius = 10, NumSides = 4, Position = Vector2.new(50, 50) })
            make("Square", { Visible = true, ZIndex = 1, Size = Vector2.new(20, 10), Filled = true, Transparency = 0.25 })
            make("Line", { ZIndex = 2, To = Vector2.new(9, 9) })
            make("Text", { Visible = true, ZIndex = 4, Text = "hi", Position = Vector2.new(0 / 0, 1e30) })
            """);

        List<GuiItem> items = [.. Scene().Items.Where(item => item.Name == "Drawing")];

        Assert.Equal(["Square", "Circle", "Text"], items.Select(item => item.ClassName));
        Assert.Equal((true, 0.75, 0.0), (items[0].Shape!.Filled, items[0].Shape!.Opacity, items[0].Shape!.Thickness));
        Assert.Equal((4, 40.0, 20.0), (items[1].Shape!.Points.Count, Math.Round(items[1].Box.X, 6), Math.Round(items[1].Box.Width, 6)));
        Assert.True(double.IsFinite(items[2].Box.X) && double.IsFinite(items[2].Box.Y));
    }
}
