using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// The mouse wheel moving a <c>ScrollingFrame</c>, which the engine does by itself.
/// </summary>
/// <remarks>
/// Every rule here was measured in a Studio playtest, with the wheel driven by the Studio
/// MCP, because Roblox documents none of them:
/// <list type="bullet">
/// <item>A notch moves 100 pixels, whatever the window's size, animated over about 0.23 s.
/// The animation fits a cubic ease-out to within a few pixels; the curve is a fit, not a
/// reading of the engine.</item>
/// <item>It takes the nearest frame under the pointer that has <c>ScrollingEnabled</c> and
/// can still move that way. One at its end, or disabled, passes the notch on to the next
/// one out, and a plain frame on top blocks nothing.</item>
/// <item>It moves Y, or X when the canvas does not overflow the frame's height: an X-only
/// frame, or an XY one that overflows only sideways. That is the frame's height, not the
/// window's, which a horizontal bar makes shorter.</item>
/// <item>It clamps at both ends. <c>ElasticBehavior</c> does not show for the wheel.</item>
/// <item>The wheel is game-processed whenever an enabled ScrollingFrame is under the pointer,
/// even one that cannot move and even with <c>Active</c> false, the default. Over a plain
/// frame, or a disabled ScrollingFrame, it is not.</item>
/// </list>
/// </remarks>
public sealed partial class RobloxApi
{
    private const double WheelStep = 100;

    private const double WheelScrollSeconds = 0.23;

    private sealed class WheelScroll
    {
        public GuiVector From, To, Written;

        public double Started;
    }

    private readonly Dictionary<RobloxInstance, WheelScroll> _wheelScrolls = [];

    /// <summary>A bar held by the mouse: where the press was, and what a pixel of it is worth.</summary>
    private (RobloxInstance Frame, bool Vertical, double Pressed, double Canvas, double PerPixel)? _barDrag;

    /// <summary>
    /// A press on a bar's thumb takes hold of it. Measured: a press on the track beside the
    /// thumb does nothing, held or not.
    /// </summary>
    private void GrabScrollBar(Lua L, List<RobloxInstance> under, double x, double y)
    {
        _barDrag = null;

        foreach (RobloxInstance frame in under)
        {
            if (!frame.IsA("ScrollingFrame") || !ReadBoolean(frame, "ScrollingEnabled", true) ||
                !_guiRects.TryGetValue(frame, out GuiRect? rect))
            {
                continue;
            }

            double thickness = Math.Clamp(ReadNumber(frame, "ScrollBarThickness") * UiScaleOf(frame), 0, 1000);
            var box = new GuiBox(rect.Position.X, rect.Position.Y + TopBarHeight, rect.Size.X, rect.Size.Y);

            foreach ((bool vertical, GuiBox thumb) in ScrollThumbs(L, frame, rect, box, thickness))
            {
                if (x < thumb.X || x >= thumb.Right || y < thumb.Y || y >= thumb.Bottom)
                    continue;

                double window = vertical ? rect.Inner.Y : rect.Inner.X, canvas = vertical ? rect.Content.Y : rect.Content.X;
                double travel = window - (vertical ? thumb.Height : thumb.Width);
                GuiVector at = ReadVector(L, frame, "CanvasPosition");

                _barDrag = (frame, vertical, vertical ? y : x, vertical ? at.Y : at.X,
                    travel > 0 ? (canvas - window) / travel : 0);
                return;
            }
        }
    }

    /// <summary>
    /// Measured: a thumb dragged 50 pixels down a 300-pixel frame on a 1,400-pixel canvas
    /// moved it 233.3, which is the drag times the canvas's room over the thumb's, eased in
    /// as the wheel is. Moving across the bar does nothing.
    /// </summary>
    private void DragScrollBar(Lua L, double x, double y)
    {
        if (_barDrag is not { } drag || drag.Frame.IsDestroyed)
            return;

        GuiRect rect = _guiRects.GetValueOrDefault(drag.Frame, GuiRect.Empty);
        GuiVector furthest = GuiVector.Max(rect.Content - rect.Inner, default);
        GuiVector canvas = ReadVector(L, drag.Frame, "CanvasPosition");
        double wanted = drag.Canvas + (((drag.Vertical ? y : x) - drag.Pressed) * drag.PerPixel);

        GuiVector to = drag.Vertical
            ? canvas with { Y = Math.Clamp(wanted, 0, furthest.Y) }
            : canvas with { X = Math.Clamp(wanted, 0, furthest.X) };

        GuiVector from = _wheelScrolls.TryGetValue(drag.Frame, out WheelScroll? running) ? running.Written : canvas;
        _wheelScrolls[drag.Frame] = new WheelScroll { From = from, To = to, Written = canvas, Started = Lua.Clock() };
    }

