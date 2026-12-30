using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Emulator.Core.Http;
using Emulator.Core.Roblox;

namespace Emulator.App;

/// <summary>
/// Draws a <see cref="GuiScene"/>, scaled to fit.
/// </summary>
/// <remarks>
/// One element that paints everything itself. Every position has already been worked out by
/// Roblox's rules, so giving WPF an element per object would only have it lay them out again.
/// </remarks>
public sealed class GuiCanvas : FrameworkElement
{
    private static readonly Brush Backdrop = Frozen(Color.FromRgb(0x2B, 0x30, 0x38));
    private static readonly Brush PlaceholderFill = Frozen(Color.FromArgb(0x50, 0x80, 0x88, 0x96));
    private static readonly Brush PlaceholderInk = Frozen(Color.FromRgb(0xD6, 0xDA, 0xE1));
    private static readonly Pen PlaceholderPen = DashedPen();
    private static readonly Brush SelectionFill = Frozen(Color.FromRgb(110, 160, 245));
    private static readonly GuiFont PlaceholderFont = new("Code", 400, false);

    private readonly GuiImages _images;

    private readonly HashSet<int> _pressed = [];
    private readonly HashSet<string> _keysDown = new(StringComparer.Ordinal);

    private GuiScene? _scene;
    private Point _pointer = new(double.NaN, double.NaN);

    public GuiCanvas()
    {
        _images = new GuiImages(this);

        // Only so that a TextBox in the picture can be typed in. The emulator drops every key
        // unless one of the script's boxes has the focus, so this is not where that is decided.
        Focusable = true;
        FocusVisualStyle = null;
    }

    /// <summary>Where the pictures come from. None are drawn without it.</summary>
    public ImageAssets? Images { get; set; }

    /// <summary>What to draw. The same scene again does not redraw it.</summary>
    public GuiScene? Scene
    {
        get => _scene;
        set
        {
            if (ReferenceEquals(_scene, value))
                return;

            _scene = value;
            InvalidateVisual();
        }
    }

    /// <summary>Raised for what the mouse does over the picture, in the emulated screen's pixels.</summary>
    public event Action<PointerInput>? PointerInput;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point before = _pointer;

