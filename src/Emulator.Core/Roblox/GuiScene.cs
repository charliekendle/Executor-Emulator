using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text;

namespace Emulator.Core.Roblox;

/// <summary>
/// Everything on the emulated screen, in the order it is painted.
/// </summary>
/// <remarks>
/// Immutable, holding no Luau and no instances, because it is built on the VM thread and
/// drawn on the window's.
/// </remarks>
/// <param name="NotDrawn">What was asked for and left out or simplified, for the window to say.</param>
public sealed record GuiScene(
    double Width, double Height, IReadOnlyList<GuiItem> Items, IReadOnlyList<string> NotDrawn)
{
    /// <summary>Whether a TextBox has the focus, which is the only time the window sends keys.</summary>
    public bool TextFocused { get; init; }
}

public readonly record struct GuiBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    /// <summary>The overlap, with no width or height where there is none.</summary>
    public GuiBox Intersect(GuiBox other)
    {
        double x = Math.Max(X, other.X), y = Math.Max(Y, other.Y);
        return new(
            x, y,
            Math.Max(0, Math.Min(Right, other.Right) - x),
            Math.Max(0, Math.Min(Bottom, other.Bottom) - y));
    }
}

/// <summary>A Color3: each component from 0 to 1.</summary>
public readonly record struct GuiColor(double R, double G, double B);

/// <summary>One GuiObject.</summary>
/// <param name="Box">Where the layout put it, before <paramref name="Transform"/>.</param>
/// <param name="Transform">
/// Its own rotation and that of every ancestor, each about that object's centre.
/// </param>
/// <param name="Clip">In screen space, and applied after the transform.</param>
/// <param name="Opacity">What the CanvasGroups above it leave.</param>
public sealed record GuiItem(
    string Name, string ClassName, GuiBox Box, Matrix3x2 Transform, GuiBox Clip, double Opacity)
{
    public GuiColor Background { get; init; }

    public double BackgroundOpacity { get; init; }

    /// <summary>Colours the background and the text both, as a UIGradient does.</summary>
    public GuiGradient? Gradient { get; init; }

    /// <summary>The BorderSizePixel border. A UICorner turns it off.</summary>
    public GuiStroke? Border { get; init; }

    public GuiStroke? Stroke { get; init; }

    public GuiCorners Corners { get; init; }

    public GuiText? Text { get; init; }

    public GuiPicture? Picture { get; init; }

    /// <summary>Lines and corners rather than a box: what the Drawing library makes.</summary>
    public GuiShape? Shape { get; init; }

    /// <summary>What to write in the box standing in for something never drawn, or null.</summary>
    public string? Placeholder { get; init; }

    public IReadOnlyList<GuiBox> ScrollBars { get; init; } = [];

    /// <summary>
    /// The CanvasGroups this is inside, outermost first, each with its own opacity. The window
    /// fades each as one picture; <see cref="Opacity"/> leaves them out.
    /// </summary>
    public IReadOnlyList<GuiLayer> Groups { get; init; } = [];

    public GuiColor ScrollBarColor { get; init; }

    public double ScrollBarOpacity { get; init; }
}

/// <param name="Points">In screen pixels.</param>
/// <param name="Thickness">Of the line, which a filled shape has none of.</param>
public sealed record GuiShape(
    IReadOnlyList<GuiVector> Points, bool Closed, bool Filled, GuiColor Color, double Opacity, double Thickness);

/// <param name="Id">The same for every object in one CanvasGroup, and different from every other group's.</param>
public readonly record struct GuiLayer(int Id, double Opacity);

public readonly record struct GuiCorners(double TopLeft, double TopRight, double BottomRight, double BottomLeft)
{
    public bool AreSquare => this == default;
}

/// <param name="Offset">
/// How far the middle of the line is outside the edge of the object. Negative is inside.
/// </param>
/// <param name="Join">A LineJoinMode: Round, Bevel or Miter.</param>
public sealed record GuiStroke(
    GuiColor Color, double Opacity, double Thickness, double Offset, string Join, GuiGradient? Gradient = null);

/// <param name="Angle">In degrees, clockwise from left to right.</param>
/// <param name="OffsetX">A share of the object's width.</param>
/// <param name="OffsetY">A share of the object's height.</param>
public sealed record GuiGradient(
    double Angle, double OffsetX, double OffsetY,
    IReadOnlyList<(double Time, GuiColor Color)> Colors,
    IReadOnlyList<(double Time, double Opacity)> Opacities)
{
    public GuiColor ColorAt(double time) => At(Colors, time, static (a, b, t) => new(
        a.R + ((b.R - a.R) * t), a.G + ((b.G - a.G) * t), a.B + ((b.B - a.B) * t)));

    public double OpacityAt(double time) => At(Opacities, time, static (a, b, t) => a + ((b - a) * t));

    private static T At<T>(IReadOnlyList<(double Time, T Value)> points, double time, Func<T, T, double, T> mix)
    {
        for (int i = 1; i < points.Count; i++)
        {
            (double start, T from) = points[i - 1];
            (double end, T to) = points[i];

            if (time <= end)
                return end > start ? mix(from, to, Math.Clamp((time - start) / (end - start), 0, 1)) : to;
        }

        return points[^1].Value;
    }
}

