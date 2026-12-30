using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// Builds the <see cref="GuiScene"/> the Viewport tab draws: what the layout placed, with
/// the properties that say how it looks.
/// </summary>
/// <remarks>
/// Published rather than asked for. While a script runs, the VM thread is inside it, so a
/// question from the window would wait until the script had finished.
/// <para>
/// The values come from an untrusted script and end up on the window's thread, where neither
/// Stop nor the timeout reaches. Counts, lengths and sizes are therefore limited here.
/// </para>
/// </remarks>
public sealed partial class RobloxApi
{
    private const double SceneInterval = 1.0 / 30.0;

    private const int MaxSceneItems = 5000;

    private const int MaxTextLength = 4000;

    /// <summary>Longer than any real image address.</summary>
    private const int MaxImageAddress = 300;

    /// <summary>
    /// All the text in a scene. Each object's is limited too, but five thousand of those
    /// would still be twenty million letters to lay out.
    /// </summary>
    private const int MaxSceneText = 200_000;

    /// <summary>Far beyond any screen, and well inside what the window can multiply without overflowing.</summary>
    private const double MaxCoordinate = 1_000_000;

    private static readonly GuiBox ScreenBox = new(0, 0, ScreenSize.X, ScreenSize.Y);

    private readonly HashSet<string> _notDrawn = new(StringComparer.Ordinal);
    private volatile GuiScene? _scene;
    private volatile bool _sceneWanted;
    private bool _sceneStale = true;
    private long _sceneShape = -1;
    private double _sceneBuiltAt, _sceneCost;
    private int _sceneText, _sceneItems, _sceneGroups;

    /// <summary>The last scene built, or null. Safe to read from any thread.</summary>
    public GuiScene? Scene => _scene;

    /// <summary>
    /// Whether anything is showing the scene. Building one costs the script time, so none is
    /// built otherwise. Safe to set from any thread.
    /// </summary>
    public bool SceneWanted
    {
        get => _sceneWanted;
        set => _sceneWanted = value;
    }

    internal bool SceneIsStale => _sceneStale || _sceneShape != RobloxInstance.ShapeVersion;

    private void InvalidateScene(RobloxInstance instance)
    {
        // The flag first: this runs on every property write there is.
        if (!_sceneStale && (instance.IsA("GuiBase") || instance.IsA("UIBase")))
            _sceneStale = true;
    }

    /// <summary>
    /// Builds a scene at a frame boundary if one is wanted, something changed and it is time.
    /// </summary>
    /// <remarks>
    /// Gated on the clock, because this is called as fast as the pump spins, and on what the
    /// last one cost, so that a very large GUI cannot take most of the script's time.
    /// </remarks>
    private void StepScene(Lua L)
    {
        if (!_sceneWanted || !SceneIsStale)
            return;

        if (Lua.Clock() - _sceneBuiltAt >= Math.Max(SceneInterval, _sceneCost * 5))
            BuildScene(L);
    }

    /// <summary>Builds the scene now and publishes it. On the VM thread only.</summary>
    internal GuiScene BuildScene(Lua L)
    {
        double startedAt = Lua.Clock();

        UpdateLayout(L);
        _sceneStale = false;
        _sceneShape = RobloxInstance.ShapeVersion;
        _notDrawn.Clear();
        _sceneText = _sceneItems = _sceneGroups = 0;

        var items = new List<GuiItem>();

        AddScreens(L, items, _localPlayer.FindFirstChildOfClass("PlayerGui"), placed => ReadItem(L, placed));
        AddScreens(L, items, DataModel.FindFirstChildOfClass("CoreGui"), placed => ReadItem(L, placed));

        // Over everything Roblox draws, its own interface included.
        AddDrawings(items);

        var scene = new GuiScene(ScreenSize.X, ScreenSize.Y, items, [.. _notDrawn.Order(StringComparer.Ordinal)])
        {
            TextFocused = HasTextFocus,
        };
        _scene = scene;
        _sceneBuiltAt = Lua.Clock();
        _sceneCost = _sceneBuiltAt - startedAt;
        return scene;
    }