        // WPF also raises this when the picture is redrawn under a mouse that has not moved.
        if (Track(e) && _pointer != before)
            Send(PointerAction.Move);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        Send(PointerAction.Leave);
        _pointer = new Point(double.NaN, double.NaN);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);

        if (ButtonNumber(e.ChangedButton) is not { } button || !Track(e))
            return;

        _pressed.Add(button);
        Focus();
        Send(PointerAction.Down, button);

        // So that a drag, and the release that ends it, are seen outside the picture.
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);

        if (ButtonNumber(e.ChangedButton) is not { } button || !_pressed.Remove(button))
            return;

        Track(e);
        Send(PointerAction.Up, button);

        if (_pressed.Count == 0)
            ReleaseMouseCapture();

        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);

        // Taken by something else, such as switching to another program. No release will come.
        foreach (int button in _pressed)
            Send(PointerAction.Up, button);

        _pressed.Clear();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        if (Track(e))
            Send(PointerAction.Wheel, forward: e.Delta > 0);

        e.Handled = true;
    }

    // ------------------------------------------------------------ keyboard

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        if (control && e.Key == Key.V && _scene?.TextFocused == true)
        {
            string pasted = Clipboard.ContainsText() ? Clipboard.GetText() : "";

            if (pasted.Length > 0)
                PointerInput?.Invoke(new PointerInput(PointerAction.Text, 0, 0, Text: pasted));

            e.Handled = true;
            return;
        }

        // The person's own keystroke copying what they selected, as in any other program. A
        // script cannot press it: VirtualInputManager's keys never come through the window.
        if (control && e.Key is Key.C or Key.X && _scene?.TextFocused == true && SelectedText() is { Length: > 0 } copied)
            Clipboard.SetText(copied);

        if (KeyName(e.Key == Key.System ? e.SystemKey : e.Key) is not { } name)
            return;

        _keysDown.Add(name);
        PointerInput?.Invoke(new PointerInput(
            PointerAction.KeyDown, 0, 0, Key: name, Control: control,
            Shift: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)));

        // Kept from the rest of the window only while a box is typing, so Tab still moves on
        // otherwise. Never a key that types: WPF raises no TextInput for a handled KeyDown, so
        // handling a letter here is what stopped every character reaching the box.
        if (_scene?.TextFocused == true && name is "Tab" or "Left" or "Right" or "Up" or "Down" or "Home"
                or "End" or "PageUp" or "PageDown" or "Return" or "Escape" or "Backspace" or "Delete")
        {
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);

        if (KeyName(e.Key == Key.System ? e.SystemKey : e.Key) is { } name && _keysDown.Remove(name))
            PointerInput?.Invoke(new PointerInput(PointerAction.KeyUp, 0, 0, Key: name));
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);

        if (e.Text.Length == 0 || Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            return;

        PointerInput?.Invoke(new PointerInput(PointerAction.Text, 0, 0, Text: e.Text));
        e.Handled = _scene?.TextFocused == true;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);

        // No release will come for a key held while the focus went elsewhere.
        foreach (string name in _keysDown)
            PointerInput?.Invoke(new PointerInput(PointerAction.KeyUp, 0, 0, Key: name));

        _keysDown.Clear();
    }

    /// <summary>The selection in the box being typed in, as the last scene drew it.</summary>
    private string? SelectedText()
    {
        foreach (GuiItem item in _scene?.Items ?? [])
        {
            if (item.Text is { Caret: >= 0 } text)
            {
                (int start, int end) = Selected(text, text.Text.Length);
                return text.Text[start..end];
            }
        }

        return null;
    }

    /// <summary>Roblox's KeyCode name for a key, or null for one the emulator does not pass on.</summary>
    private static string? KeyName(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => Digits[key - Key.D0],
        >= Key.NumPad0 and <= Key.NumPad9 => "Keypad" + Digits[key - Key.NumPad0],
        >= Key.F1 and <= Key.F12 => key.ToString(),
        Key.Space => "Space",
        Key.Return => "Return",
        Key.Back => "Backspace",
        Key.Delete => "Delete",
        Key.Tab => "Tab",
        Key.Escape => "Escape",
        Key.Left => "Left",
        Key.Right => "Right",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Insert => "Insert",
        Key.LeftShift => "LeftShift",
        Key.RightShift => "RightShift",
        Key.LeftCtrl => "LeftControl",
        Key.RightCtrl => "RightControl",
        Key.LeftAlt => "LeftAlt",
        Key.RightAlt => "RightAlt",
        Key.CapsLock => "CapsLock",
        Key.OemMinus => "Minus",
        Key.OemPlus => "Equals",
        Key.OemComma => "Comma",
        Key.OemPeriod => "Period",
        Key.OemQuestion => "Slash",
        Key.OemSemicolon => "Semicolon",
        Key.OemQuotes => "Quote",
        Key.OemOpenBrackets => "LeftBracket",
        Key.OemCloseBrackets => "RightBracket",
        Key.OemPipe => "BackSlash",
        Key.OemTilde => "Backquote",
        Key.Multiply => "KeypadMultiply",
        Key.Add => "KeypadPlus",
        Key.Subtract => "KeypadMinus",
        Key.Divide => "KeypadDivide",
        Key.Decimal => "KeypadPeriod",
        _ => null,
    };

    private static readonly string[] Digits = ["Zero", "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight", "Nine"];

    private static int? ButtonNumber(MouseButton button) => button switch
    {
        MouseButton.Left => 0,
        MouseButton.Right => 1,
        MouseButton.Middle => 2,
        _ => null,
    };

    private void Send(PointerAction action, int button = 0, bool forward = false) =>
        PointerInput?.Invoke(new PointerInput(action, _pointer.X, _pointer.Y, button, forward));

    /// <summary>Notes where the mouse is on the emulated screen, to a whole pixel.</summary>
    private bool Track(MouseEventArgs e)
    {
        if (_scene is not { } scene || ActualWidth <= 0 || ActualHeight <= 0)
            return false;

        (double scale, double left, double top) = Fit(scene);
        Point at = e.GetPosition(this);
        _pointer = new Point(Math.Floor((at.X - left) / scale), Math.Floor((at.Y - top) / scale));
        return true;
    }

    /// <summary>How the emulated screen is scaled, and where its corner goes.</summary>
    private (double Scale, double Left, double Top) Fit(GuiScene scene)
    {
        double scale = Math.Min(ActualWidth / scene.Width, ActualHeight / scene.Height);
        return (scale, (ActualWidth - (scene.Width * scale)) / 2, (ActualHeight - (scene.Height * scale)) / 2);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_scene is not { } scene || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        (double scale, double left, double top) = Fit(scene);
        var screen = new Rect(0, 0, scene.Width, scene.Height);

        dc.PushTransform(new TranslateTransform(left, top));
        dc.PushTransform(new ScaleTransform(scale, scale));
        dc.PushClip(new RectangleGeometry(screen));
        dc.DrawRectangle(Backdrop, null, screen);

        _images.Begin();

        // A CanvasGroup's objects are faded together, as one picture, so that where two of them
        // overlap is no darker than either. WPF's opacity push is such a layer.
        var open = new List<GuiLayer>();

        foreach (GuiItem item in scene.Items)
        {
            int shared = 0;

            while (shared < open.Count && shared < item.Groups.Count && open[shared] == item.Groups[shared])
                shared++;

            for (; open.Count > shared; open.RemoveAt(open.Count - 1))
                dc.Pop();

            for (; open.Count < item.Groups.Count; open.Add(item.Groups[open.Count]))
                dc.PushOpacity(item.Groups[open.Count].Opacity);

            DrawItem(dc, item);
        }

        foreach (GuiLayer _ in open)
            dc.Pop();

        _images.End();

        foreach (string unused in _gradientImages.Keys.Where(key => !_gradientImagesUsed.Contains(key)).ToList())
            _gradientImages.Remove(unused);

        _gradientImagesUsed.Clear();

        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    private void DrawItem(DrawingContext dc, GuiItem item)
    {
        dc.PushClip(new RectangleGeometry(ToRect(item.Clip)));
        dc.PushTransform(new MatrixTransform(
            item.Transform.M11, item.Transform.M12, item.Transform.M21,
            item.Transform.M22, item.Transform.M31, item.Transform.M32));
        dc.PushOpacity(item.Opacity);

        if (item.Border is { } border)
            DrawStroke(dc, item, border);

        if (item.BackgroundOpacity > 0)
        {
            Brush fill = Paint(item.Background, item.BackgroundOpacity, item.Gradient, item.Box);

            if (item.Corners.AreSquare)
                dc.DrawRectangle(fill, null, ToRect(item.Box));
            else
                dc.DrawGeometry(fill, null, Outline(item.Box, item.Corners, 0));
        }

        if (item.Shape is { Points.Count: > 1 } shape)
            DrawShape(dc, item, shape);

        if (item.Picture is { } picture)
            DrawPicture(dc, item, picture);

        if (item.Placeholder is { } label)
            DrawPlaceholder(dc, item.Box, label);

        if (item.Stroke is { } stroke)
            DrawStroke(dc, item, stroke);

        if (item.Text is { } text)
            DrawText(dc, item, text);

        foreach (GuiBox bar in item.ScrollBars)
            dc.DrawRectangle(Paint(item.ScrollBarColor, item.ScrollBarOpacity, null, bar), null, ToRect(bar));

        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    // -------------------------------------------------------------- shapes

    private static void DrawStroke(DrawingContext dc, GuiItem item, GuiStroke stroke) =>
        dc.DrawGeometry(
            null,
            PenFor(stroke, stroke.Thickness, item.Box),
            Outline(item.Box, item.Corners, stroke.Offset));

    private static void DrawShape(DrawingContext dc, GuiItem item, GuiShape shape)
    {
        var geometry = new StreamGeometry();

        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(new Point(shape.Points[0].X, shape.Points[0].Y), shape.Filled, shape.Closed);
            context.PolyLineTo([.. shape.Points.Skip(1).Select(point => new Point(point.X, point.Y))], true, true);
        }

        geometry.Freeze();

        dc.DrawGeometry(
            shape.Filled ? Frozen(ToColor(shape.Color, shape.Opacity)) : null,
            shape.Thickness > 0
                ? PenFor(new GuiStroke(shape.Color, shape.Opacity, shape.Thickness, 0, "Miter"), shape.Thickness, item.Box)
                : null,
            geometry);
    }

    private static Pen PenFor(GuiStroke stroke, double thickness, GuiBox box)
    {
        var pen = new Pen(Paint(stroke.Color, stroke.Opacity, stroke.Gradient, box), thickness)
        {
            LineJoin = stroke.Join switch
            {
                "Miter" => PenLineJoin.Miter,
                "Bevel" => PenLineJoin.Bevel,
                _ => PenLineJoin.Round,
            },
        };

        pen.Freeze();
        return pen;
    }

    /// <summary>The edge of a box moved outwards, with its corners rounded to match.</summary>
    private static Geometry Outline(GuiBox box, GuiCorners corners, double grow)
    {
        double left = box.X - grow, top = box.Y - grow, right = box.Right + grow, bottom = box.Bottom + grow;

        if (right <= left || bottom <= top)
            return Geometry.Empty;

        // A square corner stays square however far out the line is.
        double Radius(double radius) => radius <= 0 ? 0 : Math.Max(0, radius + grow);

        double topLeft = Radius(corners.TopLeft), topRight = Radius(corners.TopRight);
        double bottomRight = Radius(corners.BottomRight), bottomLeft = Radius(corners.BottomLeft);

        var geometry = new StreamGeometry();

        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(new Point(left + topLeft, top), isFilled: true, isClosed: true);
            context.LineTo(new Point(right - topRight, top), true, true);
            Corner(context, topRight, right, top + topRight);
            context.LineTo(new Point(right, bottom - bottomRight), true, true);
            Corner(context, bottomRight, right - bottomRight, bottom);
            context.LineTo(new Point(left + bottomLeft, bottom), true, true);
            Corner(context, bottomLeft, left, bottom - bottomLeft);
            context.LineTo(new Point(left, top + topLeft), true, true);
            Corner(context, topLeft, left + topLeft, top);
        }

        geometry.Freeze();
        return geometry;
    }

    private static void Corner(StreamGeometryContext context, double radius, double x, double y)
    {
        if (radius > 0)
            context.ArcTo(new Point(x, y), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, true);
    }

    private void DrawPicture(DrawingContext dc, GuiItem item, GuiPicture picture)
    {
        if (Images is null)
            return;

        ImageAsset asset = Images.Get(picture.Uri);

        if (asset.State != ImageAssetState.Ready)
        {
            DrawPlaceholder(dc, item.Box, asset.Reason is null ? picture.Uri : $"{picture.Uri}\n{asset.Reason}");
            return;
        }

        if (_images.Find(Images, picture, asset) is not { } bitmap)
            return;

        GuiVector? size = asset.IsThumbnail
            ? picture.GuessOriginalSize(asset.Width, asset.Height)
            : new GuiVector(asset.Width, asset.Height);

        if (size is null && picture.HasRegion)
        {
            DrawPlaceholder(dc, item.Box, $"{picture.Uri}\npart of an image, which needs the original");
            return;
        }

        GuiPicturePlan plan = size is { } original
            ? picture.Place(item.Box, original.X, original.Y)
            : (picture with { ScaleType = "Stretch" }).Place(item.Box, asset.Width, asset.Height);

        // The scaling mode belongs to a drawing, and cannot be pushed like the rest. A gradient's
        // transparency is a mask over the image; its colour is multiplied in band by band below.
        var drawing = new DrawingGroup
        {
            Opacity = picture.Opacity,
            OpacityMask = item.Gradient is { } fade && fade.Opacities.Any(point => point.Opacity < 1)
                ? Paint(new GuiColor(1, 1, 1), 1, fade with { Colors = [(0, new GuiColor(1, 1, 1))] }, item.Box)
                : null,
        };
        RenderOptions.SetBitmapScalingMode(
            drawing, picture.Pixelated ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);

        // Smoothed edges let the background through where two slices meet.
        if (plan.Parts.Count > 1)
            RenderOptions.SetEdgeMode(drawing, EdgeMode.Aliased);

        if (!item.Corners.AreSquare)
            drawing.ClipGeometry = Outline(item.Box, item.Corners, 0);

        using (DrawingContext inside = drawing.Open())
        {
            if (item.Gradient is { } gradient && gradient.Colors.Any(point => point.Color != new GuiColor(1, 1, 1)) &&
                GradientImage(bitmap, plan, item.Box, gradient, picture.Uri) is { } tinted)
            {
                inside.DrawImage(tinted, ToRect(item.Box));
            }
            else
            {
                DrawParts(inside, bitmap, plan, item.Box);
            }
        }

        dc.DrawDrawing(drawing);
    }

    private static void DrawParts(DrawingContext dc, BitmapSource bitmap, GuiPicturePlan plan, GuiBox box)
    {
        foreach (GuiPicturePart part in plan.Parts)
        {
            var brush = new ImageBrush(bitmap)
            {
                Viewbox = ToRect(part.Source),
                Viewport = ToRect(part.Target),
                ViewportUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.Fill,
                TileMode = plan.Repeats ? TileMode.Tile : TileMode.None,
            };

            brush.Freeze();
            dc.DrawRectangle(brush, null, ToRect(plan.Repeats ? box : part.Target));
        }
    }

    /// <summary>The largest object a gradient is multiplied into an image for, in pixels.</summary>
    private const int MaxGradientPixels = 2_000_000;

    private readonly Dictionary<string, BitmapSource> _gradientImages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gradientImagesUsed = new(StringComparer.Ordinal);

    /// <summary>
    /// The image as the object shows it, with a UIGradient's colour multiplied into every pixel,
    /// which WPF cannot do as it draws. Made at the object's size, once, and kept while it is
    /// drawn; null for an object too large, which is then drawn without the colour.
    /// </summary>
    private BitmapSource? GradientImage(BitmapSource bitmap, GuiPicturePlan plan, GuiBox box, GuiGradient gradient, string uri)
    {
        int width = (int)Math.Ceiling(box.Width), height = (int)Math.Ceiling(box.Height);

        if (width <= 0 || height <= 0 || (long)width * height > MaxGradientPixels)
            return null;

        string key = string.Join("|", uri, bitmap.GetHashCode(), width, height, gradient.Angle, gradient.OffsetX, gradient.OffsetY,
            string.Join(";", gradient.Colors.Select(point => $"{point.Time},{point.Color}")),
            string.Join(";", plan.Parts.Select(part => $"{part.Source}>{part.Target.X - box.X},{part.Target.Y - box.Y},{part.Target.Width},{part.Target.Height}")),
            plan.Repeats);

        _gradientImagesUsed.Add(key);

        if (_gradientImages.TryGetValue(key, out BitmapSource? known))
            return known;

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);

        using (DrawingContext context = visual.RenderOpen())
        {
            context.PushTransform(new TranslateTransform(-box.X, -box.Y));
            DrawParts(context, bitmap, plan, box);
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);

        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        target.CopyPixels(pixels, stride, 0);

        // The same line Paint lays a gradient along: through the offset centre, long enough that
        // the first and last colours land on the corners.
        double angle = gradient.Angle * Math.PI / 180;
        double across = Math.Cos(angle), down = Math.Sin(angle);
        double half = ((Math.Abs(across) * box.Width) + (Math.Abs(down) * box.Height)) / 2;
        double centreX = box.Width * (0.5 + gradient.OffsetX), centreY = box.Height * (0.5 + gradient.OffsetY);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double along = half > 0 ? ((((x + 0.5 - centreX) * across) + ((y + 0.5 - centreY) * down)) / (2 * half)) + 0.5 : 0;
                GuiColor tint = gradient.ColorAt(Math.Clamp(along, 0, 1));
                int at = (y * stride) + (x * 4);

                // Premultiplied, and scaling a channel down keeps it under its alpha.
                pixels[at] = (byte)(pixels[at] * tint.B);
                pixels[at + 1] = (byte)(pixels[at + 1] * tint.G);
                pixels[at + 2] = (byte)(pixels[at + 2] * tint.R);
            }
        }

        BitmapSource tinted = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        tinted.Freeze();
        _gradientImages[key] = tinted;
        return tinted;
    }

    private static void DrawPlaceholder(DrawingContext dc, GuiBox box, string label)
    {
        Rect rect = ToRect(box);
        dc.DrawRectangle(PlaceholderFill, PlaceholderPen, rect);

        if (box.Width < 40 || box.Height < 16)
            return;

        FormattedText text = GuiTextLayout.Format(label, PlaceholderFont, 14, PlaceholderInk);
        text.MaxTextWidth = box.Width;
        text.MaxTextHeight = box.Height;
        text.TextAlignment = TextAlignment.Center;
        text.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(text, new Point(box.X, box.Y + ((box.Height - text.Height) / 2)));
    }

    // ---------------------------------------------------------------- text

    private void DrawText(DrawingContext dc, GuiItem item, GuiText text)
    {
        double size = text.Scaled ? GuiTextLayout.FittingSize(text) : text.Size;
        Brush ink = Paint(text.Color, text.Opacity, item.Gradient, item.Box);
        FormattedText formatted = GuiTextLayout.Layout(text, size, ink);

        foreach (GuiTextSpan span in text.Spans)
        {
            if (span.Color is { } color)
            {
                formatted.SetForegroundBrush(
                    Paint(color, text.Opacity, item.Gradient, item.Box), span.Start, span.Length);
            }
        }

        Point origin = GuiTextLayout.Origin(text, formatted);
        (int start, int end) = Selected(text, formatted.Text.Length);
        int length = formatted.Text.Length, visible = Math.Min(text.Visible, length);

        foreach (GuiTextSpan span in text.Spans)
        {
            if (span.Mark is { } mark && Math.Min(span.Start + span.Length, visible) - span.Start is > 0 and var marked &&
                formatted.BuildHighlightGeometry(origin, span.Start, marked) is { } behind)
            {
                dc.DrawGeometry(Frozen(ToColor(mark, span.MarkOpacity * text.Opacity)), null, behind);
            }
        }

        // Measured in Studio: a light blue behind the letters, which turn white.
        if (end > start)
        {
            if (formatted.BuildHighlightGeometry(origin, start, end - start) is { } highlight)
                dc.DrawGeometry(SelectionFill, null, highlight);

            formatted.SetForegroundBrush(Brushes.White, start, end - start);
        }

        // MaxVisibleGraphemes: the rest are laid out where they would be, and not drawn.
        if (visible < length)
            formatted.SetForegroundBrush(Brushes.Transparent, visible, length - visible);

        Geometry? letters = null;

        // An outline around some of the letters is the outline around all of them, cut to the
        // room those take, widened so that the line's outer half is not cut off as well.
        void Outline(Pen pen, int from, int count)
        {
            letters ??= formatted.BuildGeometry(origin);

            if (from == 0 && count >= length)
            {
                dc.DrawGeometry(null, pen, letters);
                return;
            }

            if (formatted.BuildHighlightGeometry(origin, from, count) is not { } area)
                return;

            dc.PushClip(Geometry.Combine(area, area.GetWidenedPathGeometry(new Pen(Brushes.Black, pen.Thickness * 2)),
                GeometryCombineMode.Union, null));
            dc.DrawGeometry(null, pen, letters);
            dc.Pop();
        }

        // Twice the thickness and underneath, so the letters cover the half that is inside.
        if (text.Outline is { } outline && visible > 0)
            Outline(PenFor(outline, outline.Thickness * 2, item.Box), 0, visible);

        foreach (GuiTextSpan span in text.Spans)
        {
            if (span.Stroke is { } stroke && Math.Min(span.Start + span.Length, visible) - span.Start is > 0 and var stroked)
                Outline(PenFor(stroke with { Opacity = stroke.Opacity * text.Opacity }, stroke.Thickness * 2, item.Box), span.Start, stroked);
        }

        dc.DrawText(formatted, origin);

        if (text.Caret >= 0)
            DrawCaret(dc, text, formatted, origin, size);
    }

    private static (int Start, int End) Selected(GuiText text, int length)
    {
        if (text.ShowsPlaceholder || text.Caret < 0 || text.SelectionStart < 0)
            return (0, 0);

        int caret = Math.Min(text.Caret, length), anchor = Math.Min(text.SelectionStart, length);
        return (Math.Min(caret, anchor), Math.Max(caret, anchor));
    }

    /// <summary>A line before the letter at the caret, or after the last one.</summary>
    private static void DrawCaret(DrawingContext dc, GuiText text, FormattedText formatted, Point origin, double size)
    {
        IReadOnlyList<GuiBox> stops = GuiTextLayout.Carets(text, formatted, origin, size);
        GuiBox stop = stops[Math.Clamp(text.ShowsPlaceholder ? 0 : text.Caret, 0, stops.Count - 1)];

        var pen = new Pen(Frozen(ToColor(text.Color, 1)), Math.Max(1, size / 14));
        pen.Freeze();
        dc.DrawLine(pen, new Point(stop.X, stop.Y), new Point(stop.X, stop.Bottom));
    }

    // -------------------------------------------------------------- colour

    /// <summary>A colour, with a gradient multiplied into it if there is one.</summary>
    private static Brush Paint(GuiColor color, double opacity, GuiGradient? gradient, GuiBox box)
    {
        if (gradient is null)
            return Frozen(ToColor(color, opacity));

        double angle = gradient.Angle * Math.PI / 180;
        double across = Math.Cos(angle), down = Math.Sin(angle);

        // Long enough that the first and last colours land on the corners.
        double half = ((Math.Abs(across) * box.Width) + (Math.Abs(down) * box.Height)) / 2;
        double x = box.X + (box.Width * (0.5 + gradient.OffsetX)), y = box.Y + (box.Height * (0.5 + gradient.OffsetY));

        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(x - (across * half), y - (down * half)),
            EndPoint = new Point(x + (across * half), y + (down * half)),
        };

        // Colour and transparency have keypoints of their own, and WPF has one list.
        IEnumerable<double> times = gradient.Colors.Select(point => point.Time)
            .Concat(gradient.Opacities.Select(point => point.Time))
            .Distinct()
            .Order();

        foreach (double time in times)
        {
            GuiColor tint = gradient.ColorAt(time);
            brush.GradientStops.Add(new GradientStop(
                ToColor(
                    new GuiColor(color.R * tint.R, color.G * tint.G, color.B * tint.B),
                    opacity * gradient.OpacityAt(time)),
                time));
        }

        brush.Freeze();
        return brush;
    }

    private static Color ToColor(GuiColor color, double opacity) => Color.FromArgb(
        Channel(opacity), Channel(color.R), Channel(color.G), Channel(color.B));

    private static byte Channel(double value) => (byte)Math.Round(value * 255);

    private static Rect ToRect(GuiBox box) => new(box.X, box.Y, box.Width, box.Height);

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen DashedPen()
    {
        var pen = new Pen(Frozen(Color.FromRgb(0x8A, 0x91, 0x9E)), 1) { DashStyle = DashStyles.Dash };
        pen.Freeze();
        return pen;
    }
}
