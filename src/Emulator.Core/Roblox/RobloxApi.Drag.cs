using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// Dragging a GuiObject with the mouse: a <c>UIDragDetector</c> inside it, or the deprecated
/// <c>Draggable</c>.
/// </summary>
/// <remarks>
/// Measured in a Studio playtest, each a press, a move of (50, 30) and a release:
/// <list type="bullet">
/// <item>The defaults, TranslatePlane and Offset: <c>DragStart</c> with the mouse's
/// <c>GetMouseLocation</c>, then per move <c>DragContinue</c> with it, <i>then</i>
/// <c>DragUDim2</c> and <c>Position</c>, each offset the delta rounded to a whole pixel; last
/// <c>DragEnd</c>. Position ended at the start plus (0, 50, 0, 30).</item>
/// <item>Scale puts the delta over the parent's size into the scale instead: 50 / 1053 and
/// 30 / 543 for a ScreenGui that size. TranslateLine keeps to <c>DragAxis</c>, (1, 0) by
/// default, so only X moved. A <c>BoundingUI</c> stops the object at its edge: a drag of
/// (200, 200) moved one 60 pixels each way, which is where it touched.</item>
/// <item>Rotate turns about the Position point, not the centre: from (35, 0) off the centre
/// to (0, 35) off it read 31.1 degrees, which is the angle about the top left corner.</item>
/// <item><c>Draggable</c>: <c>DragBegin</c> with the Position it started at, Position moved
/// by the mouse, and <c>DragStopped</c> with the release's x and y under the top bar.</item>
/// </list>
/// </remarks>
public sealed partial class RobloxApi
{
    private sealed class GuiDrag
    {
        public required RobloxInstance Target;

        /// <summary>Null for the deprecated Draggable.</summary>
        public RobloxInstance? Detector;

        public double StartX, StartY;

        public GuiDim2 StartPosition;

        public double StartRotation, StartAngle;

        /// <summary>How far the bounding object lets it go each way, from where it started.</summary>
        public double MinX = double.NegativeInfinity, MaxX = double.PositiveInfinity;

        public double MinY = double.NegativeInfinity, MaxY = double.PositiveInfinity;
    }

    private GuiDrag? _guiDrag;

    /// <summary>A press takes hold of the nearest object that can be dragged.</summary>
    private void StartGuiDrag(Lua L, List<RobloxInstance> reached, double x, double y)
    {
        _guiDrag = null;

        foreach (RobloxInstance target in reached)
        {
            RobloxInstance? detector = target.Children.FirstOrDefault(child =>
                child.ClassName == "UIDragDetector" && ReadBoolean(child, "Enabled", true));

            if (detector is null && !ReadBoolean(target, "Draggable", false))
                continue;

            GuiRect rect = _guiRects.GetValueOrDefault(target, GuiRect.Empty);
            GuiVector anchor = ReadVector(L, target, "AnchorPoint");
            double pivotX = rect.Position.X + (anchor.X * rect.Size.X);
            double pivotY = rect.Position.Y + TopBarHeight + (anchor.Y * rect.Size.Y);

            var drag = new GuiDrag
            {
                Target = target,
                Detector = detector,
                StartX = x,
                StartY = y,
                StartPosition = ReadDim2(L, target, "Position"),
                StartRotation = ReadNumber(target, "Rotation"),
                StartAngle = Math.Atan2(y - pivotY, x - pivotX),
            };

            if (detector?.Properties.GetValueOrDefault("BoundingUI") is RobloxInstance { IsDestroyed: false } bound &&
                _guiRects.TryGetValue(bound, out GuiRect? limit))
            {
                drag.MinX = Math.Min(0, limit.Position.X - rect.Position.X);
                drag.MaxX = Math.Max(0, limit.Position.X + limit.Size.X - (rect.Position.X + rect.Size.X));
                drag.MinY = Math.Min(0, limit.Position.Y - rect.Position.Y);
                drag.MaxY = Math.Max(0, limit.Position.Y + limit.Size.Y - (rect.Position.Y + rect.Size.Y));
            }

            _guiDrag = drag;

            if (detector is null)
            {
                Fire(L, target, "DragBegin", Dim2Value(drag.StartPosition));
            }
            else
            {
                if (ReadEnum(L, detector, "DragStyle") == "Scriptable")
                {
                    _context.NoteApproximated(
                        "UIDragDetector",
                        "DragStyle Scriptable moves nothing: the functions SetDragStyleFunction takes are not run");
                }

                Fire(L, detector, "DragStart", Vector2Value(x, y));
            }

            return;
        }
    }