    // ---------------------------------------------------------- the order

    /// <summary>
    /// Adds what <paramref name="read"/> makes of each visible object, in the order they are
    /// painted. Null leaves one out.
    /// </summary>
    private void AddScreens<T>(
        Lua L, List<T> items, RobloxInstance? container, Func<PlacedObject, T?> read) where T : class
    {
        if (container is null)
            return;

        IEnumerable<RobloxInstance> screens = container.GetDescendants()
            .Where(screen => screen.IsA("ScreenGui") && ReadBoolean(screen, "Enabled", true))
            .OrderBy(screen => ReadNumber(screen, "DisplayOrder"));

        foreach (RobloxInstance screen in screens)
        {
            bool global = ReadEnum(L, screen, "ZIndexBehavior") == "Global";
            var painted = new List<(T Item, double ZIndex)>();

            AddObjects(L, painted, screen, new SceneContext(
                Matrix3x2.Identity, ScreenBox, 1, ScaleOf(screen), Rotated: false, global, Depth: 0, [], null), read);

            // Global compares every object in the ScreenGui with every other. With Sibling
            // the walk has already put them in order.
            items.AddRange(global
                ? painted.OrderBy(entry => entry.ZIndex).Select(entry => entry.Item)
                : painted.Select(entry => entry.Item));
        }
    }

    /// <summary>What an object passes down to the objects inside it.</summary>
    /// <param name="GroupZ">
    /// The ZIndex of the outermost CanvasGroup it is in, which every object inside paints at, so
    /// that a group stays one picture when ZIndexBehavior is Global.
    /// </param>
    private readonly record struct SceneContext(
        Matrix3x2 Transform, GuiBox Clip, double Opacity, double UiScale, bool Rotated, bool Global, int Depth,
        IReadOnlyList<GuiLayer> Groups, double? GroupZ);

    /// <summary>A visible object, where it is and what it inherited.</summary>
    private readonly record struct PlacedObject(
        RobloxInstance Instance, GuiRect Rect, GuiBox Box, Matrix3x2 Transform, GuiBox Clip, double Opacity, double Scale,
        IReadOnlyList<GuiLayer> Groups);

