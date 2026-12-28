using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Emulator.Core.Roblox;

namespace Emulator.App;

/// <summary>
/// Lays text out, for the canvas that draws it and for the script that asks how big it is.
/// </summary>
/// <remarks>
/// One piece of code for both, so that a label sized to its text is the size the text is drawn.
/// The canvas is on the window's thread and a script on its own, so nothing is shared between
/// threads. The pixels per dip are fixed for the same reason: the emulated screen has no DPI.
/// </remarks>
internal static class GuiTextLayout
{
    [ThreadStatic]
    private static Dictionary<string, FontFamily>? _families;

    /// <summary>The space the text takes in its area, in whole pixels.</summary>
    public static GuiVector Measure(GuiText text)
    {
        FormattedText formatted = Layout(text, text.Scaled ? FittingSize(text) : text.Size, Brushes.Black);

        double width = formatted.WidthIncludingTrailingWhitespace;

        // Measured in Studio: wrapped text is as wide as its widest line without the space it
        // broke at - 134 for a line in a 150-pixel label - not the width it was wrapped to.
        if (formatted.MaxTextWidth > 0)
            width = Math.Min(formatted.Width, formatted.MaxTextWidth);

        // Upwards, or a label of this size would be a fraction too narrow and wrap. The margin is
        // for heights that are whole apart from rounding; a width with one would be that fraction.
        return new GuiVector(Math.Ceiling(width), Math.Ceiling(formatted.Height - 0.01));
    }

    public static FormattedText Layout(GuiText text, double size, Brush ink)
    {
        FormattedText formatted = Format(text.Text, text.Font, size, ink);

        // Left to itself a line is as high as its largest letters, which a fixed height is not.
        double largest = text.Scaled ? size : text.Spans.Max(span => span.Size) ?? size;

        if (largest <= size)
            formatted.LineHeight = size * text.LineHeight;
        else if (text.LineHeight != 1)
            formatted.LineHeight = largest * text.LineHeight;

        formatted.TextAlignment = text.AlignX switch
        {
            0 => TextAlignment.Left,
            1 => TextAlignment.Right,
            _ => TextAlignment.Center,
        };

        foreach (GuiTextSpan span in text.Spans)
        {
            if (span.Weight is { } weight)
                formatted.SetFontWeight(FontWeight.FromOpenTypeWeight(weight), span.Start, span.Length);

            if (span.Italic)
                formatted.SetFontStyle(FontStyles.Italic, span.Start, span.Length);

            if (span.Size is { } spanSize && !text.Scaled)
                formatted.SetFontSize(EmSize(text.Font, spanSize * span.SizeFactor), span.Start, span.Length);
            else if (span.SizeFactor != 1)
                formatted.SetFontSize(EmSize(text.Font, SizeAt(text, size, span.Start) * span.SizeFactor), span.Start, span.Length);

            if (span.Underline)
                formatted.SetTextDecorations(TextDecorations.Underline, span.Start, span.Length);

            if (span.Strike)
                formatted.SetTextDecorations(TextDecorations.Strikethrough, span.Start, span.Length);
        }

        if (text.Area.Width > 0 && (text.Wrapped || text.Truncated))
        {
            formatted.MaxTextWidth = text.Area.Width;

            if (text.Truncated && text.Area.Height > 0)
            {
                formatted.MaxTextHeight = Math.Max(text.Area.Height, size * text.LineHeight);
                formatted.Trimming = TextTrimming.CharacterEllipsis;

                if (!text.Wrapped)
                    formatted.MaxLineCount = text.Text.Count(letter => letter == '\n') + 1;
            }
            else
            {
                formatted.Trimming = TextTrimming.None;
            }
        }

        return formatted;
    }

    /// <summary>The size a letter has from the spans before the one being applied.</summary>
    private static double SizeAt(GuiText text, double size, int index)
    {
        double found = size;

        foreach (GuiTextSpan span in text.Spans)
        {
            if (span.SizeFactor == 1 && span.Size is { } spanSize && !text.Scaled &&
                index >= span.Start && index < span.Start + span.Length)
            {
                found = spanSize;
            }
        }

        return found;
    }

    /// <summary>Where a text laid out by <see cref="Layout"/> is drawn from, in its area.</summary>
    public static Point Origin(GuiText text, FormattedText formatted)
    {
        GuiBox area = text.Area;

        // Without a width to align in, WPF aligns about the point it is given.
        double x = formatted.MaxTextWidth > 0 ? area.X : area.X + (area.Width * text.AlignX);
        return new Point(x, area.Y + ((area.Height - formatted.Height) * text.AlignY));
    }