    private void ContinueGuiDrag(Lua L, double x, double y)
    {
        if (_guiDrag is not { } drag || drag.Target.IsDestroyed)
            return;

        double dx = x - drag.StartX, dy = y - drag.StartY;

        if (drag.Detector is not { } detector)
        {
            GuiDim2 start = drag.StartPosition;
            WriteDim2(L, drag.Target, "Position", start with
            {
                X = start.X with { Offset = start.X.Offset + dx },
                Y = start.Y with { Offset = start.Y.Offset + dy },
            });
            return;
        }

        if (detector.IsDestroyed)
            return;

        Fire(L, detector, "DragContinue", Vector2Value(x, y));

        string style = ReadEnum(L, detector, "DragStyle");
        bool custom = ReadEnum(L, detector, "ResponseStyle") is "CustomOffset" or "CustomScale";

        if (style == "Rotate")
        {
            GuiRect rect = _guiRects.GetValueOrDefault(drag.Target, GuiRect.Empty);
            GuiVector anchor = ReadVector(L, drag.Target, "AnchorPoint");
            double pivotX = rect.Position.X + (anchor.X * rect.Size.X);
            double pivotY = rect.Position.Y + TopBarHeight + (anchor.Y * rect.Size.Y);
            double turned = (Math.Atan2(y - pivotY, x - pivotX) - drag.StartAngle) * 180 / Math.PI;
            turned = ((turned + 540) % 360) - 180;

            double least = ReadNumber(detector, "MinDragAngle"), most = ReadNumber(detector, "MaxDragAngle");

            if (least < most)
                turned = Math.Clamp(turned, least, most);

            WriteNumber(L, detector, "DragRotation", turned);

            if (!custom)
                WriteNumber(L, drag.Target, "Rotation", drag.StartRotation + turned);

            return;
        }

        if (style == "Scriptable")
            return;

        if (style == "TranslateLine")
        {
            GuiVector axis = ReadVector(L, detector, "DragAxis");
            double length = Math.Sqrt((axis.X * axis.X) + (axis.Y * axis.Y));

            if (length > 0)
            {
                double along = ((dx * axis.X) + (dy * axis.Y)) / length;
                (dx, dy) = (along * axis.X / length, along * axis.Y / length);
            }
        }

        dx = Math.Round(Math.Clamp(dx, drag.MinX, drag.MaxX));
        dy = Math.Round(Math.Clamp(dy, drag.MinY, drag.MaxY));

        bool scale = ReadEnum(L, detector, "ResponseStyle") is "Scale" or "CustomScale";
        GuiVector parent = ParentSize(drag.Target);

        GuiDim2 moved = scale
            ? new GuiDim2(new GuiDim(parent.X > 0 ? dx / parent.X : 0, 0), new GuiDim(parent.Y > 0 ? dy / parent.Y : 0, 0))
            : new GuiDim2(new GuiDim(0, dx), new GuiDim(0, dy));

        GuiDim2 least2 = ReadDim2(L, detector, "MinDragTranslation"), most2 = ReadDim2(L, detector, "MaxDragTranslation");

        if (least2 != most2)
        {
            static GuiDim Limit(GuiDim value, GuiDim low, GuiDim high) => new(
                Math.Clamp(value.Scale, Math.Min(low.Scale, high.Scale), Math.Max(low.Scale, high.Scale)),
                Math.Clamp(value.Offset, Math.Min(low.Offset, high.Offset), Math.Max(low.Offset, high.Offset)));

            moved = new GuiDim2(Limit(moved.X, least2.X, most2.X), Limit(moved.Y, least2.Y, most2.Y));
        }

        WriteDim2(L, detector, "DragUDim2", moved);

        if (!custom)
        {
            GuiDim2 start = drag.StartPosition;
            WriteDim2(L, drag.Target, "Position", new GuiDim2(
                new GuiDim(start.X.Scale + moved.X.Scale, start.X.Offset + moved.X.Offset),
                new GuiDim(start.Y.Scale + moved.Y.Scale, start.Y.Offset + moved.Y.Offset)));
        }
    }

    private void EndGuiDrag(Lua L, double x, double y)
    {
        if (_guiDrag is not { } drag)
            return;

        _guiDrag = null;

        if (drag.Detector is { } detector)
            Fire(L, detector, "DragEnd", Vector2Value(x, y));
        else
            Fire(L, drag.Target, "DragStopped", Math.Round(x), Math.Round(y - TopBarHeight));
    }

    private GuiVector ParentSize(RobloxInstance instance)
    {
        if (instance.Parent is { } parent && _guiRects.TryGetValue(parent, out GuiRect? rect))
            return rect.Size;

        return ScreenSize with { Y = ScreenSize.Y - TopBarHeight };
    }

    private static RobloxConstructedValue Vector2Value(double x, double y) => new("Vector2", "new", [x, y]);

    private static RobloxConstructedValue Dim2Value(GuiDim2 value) =>
        new("UDim2", "new", [value.X.Scale, value.X.Offset, value.Y.Scale, value.Y.Offset]);

    private void WriteDim2(Lua L, RobloxInstance instance, string property, GuiDim2 value)
    {
        int top = L.Top;
        CallConstructor(L, "UDim2", "new", [value.X.Scale, value.X.Offset, value.Y.Scale, value.Y.Offset]);
        WriteProperty(L, instance, property, -1);
        L.Top = top;
    }
}