    private void AddObjects<T>(
        Lua L, List<(T Item, double ZIndex)> painted, RobloxInstance parent, SceneContext context,
        Func<PlacedObject, T?> read) where T : class
    {
        IEnumerable<(RobloxInstance Instance, double ZIndex)> children = VisibleObjects(parent, context.Depth)
            .Select(child => (child, ReadNumber(child, "ZIndex")));

        // Both sorts are stable, so equal indexes keep the order they were added in.
        if (!context.Global)
            children = children.OrderBy(child => child.Item2);

        foreach ((RobloxInstance child, double zIndex) in children.ToList())
        {
            if (_sceneItems >= MaxSceneItems)
            {
                _notDrawn.Add($"objects after the first {MaxSceneItems:N0}");
                return;
            }

            // Past the layout's depth limit there is no rectangle.
            if (!_guiRects.TryGetValue(child, out GuiRect? rect) || !IsDrawable(rect))
                continue;

            var box = new GuiBox(rect.Position.X, rect.Position.Y + TopBarHeight, rect.Size.X, rect.Size.Y);
            double rotation = ReadNumber(child, "Rotation");
            Matrix3x2 transform = context.Transform;

            if (rotation != 0)
            {
                var centre = new Vector2((float)(box.X + (box.Width / 2)), (float)(box.Y + (box.Height / 2)));
                transform = Matrix3x2.CreateRotation((float)(rotation % 360 * Math.PI / 180), centre) * transform;
            }

            bool rotated = context.Rotated || rotation != 0;
            double opacity = context.Opacity;
            IReadOnlyList<GuiLayer> groups = context.Groups;

            // Documented: the group is drawn as one picture, its own background included, and
            // then faded. The Studio here drew one at GroupTransparency 1 fully opaque, which is
            // its fallback for a GPU that cannot, so that was not a measurement.
            if (child.ClassName == "CanvasGroup")
            {
                groups = [.. groups, new GuiLayer(++_sceneGroups, Opacity(child, "GroupTransparency"))];

                GuiColor tint = ReadColor(L, child, "GroupColor3");

                if (tint.R < 1 || tint.G < 1 || tint.B < 1)
                {
                    _notDrawn.Add("CanvasGroup.GroupColor3, which would multiply the whole picture");
                }
            }

            double paintedAt = context.GroupZ ?? zIndex;

            double scale = context.UiScale * ScaleOf(child);
            GuiBox visible = box.Intersect(context.Clip);

            // Rotated objects are kept, as their box is not where they end up.
            if ((rotated || (visible.Width > 0 && visible.Height > 0) || HasText(child)) &&
                read(new PlacedObject(child, rect, box, transform, context.Clip, opacity, scale, groups)) is { } item)
            {
                painted.Add((item, paintedAt));
                _sceneItems++;
            }

            GuiBox clip = context.Clip;

            // Documented: a rotated object, or one inside a rotated object, does not clip.
            if (!rotated && ReadBoolean(child, "ClipsDescendants", child.ClassName is "ScrollingFrame" or "CanvasGroup"))
                clip = visible;

            AddObjects(L, painted, child, new SceneContext(
                transform, clip, opacity, scale, rotated, context.Global, context.Depth + 1, groups,
                context.GroupZ ?? (child.ClassName == "CanvasGroup" ? zIndex : null)), read);
        }
    }

    /// <summary>The objects directly inside another, or inside a Folder that is.</summary>
    private static IEnumerable<RobloxInstance> VisibleObjects(RobloxInstance parent, int depth)
    {
        if (depth > MaxGuiDepth)
            yield break;

        foreach (RobloxInstance child in parent.Children)
        {
            if (child.IsA("GuiObject"))
            {
                if (ReadBoolean(child, "Visible", true))
                    yield return child;
            }
            else if (!child.IsA("LayerCollector"))
            {
                foreach (RobloxInstance nested in VisibleObjects(child, depth + 1))
                    yield return nested;
            }
        }
    }

    private static bool IsDrawable(GuiRect rect) =>
        Math.Abs(rect.Position.X) < MaxCoordinate && Math.Abs(rect.Position.Y) < MaxCoordinate &&
        rect.Size.X < MaxCoordinate && rect.Size.Y < MaxCoordinate;

    private static bool HasText(RobloxInstance instance) =>
        instance.ClassName is "TextLabel" or "TextButton" or "TextBox";

    private static double ScaleOf(RobloxInstance instance) =>
        instance.FindFirstChildOfClass("UIScale") is { } scale
            ? Math.Clamp(ReadNumber(scale, "Scale"), 0, 1000)
            : 1;

    // --------------------------------------------------------- the object