    /// <summary>
    /// Where a caret goes before each letter and after the last, in screen pixels: its x, the
    /// top of its line and the line's height. For the engine to put a click's caret where the
    /// letters are drawn, and to move between lines.
    /// </summary>
    public static IReadOnlyList<GuiBox> Carets(GuiText text)
    {
        double size = text.Scaled ? FittingSize(text) : text.Size;
        FormattedText formatted = Layout(text, size, Brushes.Black);
        return Carets(text, formatted, Origin(text, formatted), size);
    }

    public static IReadOnlyList<GuiBox> Carets(GuiText text, FormattedText formatted, Point origin, double size)
    {
        int length = formatted.Text.Length;
        var stops = new GuiBox[length + 1];
        double height = size * text.LineHeight;

        if (length == 0 || text.ShowsPlaceholder)
        {
            double x = text.Area.X + (text.Area.Width * text.AlignX);

            if (length > 0 && formatted.BuildHighlightGeometry(origin, 0, 1) is { } first)
                x = first.Bounds.Left;

            Array.Fill(stops, new GuiBox(x, origin.Y + ((formatted.Height - height) / 2), 0, height));
            return stops;
        }

        Rect last = default;

        for (int index = 0; index < length; index++)
        {
            if (formatted.BuildHighlightGeometry(origin, index, 1) is not { } letter)
            {
                stops[index] = index == 0 ? new GuiBox(origin.X, origin.Y, 0, height) : stops[index - 1];
                continue;
            }

            last = letter.Bounds;
            stops[index] = new GuiBox(last.Left, last.Top, 0, last.Height);
        }

        // After a newline the caret is at the start of the next line, which has no letter yet.
        stops[length] = formatted.Text[^1] == '\n'
            ? new GuiBox(origin.X + ((formatted.MaxTextWidth > 0 ? text.Area.Width : 0) * text.AlignX),
                last.Bottom, 0, last.Height)
            : new GuiBox(last.Right, last.Top, 0, last.Height);

        return stops;
    }

    /// <summary>The largest whole size at which TextScaled text fits its area.</summary>
    public static double FittingSize(GuiText text)
    {
        int low = (int)Math.Ceiling(text.MinSize), high = Math.Max(low, (int)text.MaxSize);

        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            FormattedText formatted = Layout(text, middle, Brushes.Black);

            // MinWidth is the longest word, which would otherwise be broken to fit.
            if (formatted.Height <= text.Area.Height && formatted.MinWidth <= text.Area.Width)
                low = middle;
            else
                high = middle - 1;
        }

        return low;
    }

    public static FormattedText Format(string text, GuiFont font, double size, Brush ink) => new(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        new Typeface(
            FamilyFor(font.Family),
            font.Italic ? FontStyles.Italic : FontStyles.Normal,
            FontWeight.FromOpenTypeWeight(font.Weight),
            FontStretches.Normal),
        EmSize(font, size),
        ink,
        pixelsPerDip: 1);

    /// <summary>
    /// Roblox's TextSize is the height of a line. WPF's is the em, which is smaller.
    /// </summary>
    private static double EmSize(GuiFont font, double lineHeight) => lineHeight / FamilyFor(font.Family).LineSpacing;

    /// <summary>
    /// The nearest font this PC has. Roblox's own are not shipped with the emulator.
    /// </summary>
    private static string InstalledNames(string family) => family switch
    {
        "SourceSansPro" or "SourceSans" => "Source Sans Pro, Segoe UI",
        "Gotham" or "GothamSSm" or "Montserrat" or "BuilderSans" or "BuilderExtended" => "Montserrat, Gotham, Segoe UI",
        "Arial" or "LegacyArial" or "Arimo" or "Legacy" => "Arial",
        "Code" or "Inconsolata" or "RobotoMono" or "BuilderMono" => "Inconsolata, Consolas, Courier New",
        "Roboto" or "RobotoCondensed" => "Roboto, Segoe UI",
        "Merriweather" or "Garamond" or "Bodoni" or "RomanAntique" or "Antique" or "TimesNewRoman" => "Merriweather, Georgia, Times New Roman",
        _ => "Segoe UI",
    };

    private static FontFamily FamilyFor(string family)
    {
        string names = InstalledNames(family);
        _families ??= [];

        if (!_families.TryGetValue(names, out FontFamily? found))
            _families[names] = found = new FontFamily(names);

        return found;
    }
}