/// <param name="Family">A Roblox family name such as <c>SourceSansPro</c>, without path or extension.</param>
/// <param name="Weight">100 to 900.</param>
public readonly record struct GuiFont(string Family, int Weight, bool Italic);

public sealed record GuiText(string Text, GuiColor Color, double Opacity, double Size, GuiFont Font)
{
    public bool Scaled { get; init; }

    /// <summary>The limits a UITextSizeConstraint puts on scaled text.</summary>
    public double MinSize { get; init; } = 1;

    public double MaxSize { get; init; } = 100;

    public bool Wrapped { get; init; }

    public bool Truncated { get; init; }

    /// <summary>0 for left or top, 0.5 for centre, 1 for right or bottom.</summary>
    public double AlignX { get; init; }

    public double AlignY { get; init; }

    public double LineHeight { get; init; } = 1;

    /// <summary>An outline around the letters, from TextStroke or a contextual UIStroke.</summary>
    public GuiStroke? Outline { get; init; }

    /// <summary>The parts RichText styles differently. Later ones win.</summary>
    public IReadOnlyList<GuiTextSpan> Spans { get; init; } = [];

    /// <summary>The space inside a UIPadding, which moves text but not the background.</summary>
    public GuiBox Area { get; init; }

    /// <summary>Where the caret is drawn, as an index into <see cref="Text"/>, or -1 for none.</summary>
    public int Caret { get; init; } = -1;

    /// <summary>The selection's other end, as an index into <see cref="Text"/>, or -1 for none.</summary>
    public int SelectionStart { get; init; } = -1;

    /// <summary>Whether <see cref="Text"/> is the placeholder, so the caret goes before it.</summary>
    public bool ShowsPlaceholder { get; init; }

    /// <summary>
    /// Where MaxVisibleGraphemes starts hiding letters. They keep their room, so the rest stay
    /// where they would be with all of it showing.
    /// </summary>
    public int Visible { get; init; } = int.MaxValue;
}

public sealed record GuiTextSpan(int Start, int Length)
{
    public GuiColor? Color { get; init; }

    public double? Size { get; init; }

    public int? Weight { get; init; }

    public bool Italic { get; init; }

    public bool Underline { get; init; }

    public bool Strike { get; init; }

    /// <summary>A share of the size the span would otherwise have: SmallCaps' lower case letters.</summary>
    public double SizeFactor { get; init; } = 1;

    /// <summary>A <c>stroke</c> tag's outline around these letters.</summary>
    public GuiStroke? Stroke { get; init; }

    /// <summary>A <c>mark</c> tag's colour behind these letters, and its opacity.</summary>
    public GuiColor? Mark { get; init; }

    public double MarkOpacity { get; init; } = 1;
}

/// <summary>Roblox's rich text markup, turned into plain text and the spans that style it.</summary>
/// <remarks>
/// Text whose tags do not match up is shown as it was written, which is what Roblox does.
/// </remarks>
internal static class GuiRichText
{
    public static (string Text, IReadOnlyList<GuiTextSpan> Spans) Parse(string source)
    {
        var text = new StringBuilder();
        var open = new Stack<(string Tag, GuiTextSpan Style)>();

        // Closed innermost first, so an inner style has to be listed after the outer one.
        var spans = new List<GuiTextSpan>();

        for (int i = 0; i < source.Length;)
        {
            if (source[i] != '<')
            {
                int next = source.IndexOf('<', i);
                next = next < 0 ? source.Length : next;
                text.Append(WebUtility.HtmlDecode(source[i..next]));
                i = next;
                continue;
            }

            int end = source.IndexOf('>', i);

            if (end < 0)
                return (source, []);

            string tag = source[(i + 1)..end].Trim();
            i = end + 1;

            if (tag.StartsWith("!--", StringComparison.Ordinal))
                continue;

            if (tag is "br/" or "br /")
            {
                text.Append('\n');
                continue;
            }

            if (tag.StartsWith('/'))
            {
                if (!open.TryPop(out (string Tag, GuiTextSpan Style) opened) || opened.Tag != tag[1..].Trim())
                    return (source, []);

                int start = opened.Style.Start, length = text.Length - start;

                if (opened.Tag is "sc" or "smallcaps")
                    spans.AddRange(SmallCaps(text, start, length));

                // Measured: both draw capitals, and SmallCaps the lower case ones at about 0.8 of the
                // size, from a cap height of 14 pixels against 17 in 30-pixel GothamBold.
                if (opened.Tag is "uc" or "uppercase" or "sc" or "smallcaps")
                {
                    for (int at = start; at < text.Length; at++)
                        text[at] = char.ToUpperInvariant(text[at]);
                }

                spans.Add(opened.Style with { Length = length });
                continue;
            }

            string name = tag.Split(' ', 2)[0];

            if (Style(name, tag, text.Length) is not { } style)
                return (source, []);

            open.Push((name, style));
        }

        if (open.Count > 0)
            return (source, []);

        spans.Reverse();
        return (text.ToString(), spans);
    }