    private GuiItem ReadItem(Lua L, PlacedObject placed)
    {
        (RobloxInstance instance, GuiRect rect, GuiBox box, Matrix3x2 transform, GuiBox clip, double opacity, double scale,
            IReadOnlyList<GuiLayer> groups) = placed;

        double background = Opacity(instance, "BackgroundTransparency");
        RobloxInstance? corner = instance.FindFirstChildOfClass("UICorner");
        GuiStroke? border = null, stroke = null, outline = null;

        double borderSize = Math.Clamp(ReadNumber(instance, "BorderSizePixel"), 0, 1000);

        if (corner is null && borderSize > 0 && background > 0)
        {
            double offset = ReadEnum(L, instance, "BorderMode") switch
            {
                "Middle" => 0,
                "Inset" => -borderSize / 2,
                _ => borderSize / 2,
            };

            border = new GuiStroke(ReadColor(L, instance, "BorderColor3"), background, borderSize, offset, "Miter");
        }

        foreach (RobloxInstance child in instance.Children)
        {
            if (child.ClassName != "UIStroke" || !ReadBoolean(child, "Enabled", true))
                continue;

            if (HasText(instance) && ReadEnum(L, child, "ApplyStrokeMode") == "Contextual")
                outline = ReadStroke(L, child, box, scale);
            else
                stroke = ReadStroke(L, child, box, scale);
        }

        var item = new GuiItem(Shorten(instance.Name, 100), instance.ClassName, box, transform, clip, opacity)
        {
            Background = TintFor(instance, ReadColor(L, instance, "BackgroundColor3")),
            BackgroundOpacity = background,
            Gradient = ReadGradient(L, instance),
            Border = border,
            Stroke = stroke,
            Corners = corner is null ? default : ReadCorners(L, corner, box, scale),
            Text = HasText(instance) ? ReadText(L, instance, box, scale, outline) : null,
            Picture = instance.ClassName is "ImageLabel" or "ImageButton" ? ReadPicture(L, instance, box, scale) : null,
            Placeholder = ReadPlaceholder(instance),
            Groups = groups,
        };

        return instance.ClassName == "ScrollingFrame" ? WithScrollBars(L, item, instance, rect, scale) : item;
    }

    private GuiCorners ReadCorners(Lua L, RobloxInstance corner, GuiBox box, double scale)
    {
        double shortest = Math.Min(box.Width, box.Height);

        // CornerRadius sets all four, and has no default of its own in the database.
        double Radius(string property)
        {
            string source = !corner.Properties.ContainsKey(property) && corner.Properties.ContainsKey("CornerRadius")
                ? "CornerRadius"
                : property;

            double radius = ReadDim(L, corner, source).Resolve(shortest, scale);
            return double.IsFinite(radius) ? Math.Clamp(radius, 0, shortest / 2) : 0;
        }

        return new(
            Radius("TopLeftRadius"), Radius("TopRightRadius"),
            Radius("BottomRightRadius"), Radius("BottomLeftRadius"));
    }

    private GuiStroke? ReadStroke(Lua L, RobloxInstance stroke, GuiBox box, double scale)
    {
        double thickness = ReadNumber(stroke, "Thickness") *
            (ReadEnum(L, stroke, "StrokeSizingMode") == "ScaledSize" ? Math.Min(box.Width, box.Height) : scale);

        thickness = Math.Min(thickness, 1000);
        double opacity = Opacity(stroke, "Transparency");

        if (thickness <= 0 || opacity <= 0)
            return null;

        double offset = ReadEnum(L, stroke, "BorderStrokePosition") switch
        {
            "Center" => 0,
            "Inner" => -thickness / 2,
            _ => thickness / 2,
        };

        // Measured: an offset of 6 moved a 2-pixel outer line's middle to 7 pixels out.
        offset += ReadDim(L, stroke, "BorderOffset").Resolve(Math.Min(box.Width, box.Height), scale);

        return new GuiStroke(
            ReadColor(L, stroke, "Color"), opacity, thickness, offset,
            ReadEnum(L, stroke, "LineJoinMode"), ReadGradient(L, stroke));
    }

