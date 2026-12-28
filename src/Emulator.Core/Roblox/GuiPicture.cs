namespace Emulator.Core.Roblox;

/// <summary>The image of an ImageLabel or ImageButton, and how it fills the object.</summary>
/// <param name="Uri">As the script wrote it. Nothing has checked it.</param>
/// <param name="Color">Multiplied into every pixel.</param>
public sealed record GuiPicture(string Uri, GuiColor Color, double Opacity)
{
    /// <summary>A ScaleType: Stretch, Slice, Tile, Fit or Crop.</summary>
    public string ScaleType { get; init; } = "Stretch";

    /// <summary>In pixels of the original image, measured from <see cref="Region"/>.</summary>
    public GuiBox SliceCenter { get; init; }

    public double SliceScale { get; init; } = 1;

    /// <summary>The size of one tile on the screen.</summary>
    public GuiVector TileSize { get; init; }

    /// <summary>ImageRectOffset and ImageRectSize, in pixels of the original. Empty for all of it.</summary>
    public GuiBox Region { get; init; }

    public bool Pixelated { get; init; }

    public bool HasRegion => Region.Width > 0 && Region.Height > 0;

    /// <summary>Works out which parts of an image go where.</summary>
    /// <param name="width">The original image's width in pixels.</param>
    /// <param name="height">The original image's height in pixels.</param>
    public GuiPicturePlan Place(GuiBox box, double width, double height)
    {
        var whole = new GuiBox(0, 0, width, height);
        GuiBox source = HasRegion ? Region.Intersect(whole) : whole;

        if (source.Width <= 0 || source.Height <= 0 || box.Width <= 0 || box.Height <= 0)
            return new GuiPicturePlan([], false);

        GuiPicturePart Part(GuiBox from, GuiBox to) => new(
            new GuiBox(from.X / width, from.Y / height, from.Width / width, from.Height / height), to);

        switch (ScaleType)
        {
            case "Tile":
                // A tile smaller than a pixel cannot be seen, and there would be millions.
                return new GuiPicturePlan(
                    [Part(source, new GuiBox(box.X, box.Y, Math.Max(1, TileSize.X), Math.Max(1, TileSize.Y)))], true);

            case "Fit":
            {
                double scale = Math.Min(box.Width / source.Width, box.Height / source.Height);
                double across = source.Width * scale, down = source.Height * scale;

                return new GuiPicturePlan(
                    [Part(source, new GuiBox(
                        box.X + ((box.Width - across) / 2), box.Y + ((box.Height - down) / 2), across, down))],
                    false);
            }

            case "Crop":
            {
                double scale = Math.Max(box.Width / source.Width, box.Height / source.Height);
                double across = box.Width / scale, down = box.Height / scale;

                return new GuiPicturePlan(
                    [Part(new GuiBox(
                        source.X + ((source.Width - across) / 2), source.Y + ((source.Height - down) / 2), across, down),
                        box)],
                    false);
            }

            case "Slice":
            {
                IReadOnlyList<(double From, double Size, double To, double Length)> columns = Slices(
                    source.X, source.Width, SliceCenter.X, SliceCenter.Right, box.X, box.Width);
                IReadOnlyList<(double From, double Size, double To, double Length)> rows = Slices(
                    source.Y, source.Height, SliceCenter.Y, SliceCenter.Bottom, box.Y, box.Height);

                return new GuiPicturePlan(
                    [.. from row in rows
                        from column in columns
                        select Part(
                            new GuiBox(column.From, row.From, column.Size, row.Size),
                            new GuiBox(column.To, row.To, column.Length, row.Length))],
                    false);
            }

            default:
                return new GuiPicturePlan([Part(source, box)], false);
        }
    }

    /// <summary>One axis of a nine-slice: the two ends keep their size and the middle stretches.</summary>
    private IReadOnlyList<(double From, double Size, double To, double Length)> Slices(
        double from, double size, double min, double max, double to, double length)
    {
        min = Math.Clamp(min, 0, size);
        max = Math.Clamp(max, min, size);

        // A SliceCenter that was never set is empty and at the origin. It would make the
        // whole image one end.
        if (max <= 0)
            return [(from, size, to, length)];

        double start = min * SliceScale, end = (size - max) * SliceScale;

        if (start + end > length)
        {
            double shrink = length / (start + end);
            start *= shrink;
            end *= shrink;
        }

        // A centre with no width, such as Rect(100, 100, 100, 100), stretches the line there.
        double middle = Math.Max(max - min, Math.Min(1, size));
        double middleFrom = Math.Clamp(min, 0, size - middle);

        (double From, double Size, double To, double Length)[] slices =
        [
            (from, min, to, start),
            (from + middleFrom, middle, to + start, length - start - end),
            (from + max, size - max, to + length - end, end),
        ];

        return [.. slices.Where(slice => slice.Size > 0 && slice.Length > 0)];
    }

    /// <summary>
    /// The original image's size, for one that is only available as a thumbnail, or null if
    /// what the script set does not give it away.
    /// </summary>
    /// <remarks>
    /// SliceCenter and the ImageRect are in pixels of the original, and a thumbnail is scaled.
    /// A nine-slice nearly always has equal margins, so its two edges add up to the original
    /// size. That is believed only if it gives the shape the thumbnail has.
    /// </remarks>
    public GuiVector? GuessOriginalSize(double thumbnailWidth, double thumbnailHeight)
    {
        if (HasRegion)
            return null;

        if (ScaleType != "Slice")
            return new GuiVector(thumbnailWidth, thumbnailHeight);

        double width = SliceCenter.X + SliceCenter.Right, height = SliceCenter.Y + SliceCenter.Bottom;

        return width > 0 && height > 0 &&
            Math.Abs((width / height * thumbnailHeight / thumbnailWidth) - 1) < 0.03
                ? new GuiVector(width, height)
                : null;
    }
}

/// <param name="Source">The part of the image to take, as fractions of its size.</param>
public readonly record struct GuiPicturePart(GuiBox Source, GuiBox Target);

/// <param name="Repeats">Whether the one part is repeated until the object is full.</param>
public sealed record GuiPicturePlan(IReadOnlyList<GuiPicturePart> Parts, bool Repeats);
