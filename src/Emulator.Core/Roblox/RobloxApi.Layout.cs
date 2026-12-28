using System.Text.Json;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// The layout properties - <c>AbsolutePosition</c>, <c>AbsoluteSize</c>,
/// <c>AbsoluteContentSize</c> and the rest - and the reading of the instance tree that
/// <see cref="GuiLayout"/> computes them from.
/// </summary>
/// <remarks>
/// Worked out when something asks, or at the next frame boundary if nothing does, which is
/// when Roblox raises <c>Changed</c> for them. Either way only if something that affects a
/// layout was written since the last time.
/// <para>
/// There is no window behind this. The screen is <see cref="ScreenSize"/>, always.
/// </para>
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>The emulated screen, as <c>Camera.ViewportSize</c> reports it.</summary>
    internal static readonly GuiVector ScreenSize = new(1920, 1080);

    /// <summary>
    /// The height of Roblox's top bar, which <c>GuiService:GetGuiInset</c> returns.
    /// </summary>
    /// <remarks>
    /// Roblox's reference gives no number. 58 is what developers report the call returning
    /// since the top bar was redesigned; it was 36 before.
    /// </remarks>
    internal const double TopBarHeight = 58;

    /// <summary>
    /// How deep a GUI is followed. The layout recurses, and running out of stack would take
    /// the process down rather than raise an error.
    /// </summary>
    private const int MaxGuiDepth = 200;

    /// <summary>
    /// How many GUI roots off screen are sized before the rest are reported as a gap.
    /// </summary>
    private const int MaxDetachedGuiRoots = 200;

    /// <summary>Every property <see cref="BuildNode"/> reads. Writing any other moves nothing.</summary>
    private static readonly HashSet<string> LayoutInputs = new(StringComparer.Ordinal)
    {
        "Position", "Size", "AnchorPoint", "Visible", "LayoutOrder", "Rotation", "SizeConstraint", "AutomaticSize",
        "CanvasSize", "CanvasPosition", "AutomaticCanvasSize", "ScrollBarThickness", "ScrollingDirection",
        "VerticalScrollBarInset", "HorizontalScrollBarInset",
        "FillDirection", "HorizontalAlignment", "VerticalAlignment", "SortOrder", "Padding", "Wraps",
        "HorizontalFlex", "VerticalFlex", "CellSize", "CellPadding", "FillDirectionMaxCells", "StartCorner",
        "PaddingLeft", "PaddingRight", "PaddingTop", "PaddingBottom",
        "Scale", "MinSize", "MaxSize", "AspectRatio", "AspectType", "DominantAxis",
        "ScreenInsets", "IgnoreGuiInset",
        "Text", "PlaceholderText", "TextSize", "Font", "FontFace", "TextWrapped", "TextScaled", "TextTruncate",
        "RichText", "LineHeight", "MinTextSize", "MaxTextSize",
        "ItemLineAlignment", "FlexMode", "GrowRatio", "ShrinkRatio", "HorizontalPadding", "VerticalPadding",
        "Circular", "FillEmptySpaceColumns", "FillEmptySpaceRows", "MajorAxis",
    };

    private static readonly HashSet<string> GuiServiceMethods = new(StringComparer.Ordinal)
    {
        "AddSelectionParent", "AddSelectionTuple", "CloseInspectMenu", "DismissNotification", "GetEmotesMenuOpen",
        "GetGameplayPausedNotificationEnabled", "GetInspectMenuEnabled",
        "InspectPlayerFromHumanoidDescription", "InspectPlayerFromUserId", "IsTenFootInterface",
        "RemoveSelectionGroup", "Select", "SendNotification", "SetEmotesMenuOpen",
        "SetGameplayPausedNotificationEnabled", "SetInspectMenuEnabled",
    };

    private readonly Dictionary<RobloxInstance, GuiNode> _guiNodes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, string> _layoutGaps = new(StringComparer.Ordinal);
    private Dictionary<RobloxInstance, GuiRect> _guiRects = new(ReferenceEqualityComparer.Instance);
    private bool _layoutStale = true;
    private long _layoutShape = -1;

    private void InvalidateLayout(RobloxInstance instance, string property)
    {
        if (!LayoutInputs.Contains(property))
            return;

        _guiNodes.Remove(instance);
        _layoutStale = true;
    }

    private void ConfigureGuiService(RobloxInstance guiService)
    {
        CustomMethod(guiService, "GetGuiInset", lua =>
        {
            CallConstructor(lua, "Vector2", "new", [0, TopBarHeight]);
            CallConstructor(lua, "Vector2", "new", [0, 0]);
            return 2;
        });

        // This used to refuse with "it reads or drives Roblox's own interface, and this
        // emulator has none", which stopped being true: there is a screen, it has a size,
        // and GetGuiInset above already answers for the top bar. The refusal outlived its
        // reason, the way Drawing's did.
        CustomMethod(guiService, "GetInsetArea", lua =>
        {
            (string? enumType, string? insets) = ReadEnumItem(lua, 2);

            if (enumType != "ScreenInsets")
                throw new LuauArgumentException(1, "Enum.ScreenInsets", lua.TypeName(2));

            // Only the top bar is in the way here. A desktop screen has no notch, so the
            // device's safe area is the whole of it, and that is what makes
            // DeviceSafeInsets and None the same answer rather than an oversight.
            double top = insets is "CoreUISafeInsets" or "TopbarSafeInsets" ? TopBarHeight : 0;

            CallConstructor(lua, "Rect", "new", [0, top, ScreenSize.X, ScreenSize.Y]);
            return 1;
        });
    }

    // ------------------------------------------------------------- answers

    private static bool IsComputedByLayout(RobloxInstance self, string key) => key switch
    {
        "AbsolutePosition" or "AbsoluteSize" or "AbsoluteRotation" => self.IsA("GuiBase2d"),
        "AbsoluteContentSize" => self.IsA("UIGridStyleLayout"),
        "AbsoluteCellSize" or "AbsoluteCellCount" => self.IsA("UIGridLayout"),
        "AbsoluteCanvasSize" or "AbsoluteWindowSize" => self.IsA("ScrollingFrame"),
        "TextBounds" or "TextFits" or "ContentText" => HasText(self),
        "ViewportSize" => self.IsA("Camera"),
        _ => false,
    };

    /// <summary>Pushes a property the layout answers, or returns false if it is not one.</summary>
    private bool PushLayoutProperty(Lua L, RobloxInstance self, string key)
    {
        // The rectangle the top bar occupies, which has to agree with what GetGuiInset
        // says about it or a script measuring both finds the screen contradicting itself.
        if (key == "TopbarInset" && self.IsA("GuiService"))
        {
            CallConstructor(L, "Rect", "new", [0, 0, ScreenSize.X, TopBarHeight]);
            return true;
        }

        // A second view of ScreenInsets, with no default of its own in the database.
        if (key == "IgnoreGuiInset" && self.IsA("ScreenGui") && !self.Properties.ContainsKey(key))
        {
            L.PushBoolean(ReadEnum(L, self, "ScreenInsets") != "CoreUISafeInsets");
            return true;
        }

        if (!IsComputedByLayout(self, key))
            return false;

        if (key == "ViewportSize")
        {
            CallConstructor(L, "Vector2", "new", [ScreenSize.X, ScreenSize.Y]);
            return true;
        }

        if (key == "ContentText")
        {
            string text = ReadString(self, "Text");
            L.PushString(ReadBoolean(self, "RichText", false) ? GuiRichText.Parse(text).Text : text);
            return true;
        }

        UpdateLayout(L);
        ReportLayoutGaps(self);

        // Nil rather than a size of nothing. The console has the reason.
        if (key is "TextBounds" or "TextFits" && _textMeasurer is null)
        {
            _context.NoteApproximated($"{self.ClassName}.{key}", NoMeasurer);
            return false;
        }

        GuiRect rect = _guiRects.GetValueOrDefault(self, GuiRect.Empty);

        if (key == "TextFits")
        {
            L.PushBoolean(!rect.TextOverflows);
            return true;
        }

        if (key == "AbsoluteRotation")
        {
            L.PushNumber(rect.Rotation);
            return true;
        }

        GuiVector value = key switch
        {
            "AbsolutePosition" => rect.Position,
            "AbsoluteSize" => rect.Size,
            "AbsoluteContentSize" or "AbsoluteCanvasSize" => rect.Content,
            "AbsoluteCellSize" or "AbsoluteWindowSize" => rect.Inner,
            "TextBounds" => rect.TextBounds,
            _ => rect.Count,
        };

        CallConstructor(L, "Vector2", "new", [value.X, value.Y]);
        return true;
    }

    /// <summary>
    /// Says what the numbers leave out. Only once a script reads one: a gap in a layout
    /// nobody measured is not worth a line in the console.
    /// </summary>
    private void ReportLayoutGaps(RobloxInstance self)
    {
        foreach ((string api, string explanation) in _layoutGaps)
            _context.NoteApproximated(api, explanation);

        if (_guiRects.ContainsKey(self))
            return;

        for (RobloxInstance? ancestor = self; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.IsA("LayerCollector") && !ancestor.IsA("ScreenGui"))
            {
                _context.NoteApproximated(
                    ancestor.ClassName,
                    "its contents are not laid out, so their absolute sizes read as zero: its size on " +
                    "screen comes from the 3D world, which this emulator does not have");
                return;
            }
        }
    }

    // -------------------------------------------------------------- update

    /// <summary>
    /// Lays the GUIs out again if anything that affects them has changed, queueing
    /// <c>Changed</c> for every answer that is now different.
    /// </summary>
    /// <returns>True if it queued anything.</returns>
    private bool UpdateLayout(Lua L)
    {
        long shape = RobloxInstance.ShapeVersion;

        if (!_layoutStale && shape == _layoutShape)
            return false;

        _layoutStale = false;
        _layoutShape = shape;
        _layoutGaps.Clear();

        _textBudget = MaxTextMeasured;
        var layout = new GuiLayout(MeasureText);

        // The two places a ScreenGui is shown from. StarterGui is a template that Roblox
        // copies into PlayerGui, and an unparented GUI is not on screen.
        ArrangeScreenGuis(L, layout, _localPlayer.FindFirstChildOfClass("PlayerGui"));
        ArrangeScreenGuis(L, layout, DataModel.FindFirstChildOfClass("CoreGui"));
        ArrangeDetachedGuis(L, layout);

        if (layout.GaveUp)
        {
            _layoutGaps["GuiObject.AutomaticSize"] =
                "too many automatically sized objects are nested inside one another, so some were left at their Size";
        }

        Dictionary<RobloxInstance, GuiRect> previous = _guiRects;
        _guiRects = layout.Rects;

        bool changed = false;

        foreach ((RobloxInstance instance, GuiRect now) in _guiRects)
        {
            if (instance.Signals.Count == 0)
                continue;

            GuiRect before = previous.GetValueOrDefault(instance, GuiRect.Empty);

            if (now == before)
                continue;

            changed = true;
            RaiseLayoutChanges(instance, before, now);
        }

        return changed;
    }

    private static void RaiseLayoutChanges(RobloxInstance instance, GuiRect before, GuiRect now)
    {
        bool scrolls = instance.IsA("ScrollingFrame");

        if (now.Position != before.Position)
            instance.RaiseChanged("AbsolutePosition");

        if (now.Size != before.Size)
            instance.RaiseChanged("AbsoluteSize");

        if (now.Rotation != before.Rotation)
            instance.RaiseChanged("AbsoluteRotation");

        if (now.Content != before.Content)
            instance.RaiseChanged(scrolls ? "AbsoluteCanvasSize" : "AbsoluteContentSize");

        if (now.Inner != before.Inner)
            instance.RaiseChanged(scrolls ? "AbsoluteWindowSize" : "AbsoluteCellSize");

        if (now.Count != before.Count)
            instance.RaiseChanged("AbsoluteCellCount");

        if (now.TextBounds != before.TextBounds)
            instance.RaiseChanged("TextBounds");

        if (now.TextOverflows != before.TextOverflows)
            instance.RaiseChanged("TextFits");
    }

    private void ArrangeScreenGuis(Lua L, GuiLayout layout, RobloxInstance? container)
    {
        if (container is null)
            return;

        foreach (RobloxInstance screen in container.GetDescendants())
        {
            if (screen.IsA("ScreenGui"))
                ArrangeScreenGui(L, layout, screen);
        }
    }

    private void ArrangeScreenGui(Lua L, GuiLayout layout, RobloxInstance screen)
    {
        string insets = ReadEnum(L, screen, "ScreenInsets");

        if (insets == "CoreUISafeInsets" && ReadBoolean(screen, "IgnoreGuiInset", false))
            insets = "DeviceSafeInsets";

        // Positions are measured from under the top bar, so a GUI that ignores the inset
        // starts above zero.
        (GuiVector position, GuiVector size) = insets switch
        {
            "CoreUISafeInsets" => (default, ScreenSize - new GuiVector(0, TopBarHeight)),
            "TopbarSafeInsets" => (new GuiVector(0, -TopBarHeight), new GuiVector(ScreenSize.X, TopBarHeight)),
            _ => (new GuiVector(0, -TopBarHeight), ScreenSize),
        };

        if (insets == "TopbarSafeInsets")
        {
            _layoutGaps["ScreenGui.ScreenInsets"] =
                "TopbarSafeInsets is given the whole top bar; Roblox leaves out the part its own buttons cover";
        }

        layout.ArrangeRoot(BuildNode(L, screen, GuiKind.Other, 0), position, size);
    }

    /// <summary>
    /// Arranges the GUI that is not on screen at all.
    /// </summary>
    /// <remarks>
    /// This used to be left out on the reasoning that an unparented GUI is not shown, and
    /// the reasoning was wrong: a real client sizes it anyway. Measured, with no parent at
    /// all and under a Folder alike - a 300x150 Frame with a UISizeConstraint of 200x120
    /// and a 2:1 UIAspectRatioConstraint answers 200x100 off screen exactly as it would on
    /// it, and its children scale against that. An anti-tamper payload builds four such
    /// frames, reads <c>AbsoluteSize</c> from each and mixes the numbers into a key, so
    /// answering 0 was a fingerprint rather than an omission.
    ///
    /// Two things are measured rather than assumed. A detached root's own
    /// <c>AbsolutePosition</c> is 0, whatever its <c>Position</c> and <c>AnchorPoint</c>
    /// say, while its children position normally from there - so the root is arranged at
    /// the origin and only its size is measured. And an unparented <c>ScreenGui</c> still
    /// reports the viewport's size, so it goes through the same path as one on screen.
    ///
    /// The scan is over every instance the VM has seen, which is why it is bounded and why
    /// it runs only when the layout is recomputed. A GuiBase2d that is neither a ScreenGui
    /// nor a GuiObject - a detached SurfaceGui, whose size a real client takes from its
    /// adornee - is left alone and reported rather than guessed at.
    /// </remarks>
    private void ArrangeDetachedGuis(Lua L, GuiLayout layout)
    {
        int arranged = 0;

        foreach (RobloxInstance instance in _bridge.KnownInstances)
        {
            if (instance.IsDestroyed || !instance.IsA("GuiBase2d"))
                continue;

            if (instance.Parent is { } parent && parent.IsA("GuiBase2d"))
                continue;

            // Already placed by ArrangeScreenGuis, which runs first.
            if (layout.Rects.ContainsKey(instance))
                continue;

            if (++arranged > MaxDetachedGuiRoots)
            {
                _layoutGaps["GuiObject.AbsoluteSize"] =
                    $"more than {MaxDetachedGuiRoots} GUI objects are off screen, so the rest were left unsized";
                return;
            }

            if (instance.IsA("ScreenGui"))
                ArrangeScreenGui(L, layout, instance);
            else if (instance.IsA("GuiObject"))
                layout.ArrangeDetached(BuildNode(L, instance, KindOf(instance), 0));
            else
                _layoutGaps[$"{instance.ClassName}.AbsoluteSize"] = "an off-screen one of these is not sized";
        }
    }

    // ----------------------------------------------------------- the nodes

    private static GuiKind KindOf(RobloxInstance instance) => instance.ClassName switch
    {
        "Frame" or "TextLabel" or "TextButton" or "TextBox" or "ImageLabel" or "ImageButton" => GuiKind.Object,
        "ScrollingFrame" => GuiKind.ScrollingFrame,
        "UIListLayout" => GuiKind.ListLayout,
        "UIGridLayout" => GuiKind.GridLayout,
        "UIPadding" => GuiKind.Padding,
        "UIScale" => GuiKind.Scale,
        "UISizeConstraint" => GuiKind.SizeConstraint,
        "UIAspectRatioConstraint" => GuiKind.AspectRatioConstraint,
        "UITextSizeConstraint" => GuiKind.TextSizeConstraint,
        "UIPageLayout" => GuiKind.PageLayout,
        "UITableLayout" => GuiKind.TableLayout,
        "UIFlexItem" => GuiKind.FlexItem,
        _ => instance.IsA("GuiObject") ? GuiKind.Object : GuiKind.Other,
    };

    /// <summary>
    /// The node for an instance and everything under it. The properties are read out of Luau
    /// once and kept until one of them is written; the children are gathered afresh.
    /// </summary>
    private GuiNode BuildNode(Lua L, RobloxInstance instance, GuiKind kind, int depth)
    {
        if (!_guiNodes.TryGetValue(instance, out GuiNode? node))
        {
            node = ReadNode(L, instance, kind);
            _guiNodes[instance] = node;
        }

        // The engine's, not a property, so it is read afresh: it moves during a turn.
        if (kind == GuiKind.PageLayout)
            node.PagePosition = PagePosition(L, instance);

        node.Children.Clear();
        node.Measured.Clear();
        NoteGaps(L, node);

        if (depth == MaxGuiDepth)
        {
            _layoutGaps["GuiObject.AbsoluteSize"] = $"objects nested more than {MaxGuiDepth} deep are not laid out";
            return node;
        }

        foreach (RobloxInstance child in instance.Children)
        {
            // Another ScreenGui in here is laid out against the screen, on its own.
            if (!child.IsA("LayerCollector"))
                node.Children.Add(BuildNode(L, child, KindOf(child), depth + 1));
        }

        return node;
    }

    private void NoteGaps(Lua L, GuiNode node)
    {
        RobloxInstance instance = node.Instance;

        if (node.Kind == GuiKind.ListLayout &&
            (instance.Properties.ContainsKey("HorizontalPadding") || instance.Properties.ContainsKey("VerticalPadding")))
        {
            _layoutGaps["UIListLayout.HorizontalPadding"] =
                "HorizontalPadding and VerticalPadding are not implemented, so Padding is used between lines as well";
        }

        if (node.Kind == GuiKind.PageLayout && ReadBoolean(instance, "ScrollWheelInputEnabled", true))
        {
            _layoutGaps["UIPageLayout input"] =
                "the wheel, touch and gamepad do not turn pages; Next, Previous and JumpTo do";
        }

        if (node.Text is not null && (node.AutomaticX || node.AutomaticY) && _textMeasurer is null)
            _layoutGaps[$"{instance.ClassName}.AutomaticSize"] = NoMeasurer;

        if (node.Text?.Text.Length == MaxTextLength)
            _layoutGaps[$"{instance.ClassName}.TextBounds"] = $"only the first {MaxTextLength:N0} characters are measured";
    }

    private GuiNode ReadNode(Lua L, RobloxInstance instance, GuiKind kind)
    {
        var node = new GuiNode(instance, kind);

        if (node.IsObject)
        {
            node.Position = ReadDim2(L, instance, "Position");
            node.Size = ReadDim2(L, instance, "Size");
            node.AnchorPoint = ReadVector(L, instance, "AnchorPoint");
            node.Visible = ReadBoolean(instance, "Visible", true);
            node.LayoutOrder = ReadNumber(instance, "LayoutOrder");
            node.Rotation = ReadNumber(instance, "Rotation");
            node.SizeConstraint = ReadEnum(L, instance, "SizeConstraint");
            (node.AutomaticX, node.AutomaticY) = ReadAxes(L, instance, "AutomaticSize");
        }

        if (HasText(instance))
            node.Text = ReadWholeText(L, instance);

        switch (kind)
        {
            case GuiKind.TextSizeConstraint:
                node.MinTextSize = Math.Clamp(ReadNumber(instance, "MinTextSize"), 1, 100);
                node.MaxTextSize = Math.Clamp(ReadNumber(instance, "MaxTextSize"), node.MinTextSize, 100);
                break;

            case GuiKind.ScrollingFrame:
                node.CanvasSize = ReadDim2(L, instance, "CanvasSize");
                node.CanvasPosition = ReadVector(L, instance, "CanvasPosition");
                (node.AutomaticCanvasX, node.AutomaticCanvasY) = ReadAxes(L, instance, "AutomaticCanvasSize");
                node.ScrollBarThickness = ReadNumber(instance, "ScrollBarThickness");
                node.ScrollingDirection = ReadEnum(L, instance, "ScrollingDirection");
                node.VerticalScrollBarInset = ReadEnum(L, instance, "VerticalScrollBarInset");
                node.HorizontalScrollBarInset = ReadEnum(L, instance, "HorizontalScrollBarInset");
                break;

            case GuiKind.FlexItem:
                node.FlexMode = ReadEnum(L, instance, "FlexMode");
                node.GrowRatio = ReadNumber(instance, "GrowRatio");
                node.ShrinkRatio = ReadNumber(instance, "ShrinkRatio");
                node.ItemLineAlignment = ReadEnum(L, instance, "ItemLineAlignment");
                break;

            case GuiKind.PageLayout or GuiKind.TableLayout:
                node.Horizontal = kind == GuiKind.TableLayout || ReadEnum(L, instance, "FillDirection") == "Horizontal";
                node.SortByLayoutOrder = ReadEnum(L, instance, "SortOrder") == "LayoutOrder";
                node.HorizontalAlignment = ReadEnum(L, instance, "HorizontalAlignment");
                node.VerticalAlignment = ReadEnum(L, instance, "VerticalAlignment");

                if (kind == GuiKind.PageLayout)
                {
                    node.Padding = ReadDim(L, instance, "Padding");
                    node.Circular = ReadBoolean(instance, "Circular", false);
                }
                else
                {
                    node.TablePadding = ReadDim2(L, instance, "Padding");
                    node.FillColumns = ReadBoolean(instance, "FillEmptySpaceColumns", false);
                    node.FillRows = ReadBoolean(instance, "FillEmptySpaceRows", false);
                    node.ColumnMajor = ReadEnum(L, instance, "MajorAxis") == "ColumnMajor";
                }

                break;

            case GuiKind.ListLayout or GuiKind.GridLayout:
                node.Horizontal = ReadEnum(L, instance, "FillDirection") == "Horizontal";
                node.SortByLayoutOrder = ReadEnum(L, instance, "SortOrder") == "LayoutOrder";
                node.HorizontalAlignment = ReadEnum(L, instance, "HorizontalAlignment");
                node.VerticalAlignment = ReadEnum(L, instance, "VerticalAlignment");

                if (kind == GuiKind.ListLayout)
                {
                    node.Padding = ReadDim(L, instance, "Padding");
                    node.Wraps = ReadBoolean(instance, "Wraps", false);
                    node.HorizontalFlex = ReadEnum(L, instance, "HorizontalFlex");
                    node.VerticalFlex = ReadEnum(L, instance, "VerticalFlex");
                    node.ItemLineAlignment = ReadEnum(L, instance, "ItemLineAlignment");
                }
                else
                {
                    node.CellSize = ReadDim2(L, instance, "CellSize");
                    node.CellPadding = ReadDim2(L, instance, "CellPadding");
                    node.MaxCells = (int)Math.Clamp(ReadNumber(instance, "FillDirectionMaxCells"), 0, int.MaxValue);
                    node.StartCorner = ReadEnum(L, instance, "StartCorner");
                }

                break;

            case GuiKind.Padding:
                node.PaddingLeft = ReadDim(L, instance, "PaddingLeft");
                node.PaddingRight = ReadDim(L, instance, "PaddingRight");
                node.PaddingTop = ReadDim(L, instance, "PaddingTop");
                node.PaddingBottom = ReadDim(L, instance, "PaddingBottom");
                break;

            case GuiKind.Scale:
                node.Scale = ReadNumber(instance, "Scale");
                break;

            case GuiKind.SizeConstraint:
                node.MinSize = ReadVector(L, instance, "MinSize");
                node.MaxSize = ReadVector(L, instance, "MaxSize");
                break;

            case GuiKind.AspectRatioConstraint:
                node.AspectRatio = ReadNumber(instance, "AspectRatio");
                node.ScaleWithParent = ReadEnum(L, instance, "AspectType") == "ScaleWithParentSize";
                node.HeightDominant = ReadEnum(L, instance, "DominantAxis") == "Height";
                break;
        }

        return node;
    }

    // ------------------------------------------------------ reading values

    private GuiDim2 ReadDim2(Lua L, RobloxInstance instance, string property)
    {
        double[] parts = ReadComponents(L, instance, property, "UDim2", 4);
        return new GuiDim2(new GuiDim(parts[0], parts[1]), new GuiDim(parts[2], parts[3]));
    }

    private GuiDim ReadDim(Lua L, RobloxInstance instance, string property)
    {
        double[] parts = ReadComponents(L, instance, property, "UDim", 2);
        return new GuiDim(parts[0], parts[1]);
    }

    private GuiVector ReadVector(Lua L, RobloxInstance instance, string property)
    {
        double[] parts = ReadComponents(L, instance, property, "Vector2", 2);
        return new GuiVector(parts[0], parts[1]);
    }

    /// <summary>
    /// The numbers of a value-type property, or of its default if what a script stored is not
    /// that type. Roblox refuses such an assignment; here it is stored, and moves nothing.
    /// </summary>
    private double[] ReadComponents(Lua L, RobloxInstance instance, string property, string type, int count)
    {
        if (instance.Properties.TryGetValue(property, out object? stored) &&
            stored is LuaValueRef reference &&
            _bridge.ReadValue(L, reference) is { } value && value.TypeName == type)
        {
            return [.. value.Components];
        }

        if (RobloxReflection.DefaultValue(instance.ClassName, property) is not { } encoded)
            return new double[count];

        JsonElement numbers = encoded.EnumerateObject().First().Value;
        return type == "UDim2" ? Flatten(numbers, count) : Numbers(numbers, count);
    }

    private static double ReadNumber(RobloxInstance instance, string property)
    {
        if (instance.Properties.TryGetValue(property, out object? stored) && stored is double or int)
        {
            double number = Convert.ToDouble(stored);
            return double.IsFinite(number) ? number : 0;
        }

        return RobloxReflection.DefaultValue(instance.ClassName, property) is { } encoded
            ? encoded.EnumerateObject().First().Value.GetDouble()
            : 0;
    }

    private static bool ReadBoolean(RobloxInstance instance, string property, bool fallback) =>
        instance.Properties.GetValueOrDefault(property) is bool stored ? stored : fallback;

    private (bool X, bool Y) ReadAxes(Lua L, RobloxInstance instance, string property)
    {
        string axes = ReadEnum(L, instance, property);
        return (axes is "X" or "XY", axes is "Y" or "XY");
    }

    /// <summary>
    /// The item name of an enum property, which a script may set from the item, its name or
    /// its number.
    /// </summary>
    private string ReadEnum(Lua L, RobloxInstance instance, string property)
    {
        string enumType = RobloxReflection.FindProperty(instance.ClassName, property)!.DataType;

        switch (instance.Properties.GetValueOrDefault(property))
        {
            case string name:
                return name;

            case double value when RobloxReflection.EnumItemName(enumType, (long)value) is { } named:
                return named;

            case RobloxEnumValue item:
                return item.ItemName;

            case LuaValueRef reference:
            {
                int top = L.Top;

                // Raw, as an EnumItem's Name is a plain field and its metatable's __index is
                // a host function.
                string? held = L.GetRef(reference.Reference) == LuaType.Table &&
                    L.RawGetField(-1, "Name") == LuaType.String
                        ? L.ToStringValue(-1)
                        : null;

                L.Top = top;

                if (held is not null)
                    return held;

                break;
            }
        }

        return RobloxReflection.DefaultValue(instance.ClassName, property) is { } encoded
            ? RobloxReflection.EnumItemName(enumType, encoded.EnumerateObject().First().Value.GetInt64()) ?? ""
            : "";
    }
}