    private GuiGradient? ReadGradient(Lua L, RobloxInstance instance)
    {
        if (instance.FindFirstChildOfClass("UIGradient") is not { } gradient ||
            !ReadBoolean(gradient, "Enabled", true))
        {
            return null;
        }

        if (ReadEnum(L, gradient, "Type") != "Linear")
            _notDrawn.Add("UIGradient types other than Linear, which are drawn as Linear");

        GuiVector offset = ReadVector(L, gradient, "Offset");
        IReadOnlyList<double> colors = ReadSequence(L, gradient, "Color", "ColorSequence");
        IReadOnlyList<double> opacities = ReadSequence(L, gradient, "Transparency", "NumberSequence");

        return new GuiGradient(
            ReadNumber(gradient, "Rotation") % 360,
            Math.Clamp(Finite(offset.X), -1000, 1000),
            Math.Clamp(Finite(offset.Y), -1000, 1000),
            colors.Count == 0
                ? [(0, new GuiColor(1, 1, 1))]
                : [.. colors.Chunk(5).Select(point => (Unit(point[0]), Color(point[1], point[2], point[3])))],
            opacities.Count == 0
                ? [(0, 1)]
                : [.. opacities.Chunk(3).Select(point => (Unit(point[0]), 1 - Unit(point[1])))]);
    }

    /// <summary>
    /// A stored sequence's keypoints end to end, or nothing if it is unset. Every default is
    /// plain white or fully opaque, which is what nothing means to the caller.
    /// </summary>
    private IReadOnlyList<double> ReadSequence(Lua L, RobloxInstance instance, string property, string type) =>
        instance.Properties.GetValueOrDefault(property) is LuaValueRef reference &&
        _bridge.ReadValue(L, reference) is { } value && value.TypeName == type && value.Components.Count <= 100
            ? value.Components
            : [];

    private GuiItem WithScrollBars(Lua L, GuiItem item, RobloxInstance frame, GuiRect rect, double scale)
    {
        double thickness = Math.Clamp(ReadNumber(frame, "ScrollBarThickness") * scale, 0, 1000);
        double opacity = Opacity(frame, "ScrollBarImageTransparency");

        if (thickness <= 0 || opacity <= 0)
            return item;

        return item with
        {
            ScrollBars = [.. ScrollThumbs(L, frame, rect, item.Box, thickness).Select(thumb => thumb.Box)],
            ScrollBarColor = ReadColor(L, frame, "ScrollBarImageColor3"),
            ScrollBarOpacity = opacity,
        };
    }

    /// <summary>Where a ScrollingFrame's bars are drawn, each with whether it is the vertical one.</summary>
    private List<(bool Vertical, GuiBox Box)> ScrollThumbs(Lua L, RobloxInstance frame, GuiRect rect, GuiBox box, double thickness)
    {
        GuiVector scrolled = ReadVector(L, frame, "CanvasPosition");
        bool left = ReadEnum(L, frame, "VerticalScrollBarPosition") == "Left";
        string direction = ReadEnum(L, frame, "ScrollingDirection");
        var bars = new List<(bool, GuiBox)>();

        (double Start, double Length) Thumb(double window, double canvas, double position)
        {
            double length = window * window / canvas;
            return (Unit(position / (canvas - window)) * (window - length), length);
        }

        // Against the whole frame: the canvas is never smaller than that, so comparing it with
        // the window would show a bar for the strip the other bar covers.
        if (direction != "X" && rect.Inner.Y > 0 && rect.Content.Y > rect.Size.Y)
        {
            (double start, double length) = Thumb(rect.Inner.Y, rect.Content.Y, scrolled.Y);
            bars.Add((true, new GuiBox(left ? box.X : box.Right - thickness, box.Y + start, thickness, length)));
        }

        if (direction != "Y" && rect.Inner.X > 0 && rect.Content.X > rect.Size.X)
        {
            (double start, double length) = Thumb(rect.Inner.X, rect.Content.X, scrolled.X);
            bars.Add((false, new GuiBox(box.X + start, box.Bottom - thickness, length, thickness)));
        }

        return bars;
    }

    private string? ReadPlaceholder(RobloxInstance instance)
    {
        if (instance.ClassName is not ("ViewportFrame" or "VideoFrame"))
            return null;

        _notDrawn.Add($"what is inside a {instance.ClassName}");
        return instance.ClassName;
    }

    // --------------------------------------------------------- the image

