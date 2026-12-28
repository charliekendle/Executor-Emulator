using Emulator.Core.Roblox;
using Emulator.Luau;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The layout pass: <c>AbsolutePosition</c>, <c>AbsoluteSize</c> and what depends on them.
/// </summary>
/// <remarks>
/// The expected numbers are worked out by hand from Roblox's documented rules. None were
/// read back from the emulator. The one exception is
/// <see cref="GuiOffScreenIsStillSized"/>, whose numbers were measured against a real
/// client - which is how the emulator's answer of 0 for all of them was found to be wrong.
/// <para>
/// The screen is 1920x1080 and the top bar 58, so a default ScreenGui is 1920x1022.
/// </para>
/// </remarks>
public sealed class GuiLayoutTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    /// <summary>
    /// <c>make(class, parent, properties)</c>, <c>box(object)</c> as "x y w h", and a
    /// 400x300 <c>root</c> frame at 100, 50.
    /// </summary>
    private const string Setup = """
        local players = game:GetService("Players")
        local playerGui = players.LocalPlayer:WaitForChild("PlayerGui")
        playerGui:ClearAllChildren()
        local function make(class, parent, properties)
            local object = Instance.new(class)
            for key, value in pairs(properties or {}) do object[key] = value end
            object.Parent = parent
            return object
        end
        local function pair(v) return string.format("%g %g", v.X, v.Y) end
        local function box(o) return pair(o.AbsolutePosition) .. " " .. pair(o.AbsoluteSize) end
        local screen = make("ScreenGui", playerGui)
        local root = make("Frame", screen, {
            Position = UDim2.fromOffset(100, 50), Size = UDim2.fromOffset(400, 300) })

        """;

    private string Layout(string source) => fixture.Single(Setup + source);

    // ------------------------------------------------------------- objects

    [Fact]
    public void ScaleAndOffsetResolveAgainstTheParent() =>
        Assert.Equal("210 65 190 160", Layout("""
            print(box(make("Frame", root, {
                Position = UDim2.new(0.25, 10, 0, 15), Size = UDim2.new(0.5, -10, 0.5, 10) })))
            """));

    [Fact]
    public void AnchorPointMovesTheObjectByItsOwnSize() =>
        Assert.Equal("250 170 100 60", Layout("""
            print(box(make("Frame", root, { AnchorPoint = Vector2.new(0.5, 0.5),
                Position = UDim2.fromScale(0.5, 0.5), Size = UDim2.fromOffset(100, 60) })))
            """));

    [Theory]
    [InlineData("RelativeXY", "200 150")]
    [InlineData("RelativeXX", "200 200")]
    [InlineData("RelativeYY", "150 150")]
    public void SizeConstraintPicksTheAxisScaleIsRelativeTo(string constraint, string size) =>
        Assert.Equal(size, Layout($$"""
            print(pair(make("Frame", root, {
                Size = UDim2.fromScale(0.5, 0.5), SizeConstraint = Enum.SizeConstraint.{{constraint}} }).AbsoluteSize))
            """));

    [Fact]
    public void AnEnumSetByNameOrNumberCountsToo() =>
        Assert.Equal("200 200 150 150", Layout("""
            local a = make("Frame", root, { Size = UDim2.fromScale(0.5, 0.5), SizeConstraint = "RelativeXX" })
            local b = make("Frame", root, { Size = UDim2.fromScale(0.5, 0.5), SizeConstraint = 2 })
            print(pair(a.AbsoluteSize), pair(b.AbsoluteSize))
            """));

    [Fact]
    public void RotationAddsUpAndMovesNothing() =>
        Assert.Equal("55 100 50 40 40", Layout("""
            root.Rotation = 30
            local child = make("Frame", root, { Rotation = 25, Size = UDim2.fromOffset(40, 40) })
            print(child.AbsoluteRotation, box(child))
            """));

    [Fact]
    public void AFolderIsLaidOutThrough() =>
        Assert.Equal("300 50 200 300", Layout("""
            local folder = make("Folder", root)
            print(box(make("Frame", folder, {
                Position = UDim2.fromScale(0.5, 0), Size = UDim2.fromScale(0.5, 1) })))
            """));

    // ------------------------------------------------------------- screens

    [Theory]
    [InlineData("", "0 0 1920 1022")]
    [InlineData("screen.IgnoreGuiInset = true", "0 -58 1920 1080")]
    [InlineData("screen.ScreenInsets = Enum.ScreenInsets.DeviceSafeInsets", "0 -58 1920 1080")]
    [InlineData("screen.ScreenInsets = Enum.ScreenInsets.None", "0 -58 1920 1080")]
    public void AScreenGuiStartsUnderTheTopBarUnlessItIgnoresTheInset(string change, string expected) =>
        Assert.Equal($"{expected} {expected}", Layout($$"""
            {{change}}
            print(box(screen), box(make("Frame", screen, { Size = UDim2.fromScale(1, 1) })))
            """));

    [Fact]
    public void TheInsetTheCameraAndTheScreenGuiAgree() =>
        Assert.Equal("0 58 0 0 1920 1080 false", Layout("""
            local topLeft, bottomRight = game:GetService("GuiService"):GetGuiInset()
            print(pair(topLeft), pair(bottomRight), pair(workspace.CurrentCamera.ViewportSize), screen.IgnoreGuiInset)
            """));

    /// <summary>
    /// The three ways of asking where the top bar is have to give the same answer.
    /// </summary>
    /// <remarks>
    /// <c>GetInsetArea</c> used to refuse with "it reads or drives Roblox's own interface,
    /// and this emulator has none", which stopped being true once there was a screen with
    /// a size - the same way <c>Drawing</c>'s reason outlived itself. A script that
    /// measures the screen two ways and finds it contradicting itself has caught the
    /// emulator out, which is what this holds shut.
    /// </remarks>
    [Fact]
    public void TheTopBarIsInTheSamePlaceWhicheverWayItIsAsked() =>
        Assert.Equal("0 58|0 0 1920 58|0 58 1920 1080|0 58 1920 1080|0 0 1920 1080|0 0 1920 1080", Layout("""
            local service = game:GetService("GuiService")
            local function rect(r) return pair(r.Min) .. " " .. pair(r.Max) end
            local topLeft = service:GetGuiInset()
            print(table.concat({
                pair(topLeft),
                rect(service.TopbarInset),
                rect(service:GetInsetArea(Enum.ScreenInsets.CoreUISafeInsets)),
                rect(service:GetInsetArea(Enum.ScreenInsets.TopbarSafeInsets)),
                rect(service:GetInsetArea(Enum.ScreenInsets.DeviceSafeInsets)),
                rect(service:GetInsetArea(Enum.ScreenInsets.None)),
            }, "|"))
            """));

    [Fact]
    public void GetInsetAreaWantsAScreenInsetsItem() =>
        Assert.Contains(
            "Enum.ScreenInsets",
            fixture.Error("""game:GetService("GuiService"):GetInsetArea("CoreUISafeInsets")"""));

    /// <summary>
    /// A ScreenGui reports the viewport's size wherever it is, on screen or not.
    /// </summary>
    /// <remarks>
    /// This test used to assert the opposite - that an unparented ScreenGui, and one under
    /// StarterGui, had no size - and it was holding the bug in place. Measured against a
    /// real client: a ScreenGui unparented, under StarterGui, under Workspace and under
    /// ReplicatedStorage all report a viewport-sized area, and a child of scale 1 fills it
    /// in every one of them.
    /// </remarks>
    [Fact]
    public void AScreenGuiHasASizeWhereverItIs() =>
        Assert.Equal(
            "1920 1022 80 80|1920 1022 80 80|1920 1022 80 80|1920 1022 80 80",
            Layout("""
            local function sized(parent)
                local gui = make("ScreenGui", parent)
                local fill = make("Frame", gui, { Size = UDim2.fromScale(1, 1) })
                local fixed = make("Frame", gui, { Size = UDim2.fromOffset(80, 80) })
                return pair(fill.AbsoluteSize) .. " " .. pair(fixed.AbsoluteSize)
            end
            print(table.concat({ sized(nil), sized(game:GetService("StarterGui")),
                sized(game:GetService("CoreGui")), sized(gethui()) }, "|"))
            """));

    [Fact]
    public void AGuiInTheWorldSaysWhyItHasNoSize()
    {
        Assert.Equal("0 0", Layout("""
            local billboard = make("BillboardGui", playerGui, { Size = UDim2.fromOffset(100, 100) })
            print(pair(make("Frame", billboard, { Size = UDim2.fromScale(1, 1) }).AbsoluteSize))
            """));

        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("3D world"));
    }

    // ----------------------------------------------------------- modifiers

    [Fact]
    public void PaddingShrinksTheSpaceTheChildrenGet() =>
        // Left is 10% of 400, top 20; right 10, bottom none.
        Assert.Equal("140 70 350 280", Layout("""
            make("UIPadding", root, { PaddingLeft = UDim.new(0.1, 0), PaddingTop = UDim.new(0, 20),
                PaddingRight = UDim.new(0, 10) })
            print(box(make("Frame", root, { Size = UDim2.fromScale(1, 1) })))
            """));

    [Fact]
    public void AScaleMultipliesTheObjectAndTheOffsetsInsideIt() =>
        Assert.Equal("100 50 800 600|120 50 500 100", Layout("""
            make("UIScale", root, { Scale = 2 })
            local child = make("Frame", root, {
                Position = UDim2.fromOffset(10, 0), Size = UDim2.new(0.5, 50, 0, 50) })
            print(box(root) .. "|" .. box(child))
            """));

    [Fact]
    public void ASizeConstraintClampsAndItsDefaultDoesNot() =>
        Assert.Equal("400 300|250 300|400 320", Layout("""
            local limit = make("UISizeConstraint", root)
            local plain = pair(root.AbsoluteSize)
            limit.MaxSize = Vector2.new(250, math.huge)
            local clamped = pair(root.AbsoluteSize)
            limit.MaxSize = Vector2.new(math.huge, math.huge)
            limit.MinSize = Vector2.new(0, 320)
            print(plain .. "|" .. clamped .. "|" .. pair(root.AbsoluteSize))
            """));

    [Fact]
    public void ASizeConstraintsUnlimitedDefaultCanBeRead() =>
        Assert.Equal("inf inf", fixture.Single("""
            local limit = Instance.new("UISizeConstraint")
            print(limit.MaxSize.X, limit.MaxSize.Y)
            """));

    [Theory]
    [InlineData("AspectRatio = 1", "300 300")]
    [InlineData("AspectRatio = 2", "400 200")]
    [InlineData("AspectRatio = 1, DominantAxis = Enum.DominantAxis.Height", "300 300")]
    [InlineData("AspectRatio = 0.5, AspectType = Enum.AspectType.ScaleWithParentSize", "400 800")]
    [InlineData("AspectRatio = 0.25, AspectType = Enum.AspectType.ScaleWithParentSize", "255.5 1022")]
    [InlineData("AspectRatio = 3, AspectType = Enum.AspectType.ScaleWithParentSize, DominantAxis = Enum.DominantAxis.Height", "900 300")]
    public void AnAspectRatioIsKeptWithinItsLimit(string properties, string size) =>
        Assert.Equal(size, Layout($$"""
            make("UIAspectRatioConstraint", root, { {{properties}} })
            print(pair(root.AbsoluteSize))
            """));

    // ---------------------------------------------------------- automatic

    [Fact]
    public void AutomaticSizeFitsTheChildrenAndNeverGoesUnderSize() =>
        // Height: the list is 40 + 5 + 40, and the padding 10 + 10. Width stays at Size.
        Assert.Equal("120 105|120 200", Layout("""
            local panel = make("Frame", root, {
                Size = UDim2.fromOffset(120, 0), AutomaticSize = Enum.AutomaticSize.Y })
            make("UIListLayout", panel, { Padding = UDim.new(0, 5) })
            make("UIPadding", panel, { PaddingTop = UDim.new(0, 10), PaddingBottom = UDim.new(0, 10) })
            for i = 1, 2 do make("Frame", panel, { Size = UDim2.new(1, 0, 0, 40) }) end
            local fitted = pair(panel.AbsoluteSize)
            panel.Size = UDim2.fromOffset(120, 200)
            print(fitted .. "|" .. pair(panel.AbsoluteSize))
            """));

    [Fact]
    public void AutomaticSizeNestsAndKeepsTheAnchor() =>
        // The inner frame is 70x30 at 10, 5 in the outer, which is anchored by its centre.
        Assert.Equal("260 182.5 80 35", Layout("""
            local outer = make("Frame", root, { AutomaticSize = Enum.AutomaticSize.XY,
                AnchorPoint = Vector2.new(0.5, 0.5), Position = UDim2.fromScale(0.5, 0.5) })
            local inner = make("Frame", outer, {
                AutomaticSize = Enum.AutomaticSize.XY, Position = UDim2.fromOffset(10, 5) })
            make("Frame", inner, { Size = UDim2.fromOffset(70, 30) })
            print(box(outer))
            """));

    // ---------------------------------------------------------------- text

    /// <summary>
    /// Every letter half as wide as the text is high, wrapped anywhere. The real measurer is
    /// WPF's and in the app; these are about when it is asked, and with what.
    /// </summary>
    private static GuiVector FakeMeasure(GuiText text)
    {
        double size = text.Scaled ? Math.Min(text.MaxSize, text.Area.Height) : text.Size;
        double width = text.Text.Length * size / 2;
        double room = text.Wrapped && text.Area.Width > 0 ? Math.Floor(text.Area.Width / (size / 2)) * size / 2 : width;
        return text.Truncated
            ? new(Math.Min(width, text.Area.Width), size)
            : new(Math.Min(width, room), Math.Ceiling(width / Math.Max(room, 1)) * size);
    }

    private string Measured(string source)
    {
        SetMeasurer(FakeMeasure);

        try
        {
            return string.Join("|", fixture.Output(Setup + """
                local function label(properties)
                    local all = { Text = "12345678", TextSize = 20, Size = UDim2.new() }
                    for key, value in pairs(properties or {}) do all[key] = value end
                    return make("TextLabel", root, all)
                end

                """ + source));
        }
        finally
        {
            SetMeasurer(null);
        }
    }

    private void SetMeasurer(Func<GuiText, GuiVector>? measurer) =>
        fixture.Host.InvokeAsync(env => env.Roblox.TextMeasurer = measurer).GetAwaiter().GetResult();

    [Fact]
    public void AutomaticSizeGrowsToTheText() =>
        Assert.Equal("80 20|40 40|90 25|40 40|200 20|160 40|400 100|1", Measured("""
            local XY, Y = Enum.AutomaticSize.XY, Enum.AutomaticSize.Y
            print(pair(label({ AutomaticSize = XY }).AbsoluteSize))
            print(pair(label({ AutomaticSize = Y, Size = UDim2.fromOffset(40, 0), TextWrapped = true }).AbsoluteSize))
            local padded = label()
            make("UIPadding", padded, { PaddingLeft = UDim.new(0, 10), PaddingTop = UDim.new(0, 5) })
            padded.AutomaticSize = XY
            print(pair(padded.AbsoluteSize))
            -- A limit on the width is where wrapped text wraps.
            local limited = label({ AutomaticSize = XY, TextWrapped = true })
            make("UISizeConstraint", limited, { MaxSize = Vector2.new(40, math.huge) })
            print(pair(limited.AbsoluteSize))
            -- Size is the least it can be, and children count as well.
            print(pair(label({ AutomaticSize = XY, Size = UDim2.fromOffset(200, 0) }).AbsoluteSize))
            local scaled = label({ AutomaticSize = XY })
            make("UIScale", scaled, { Scale = 2 })
            print(pair(scaled.AbsoluteSize))
            -- Documented: with TextScaled as well, the text grows to the largest size there is.
            print(pair(label({ AutomaticSize = XY, TextScaled = true }).AbsoluteSize))
            local list = make("Frame", root, { AutomaticSize = Y })
            make("UIListLayout", list)
            for i = 1, 3 do make("TextLabel", list, { Text = "a", TextSize = 10, AutomaticSize = XY, Size = UDim2.new() }) end
            print(list.AbsoluteSize.Y == 30 and 1 or list.AbsoluteSize.Y)
            """));

    [Fact]
    public void TextBoundsFollowTheTextAndSayWhenTheyChange() =>
        Assert.Equal("80 20 true|20 20|40 60|bounds|80 20|0 0|40 20 false|b & c <b>b</b>", Measured("""
            local text = label({ Size = UDim2.fromOffset(100, 50) })
            print(pair(text.TextBounds), text.TextFits)
            text.Text = "12"
            print(pair(text.TextBounds))
            text.Size, text.TextWrapped, text.Text = UDim2.fromOffset(40, 50), true, "1234567890"
            print(pair(text.TextBounds))
            task.wait()
            text:GetPropertyChangedSignal("TextBounds"):Once(function() print("bounds") end)
            text.TextColor3 = Color3.new()
            task.wait()
            text.Size, text.Text = UDim2.fromOffset(100, 50), "12345678"
            task.wait()
            -- Letters that are not shown yet still take their place.
            text.MaxVisibleGraphemes = 1
            print(pair(text.TextBounds))
            text.Text = ""
            print(pair(text.TextBounds))
            local cut = label({ Size = UDim2.fromOffset(40, 20), TextTruncate = Enum.TextTruncate.AtEnd })
            print(pair(cut.TextBounds), cut.TextFits)
            print(label({ RichText = true, Text = "<b>b</b> &amp; c" }).ContentText, label({ Text = "<b>b</b>" }).ContentText)
            assert(not pcall(function() cut.TextBounds = Vector2.new() end))
            """));

    [Fact]
    public void TextServiceMeasuresTextThatIsNotOnScreen()
    {
        Assert.Equal("80 20|40 40|80 20|20 20", Measured("""
            local service = game:GetService("TextService")
            local huge = Vector2.new(math.huge, math.huge)
            print(pair(service:GetTextSize("12345678", 20, Enum.Font.SourceSans, huge)))
            print(pair(service:GetTextSize("12345678", 20, Enum.Font.SourceSans, Vector2.new(40, 1000))))
            local params = Instance.new("GetTextBoundsParams")
            params.Text, params.Size, params.Font = "12345678", 20, Font.fromEnum(Enum.Font.SourceSansBold)
            print(pair(service:GetTextBoundsAsync(params)))
            params.Text, params.RichText, params.Width = "<b>12</b>", true, 100
            print(pair(service:GetTextBoundsAsync(params)))
            """));

        string errors = Measured("""
            local service = game:GetService("TextService")
            local function fails(...) print(select(2, pcall(...))) end
            fails(service.GetTextSize, service, "a", 20, Enum.KeyCode.A, Vector2.new())
            fails(service.GetTextSize, service, "a", 20, Enum.Font.Code, 5)
            fails(service.GetTextBoundsAsync, service, Instance.new("GetTextBoundsParams"))
            fails(service.GetTextBoundsAsync, service, workspace)
            fails(service.FilterStringAsync, service, "a", 1)
            """);

        foreach (string expected in (string[])["Enum.Font", "Vector2 for frameSize", "Size was not set", "got a Workspace", "Roblox's servers"])
            Assert.Contains(expected, errors);
    }

    [Fact]
    public void WithoutAMeasurerTextSaysItIsNotMeasured()
    {
        Assert.Equal("nil false", Layout("""
            local text = make("TextLabel", root, { Text = "hello", AutomaticSize = Enum.AutomaticSize.X })
            print(text.TextBounds, (pcall(function()
                return game:GetService("TextService"):GetTextSize("a", 20, Enum.Font.Code, Vector2.new())
            end)))
            """));

        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("text is not measured"));
    }

    [Fact]
    public void TooMuchTextToMeasureAtOnceIsLeftOut()
    {
        int measured = 0;
        SetMeasurer(text =>
        {
            Interlocked.Add(ref measured, text.Text.Length);
            return new(1, 1);
        });

        fixture.Output(Setup + """
            for i = 1, 600 do make("TextLabel", root, { Text = string.rep("x", 5000), TextScaled = true }) end
            print(root.AbsoluteSize)
            """);
        SetMeasurer(null);

        Assert.InRange(measured, 1, 1_000_000);
        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("too much text"));
    }

    // --------------------------------------------------------------- lists

    [Fact]
    public void AListStacksInLayoutOrderAndReportsItsContentSize() =>
        // b, a, c by LayoutOrder. Position is ignored inside a layout.
        Assert.Equal("100 90|100 50|100 160|80 150", Layout("""
            local list = make("UIListLayout", root, {
                Padding = UDim.new(0, 10), SortOrder = Enum.SortOrder.LayoutOrder })
            local a = make("Frame", root, { Size = UDim2.fromOffset(50, 60), LayoutOrder = 2,
                Position = UDim2.fromOffset(999, 999) })
            local b = make("Frame", root, { Size = UDim2.fromOffset(80, 30), LayoutOrder = 1 })
            local c = make("Frame", root, { Size = UDim2.fromOffset(50, 40), LayoutOrder = 3 })
            print(table.concat({ pair(a.AbsolutePosition), pair(b.AbsolutePosition),
                pair(c.AbsolutePosition), pair(list.AbsoluteContentSize) }, "|"))
            """));

    [Fact]
    public void AListSortsByNameByDefaultAndSkipsTheInvisible() =>
        Assert.Equal("100 50|100 70|0 40", Layout("""
            local list = make("UIListLayout", root)
            local size = UDim2.fromOffset(0, 20)
            local z = make("Frame", root, { Name = "z", Size = size })
            make("Frame", root, { Name = "m", Size = size, Visible = false })
            local a = make("Frame", root, { Name = "a", Size = size })
            print(table.concat({ pair(a.AbsolutePosition), pair(z.AbsolutePosition),
                pair(list.AbsoluteContentSize) }, "|"))
            """));

    [Fact]
    public void AListAlignsAlongAndAcross() =>
        // Horizontal: 50 + 50 wide in 400, right aligned; each centred in 300.
        Assert.Equal("400 180|450 190", Layout("""
            make("UIListLayout", root, { FillDirection = Enum.FillDirection.Horizontal,
                HorizontalAlignment = Enum.HorizontalAlignment.Right,
                VerticalAlignment = Enum.VerticalAlignment.Center })
            local a = make("Frame", root, { Name = "a", Size = UDim2.fromOffset(50, 40) })
            local b = make("Frame", root, { Name = "b", Size = UDim2.fromOffset(50, 20) })
            print(pair(a.AbsolutePosition) .. "|" .. pair(b.AbsolutePosition))
            """));

    [Fact]
    public void AWrappingListStartsAnotherLine() =>
        Assert.Equal("100 50|270 50|100 100|320 90", Layout("""
            local list = make("UIListLayout", root, { FillDirection = Enum.FillDirection.Horizontal,
                Wraps = true, Padding = UDim.new(0, 20) })
            local at = {}
            for i, height in ipairs({ 30, 20, 40 }) do
                at[i] = make("Frame", root, { Name = tostring(i), Size = UDim2.fromOffset(150, height) })
            end
            print(table.concat({ pair(at[1].AbsolutePosition), pair(at[2].AbsolutePosition),
                pair(at[3].AbsolutePosition), pair(list.AbsoluteContentSize) }, "|"))
            """));

    /// <summary>
    /// UIListLayout's flex and UIFlexItem, every row of it read off a Studio playtest: a
    /// 400-pixel row with 6 pixels of padding, each item's offset and width.
    /// </summary>
    [Fact]
    public void AFlexRowGrowsShrinksAndSpacesAsInStudio() =>
        Assert.Equal(
            """
            fill-uneq: 0+62.6667 68.6667+112.667 187.333+212.667
            fill-over: 0+43.1111 49.1111+86.2222 141.333+258.667
            none-grow: 0+80 86+228 320+80
            between: 0+80 160+80 320+80
            around: 26.6667+80 160+80 293.333+80
            evenly: 30+80 140+80 250+120
            shrink: 0+200 206+0 212+200
            fillmode: 0+50 56+119 181+219
            custom: 0+109.5 115.5+228.5 350+50
            shrink-ratio: 0+100 106+222 334+66
            mix: 0+80 86+228 320+80
            """.ReplaceLineEndings("\n"),
            Layout("""
                local F, M = Enum.UIFlexAlignment, Enum.UIFlexMode
                local function row(name, flex, items)
                    local f = make("Frame", root, { Name = name, Size = UDim2.fromOffset(400, 40) })
                    make("UIListLayout", f, { FillDirection = Enum.FillDirection.Horizontal, SortOrder = Enum.SortOrder.LayoutOrder,
                        Padding = UDim.new(0, 6), HorizontalFlex = flex })
                    local out = {}
                    for i, spec in items do
                        local c = make("Frame", f, { LayoutOrder = i, Size = UDim2.fromOffset(spec[1], 20) })
                        if spec[2] then make("UIFlexItem", c, spec[2]) end
                        table.insert(out, c)
                    end
                    local text = {}
                    for _, c in out do
                        table.insert(text, string.format("%g+%g", c.AbsolutePosition.X - f.AbsolutePosition.X, c.AbsoluteSize.X))
                    end
                    return name .. ": " .. table.concat(text, " ")
                end
                local lines = {
                    row("fill-uneq", F.Fill, { { 50 }, { 100 }, { 200 } }),
                    row("fill-over", F.Fill, { { 50 }, { 100 }, { 300 } }),
                    row("none-grow", F.None, { { 80 }, { 80, { FlexMode = M.Grow } }, { 80 } }),
                    row("between", F.SpaceBetween, { { 80 }, { 80 }, { 80 } }),
                    row("around", F.SpaceAround, { { 80 }, { 80 }, { 80 } }),
                    row("evenly", F.SpaceEvenly, { { 80 }, { 80 }, { 120 } }),
                    row("shrink", F.None, { { 200 }, { 200, { FlexMode = M.Shrink } }, { 200 } }),
                    row("fillmode", F.None, { { 50 }, { 100, { FlexMode = M.Fill } }, { 200, { FlexMode = M.Fill } } }),
                    row("custom", F.None, { { 50, { FlexMode = M.Custom, GrowRatio = 1 } }, { 50, { FlexMode = M.Custom, GrowRatio = 3 } }, { 50 } }),
                    row("shrink-ratio", F.None, { { 100 }, { 300, { FlexMode = M.Custom, ShrinkRatio = 1 } }, { 300, { FlexMode = M.Custom, ShrinkRatio = 3 } } }),
                    row("mix", F.SpaceBetween, { { 80 }, { 80, { FlexMode = M.Grow } }, { 80 } }),
                }
                print(table.concat(lines, "\n"))
                """));

    /// <summary>
    /// The cross axis of a flex row, and wrapped lines that each fill on their own: Studio's
    /// numbers as offset, size and line.
    /// </summary>
    [Fact]
    public void AFlexRowStretchesAcrossAndFillsEachWrappedLine() =>
        Assert.Equal("0,0 80x30|86,0 80x30|172,20 80x10|258,10 80x10 :: 0,0 197x20|203,0 197x20|0,26 247x20|253,26 147x20 :: 400 46", Layout("""
            local function cells(f, sizes)
                local out = {}
                for i, size in sizes do out[i] = make("Frame", f, { LayoutOrder = i, Size = UDim2.fromOffset(size[1], size[2]) }) end
                return out
            end
            local function show(f, list)
                local text = {}
                for _, c in list do
                    table.insert(text, string.format("%g,%g %gx%g", c.AbsolutePosition.X - f.AbsolutePosition.X,
                        c.AbsolutePosition.Y - f.AbsolutePosition.Y, c.AbsoluteSize.X, c.AbsoluteSize.Y))
                end
                return table.concat(text, "|")
            end
            local a = make("Frame", root, { Size = UDim2.fromOffset(400, 40) })
            make("UIListLayout", a, { FillDirection = Enum.FillDirection.Horizontal, SortOrder = Enum.SortOrder.LayoutOrder, Padding = UDim.new(0, 6) })
            local first = cells(a, { { 80, 30 }, { 80, 10 }, { 80, 10 }, { 80, 10 } })
            for i, alignment in { [2] = "Stretch", [3] = "End", [4] = "Center" } do
                make("UIFlexItem", first[i], { ItemLineAlignment = Enum.ItemLineAlignment[alignment] })
            end
            local b = make("Frame", root, { Size = UDim2.fromOffset(400, 40) })
            local list = make("UIListLayout", b, { FillDirection = Enum.FillDirection.Horizontal, SortOrder = Enum.SortOrder.LayoutOrder,
                Padding = UDim.new(0, 6), HorizontalFlex = Enum.UIFlexAlignment.Fill, Wraps = true })
            local second = cells(b, { { 150, 20 }, { 150, 20 }, { 150, 20 }, { 50, 20 } })
            print(show(a, first) .. " :: " .. show(b, second) .. " :: " .. pair(list.AbsoluteContentSize))
            """));

    /// <summary>
    /// UIPageLayout's places and turns, as three 300-pixel pages in a Studio playtest read: the
    /// first page showing, the last before it when Circular, CurrentPage changing at once and
    /// the pages easing there.
    /// </summary>
    [Fact]
    public void APageLayoutShowsOnePageAndTurns() =>
        Assert.Equal(
            "P1 0,300,-300 900 120 | P2 0,300,-300 | P2 -300,0,300 | P1 0,300,-300 | P3 300,-300,0 | P2 -300,0,300 | P1 0,300,600 | 0,310,620 | " +
            "events PageEnter P2, PageLeave P1, PageEnter P3, Stopped P2, PageLeave P3",
            Layout("""
                local frame = make("Frame", root, { Size = UDim2.fromOffset(300, 120), ClipsDescendants = true })
                local layout = make("UIPageLayout", frame, { TweenTime = 0.2, Circular = true })
                local pages = {}
                for i = 1, 3 do pages[i] = make("Frame", frame, { Name = "P" .. i, Size = UDim2.fromScale(1, 1) }) end
                local function at()
                    local t = {}
                    for i = 1, 3 do table.insert(t, string.format("%g", pages[i].AbsolutePosition.X - frame.AbsolutePosition.X)) end
                    return table.concat(t, ",")
                end
                local out, events = {}, {}
                for _, name in { "PageEnter", "PageLeave", "Stopped" } do
                    layout[name]:Connect(function(page) table.insert(events, name .. " " .. page.Name) end)
                end
                table.insert(out, layout.CurrentPage.Name .. " " .. at() .. " " .. pair(layout.AbsoluteContentSize))
                layout:Next()
                table.insert(out, layout.CurrentPage.Name .. " " .. at())
                task.wait(0.4)
                table.insert(out, layout.CurrentPage.Name .. " " .. at())
                local turned = table.concat(events, ", ")
                layout:Next() layout:Next() task.wait(0.4)
                table.insert(out, layout.CurrentPage.Name .. " " .. at())
                layout:Previous() task.wait(0.4)
                table.insert(out, layout.CurrentPage.Name .. " " .. at())
                layout:JumpTo(pages[2]) task.wait(0.4)
                table.insert(out, layout.CurrentPage.Name .. " " .. at())
                layout.Circular = false
                layout:JumpToIndex(0) task.wait(0.4) layout:Previous() task.wait(0.4)
                table.insert(out, layout.CurrentPage.Name .. " " .. at())
                layout.Padding = UDim.new(0, 10)
                table.insert(out, at())
                print(table.concat(out, " | ") .. " | events " .. turned)
                """));

    /// <summary>UITableLayout, as Studio laid out the same two tables.</summary>
    [Fact]
    public void ATableLayoutLinesCellsUpInRowsAndColumns() =>
        Assert.Equal(
            "R1 0,0 208x30: 0,0 50x30 54,0 60x30 118,0 90x30 R2 0,34 208x40: 0,34 50x40 54,34 60x40 118,34 90x40 = 208 74 | " +
            "R1 0,0 300x41.1429: 0,0 73x41.1429 77,0 87.6x41.1429 168.6,0 131.4x41.1429 R2 0,45.1429 300x54.8571: 0,45.1429 73x54.8571 77,45.1429 87.6x54.8571 168.6,45.1429 131.4x54.8571 = 300 100 | " +
            "R1 0,0 60x64: 0,0 60x30 0,34 60x30 R2 64,0 60x64: 64,0 60x30 64,34 60x30 = 124 64",
            Layout("""
                local function tbl(props, spec)
                    local t = make("Frame", root, { Size = UDim2.fromOffset(300, 100) })
                    props.Padding = UDim2.fromOffset(4, 4)
                    local layout = make("UITableLayout", t, props)
                    local parts = {}
                    for r, cells in spec do
                        local row = make("Frame", t, { Name = "R" .. r, Size = UDim2.fromOffset(10, 10) })
                        for c, size in cells do make("Frame", row, { Name = "C" .. c, Size = UDim2.fromOffset(size[1], size[2]) }) end
                    end
                    local function rel(o) return string.format("%g,%g %gx%g", o.AbsolutePosition.X - t.AbsolutePosition.X,
                        o.AbsolutePosition.Y - t.AbsolutePosition.Y, o.AbsoluteSize.X, o.AbsoluteSize.Y) end
                    for r, cells in spec do
                        local row = t["R" .. r]
                        table.insert(parts, "R" .. r .. " " .. rel(row) .. ":")
                        for c = 1, #cells do table.insert(parts, rel(row["C" .. c])) end
                    end
                    return table.concat(parts, " ") .. " = " .. pair(layout.AbsoluteContentSize)
                end
                local cells = { { { 50, 30 }, { 60, 30 }, { 70, 30 } }, { { 50, 30 }, { 60, 20 }, { 90, 40 } } }
                print(table.concat({
                    tbl({}, cells),
                    tbl({ FillEmptySpaceColumns = true, FillEmptySpaceRows = true }, cells),
                    tbl({ MajorAxis = Enum.TableMajorAxis.ColumnMajor }, { { { 50, 30 }, { 60, 30 } }, { { 50, 30 }, { 60, 20 } } }),
                }, " | "))
                """));

    // --------------------------------------------------------------- grids

    private const string FiveCells = """
        local at = {}
        for i = 1, 5 do at[i] = make("Frame", root, { Name = tostring(i) }) end
        local function show(...)
            local out = {}
            for _, i in ipairs({ ... }) do table.insert(out, pair(at[i].AbsolutePosition)) end
            return table.concat(out, "|")
        end

        """;

    [Fact]
    public void AGridFillsARowThenStartsAnother() =>
        // Cells of 100 with 5 between: three fit in 400, not four.
        Assert.Equal("100 50|310 50|100 155|100 100|310 205|3 2", Layout(FiveCells + """
            local grid = make("UIGridLayout", root)
            print(show(1, 3, 4) .. "|" .. pair(at[1].AbsoluteSize) .. "|" ..
                pair(grid.AbsoluteContentSize) .. "|" .. pair(grid.AbsoluteCellCount))
            """));

    [Fact]
    public void AGridHonoursMaxCellsDirectionAndCorner() =>
        // Two to a column, filled from the bottom right.
        Assert.Equal("180 90|180 50|140 90|140 50|100 90", Layout(FiveCells + """
            make("UIGridLayout", root, { CellSize = UDim2.fromOffset(40, 40), CellPadding = UDim2.new(),
                FillDirection = Enum.FillDirection.Vertical, FillDirectionMaxCells = 2,
                StartCorner = Enum.StartCorner.BottomRight })
            print(show(1, 2, 3, 4, 5))
            """));

    [Fact]
    public void ACentredGridCentresItsShortLineToo() =>
        // 300 wide in 400, so it starts at 150; the last two take 200 of that.
        Assert.Equal("150 50|200 150|300 150", Layout(FiveCells + """
            make("UIGridLayout", root, { CellPadding = UDim2.new(), FillDirectionMaxCells = 3,
                HorizontalAlignment = Enum.HorizontalAlignment.Center })
            print(show(1, 4, 5))
            """));

    [Fact]
    public void ThirdsFitThreeToARow() =>
        Assert.Equal("3 2", Layout(FiveCells + """
            local grid = make("UIGridLayout", root, {
                CellSize = UDim2.new(1 / 3, 0, 0, 10), CellPadding = UDim2.new() })
            print(pair(grid.AbsoluteCellCount))
            """));

    // ----------------------------------------------------------- scrolling

    [Fact]
    public void AScrollingFramesChildrenMoveWithTheCanvas() =>
        // CanvasPosition is held to the end of the canvas: 600 - 100.
        Assert.Equal("188 100|200 600|100 -450|200 300", Layout("""
            local scroll = make("ScrollingFrame", root, { Size = UDim2.fromOffset(200, 100),
                CanvasSize = UDim2.fromOffset(0, 600), CanvasPosition = Vector2.new(0, 9999) })
            local child = make("Frame", scroll, { Size = UDim2.fromScale(1, 0.5) })
            print(table.concat({ pair(scroll.AbsoluteWindowSize), pair(scroll.AbsoluteCanvasSize),
                pair(child.AbsolutePosition), pair(child.AbsoluteSize) }, "|"))
            """));

    [Fact]
    public void AutomaticCanvasSizeFollowsTheContent() =>
        // Inset by the bar, so the canvas is 12 narrower once it is needed.
        Assert.Equal("188 250|188 50", Layout("""
            local scroll = make("ScrollingFrame", root, { Size = UDim2.fromOffset(200, 100),
                CanvasSize = UDim2.new(), AutomaticCanvasSize = Enum.AutomaticSize.Y,
                VerticalScrollBarInset = Enum.ScrollBarInset.ScrollBar })
            make("UIListLayout", scroll)
            local item
            for i = 1, 5 do item = make("Frame", scroll, { Size = UDim2.new(1, 0, 0, 50) }) end
            print(pair(scroll.AbsoluteCanvasSize) .. "|" .. pair(item.AbsoluteSize))
            """));

    // ------------------------------------------------------------- changes

    /// <summary>
    /// Each read lays out again, so a write is visible at once. The third number is the
    /// child of a root taken off screen: it is 100 rather than 0 because a detached object
    /// is still sized, which <see cref="GuiOffScreenIsStillSized"/> measures.
    /// </summary>
    [Fact]
    public void AReadAfterAWriteSeesTheWrite() =>
        Assert.Equal("400 100 100 400", Layout("""
            local child = make("Frame", root, { Size = UDim2.fromScale(1, 1) })
            local function width() return child.AbsoluteSize.X end
            local out = { width() }
            root.Size = UDim2.fromOffset(100, 100); table.insert(out, width())
            root.Parent = nil; table.insert(out, width())
            root.Size = UDim2.fromOffset(400, 100); root.Parent = screen; table.insert(out, width())
            print(table.concat(out, " "))
            """));

    [Fact]
    public void RenamingAnItemMovesItInAListSortedByName() =>
        Assert.Equal("50 70", Layout("""
            make("UIListLayout", root)
            local a = make("Frame", root, { Name = "a", Size = UDim2.fromOffset(20, 20) })
            make("Frame", root, { Name = "b", Size = UDim2.fromOffset(20, 20) })
            local before = a.AbsolutePosition.Y
            a.Name = "c"
            print(before, a.AbsolutePosition.Y)
            """));

    [Fact]
    public void ACloneIsLaidOutByItsOwnProperties() =>
        Assert.Equal("40 90", Layout("""
            local a = make("Frame", root, { Size = UDim2.fromOffset(40, 10) })
            local _ = a.AbsoluteSize
            local b = a:Clone()
            b.Parent = root
            b.Size = UDim2.fromOffset(90, 10)
            print(a.AbsoluteSize.X, b.AbsoluteSize.X)
            """));

    [Fact]
    public void TheChangeSignalsFireAndAHandlersOwnResizeIsLaidOutToo() =>
        // The usual idiom: size the canvas from the list, then react to that.
        Assert.Equal(["content 60", "panel 60"], fixture.Output(Setup + """
            local list = make("UIListLayout", root)
            local panel = make("Frame", screen)
            list:GetPropertyChangedSignal("AbsoluteContentSize"):Connect(function()
                print("content", list.AbsoluteContentSize.Y)
                panel.Size = UDim2.fromOffset(10, list.AbsoluteContentSize.Y)
            end)
            panel:GetPropertyChangedSignal("AbsoluteSize"):Connect(function()
                print("panel", panel.AbsoluteSize.Y)
            end)
            for i = 1, 3 do make("Frame", root, { Size = UDim2.fromOffset(20, 20) }) end
            """));

    [Fact]
    public void AWriteThatMovesNothingFiresNothing() =>
        Assert.Equal(["done"], fixture.Output(Setup + """
            local _ = root.AbsoluteSize
            task.wait()
            root:GetPropertyChangedSignal("AbsoluteSize"):Connect(function() print("fired") end)
            root.BackgroundTransparency = 0.5
            root.Position = UDim2.fromOffset(1, 1)
            task.wait(0.05)
            print("done")
            """));

    [Fact]
    public void ATweenedSizeIsSeenAsItMoves() =>
        Assert.Equal("true 200", Layout("""
            local child = make("Frame", root, { Size = UDim2.fromScale(1, 1) })
            local steps = 0
            child:GetPropertyChangedSignal("AbsoluteSize"):Connect(function() steps += 1 end)
            local tween = game:GetService("TweenService"):Create(
                root, TweenInfo.new(0.2), { Size = UDim2.fromOffset(200, 300) })
            tween:Play()
            tween.Completed:Wait()
            print(steps > 2, child.AbsoluteSize.X)
            """));

    [Theory]
    [InlineData("""Instance.new("Frame").AbsoluteSize = Vector2.new(1, 1)""", "AbsoluteSize")]
    [InlineData("""Instance.new("UIListLayout").AbsoluteContentSize = Vector2.new(1, 1)""", "AbsoluteContentSize")]
    [InlineData("workspace.CurrentCamera.ViewportSize = Vector2.new(1, 1)", "ViewportSize")]
    public void TheAnswersCannotBeAssigned(string source, string property) =>
        Assert.Contains($"{property} is a read-only property", fixture.Error(source));

    // -------------------------------------------------------------- limits

    [Fact]
    public void AGuiNestedPastTheLimitIsCutOffAndSaysSo()
    {
        Assert.Equal("10 0", Layout("""
            local current, middle = root, nil
            for i = 1, 400 do
                current = make("Frame", current, { Size = UDim2.fromOffset(10, 10) })
                if i == 100 then middle = current end
            end
            print(middle.AbsoluteSize.X, current.AbsoluteSize.X)
            """));

        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("deep are not laid out"));
    }

    [Fact]
    public void AutomaticSizesNestedToExplodeStopAtABudget()
    {
        // Each level offers the next two different sizes, so the work doubles per level.
        Layout("""
            local current = root
            for i = 1, 60 do
                current = make("Frame", current, {
                    Size = UDim2.new(0.5, 1, 0.5, 1), AutomaticSize = Enum.AutomaticSize.XY })
                make("Frame", current, { Size = UDim2.new(1.5, 3, 1.5, 3) })
            end
            print(root.AbsoluteSize.X)
            """);

        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("too many automatically sized"));
    }

    [Fact]
    public void NumbersThatAreNotNumbersDoNotTakeItDown() =>
        Assert.Equal("ok", Layout("""
            local nan, inf = 0 / 0, math.huge
            make("UIGridLayout", root, { CellSize = UDim2.new(nan, 0, inf, 0) })
            root.Size = UDim2.new(nan, inf, inf, -inf)
            make("UIAspectRatioConstraint", root, { AspectRatio = nan })
            local scroll = make("ScrollingFrame", root, { CanvasPosition = Vector2.new(nan, inf) })
            make("Frame", scroll, { Size = "wrong", Position = 5, LayoutOrder = nan })
            local _ = scroll.AbsoluteSize
            print("ok")
            """));

    /// <summary>
    /// GUI that is not on screen at all. Unlike the rest of this file, every number here
    /// was read off a real client rather than worked out from the documented rules - the
    /// emulator used to answer 0 for all of them, on the reasoning that an unparented GUI
    /// is not shown, and an anti-tamper payload reads exactly these.
    /// </summary>
    [Fact]
    public void GuiOffScreenIsStillSized() =>
        Assert.Equal("ok", Layout("""
            local bad = {}
            local function check(name, got, want)
                if got ~= want then table.insert(bad, name .. ": " .. got .. " wanted " .. want) end
            end

            local a = make("Frame", nil, { Size = UDim2.fromOffset(300, 150) })
            make("UISizeConstraint", a, { MinSize = Vector2.new(50, 50), MaxSize = Vector2.new(200, 120) })
            make("UIAspectRatioConstraint", a, { AspectRatio = 2,
                AspectType = Enum.AspectType.FitWithinMaxSize, DominantAxis = Enum.DominantAxis.Width })
            check("size and aspect", box(a), "0 0 200 100")

            local b = make("Frame", nil, { Size = UDim2.fromOffset(220, 220) })
            make("UIAspectRatioConstraint", b, { AspectRatio = 2.3333333333333335 })
            check("aspect 2.33", box(b), "0 0 220 94.2857")

            local c = make("Frame", nil, { Size = UDim2.fromOffset(300, 300) })
            make("UIAspectRatioConstraint", c, { AspectRatio = 1.7777777777777777 })
            check("aspect 1.78", box(c), "0 0 300 168.75")

            local d = make("Frame", nil, { Size = UDim2.fromOffset(300, 300) })
            make("UISizeConstraint", d, { MaxSize = Vector2.new(200, 120) })
            check("max size", box(d), "0 0 200 120")

            -- A detached root sits at the origin whatever its Position and AnchorPoint
            -- say, and its children position from there as usual.
            local e = make("Frame", nil, { Size = UDim2.fromOffset(300, 150),
                Position = UDim2.new(0.5, 40, 0.25, 20), AnchorPoint = Vector2.new(0.5, 1) })
            check("root ignores its position", box(e), "0 0 300 150")
            check("child does not", box(make("Frame", e,
                { Size = UDim2.fromOffset(100, 50), Position = UDim2.fromOffset(25, 35) })), "25 35 100 50")

            check("scale against nothing",
                box(make("Frame", nil, { Size = UDim2.fromScale(0.5, 0.5) })), "0 0 0 0")

            check("under a Folder", box(make("Frame", Instance.new("Folder"),
                { Size = UDim2.fromOffset(300, 150) })), "0 0 300 150")

            local f = make("Frame", nil, { Size = UDim2.fromOffset(0, 0), AutomaticSize = Enum.AutomaticSize.XY })
            make("Frame", f, { Size = UDim2.fromOffset(70, 30) })
            check("automatic size", box(f), "0 0 70 30")

            local g = make("Frame", nil, { Size = UDim2.fromOffset(200, 200) })
            make("UIListLayout", g, { Padding = UDim.new(0, 5) })
            local one = make("Frame", g, { Size = UDim2.fromOffset(50, 20) })
            local two = make("Frame", g, { Size = UDim2.fromOffset(50, 20) })
            check("list", pair(one.AbsolutePosition) .. " / " .. pair(two.AbsolutePosition), "0 0 / 0 25")

            -- An unparented ScreenGui still reports the viewport, so its children fill it.
            local screenless = make("ScreenGui", nil)
            check("detached ScreenGui",
                box(make("Frame", screenless, { Size = UDim2.fromScale(1, 1) })), "0 0 1920 1022")

            print(#bad == 0 and "ok" or table.concat(bad, " | "))
            """));

    [Fact]
    public void BuildingAndMeasuringALargeListStaysQuick()
    {
        // Every read follows a write, so every read lays the whole list out again.
        ScriptResult result = fixture.Run(Setup + """
            make("UIListLayout", root)
            for i = 1, 1000 do
                local _ = make("TextLabel", root, { Size = UDim2.new(1, 0, 0, 20) }).AbsoluteSize
            end
            """);

        Assert.Equal(ScriptOutcome.Completed, result.Outcome);
        Assert.True(result.ElapsedSeconds < 5, $"took {result.ElapsedSeconds:F1}s");
    }
}
