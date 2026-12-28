using System.Numerics;
using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The picture handed to the Viewport tab: what is in it, in what order, and that a script
/// cannot use it to hang the window. How it looks is not covered here.
/// </summary>
public sealed class GuiSceneTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    private const string Setup = """
        local playerGui = game:GetService("Players").LocalPlayer:WaitForChild("PlayerGui")
        playerGui:ClearAllChildren()
        local function make(class, parent, properties)
            local object = Instance.new(class)
            for key, value in pairs(properties or {}) do object[key] = value end
            object.Parent = parent
            return object
        end
        local full = UDim2.fromScale(1, 1)
        local screen = make("ScreenGui", playerGui, { ZIndexBehavior = Enum.ZIndexBehavior.Sibling })

        """;

    private GuiScene Scene(string source)
    {
        fixture.Output(Setup + source);
        return fixture.Host.QueryAsync(env => env.CaptureScene()).GetAwaiter().GetResult();
    }

    private string Names(string source) => string.Join(" ", Scene(source).Items.Select(item => item.Name));

    private const string TwoStacks = """
        local a = make("Frame", screen, { Name = "a", Size = full, ZIndex = 2 })
        make("Frame", a, { Name = "a1", Size = full, ZIndex = 1 })
        local b = make("Frame", screen, { Name = "b", Size = full, ZIndex = 1 })
        make("Frame", b, { Name = "b9", Size = full, ZIndex = 9 })

        """;

    [Theory]
    [InlineData("Sibling", "b b9 a a1")]
    [InlineData("Global", "a1 b a b9")]
    public void ZIndexBehaviorDecidesWhatZIndexIsComparedWith(string behavior, string order) =>
        Assert.Equal(order, Names($"{TwoStacks}screen.ZIndexBehavior = Enum.ZIndexBehavior.{behavior}"));

    [Fact]
    public void ScreensGoInDisplayOrderAndHiddenOnesAreLeftOut() =>
        Assert.Equal("under over", Names("""
            make("Frame", screen, { Name = "over", Size = full })
            screen.DisplayOrder = 5
            make("Frame", make("ScreenGui", playerGui), { Name = "under", Size = full })
            make("Frame", make("ScreenGui", playerGui, { Enabled = false }), { Name = "disabled", Size = full })
            local hidden = make("Frame", screen, { Name = "hidden", Size = full, Visible = false })
            make("Frame", hidden, { Name = "inside", Size = full })
            """));

    [Fact]
    public void AClippingParentCutsItsChildrenUnlessItIsRotated()
    {
        const string Source = """
            local box = make("Frame", screen, { Size = UDim2.fromOffset(100, 100), ClipsDescendants = true })
            make("Frame", box, { Name = "partly", Position = UDim2.fromOffset(50, 0), Size = UDim2.fromOffset(100, 100) })
            make("Frame", box, { Name = "outside", Position = UDim2.fromOffset(200, 0), Size = UDim2.fromOffset(9, 9) })

            """;

        GuiScene clipped = Scene(Source);
        Assert.Equal(["Frame", "partly"], clipped.Items.Select(item => item.Name));
        Assert.Equal(new GuiBox(0, 58, 100, 100), clipped.Items[1].Clip);

        Assert.Equal("Frame partly outside", Names(Source + "box.Rotation = 10"));
    }

    [Fact]
    public void AChildTurnsWithItsParent()
    {
        GuiItem child = Scene("""
            local parent = make("Frame", screen, { Size = UDim2.fromOffset(200, 200), Rotation = 90 })
            make("Frame", parent, { Size = UDim2.fromOffset(20, 20) })
            """).Items[1];

        // The top left corner of the parent goes to its top right.
        Vector2 corner = Vector2.Transform(new Vector2(0, 58), child.Transform);
        Assert.Equal(200, corner.X, 0.01);
        Assert.Equal(58, corner.Y, 0.01);
    }

    [Fact]
    public void AnObjectsLookIsReadFromItAndItsModifiers()
    {
        GuiItem item = Scene("""
            local label = make("TextLabel", screen, {
                Size = UDim2.fromOffset(100, 40), BackgroundColor3 = Color3.new(1, 0, 0),
                BackgroundTransparency = 0.25, Text = 12, TextSize = 500, Font = Enum.Font.GothamBold,
                TextXAlignment = "Right" })
            make("UICorner", label, { CornerRadius = UDim.new(1, 0) })
            make("UIStroke", label, { Thickness = 4, ApplyStrokeMode = "Border" })
            make("UIGradient", label, { Color = ColorSequence.new(Color3.new(0, 0, 0), Color3.new(1, 1, 1)) })
            make("UIScale", label, { Scale = 0.5 })
            """).Items[0];

        Assert.Equal(new GuiColor(1, 0, 0), item.Background);
        Assert.Equal(0.75, item.BackgroundOpacity);
        Assert.Equal(new GuiCorners(10, 10, 10, 10), item.Corners);
        Assert.Null(item.Border);
        Assert.Equal((2, 1), (item.Stroke!.Thickness, item.Stroke.Offset));
        Assert.Equal(new GuiColor(0.5, 0.5, 0.5), item.Gradient!.ColorAt(0.5));
        Assert.Equal(("12", 50, 1), (item.Text!.Text, item.Text.Size, item.Text.AlignX));
        Assert.Equal(new GuiFont("Gotham", 700, false), item.Text.Font);
    }

    [Theory]
    [InlineData("a <b>b</b> &lt;c&gt;", "a b <c>", "2+1")]
    [InlineData("<b>x<i>y</i></b>", "xy", "0+2 1+1")]
    [InlineData("one<br/>two", "one\ntwo", "")]
    [InlineData("<b>never closed", "<b>never closed", "")]
    [InlineData("1 < 2", "1 < 2", "")]
    [InlineData("<uc>up</uc> <sc>Sm all</sc>", "UP SM ALL", "3+6 6+3 4+1 0+2")]
    public void RichTextBecomesTextAndSpans(string source, string text, string spans)
    {
        GuiText read = Scene($$"""
            make("TextLabel", screen, { Size = full, RichText = true, Text = "{{source}}" })
            """).Items[0].Text!;

        Assert.Equal(text, read.Text);
        Assert.Equal(spans, string.Join(" ", read.Spans.Select(span => $"{span.Start}+{span.Length}")));
    }

    /// <summary>
    /// What the Viewport needs for the drawing gaps measured in Studio: a stroke's BorderOffset,
    /// rich text's stroke, mark and small capitals, letters hidden without moving the rest, and
    /// a CanvasGroup left to the window to fade as one picture.
    /// </summary>
    [Fact]
    public void TheSceneCarriesStrokeOffsetsRichTextMarksHiddenLettersAndGroups()
    {
        GuiScene scene = Scene("""
            screen.ZIndexBehavior = Enum.ZIndexBehavior.Global
            local stroked = make("Frame", screen, { Name = "stroked", Size = UDim2.fromOffset(60, 60) })
            make("UIStroke", stroked, { Thickness = 2, BorderOffset = UDim.new(0, 6) })
            make("TextLabel", screen, { Name = "rich", Size = full, RichText = true,
                Text = '<stroke color="#ff0000" thickness="2">s</stroke><mark color="#ffff00" transparency="0.4">m</mark><sc>c</sc>' })
            make("TextLabel", screen, { Name = "typed", Size = full, Text = "abc", MaxVisibleGraphemes = 1 })
            local group = make("CanvasGroup", screen, { Name = "group", Size = full, GroupTransparency = 0.5, ZIndex = 5 })
            make("Frame", group, { Name = "inside", Size = full, BackgroundTransparency = 0.5, ZIndex = 1 })
            make("Frame", screen, { Name = "between", Size = full, ZIndex = 3 })
            """);

        GuiItem Item(string name) => scene.Items.Single(item => item.Name == name);

        Assert.Equal(7, Item("stroked").Stroke!.Offset);

        GuiTextSpan[] spans = [.. Item("rich").Text!.Spans];
        Assert.Equal("smC", Item("rich").Text!.Text);
        Assert.Equal((new GuiColor(1, 0, 0), 2.0), (spans[^1].Stroke!.Color, spans[^1].Stroke!.Thickness));
        Assert.Equal((new GuiColor(1, 1, 0), 0.6), (spans.Single(span => span.Mark is not null).Mark!.Value, Math.Round(spans.Single(span => span.Mark is not null).MarkOpacity, 6)));
        Assert.Equal(0.8, spans.Single(span => span.SizeFactor != 1).SizeFactor);

        Assert.Equal(("abc", 1), (Item("typed").Text!.Text, Item("typed").Text!.Visible));

        // The group's opacity is the window's to apply once, and its objects stay together
        // under Global even with something at a ZIndex between theirs.
        Assert.Equal([new GuiLayer(1, 0.5)], Item("inside").Groups);
        Assert.Equal((1.0, 0.5), (Item("inside").Opacity, Item("inside").BackgroundOpacity));
        Assert.Equal("between group inside", string.Join(" ", scene.Items.Select(item => item.Name).Where(name => name is "between" or "group" or "inside")));
    }

    [Fact]
    public void OnlyABarThatHasSomewhereToGoIsShown()
    {
        GuiItem item = Scene("""
            make("ScrollingFrame", screen, { Size = UDim2.fromOffset(100, 100), ScrollBarThickness = 10,
                CanvasSize = UDim2.fromOffset(0, 400), CanvasPosition = Vector2.new(0, 300) })
            """).Items[0];

        Assert.Equal([new GuiBox(90, 133, 10, 25)], item.ScrollBars);
    }

    [Fact]
    public void AnImageCarriesItsAddressAndHowToFillTheObject()
    {
        GuiScene scene = Scene("""
            make("ImageLabel", screen, { Size = UDim2.fromOffset(200, 100), Image = "rbxassetid://5",
                ImageColor3 = Color3.new(1, 0, 0), ImageTransparency = 0.25, ScaleType = Enum.ScaleType.Slice,
                SliceCenter = Rect.new(10, 20, 30, 50), SliceScale = 0.5, TileSize = UDim2.new(0.5, 0, 0, 25),
                ImageRectOffset = Vector2.new(1, 2), ImageRectSize = Vector2.new(3, 4),
                ResampleMode = Enum.ResamplerMode.Pixelated })
            make("ImageButton", screen, { Size = full, Image = "rbxassetid://5", ImageContent = Content.fromAssetId(6) })
            make("ImageLabel", screen, { Size = full })
            make("ImageLabel", screen, { Size = full, Image = "rbxassetid://5", ImageTransparency = 1 })
            local hostile = newproxy(true)
            getmetatable(hostile).__index = function() error("the picture ran a script's code") end
            make("ImageLabel", screen, { Size = full, ImageContent = hostile, ImageRectSize = Vector2.new(0 / 0, -5) })
            """);

        Assert.Equal(
            new GuiPicture("rbxassetid://5", new GuiColor(1, 0, 0), 0.75)
            {
                ScaleType = "Slice",
                SliceCenter = new GuiBox(10, 20, 20, 30),
                SliceScale = 0.5,
                TileSize = new GuiVector(100, 25),
                Region = new GuiBox(1, 2, 3, 4),
                Pixelated = true,
            },
            scene.Items[0].Picture);
        Assert.Equal("rbxassetid://6", scene.Items[1].Picture!.Uri);
        Assert.All(scene.Items.Skip(2), item => Assert.Null(item.Picture));
    }

    [Fact]
    public void EachScaleTypePutsTheImageWhereRobloxDocuments()
    {
        var box = new GuiBox(100, 0, 200, 100);
        var picture = new GuiPicture("", default, 1);

        GuiPicturePart Only(string type, double width, double height, GuiBox region = default) =>
            Assert.Single((picture with { ScaleType = type, Region = region }).Place(box, width, height).Parts);

        var all = new GuiBox(0, 0, 1, 1);
        Assert.Equal(new GuiPicturePart(all, box), Only("Stretch", 50, 50));
        Assert.Equal(new GuiPicturePart(all, new GuiBox(150, 0, 100, 100)), Only("Fit", 50, 50));
        Assert.Equal(new GuiPicturePart(new GuiBox(0, 0.25, 1, 0.5), box), Only("Crop", 50, 50));
        Assert.Equal(
            new GuiPicturePart(new GuiBox(0.5, 0, 0.25, 0.5), box), Only("Stretch", 40, 40, new GuiBox(20, 0, 10, 20)));

        // Outside the image there is nothing to take, and a tile of no size must not repeat forever.
        Assert.Empty((picture with { Region = new GuiBox(90, 0, 5, 5) }).Place(box, 50, 50).Parts);
        GuiPicturePlan tiles = (picture with { ScaleType = "Tile" }).Place(box, 50, 50);
        Assert.True(tiles.Repeats);
        Assert.Equal(new GuiBox(100, 0, 1, 1), tiles.Parts[0].Target);
    }

    [Fact]
    public void ANineSliceKeepsItsCornersAndShrinksThemOnlyWhenTheyDoNotFit()
    {
        var sliced = new GuiPicture("", default, 1) { ScaleType = "Slice", SliceCenter = new GuiBox(10, 10, 20, 20) };

        IReadOnlyList<GuiPicturePart> parts = sliced.Place(new GuiBox(0, 0, 200, 100), 40, 40).Parts;
        Assert.Equal(9, parts.Count);
        Assert.Equal(new GuiPicturePart(new GuiBox(0, 0, 0.25, 0.25), new GuiBox(0, 0, 10, 10)), parts[0]);
        Assert.Equal(new GuiPicturePart(new GuiBox(0.25, 0.25, 0.5, 0.5), new GuiBox(10, 10, 180, 80)), parts[4]);
        Assert.Equal(new GuiPicturePart(new GuiBox(0.75, 0.75, 0.25, 0.25), new GuiBox(190, 90, 10, 10)), parts[8]);

        // Too narrow for both ends: they meet, with no middle.
        parts = sliced.Place(new GuiBox(0, 0, 10, 100), 40, 40).Parts;
        Assert.Equal(6, parts.Count);
        Assert.Equal(new GuiBox(5, 0, 5, 10), parts[1].Target);

        // A centre of a single point still has a middle to stretch, and none at all is a plain stretch.
        Assert.Equal(9, (sliced with { SliceCenter = new GuiBox(20, 20, 0, 0) })
            .Place(new GuiBox(0, 0, 200, 100), 40, 40).Parts.Count);
        Assert.Single((sliced with { SliceCenter = default }).Place(new GuiBox(0, 0, 200, 100), 40, 40).Parts);

        // From a 420 x 420 thumbnail: even margins give the size away, and others do not.
        Assert.Equal(new GuiVector(40, 40), sliced.GuessOriginalSize(420, 420));
        Assert.Null(sliced.GuessOriginalSize(420, 210));
        Assert.Null((sliced with { Region = new GuiBox(0, 0, 5, 5) }).GuessOriginalSize(420, 420));
    }

    [Fact]
    public void AScriptCannotHandTheWindowMoreThanItCanDraw()
    {
        GuiScene scene = Scene("""
            for i = 1, 5200 do make("Frame", screen, { Size = full }) end
            """);
        Assert.Equal(5000, scene.Items.Count);

        scene = Scene("""
            local nan, inf = 0 / 0, math.huge
            for i = 1, 60 do make("TextLabel", screen, { Size = full, Text = string.rep("x", 1e5) }) end
            make("Frame", screen, { Name = "bad", Size = UDim2.fromOffset(inf, nan) })
            make("Frame", screen, { Name = "far", Position = UDim2.fromOffset(1e12, 0), Size = full, Rotation = 5 })
            local odd = make("ScrollingFrame", screen, { Size = full, Rotation = nan,
                CanvasPosition = Vector2.new(nan, nan), BackgroundTransparency = nan })
            make("UIGradient", odd, { Offset = Vector2.new(nan, inf), Rotation = inf })
            make("UICorner", odd, { CornerRadius = UDim.new(nan, inf) })
            """);

        Assert.True(scene.Items.Sum(item => item.Text?.Text.Length ?? 0) <= 200_000);
        Assert.DoesNotContain(scene.Items, item => item.Name is "bad" or "far");

        GuiItem kept = scene.Items[^1];
        Assert.True(kept.ScrollBars.All(bar => double.IsFinite(bar.Y)));
        Assert.True(double.IsFinite(kept.Gradient!.OffsetX + kept.Gradient.Angle + kept.Corners.TopLeft));
    }

    /// <summary>The window cannot ask while a script runs, so the scene has to arrive by itself.</summary>
    [Fact]
    public async Task AWantedSceneIsPublishedWhileTheScriptIsStillRunning()
    {
        fixture.Host.SceneWanted = true;

        try
        {
            Task run = fixture.Host.ExecuteAsync(Setup + """
                make("Frame", screen, { Name = "early", Size = full })
                task.wait(1)
                screen.early.Name = "late"
                """);

            Assert.True(SpinWait.SpinUntil(
                () => fixture.Host.Scene?.Items is [{ Name: "early" }], TimeSpan.FromSeconds(0.9)));
            Assert.False(run.IsCompleted);

            await run;
            Assert.Equal("late", fixture.Host.Scene!.Items[0].Name);
        }
        finally
        {
            fixture.Host.SceneWanted = false;
        }
    }
}