    private GuiPicture? ReadPicture(Lua L, RobloxInstance instance, GuiBox box, double scale)
    {
        double opacity = Opacity(instance, "ImageTransparency");
        string uri = StateImage(instance, _guiStates.GetValueOrDefault(instance, "Idle"), ReadImageAddress(L, instance));

        if (opacity <= 0 || uri.Length == 0)
            return null;

        GuiDim2 tile = ReadDim2(L, instance, "TileSize");
        GuiVector offset = ReadVector(L, instance, "ImageRectOffset"), size = ReadVector(L, instance, "ImageRectSize");

        return new GuiPicture(Shorten(uri, MaxImageAddress), ReadColor(L, instance, "ImageColor3"), opacity)
        {
            ScaleType = ReadEnum(L, instance, "ScaleType"),
            SliceCenter = ReadRect(L, instance, "SliceCenter"),
            SliceScale = Math.Clamp(ReadNumber(instance, "SliceScale"), 0, 1000) * scale,
            TileSize = new GuiVector(
                Pixels(tile.X.Resolve(box.Width, scale)), Pixels(tile.Y.Resolve(box.Height, scale))),
            Region = new GuiBox(Pixels(offset.X), Pixels(offset.Y), Pixels(size.X), Pixels(size.Y)),
            Pixelated = ReadEnum(L, instance, "ResampleMode") == "Pixelated",
        };
    }

    /// <summary>
    /// ImageContent where it was set, and Image otherwise. Roblox keeps each from the other;
    /// here which was written last is not known.
    /// </summary>
    private static string ReadImageAddress(Lua L, RobloxInstance instance)
    {
        if (instance.Properties.GetValueOrDefault("ImageContent") is LuaValueRef reference)
        {
            int top = L.Top;

            try
            {
                if (L.GetRef(reference.Reference) == LuaType.Userdata && L.GetMetatable(-1) &&
                    L.RawGetField(-1, "__uri") == LuaType.String)
                {
                    return L.ToStringValue(-1) ?? "";
                }
            }
            finally
            {
                L.Top = top;
            }
        }

        return ReadString(instance, "Image");
    }

    private static GuiBox ReadRect(Lua L, RobloxInstance instance, string property)
    {
        if (instance.Properties.GetValueOrDefault(property) is not LuaValueRef reference)
            return default;

        int top = L.Top;

        try
        {
            if (L.GetRef(reference.Reference) != LuaType.Table)
                return default;

            double Corner(string corner, string axis)
            {
                double value = L.RawGetField(top + 1, corner) == LuaType.Table &&
                    L.RawGetField(-1, axis) == LuaType.Number ? L.ToNumber(-1) : 0;

                L.Top = top + 1;
                return Pixels(value);
            }

            double left = Corner("Min", "X"), above = Corner("Min", "Y");

            return new GuiBox(
                left, above, Math.Max(0, Corner("Max", "X") - left), Math.Max(0, Corner("Max", "Y") - above));
        }
        finally
        {
            L.Top = top;
        }
    }

    private static double Pixels(double value) => Math.Clamp(Finite(value), 0, MaxCoordinate);

    // ---------------------------------------------------------- the text