    private static GuiTextSpan? Style(string name, string tag, int start)
    {
        var span = new GuiTextSpan(start, 0);

        return name switch
        {
            "b" => span with { Weight = 700 },
            "i" => span with { Italic = true },
            "u" => span with { Underline = true },
            "s" => span with { Strike = true },
            "font" => span with
            {
                Color = Color(Attribute(tag, "color")),
                Size = double.TryParse(
                    Attribute(tag, "size"), NumberStyles.Float, CultureInfo.InvariantCulture, out double size) &&
                    size is >= 1 and <= 100 ? size : null,
                Weight = Weight(Attribute(tag, "weight")),
            },

            "stroke" => span with
            {
                Stroke = new GuiStroke(
                    Color(Attribute(tag, "color")) ?? new GuiColor(0, 0, 0),
                    1 - Unit(Number(Attribute(tag, "transparency")) ?? 0),
                    Math.Clamp(Number(Attribute(tag, "thickness")) ?? 1, 0, 100),
                    0,
                    Attribute(tag, "joins") switch { "bevel" => "Bevel", "miter" => "Miter", _ => "Round" }),
            },
            "mark" => span with
            {
                Mark = Color(Attribute(tag, "color")) ?? new GuiColor(1, 1, 0),
                MarkOpacity = 1 - Unit(Number(Attribute(tag, "transparency")) ?? 0),
            },
            "sc" or "smallcaps" or "uc" or "uppercase" => span,
            _ => null,
        };
    }

    /// <summary>A span for each run of lower case letters, which SmallCaps draws smaller.</summary>
    private static IEnumerable<GuiTextSpan> SmallCaps(StringBuilder text, int start, int length)
    {
        for (int at = start; at < start + length;)
        {
            if (!char.IsLower(text[at]))
            {
                at++;
                continue;
            }

            int run = at;

            while (at < start + length && char.IsLower(text[at]))
                at++;

            yield return new GuiTextSpan(run, at - run) { SizeFactor = 0.8 };
        }
    }

    private static double? Number(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
            ? number
            : null;

    private static double Unit(double value) => Math.Clamp(value, 0, 1);

    private static string? Attribute(string tag, string name)
    {
        int at = tag.IndexOf($" {name}=", StringComparison.Ordinal);

        if (at < 0 || at + name.Length + 2 >= tag.Length)
            return null;

        int open = at + name.Length + 2;
        int close = tag[open] is '"' or '\'' ? tag.IndexOf(tag[open], open + 1) : -1;
        return close < 0 ? null : tag[(open + 1)..close];
    }

    private static GuiColor? Color(string? value)
    {
        if (value is null)
            return null;

        if (value.StartsWith('#') && value.Length == 7 &&
            int.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int hex))
        {
            return new GuiColor((hex >> 16) / 255.0, ((hex >> 8) & 255) / 255.0, (hex & 255) / 255.0);
        }

        if (!value.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase) || !value.EndsWith(')'))
            return null;

        string[] parts = value[4..^1].Split(',');

        return parts.Length == 3 &&
            byte.TryParse(parts[0], NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, null, out byte r) &&
            byte.TryParse(parts[1], NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, null, out byte g) &&
            byte.TryParse(parts[2], NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, null, out byte b)
                ? new GuiColor(r / 255.0, g / 255.0, b / 255.0)
                : null;
    }

    private static int? Weight(string? value) => value?.ToLowerInvariant() switch
    {
        "thin" => 100,
        "extralight" => 200,
        "light" => 300,
        "regular" => 400,
        "medium" => 500,
        "semibold" => 600,
        "bold" => 700,
        "extrabold" => 800,
        "heavy" => 900,
        { } number when int.TryParse(number, out int weight) && weight is >= 100 and <= 900 => weight,
        _ => null,
    };
}