    /// <summary>
    /// Starts the scroll one notch makes, and says whether an enabled ScrollingFrame is
    /// under the pointer, which is what makes the wheel game-processed.
    /// </summary>
    /// <remarks>
    /// Nothing moves until the next frame, as in Roblox, where <c>InputChanged</c> has
    /// already been heard when <c>CanvasPosition</c> first changes. Worked out before any
    /// handler runs, because a handler that waits lets the next notch in.
    /// </remarks>
    private bool StartWheelScroll(Lua L, List<RobloxInstance> under, bool forward)
    {
        bool overScroller = false;

        foreach (RobloxInstance frame in under)
        {
            if (!frame.IsA("ScrollingFrame") || !ReadBoolean(frame, "ScrollingEnabled", true))
                continue;

            overScroller = true;

            GuiRect rect = _guiRects.GetValueOrDefault(frame, GuiRect.Empty);
            GuiVector furthest = GuiVector.Max(rect.Content - rect.Inner, default);
            GuiVector canvas = ReadVector(L, frame, "CanvasPosition");

            // A notch during a scroll goes on from where that one was going.
            GuiVector at = _wheelScrolls.TryGetValue(frame, out WheelScroll? running)
                ? running.To
                : new(Math.Clamp(canvas.X, 0, furthest.X), Math.Clamp(canvas.Y, 0, furthest.Y));

            // Y is the wheel's axis only if the canvas overflows the frame itself. Measured: a
            // 300-pixel canvas in a 300-pixel frame has 13 pixels of room under a horizontal
            // bar, and the wheel still went sideways.
            string direction = ReadEnum(L, frame, "ScrollingDirection");
            bool alongY = direction != "X" && rect.Content.Y > rect.Size.Y && furthest.Y > 0;
            bool alongX = !alongY && direction != "Y" && furthest.X > 0;
            double step = forward ? -WheelStep : WheelStep;

            GuiVector to = alongY ? at with { Y = Math.Clamp(at.Y + step, 0, furthest.Y) }
                : alongX ? at with { X = Math.Clamp(at.X + step, 0, furthest.X) }
                : at;

            if (to == at)
                continue;

            GuiVector from = running?.Written ?? canvas;
            _wheelScrolls[frame] = new WheelScroll { From = from, To = to, Written = canvas, Started = Lua.Clock() };
            break;
        }

        return overScroller;
    }

    /// <summary>
    /// Moves every frame the wheel is scrolling to where it is by now. Returns true while
    /// one still is, so the pump keeps coming round.
    /// </summary>
    private bool StepWheelScrolls(Lua L)
    {
        if (_wheelScrolls.Count == 0)
            return false;

        double now = Lua.Clock();

        foreach ((RobloxInstance frame, WheelScroll scroll) in _wheelScrolls.ToArray())
        {
            // A script that set CanvasPosition itself mid-scroll has taken the frame back.
            // Vector2 holds single precision, so the comparison allows for the rounding.
            GuiVector stored = ReadVector(L, frame, "CanvasPosition");

            if (frame.IsDestroyed
                || Math.Abs(stored.X - scroll.Written.X) > 0.01
                || Math.Abs(stored.Y - scroll.Written.Y) > 0.01)
            {
                _wheelScrolls.Remove(frame);
                continue;
            }

            double progress = Math.Clamp((now - scroll.Started) / WheelScrollSeconds, 0, 1);
            double eased = 1 - Math.Pow(1 - progress, 3);
            GuiVector value = progress >= 1 ? scroll.To : scroll.From + ((scroll.To - scroll.From) * eased);

            int top = L.Top;
            CallConstructor(L, "Vector2", "new", [value.X, value.Y]);
            WriteProperty(L, frame, "CanvasPosition", -1);
            L.Top = top;

            scroll.Written = ReadVector(L, frame, "CanvasPosition");

            if (progress >= 1)
                _wheelScrolls.Remove(frame);
        }

        return _wheelScrolls.Count > 0;
    }
}