    private GuiText? ReadText(Lua L, RobloxInstance instance, GuiBox box, double scale, GuiStroke? outline)
    {
        string text = ReadString(instance, "Text");
        GuiColor color = ReadColor(L, instance, "TextColor3");
        IReadOnlyList<GuiTextSpan> spans = [];

        // The caret, as an index into the text drawn. A focused box with nothing in it is still
        // drawn, for the caret's sake.
        int caret = instance == _focusedBox ? CharIndex(text, ReadNumber(instance, "CursorPosition")) : -1;
        double selection = caret >= 0 ? ReadNumber(instance, "SelectionStart") : -1;
        int anchor = selection >= 1 ? CharIndex(text, selection) : -1;
        bool placeholder = false;

        if (instance.ClassName == "TextBox" && text.Length == 0)
        {
            placeholder = true;
            text = ReadString(instance, "PlaceholderText");
            color = ReadColor(L, instance, "PlaceholderColor3");
        }

        text = Shorten(text, Math.Min(MaxTextLength, MaxSceneText - _sceneText));

        if (ReadBoolean(instance, "RichText", false))
            (text, spans) = GuiRichText.Parse(text);

        double shown = ReadNumber(instance, "MaxVisibleGraphemes");
        int visible = int.MaxValue;

        // The hidden letters are still laid out, so that the others do not move as more show.
        if (shown >= 0 && shown < text.Length)
        {
            int[] starts = StringInfo.ParseCombiningCharacters(text);

            if (shown < starts.Length)
                visible = starts[(int)shown];
        }

        double opacity = Opacity(instance, "TextTransparency");

        if (caret < 0 && (text.Length == 0 || visible == 0 || (opacity <= 0 && outline is null)))
            return null;

        _sceneText += text.Length;

        double textStroke = Opacity(instance, "TextStrokeTransparency");

        if (outline is null && textStroke > 0)
        {
            outline = new GuiStroke(
                ReadColor(L, instance, "TextStrokeColor3"), textStroke * opacity, 1, 0, "Round");
        }

        GuiText read = Scaled(ReadStyle(L, instance, text, spans), scale) with
        {
            Color = color,
            Opacity = opacity,
            AlignX = ReadEnum(L, instance, "TextXAlignment") switch { "Left" => 0, "Right" => 1, _ => 0.5 },
            AlignY = ReadEnum(L, instance, "TextYAlignment") switch { "Top" => 0, "Bottom" => 1, _ => 0.5 },
            Outline = outline,
            Area = Padded(L, instance, box, scale),
            Caret = placeholder && caret >= 0 ? 0 : Math.Min(caret, text.Length),
            SelectionStart = placeholder ? -1 : Math.Min(anchor, text.Length),
            Visible = visible,
            ShowsPlaceholder = placeholder,
        };

        if (instance.FindFirstChildOfClass("UITextSizeConstraint") is { } limits)
        {
            double smallest = Math.Clamp(ReadNumber(limits, "MinTextSize"), 1, 100);

            read = read with
            {
                MinSize = smallest,
                MaxSize = Math.Clamp(ReadNumber(limits, "MaxTextSize"), smallest, 100),
            };
        }

        return read;
    }

    /// <summary>What of a text object decides how much room its text takes, before any UIScale.</summary>
    private GuiText ReadStyle(Lua L, RobloxInstance instance, string text, IReadOnlyList<GuiTextSpan> spans)
    {
        bool scaled = ReadBoolean(instance, "TextScaled", false);

        return new GuiText(
            text, default, 1, Math.Clamp(ReadNumber(instance, "TextSize"), 1, 100), ReadFont(L, instance))
        {
            Scaled = scaled,
            Wrapped = scaled || ReadBoolean(instance, "TextWrapped", false),
            Truncated = ReadEnum(L, instance, "TextTruncate") != "None",
            LineHeight = Math.Clamp(ReadNumber(instance, "LineHeight"), 1, 3),
            Spans = [.. spans.Where(span => span.Start + span.Length <= text.Length)],
        };
    }

    private static GuiText Scaled(GuiText text, double scale) => scale == 1 ? text : text with
    {
        Size = text.Size * scale,
        Spans = [.. text.Spans.Select(span => span.Size is { } size ? span with { Size = size * scale } : span)],
    };

