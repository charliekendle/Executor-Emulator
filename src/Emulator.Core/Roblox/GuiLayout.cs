namespace Emulator.Core.Roblox;

/// <summary>A size or a point in pixels.</summary>
public readonly record struct GuiVector(double X, double Y)
{
    public static GuiVector operator +(GuiVector a, GuiVector b) => new(a.X + b.X, a.Y + b.Y);

    public static GuiVector operator -(GuiVector a, GuiVector b) => new(a.X - b.X, a.Y - b.Y);

    public static GuiVector operator *(GuiVector a, double scale) => new(a.X * scale, a.Y * scale);

    public static GuiVector Max(GuiVector a, GuiVector b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    /// <summary>The component along an axis: 0 for X, 1 for Y.</summary>
    public double this[int axis] => axis == 0 ? X : Y;

    public static GuiVector OnAxis(int axis, double along, double across) =>
        axis == 0 ? new(along, across) : new(across, along);
}

/// <summary>A UDim: a share of some length plus a number of pixels.</summary>
internal readonly record struct GuiDim(double Scale, double Offset)
{
    public double Resolve(double length, double uiScale) => (Scale * length) + (Offset * uiScale);
}

internal readonly record struct GuiDim2(GuiDim X, GuiDim Y)
{
    public GuiVector Resolve(GuiVector size, double uiScale) =>
        new(X.Resolve(size.X, uiScale), Y.Resolve(size.Y, uiScale));
}

internal enum GuiKind
{
    /// <summary>Not part of a GUI. Its GUI children are laid out against its nearest GUI ancestor.</summary>
    Other,
    Object,
    ScrollingFrame,
    ListLayout,
    GridLayout,
    PageLayout,
    TableLayout,
    FlexItem,
    Padding,
    Scale,
    SizeConstraint,
    AspectRatioConstraint,
    TextSizeConstraint,
}

/// <summary>
/// One instance as the layout sees it: the properties that move things, already read out of
/// Luau, and the children in the order they were added.
/// </summary>
internal sealed class GuiNode(RobloxInstance instance, GuiKind kind)
{
    public RobloxInstance Instance { get; } = instance;

    public GuiKind Kind { get; } = kind;

    public List<GuiNode> Children { get; } = [];

    /// <summary>Sizes already measured, by the space offered and the scale in force.</summary>
    public Dictionary<(GuiVector Available, double UiScale), GuiVector> Measured { get; } = [];

    // GuiObject
    public GuiDim2 Position, Size;
    public GuiVector AnchorPoint;
    public bool Visible = true;
    public double LayoutOrder, Rotation;
    public string SizeConstraint = "RelativeXY";
    public bool AutomaticX, AutomaticY;

    /// <summary>What a text object says, before any UIScale. Null for one that is empty.</summary>
    public GuiText? Text;

    /// <summary>Text already measured. Kept with the node, so until something about the text changes.</summary>
    public Dictionary<(GuiVector Area, double UiScale, bool Whole), GuiVector> MeasuredText { get; } = [];

    // ScrollingFrame
    public GuiDim2 CanvasSize;
    public GuiVector CanvasPosition;
    public bool AutomaticCanvasX, AutomaticCanvasY;
    public double ScrollBarThickness;
    public string ScrollingDirection = "XY", VerticalScrollBarInset = "None", HorizontalScrollBarInset = "None";

    // UIListLayout and UIGridLayout
    public bool Horizontal, Wraps, SortByLayoutOrder;
    public string HorizontalAlignment = "Left", VerticalAlignment = "Top", StartCorner = "TopLeft";
    public GuiDim Padding;
    public GuiDim2 CellSize, CellPadding;
    public int MaxCells;

    // UIListLayout's flex, and UIFlexItem. ItemLineAlignment is on both.
    public string HorizontalFlex = "None", VerticalFlex = "None", ItemLineAlignment = "Automatic", FlexMode = "None";
    public double GrowRatio = 1, ShrinkRatio = 1;

    // UIPageLayout. The position is the engine's, in pages from the first, and moves during a turn.
    public bool Circular;
    public double PagePosition;

    // UITableLayout
    public bool FillColumns, FillRows, ColumnMajor;
    public GuiDim2 TablePadding;

    // UIPadding, UIScale and the constraints
    public GuiDim PaddingLeft, PaddingRight, PaddingTop, PaddingBottom;
    public double Scale = 1, AspectRatio = 1;
    public GuiVector MinSize, MaxSize = new(double.PositiveInfinity, double.PositiveInfinity);
    public bool ScaleWithParent, HeightDominant;
    public double MinTextSize = 1, MaxTextSize = 100;

    public bool IsObject => Kind is GuiKind.Object or GuiKind.ScrollingFrame;

    public GuiNode? Modifier(GuiKind kind) => Children.Find(child => child.Kind == kind);
}

/// <summary>What the layout worked out for one instance.</summary>
/// <param name="Content">
/// <c>AbsoluteContentSize</c> on a layout and <c>AbsoluteCanvasSize</c> on a ScrollingFrame.
/// </param>
/// <param name="Inner">
/// <c>AbsoluteCellSize</c> on a grid and <c>AbsoluteWindowSize</c> on a ScrollingFrame.
/// </param>
/// <param name="Count"><c>AbsoluteCellCount</c> on a grid.</param>
/// <param name="TextBounds">The size of a text object's text, as drawn.</param>
/// <param name="TextOverflows">Whether there is more text than the object has room for.</param>
internal sealed record GuiRect(
    GuiVector Position, GuiVector Size, double Rotation = 0,
    GuiVector Content = default, GuiVector Inner = default, GuiVector Count = default,
    GuiVector TextBounds = default, bool TextOverflows = false)
{
    public static readonly GuiRect Empty = new(default, default);
}

/// <summary>
/// Turns a GUI tree into absolute rectangles, by Roblox's documented rules.
/// </summary>
/// <remarks>
/// A tree walk in two halves. <see cref="Measure"/> answers how big an object is in a given
/// space and <see cref="Arrange"/> places it and its children. They are separate because
/// <c>AutomaticSize</c> has to know the size of the children before the object has one.
/// <para>
/// No Luau and no WPF. The nodes are a snapshot, so this can be tested with numbers and the
/// result can cross to another thread.
/// </para>
/// </remarks>
/// <param name="measureText">
/// The size of a node's text in an area, at a scale. The last argument asks for all of the text
/// even if the object would truncate it.
/// </param>
internal sealed class GuiLayout(Func<GuiNode, GuiVector, double, bool, GuiVector> measureText)
{
    /// <summary>Stands for no limit, as infinity is not a size that text can be laid out in.</summary>
    public const double Unlimited = 1_000_000;

    /// <summary>
    /// How many automatically sized objects may be measured before the rest are taken at
    /// their plain Size.
    /// </summary>
    /// <remarks>
    /// An object that sizes to its children measures them more than once, so nesting such
    /// objects with scaled sizes multiplies the work at each level. No real interface comes
    /// near this. A script written to would otherwise hang the emulator where neither Stop
    /// nor the timeout can reach.
    /// </remarks>
    private const int AutomaticBudget = 500_000;

    private int _automaticMeasures;

    /// <summary>True if the budget ran out, so some automatic sizes were not worked out.</summary>
    public bool GaveUp { get; private set; }

    public Dictionary<RobloxInstance, GuiRect> Rects { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>Lays out everything under a ScreenGui, whose own rectangle is given.</summary>
    public void ArrangeRoot(GuiNode root, GuiVector position, GuiVector size)
    {
        Rects[root.Instance] = new GuiRect(position, size);
        ArrangeChildren(root, position, size, size, root.Modifier(GuiKind.Scale)?.Scale ?? 1, 0);
    }

    /// <summary>
    /// Arranges an object with no GUI parent: a real client measures it against nothing
    /// and puts it at the origin, and its children lay out from there as usual.
    /// </summary>
    public void ArrangeDetached(GuiNode root) =>
        Arrange(root, default, Measure(root, default, 1), 1, 0);

    // ------------------------------------------------------------- measure

    /// <summary>The size of an object offered <paramref name="available"/> by its parent.</summary>
    private GuiVector Measure(GuiNode node, GuiVector available, double uiScale)
    {
        if (node.Measured.TryGetValue((available, uiScale), out GuiVector known))
            return known;

        GuiVector basis = node.SizeConstraint switch
        {
            "RelativeXX" => new(available.X, available.X),
            "RelativeYY" => new(available.Y, available.Y),
            _ => available,
        };

        GuiVector size = GuiVector.Max(node.Size.Resolve(basis, uiScale), default);

        bool automatic = node.AutomaticX || node.AutomaticY;

        if (automatic && ++_automaticMeasures > AutomaticBudget)
        {
            GaveUp = true;
            automatic = false;
        }

        if (automatic)
        {
            GuiVector content = ContentExtent(node, size, uiScale);

            size = new(
                node.AutomaticX ? Math.Max(size.X, content.X) : size.X,
                node.AutomaticY ? Math.Max(size.Y, content.Y) : size.Y);

            // Settling the width can change the height: a list that wraps, or a child sized
            // from its parent's width.
            if (node.AutomaticX && node.AutomaticY)
                size = new(size.X, Math.Max(size.Y, ContentExtent(node, size, uiScale).Y));
        }

        size = Constrain(node, size, available, uiScale);

        // UIScale multiplies the finished size, limits included.
        size *= node.Modifier(GuiKind.Scale)?.Scale ?? 1;

        node.Measured[(available, uiScale)] = size;
        return size;
    }

    private static GuiVector Constrain(GuiNode node, GuiVector size, GuiVector available, double uiScale)
    {
        if (node.Modifier(GuiKind.SizeConstraint) is { } limits)
        {
            size = new(
                Math.Max(Math.Min(size.X, limits.MaxSize.X * uiScale), limits.MinSize.X * uiScale),
                Math.Max(Math.Min(size.Y, limits.MaxSize.Y * uiScale), limits.MinSize.Y * uiScale));
        }

        if (node.Modifier(GuiKind.AspectRatioConstraint) is not { AspectRatio: > 0 } aspect)
            return size;

        // Within its own size there is one largest rectangle of a given shape. Within the
        // parent, the dominant axis is kept unless the other then sticks out.
        GuiVector limit = size;

        if (aspect.ScaleWithParent)
        {
            limit = available;
            size = aspect.HeightDominant
                ? new(size.Y * aspect.AspectRatio, size.Y)
                : new(size.X, size.X / aspect.AspectRatio);

            if (size.X <= limit.X && size.Y <= limit.Y)
                return size;
        }

        double width = Math.Min(limit.X, limit.Y * aspect.AspectRatio);
        return new(width, width / aspect.AspectRatio);
    }

    /// <summary>How big an object would have to be to hold its children and its text, padding included.</summary>
    private GuiVector ContentExtent(GuiNode node, GuiVector size, double uiScale)
    {
        (GuiVector start, GuiVector end) = PaddingOf(node, size, uiScale);
        GuiVector inner = GuiVector.Max(size - start - end, default);

        GuiVector? extent = ChildrenExtent(node, inner, uiScale);

        if (node.Text is not null)
            extent = GuiVector.Max(extent ?? default, TextExtent(node, inner, start + end, uiScale));

        return extent is { } needed ? needed + start + end : default;
    }

    /// <summary>
    /// The text in the space an automatic size could grow to: no limit, unless a
    /// UISizeConstraint sets one.
    /// </summary>
    private GuiVector TextExtent(GuiNode node, GuiVector inner, GuiVector padding, double uiScale)
    {
        GuiVector limit = node.Modifier(GuiKind.SizeConstraint)?.MaxSize ?? new(Unlimited, Unlimited);

        double Room(bool automatic, int axis) => automatic
            ? Math.Clamp((limit[axis] * uiScale) - padding[axis], 0, Unlimited)
            : inner[axis];

        return measureText(node, new(Room(node.AutomaticX, 0), Room(node.AutomaticY, 1)), uiScale, true);
    }

    /// <summary>The space the children occupy from the content's corner, or null if there are none.</summary>
    private GuiVector? ChildrenExtent(GuiNode node, GuiVector inner, double uiScale)
    {
        GuiVector? extent = null;

        if (LayoutOf(node) is { } layout)
        {
            Placement placement = Place(node, layout, inner, uiScale);

            if (placement.Items.Count > 0)
                extent = placement.Content;
        }

        foreach (GuiNode child in FreeChildren(node))
        {
            if (!child.Visible)
                continue;

            GuiVector size = Measure(child, inner, uiScale);
            GuiVector corner = FreePosition(child, inner, size, uiScale) + size;
            extent = GuiVector.Max(extent ?? default, corner);
        }

        return extent;
    }

    // ------------------------------------------------------------- arrange

    private void Arrange(GuiNode node, GuiVector position, GuiVector size, double uiScale, double rotation)
    {
        rotation += node.Rotation;
        uiScale *= node.Modifier(GuiKind.Scale)?.Scale ?? 1;

        if (node.Kind == GuiKind.ScrollingFrame)
        {
            ArrangeScrollingFrame(node, position, size, uiScale, rotation);
            return;
        }

        GuiVector bounds = default;
        bool overflows = false;

        if (node.Text is not null)
        {
            (GuiVector start, GuiVector end) = PaddingOf(node, size, uiScale);
            GuiVector area = GuiVector.Max(size - start - end, default);
            bounds = measureText(node, area, uiScale, false);

            // Truncated text always fits, so it is the whole of it that has to.
            GuiVector whole = node.Text.Truncated ? measureText(node, area, uiScale, true) : bounds;
            overflows = whole.X > area.X || whole.Y > area.Y;
        }

        Rects[node.Instance] = new GuiRect(position, size, rotation, TextBounds: bounds, TextOverflows: overflows);
        ArrangeChildren(node, position, size, size, uiScale, rotation);
    }

    private void ArrangeScrollingFrame(
        GuiNode node, GuiVector position, GuiVector size, double uiScale, double rotation)
    {
        bool scrollsX = node.ScrollingDirection != "Y", scrollsY = node.ScrollingDirection != "X";
        double bar = node.ScrollBarThickness * uiScale;

        // A bar takes room, which can be what makes the other one necessary, so this settles
        // in at most three passes.
        bool barX = false, barY = false;
        GuiVector canvas = size;

        for (int pass = 0; pass < 3; pass++)
        {
            GuiVector area = GuiVector.Max(default, new(
                size.X - (TakesRoom(node.VerticalScrollBarInset, barY) ? bar : 0),
                size.Y - (TakesRoom(node.HorizontalScrollBarInset, barX) ? bar : 0)));

            canvas = GuiVector.Max(node.CanvasSize.Resolve(size, uiScale), area);

            if (node.AutomaticCanvasX || node.AutomaticCanvasY)
            {
                GuiVector content = ContentExtent(node, canvas, uiScale);
                canvas = new(
                    node.AutomaticCanvasX ? Math.Max(canvas.X, content.X) : canvas.X,
                    node.AutomaticCanvasY ? Math.Max(canvas.Y, content.Y) : canvas.Y);
            }

            bool needsX = scrollsX && canvas.X > area.X, needsY = scrollsY && canvas.Y > area.Y;

            if (needsX == barX && needsY == barY)
                break;

            barX |= needsX;
            barY |= needsY;
        }

        GuiVector window = GuiVector.Max(default, new(size.X - (barY ? bar : 0), size.Y - (barX ? bar : 0)));
        GuiVector furthest = GuiVector.Max(canvas - window, default);

        var scrolled = new GuiVector(
            Math.Clamp(node.CanvasPosition.X, 0, furthest.X),
            Math.Clamp(node.CanvasPosition.Y, 0, furthest.Y));

        Rects[node.Instance] = new GuiRect(position, size, rotation, Content: canvas, Inner: window);
        ArrangeChildren(node, position - scrolled, canvas, size, uiScale, rotation);
    }

    private static bool TakesRoom(string inset, bool visible) => inset == "Always" || (inset == "ScrollBar" && visible);

    /// <param name="paddingBasis">What a UIPadding's scale is a share of: the object's own size.</param>
    private void ArrangeChildren(
        GuiNode node, GuiVector position, GuiVector size, GuiVector paddingBasis, double uiScale, double rotation)
    {
        (GuiVector start, GuiVector end) = PaddingOf(node, paddingBasis, uiScale);
        GuiVector origin = position + start;
        GuiVector inner = GuiVector.Max(size - start - end, default);

        if (LayoutOf(node) is { } layout)
        {
            Placement placement = Place(node, layout, inner, uiScale);

            Rects[layout.Instance] = GuiRect.Empty with
            {
                Content = placement.Content, Inner = placement.Cell, Count = placement.Count,
            };

            foreach ((GuiNode child, GuiVector offset, GuiVector childSize) in placement.Items)
                Arrange(child, origin + offset, childSize, uiScale, rotation);
        }

        foreach (GuiNode child in FreeChildren(node))
        {
            if (Cells.TryGetValue(child, out (GuiVector Offset, GuiVector Size) cell))
            {
                Arrange(child, origin + cell.Offset, cell.Size, uiScale, rotation);
                continue;
            }

            GuiVector childSize = Measure(child, inner, uiScale);
            Arrange(child, origin + FreePosition(child, inner, childSize, uiScale), childSize, uiScale, rotation);
        }
    }

    private static GuiVector FreePosition(GuiNode child, GuiVector inner, GuiVector size, double uiScale) =>
        child.Position.Resolve(inner, uiScale) -
        new GuiVector(child.AnchorPoint.X * size.X, child.AnchorPoint.Y * size.Y);

    private static (GuiVector Start, GuiVector End) PaddingOf(GuiNode node, GuiVector size, double uiScale)
    {
        if (node.Modifier(GuiKind.Padding) is not { } padding)
            return default;

        return (
            new(padding.PaddingLeft.Resolve(size.X, uiScale), padding.PaddingTop.Resolve(size.Y, uiScale)),
            new(padding.PaddingRight.Resolve(size.X, uiScale), padding.PaddingBottom.Resolve(size.Y, uiScale)));
    }

    private static GuiNode? LayoutOf(GuiNode node) =>
        node.Children.Find(child => child.Kind is GuiKind.ListLayout or GuiKind.GridLayout or GuiKind.PageLayout or GuiKind.TableLayout);

    /// <summary>
    /// The objects placed by their own Position: all of them without a layout, and with one
    /// only those it passes over - the invisible, and anything inside a Folder.
    /// </summary>
    private static IEnumerable<GuiNode> FreeChildren(GuiNode node)
    {
        bool hasLayout = LayoutOf(node) is not null;

        foreach (GuiNode child in node.Children)
        {
            if (child.IsObject)
            {
                if (!hasLayout || !child.Visible)
                    yield return child;
            }
            else if (child.Kind == GuiKind.Other)
            {
                foreach (GuiNode nested in ObjectsUnder(child))
                    yield return nested;
            }
        }
    }

    private static IEnumerable<GuiNode> ObjectsUnder(GuiNode folder)
    {
        foreach (GuiNode child in folder.Children)
        {
            if (child.IsObject)
            {
                yield return child;
            }
            else if (child.Kind == GuiKind.Other)
            {
                foreach (GuiNode nested in ObjectsUnder(child))
                    yield return nested;
            }
        }
    }

    // ---------------------------------------------------- lists and grids

    private sealed record Placement(
        List<(GuiNode Node, GuiVector Offset, GuiVector Size)> Items,
        GuiVector Content, GuiVector Cell = default, GuiVector Count = default);

    private Placement Place(GuiNode node, GuiNode layout, GuiVector inner, double uiScale)
    {
        IEnumerable<GuiNode> visible = node.Children.Where(child => child.IsObject && child.Visible);

        // Both sorts are stable, so equal keys keep the order they were added in.
        List<GuiNode> items = layout.SortByLayoutOrder
            ? [.. visible.OrderBy(child => child.LayoutOrder)]
            : [.. visible.OrderBy(child => child.Instance.Name, StringComparer.Ordinal)];

        return layout.Kind switch
        {
            GuiKind.GridLayout => PlaceGrid(items, layout, inner, uiScale),
            GuiKind.PageLayout => PlacePages(items, layout, inner, uiScale),
            GuiKind.TableLayout => PlaceTable(items, layout, inner, uiScale),
            _ => PlaceList(items, layout, inner, uiScale),
        };
    }

    /// <remarks>
    /// The flex rules were measured in a Studio playtest, a 400-pixel row with 6 pixels of
    /// padding: growing shares out the free space by GrowRatio alone, so (50, 100, 200) under
    /// Fill became (62.7, 112.7, 212.7); shrinking takes the overflow in proportion to each
    /// item's size times its ShrinkRatio, and stops at nothing; SpaceBetween, SpaceAround and
    /// SpaceEvenly replace the padding with the space left over, and only when no item grew into
    /// it. Each wrapped line flexes on its own.
    /// </remarks>
    private Placement PlaceList(List<GuiNode> items, GuiNode layout, GuiVector inner, double uiScale)
    {
        int main = layout.Horizontal ? 0 : 1, cross = 1 - main;
        double gap = layout.Padding.Resolve(inner[main], uiScale);
        string mainFlex = layout.Horizontal ? layout.HorizontalFlex : layout.VerticalFlex;
        string crossFlex = layout.Horizontal ? layout.VerticalFlex : layout.HorizontalFlex;

        var lines = new List<(List<(GuiNode Node, GuiVector Size)> Items, double Length, double Thickness)>();
        var line = new List<(GuiNode Node, GuiVector Size)>();
        double length = 0, thickness = 0;

        foreach (GuiNode item in items)
        {
            GuiVector size = Measure(item, inner, uiScale);

            if (layout.Wraps && line.Count > 0 && length + gap + size[main] > inner[main])
            {
                lines.Add((line, length, thickness));
                line = [];
                length = thickness = 0;
            }

            length += (line.Count > 0 ? gap : 0) + size[main];
            thickness = Math.Max(thickness, size[cross]);
            line.Add((item, size));
        }

        if (line.Count > 0)
            lines.Add((line, length, thickness));

        // A Fill across the lines shares out what they leave, as the items' Fill does along one.
        if (crossFlex == "Fill" && lines.Count > 0)
        {
            double spare = inner[cross] - lines.Sum(entry => entry.Thickness) - (gap * (lines.Count - 1));

            if (spare > 0)
            {
                for (int i = 0; i < lines.Count; i++)
                    lines[i] = lines[i] with { Thickness = lines[i].Thickness + (spare / lines.Count) };
            }
        }

        double total = lines.Sum(entry => entry.Thickness) + (gap * Math.Max(0, lines.Count - 1));
        double alignMain = Alignment(layout, main), alignCross = Alignment(layout, cross);
        double across = (inner[cross] - total) * alignCross;
        double longest = 0;
        var placed = new List<(GuiNode, GuiVector, GuiVector)>(items.Count);

        foreach ((List<(GuiNode Node, GuiVector Size)> members, double lineLength, double lineThickness) in lines)
        {
            double[] sizes = [.. members.Select(member => member.Size[main])];
            double free = inner[main] - lineLength;
            bool grew = false;

            (double Grow, double Shrink) Weights(GuiNode node) => (node.Modifier(GuiKind.FlexItem)?.FlexMode ?? "None") switch
            {
                "Grow" => (1, 0),
                "Shrink" => (0, 1),
                "Fill" => (1, 1),
                "Custom" when node.Modifier(GuiKind.FlexItem) is { } flex => (Math.Max(0, flex.GrowRatio), Math.Max(0, flex.ShrinkRatio)),
                _ => mainFlex == "Fill" ? (1, 1) : (0, 0),
            };

            if (free > 0)
            {
                double share = members.Sum(member => Weights(member.Node).Grow);

                for (int i = 0; i < members.Count && share > 0; i++)
                    sizes[i] += free * Weights(members[i].Node).Grow / share;

                grew = share > 0;
            }
            else if (free < 0)
            {
                double share = members.Select((member, i) => Weights(member.Node).Shrink * sizes[i]).Sum();

                for (int i = 0; i < members.Count && share > 0; i++)
                    sizes[i] = Math.Max(0, sizes[i] + (free * Weights(members[i].Node).Shrink * sizes[i] / share));
            }

            double used = sizes.Sum() + (gap * (members.Count - 1));
            double spacing = gap, along = (inner[main] - used) * alignMain;
            double room = inner[main] - sizes.Sum();

            if (!grew && room > 0 && members.Count > 0)
            {
                (along, spacing) = mainFlex switch
                {
                    "SpaceBetween" => (members.Count > 1 ? 0 : room * alignMain, members.Count > 1 ? room / (members.Count - 1) : 0),
                    "SpaceAround" => (room / members.Count / 2, room / members.Count),
                    "SpaceEvenly" => (room / (members.Count + 1), room / (members.Count + 1)),
                    _ => (along, spacing),
                };
            }

            double start = along;

            for (int i = 0; i < members.Count; i++)
            {
                (GuiNode item, GuiVector measured) = members[i];
                GuiVector size = GuiVector.OnAxis(main, sizes[i], measured[cross]);

                string lineAlignment = item.Modifier(GuiKind.FlexItem)?.ItemLineAlignment is { } own && own != "Automatic"
                    ? own
                    : layout.ItemLineAlignment;

                if (lineAlignment == "Stretch" || crossFlex == "Fill")
                    size = GuiVector.OnAxis(main, size[main], lineThickness);

                double inLineAlign = lineAlignment switch
                {
                    "Start" => 0,
                    "Center" => 0.5,
                    "End" => 1,
                    _ => alignCross,
                };

                double inLine = (lineThickness - size[cross]) * inLineAlign;
                placed.Add((item, GuiVector.OnAxis(main, along, across + inLine), size));
                along += size[main] + spacing;
            }

            longest = Math.Max(longest, along - spacing - start);
            across += lineThickness + gap;
        }

        return new Placement(placed, GuiVector.OnAxis(main, longest, total));
    }

    /// <summary>
    /// Pages side by side along the fill direction, at their own sizes, moved together so that
    /// <see cref="GuiNode.PagePosition"/> is at the start. Circular pages sit round a ring, each
    /// within half its length of the start, which is how a Studio playtest's three 300-pixel
    /// pages read 0, 300 and -300 with the first showing.
    /// </summary>
    private Placement PlacePages(List<GuiNode> items, GuiNode layout, GuiVector inner, double uiScale)
    {
        int main = layout.Horizontal ? 0 : 1, cross = 1 - main;
        double gap = layout.Padding.Resolve(inner[main], uiScale);
        GuiVector[] sizes = [.. items.Select(item => Measure(item, inner, uiScale))];
        double[] starts = new double[items.Count + 1];

        for (int i = 0; i < items.Count; i++)
            starts[i + 1] = starts[i] + sizes[i][main] + gap;

        double ring = starts[^1];

        // A position between two pages is between their starts, the last page running on to the
        // first page's start a ring later.
        double whole = Math.Floor(layout.PagePosition), part = layout.PagePosition - whole;
        int count = Math.Max(1, items.Count);
        int index = (int)(((whole % count) + count) % count);
        double laps = Math.Floor(whole / count) * ring;
        double offset = laps + starts[index] + ((starts[index + 1] - starts[index]) * part);

        var placed = new List<(GuiNode, GuiVector, GuiVector)>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            double along = starts[i] - offset;

            if (layout.Circular && ring > 0)
                along = ((((along + (ring / 2)) % ring) + ring) % ring) - (ring / 2);

            along += (inner[main] - sizes[i][main]) * Alignment(layout, main);
            double across = (inner[cross] - sizes[i][cross]) * Alignment(layout, cross);
            placed.Add((items[i], GuiVector.OnAxis(main, along, across), sizes[i]));
        }

        double thickest = sizes.Length == 0 ? 0 : sizes.Max(size => size[cross]);
        return new Placement(placed, GuiVector.OnAxis(main, Math.Max(0, ring - gap), thickest));
    }

    /// <summary>
    /// Each child is a row, or a column with ColumnMajor, and its children are the cells. Measured:
    /// every cell takes its column's widest and its row's tallest, the rows are as wide as the
    /// table, and FillEmptySpace grows them in proportion to their size.
    /// </summary>
    private Placement PlaceTable(List<GuiNode> rows, GuiNode layout, GuiVector inner, double uiScale)
    {
        GuiVector gap = layout.TablePadding.Resolve(inner, uiScale);
        int major = layout.ColumnMajor ? 0 : 1, minor = 1 - major;

        List<List<(GuiNode Node, GuiVector Size)>> cells = [.. rows.Select(row =>
            row.Children.Where(child => child.IsObject && child.Visible)
                .OrderBy(child => layout.SortByLayoutOrder ? child.LayoutOrder : 0)
                .Select(child => (child, Measure(child, inner, uiScale)))
                .ToList())];

        int columns = cells.Count == 0 ? 0 : cells.Max(row => row.Count);
        double[] widths = new double[columns], heights = new double[cells.Count];

        for (int r = 0; r < cells.Count; r++)
        {
            for (int c = 0; c < cells[r].Count; c++)
            {
                widths[c] = Math.Max(widths[c], cells[r][c].Size[minor]);
                heights[r] = Math.Max(heights[r], cells[r][c].Size[major]);
            }
        }

        void Fill(double[] lengths, double space, double between)
        {
            double sum = lengths.Sum(), spare = space - sum - (between * Math.Max(0, lengths.Length - 1));

            for (int i = 0; i < lengths.Length && sum > 0 && spare > 0; i++)
                lengths[i] += spare * lengths[i] / sum;
        }

        if (layout.ColumnMajor ? layout.FillRows : layout.FillColumns)
            Fill(widths, inner[minor], gap[minor]);

        if (layout.ColumnMajor ? layout.FillColumns : layout.FillRows)
            Fill(heights, inner[major], gap[major]);

        double rowLength = widths.Sum() + (gap[minor] * Math.Max(0, columns - 1));
        double tableLength = heights.Sum() + (gap[major] * Math.Max(0, cells.Count - 1));
        var content = GuiVector.OnAxis(minor, rowLength, tableLength);
        GuiVector corner = new((inner.X - content.X) * Alignment(layout, 0), (inner.Y - content.Y) * Alignment(layout, 1));
        var placed = new List<(GuiNode, GuiVector, GuiVector)>();
        double down = 0;

        for (int r = 0; r < cells.Count; r++)
        {
            GuiVector rowAt = corner + GuiVector.OnAxis(major, down, 0);
            placed.Add((rows[r], rowAt, GuiVector.OnAxis(minor, rowLength, heights[r])));
            double along = 0;

            for (int c = 0; c < cells[r].Count; c++)
            {
                // A cell is placed within its row, which Arrange lays out from the row's corner.
                Cells[cells[r][c].Node] = (GuiVector.OnAxis(minor, along, 0), GuiVector.OnAxis(minor, widths[c], heights[r]));
                along += widths[c] + gap[minor];
            }

            down += heights[r] + gap[major];
        }

        return new Placement(placed, content);
    }

    /// <summary>Where a table put each cell inside its row, which overrides the cell's own Position and Size.</summary>
    private Dictionary<GuiNode, (GuiVector Offset, GuiVector Size)> Cells { get; } = new(ReferenceEqualityComparer.Instance);

    private static Placement PlaceGrid(List<GuiNode> items, GuiNode layout, GuiVector inner, double uiScale)
    {
        int main = layout.Horizontal ? 0 : 1, cross = 1 - main;
        GuiVector cell = GuiVector.Max(layout.CellSize.Resolve(inner, uiScale), default);
        GuiVector gap = layout.CellPadding.Resolve(inner, uiScale);

        double step = cell[main] + gap[main];

        // The tolerance is for scales such as a third, whose three cells add up to a hair
        // over the space they were cut from.
        double fits = step > 0 ? Math.Floor(((inner[main] + gap[main]) / step) + 1e-6) : items.Count;
        // Outside the clamp as well, because a size that is not a number comes through it.
        int perLine = Math.Max(1, (int)Math.Clamp(fits, 1, Math.Max(1, items.Count)));

        if (layout.MaxCells > 0)
            perLine = Math.Min(perLine, layout.MaxCells);

        int lines = (items.Count + perLine - 1) / perLine;
        int longest = Math.Min(perLine, items.Count);

        double Span(int cells, int axis) => (cells * cell[axis]) + (Math.Max(0, cells - 1) * gap[axis]);

        GuiVector content = GuiVector.OnAxis(main, Span(longest, main), Span(lines, cross));
        bool fromRight = layout.StartCorner is "TopRight" or "BottomRight";
        bool fromBottom = layout.StartCorner is "BottomLeft" or "BottomRight";

        double blockAcross = (inner[cross] - content[cross]) * Alignment(layout, cross);
        var placed = new List<(GuiNode, GuiVector, GuiVector)>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            int lineIndex = i / perLine, index = i % perLine;
            int inLine = Math.Min(perLine, items.Count - (lineIndex * perLine));

            bool backwards = main == 0 ? fromRight : fromBottom;

            if (backwards)
                index = inLine - 1 - index;

            if (main == 0 ? fromBottom : fromRight)
                lineIndex = lines - 1 - lineIndex;

            // A line that is not full keeps to the corner the grid starts from, unless the
            // grid is centred, when it is too. Roblox's pages do not say either way.
            double align = Alignment(layout, main);
            double slack = (longest - inLine) * step;
            double lineStart = ((inner[main] - content[main]) * align) +
                (align == 0.5 ? slack / 2 : backwards ? slack : 0);

            GuiVector offset = GuiVector.OnAxis(
                main,
                lineStart + (index * step),
                blockAcross + (lineIndex * (cell[cross] + gap[cross])));

            // The cell stands in for Size, and a constraint on the object still overrides it.
            GuiVector size = Constrain(items[i], cell, cell, uiScale) *
                (items[i].Modifier(GuiKind.Scale)?.Scale ?? 1);

            placed.Add((items[i], offset, size));
        }

        return new Placement(placed, content, cell, GuiVector.OnAxis(main, longest, lines));
    }

    private static double Alignment(GuiNode layout, int axis) =>
        (axis == 0 ? layout.HorizontalAlignment : layout.VerticalAlignment) switch
        {
            "Center" => 0.5,
            "Right" or "Bottom" => 1,
            _ => 0,
        };
}