    private GuiBox Padded(Lua L, RobloxInstance instance, GuiBox box, double scale)
    {
        if (instance.FindFirstChildOfClass("UIPadding") is not { } padding)
            return box;

        double left = ReadDim(L, padding, "PaddingLeft").Resolve(box.Width, scale);
        double top = ReadDim(L, padding, "PaddingTop").Resolve(box.Height, scale);
        double width = box.Width - left - ReadDim(L, padding, "PaddingRight").Resolve(box.Width, scale);
        double height = box.Height - top - ReadDim(L, padding, "PaddingBottom").Resolve(box.Height, scale);

        return Math.Abs(left) < MaxCoordinate && Math.Abs(top) < MaxCoordinate &&
            width < MaxCoordinate && height < MaxCoordinate
                ? new GuiBox(box.X + left, box.Y + top, Math.Max(0, width), Math.Max(0, height))
                : box;
    }

    private GuiFont ReadFont(Lua L, RobloxInstance instance, string property = "FontFace")
    {
        if (instance.Properties.GetValueOrDefault(property) is LuaValueRef reference)
        {
            int top = L.Top;

            try
            {
                if (L.GetRef(reference.Reference) == LuaType.Table &&
                    L.RawGetField(-1, "Family") == LuaType.String)
                {
                    string family = L.ToStringValue(-1) ?? "";
                    L.Pop();

                    double weight = 400;

                    if (L.RawGetField(-1, "Weight") == LuaType.Table && L.RawGetField(-1, "Value") == LuaType.Number)
                        weight = L.ToNumber(-1);

                    L.Top = top + 1;

                    bool italic = L.RawGetField(-1, "Style") == LuaType.Table &&
                        L.RawGetField(-1, "Name") == LuaType.String && L.ToStringValue(-1) == "Italic";

                    return new GuiFont(
                        Shorten(Path.GetFileNameWithoutExtension(family), 100),
                        (int)Math.Clamp(Finite(weight), 100, 900),
                        italic);
                }
            }
            finally
            {
                L.Top = top;
            }
        }

        // GetTextBoundsParams has no enum. Its Font is what FontFace is elsewhere.
        if (property == "Font")
            return new GuiFont("Arial", 400, false);

        // Font is the older way to say the same thing. Which was written last is not kept,
        // so FontFace wins where a script sets both.
        return FontNamed(instance.Properties.ContainsKey("Font") ? ReadEnum(L, instance, "Font") : "Arial");
    }

    /// <summary>The font an Enum.Font item stands for.</summary>
    private static GuiFont FontNamed(string name)
    {
        foreach ((string suffix, int weight, bool italic) in FontSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
                return new GuiFont(name[..^suffix.Length], weight, italic);
        }

        return new GuiFont(name, 400, false);
    }

    private static readonly (string Suffix, int Weight, bool Italic)[] FontSuffixes =
    [
        ("Semibold", 600, false), ("Bold", 700, false), ("Black", 900, false),
        ("Medium", 500, false), ("Light", 300, false), ("Italic", 400, true),
    ];

    // ------------------------------------------------------------- values

    private static string ReadString(RobloxInstance instance, string property)
    {
        if (instance.Properties.TryGetValue(property, out object? stored))
        {
            return stored switch
            {
                string text => text,
                double or int => Convert.ToString(stored, CultureInfo.InvariantCulture)!,
                _ => "",
            };
        }

        return RobloxReflection.DefaultValue(instance.ClassName, property) is { } encoded
            ? encoded.EnumerateObject().First().Value.GetString() ?? ""
            : "";
    }

    private GuiColor ReadColor(Lua L, RobloxInstance instance, string property)
    {
        double[] parts = ReadComponents(L, instance, property, "Color3", 3);
        return Color(parts[0], parts[1], parts[2]);
    }

    private static GuiColor Color(double r, double g, double b) => new(Unit(r), Unit(g), Unit(b));

    private static double Opacity(RobloxInstance instance, string property) => 1 - Unit(ReadNumber(instance, property));

    private static double Finite(double value) => double.IsFinite(value) ? value : 0;

    private static double Unit(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);

    /// <summary>Cuts text to a length without leaving half of a surrogate pair.</summary>
    private static string Shorten(string text, int length)
    {
        if (text.Length <= length)
            return text;

        return text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }
}
