using System.Numerics;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

public enum PointerAction
{
    Move,
    Down,
    Up,
    Wheel,
    Leave,

    /// <summary>A key, for the focused TextBox only. <see cref="PointerInput.Key"/> is its KeyCode name.</summary>
    KeyDown,
    KeyUp,

    /// <summary>Typed or pasted text, in <see cref="PointerInput.Text"/>, for the focused TextBox only.</summary>
    Text,
}

/// <summary>
/// Something the mouse did over the emulated screen, or a key typed into the TextBox that has
/// the focus. They share one queue because their order matters: a click, then typing.
/// </summary>
/// <param name="X">In the emulated screen's own pixels, from its top left corner, which the top bar covers.</param>
/// <param name="Button">0, 1 or 2, as <c>SendMouseButtonEvent</c> numbers them.</param>
/// <param name="Control">Whether Ctrl was held with a key.</param>
/// <param name="Shift">Whether Shift was held with a key, which extends a selection.</param>
public readonly record struct PointerInput(
    PointerAction Action, double X, double Y, int Button = 0, bool Forward = false,
    string Key = "", string Text = "", bool Control = false, bool Shift = false);

/// <summary>
/// The mouse over a script's GUI: which objects it is on, and the events they raise.
/// </summary>
/// <remarks>
/// The Viewport tab and <c>VirtualInputManager</c> both come through here, so there is one
/// mouse. The window never waits: it leaves its input in a queue that the VM thread empties
/// at a frame boundary, or in a pass of its own when no script is running.
/// <para>
/// Handlers run inline, and one that waits lets the next input in, which is how a second
/// click can end a loop the first one started.
/// </para>
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>
    /// How many handlers may be waiting inside one another. Each holds a stretch of the
    /// thread's stack, as a wait here blocks instead of yielding.
    /// </summary>
    private const int MaxPointerDepth = 8;

    private const int MaxPointerQueue = 256;

    /// <summary>Roblox does not document how quick "quick succession" is.</summary>
    private const double RapidClickSeconds = 0.5;

    private readonly List<PointerInput> _pointerQueue = [];
    private readonly RobloxInstance _mouse = new("Mouse", "Mouse");
    private readonly Dictionary<string, List<RobloxInstance>> _pressedOn = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sunkPresses = new(StringComparer.Ordinal);
    private List<RobloxInstance> _hovered = [], _hoverReached = [];
    private (RobloxInstance? Button, double At, int Count) _lastClick;
    private int _pointerDepth;

    // ----------------------------------------------------------- the queue

    /// <summary>Leaves an input for the VM thread. Safe from any thread, and never waits.</summary>
    public void QueuePointer(PointerInput input)
    {
        lock (_pointerQueue)
        {
            // Only where the mouse has got to matters, however far behind the script is.
            if (input.Action == PointerAction.Move && _pointerQueue is [.., { Action: PointerAction.Move }])
                _pointerQueue[^1] = input;
            else if (_pointerQueue.Count < MaxPointerQueue || IsRelease(input))
                _pointerQueue.Add(input);
        }
    }

    internal bool HasPointerInput
    {
        get
        {
            lock (_pointerQueue)
            {
                return _pointerQueue.Count > 0;
            }
        }
    }

    /// <summary>
    /// Drops what a stopped run never got to. Releases stay, or a button would be down for good.
    /// </summary>
    internal void DiscardPointerInput()
    {
        lock (_pointerQueue)
        {
            _pointerQueue.RemoveAll(input => !IsRelease(input));
        }
    }

    private static bool IsRelease(PointerInput input) =>
        input.Action is PointerAction.Up or PointerAction.Leave or PointerAction.KeyUp;

    /// <returns>True if anything was delivered.</returns>
    private bool DeliverPointer(Lua L)
    {
        if (_pointerDepth >= MaxPointerDepth)
        {
            if (HasPointerInput)
            {
                _context.NoteApproximated(
                    "Viewport input",
                    $"held back while {MaxPointerDepth} input handlers are waiting inside one another: a wait " +
                    "blocks here instead of yielding");
            }

            return false;
        }

        bool delivered = false;
        _pointerDepth++;

        try
        {
            while (_context.Vm.Limit == RunLimit.None && TakePointer() is { } input)
            {
                delivered = true;

                switch (input.Action)
                {
                    case PointerAction.Move:
                        MovePointer(L, input.X, input.Y);
                        break;
                    case PointerAction.Wheel:
                        TurnWheel(L, input.X, input.Y, input.Forward);
                        break;
                    case PointerAction.Leave:
                        UpdateHover(L, [], []);
                        break;
                    case PointerAction.KeyDown or PointerAction.KeyUp:
                        PressKey(L, input.Key, input.Action == PointerAction.KeyDown, input.Control, input.Shift);
                        break;
                    case PointerAction.Text:
                        TypeText(L, input.Text);
                        break;
                    default:
                        PressPointer(
                            L, input.X, input.Y, $"MouseButton{input.Button + 1}", input.Action == PointerAction.Down);
                        break;
                }
            }
        }
        finally
        {
            _pointerDepth--;
        }

        return delivered;
    }

    private PointerInput? TakePointer()
    {
        lock (_pointerQueue)
        {
            if (_pointerQueue.Count == 0)
                return null;

            PointerInput next = _pointerQueue[0];
            _pointerQueue.RemoveAt(0);
            return next;
        }
    }

    // ---------------------------------------------------------- the events

    private void MovePointer(Lua L, double x, double y)
    {
        _input.MouseDeltaX = x - _input.MouseX;
        _input.MouseDeltaY = y - _input.MouseY;
        PlacePointer(x, y);
        _input.LastInputType = "MouseMovement";

        List<RobloxInstance> under = ObjectsAt(L, x, y);
        List<RobloxInstance> reached = Reached(L, under, isButton: false, out bool sunk);
        UpdateHover(L, under, reached);

        if (_input.PressedButtons.Contains("MouseButton1"))
        {
            DragSelect(L, x, y);
            DragScrollBar(L, x, y);
            ContinueGuiDrag(L, x, y);
        }

        RobloxInstance moved = BuildInputObject("MouseMovement", "Change", NoKeyCode);

        foreach (RobloxInstance target in reached)
            Fire(L, target, "InputChanged", moved);

        foreach (RobloxInstance target in under)
            Fire(L, target, "MouseMoved", Math.Round(x), Math.Round(y));

        // Movement is a Change, not a Begin: it reaches InputChanged.
        RaiseInput(L, "MouseMovement", "Change", NoKeyCode, processed: sunk, toActions: !sunk);
        Fire(L, _mouse, "Move");
    }

    private void PressPointer(Lua L, double x, double y, string inputType, bool down)
    {
        PlacePointer(x, y);

        if (down ? !_input.PressedButtons.Add(inputType) : !_input.PressedButtons.Remove(inputType))
            return;

        _input.LastInputType = inputType;

        // All worked out before the first handler runs, as any of them may wait and let the
        // next input in.
        List<RobloxInstance> under = ObjectsAt(L, x, y);
        List<RobloxInstance> reached = Reached(L, under, isButton: true, out bool sunk);

        List<RobloxInstance> buttons =
            [.. reached.Where(target => target.IsA("GuiButton") && ReadBoolean(target, "Interactable", true))];

        RobloxInstance[] clicked = down
            ? []
            : [.. buttons.Where(button => _pressedOn.GetValueOrDefault(inputType)?.Contains(button) == true)];

        _pressedOn[inputType] = down ? buttons : [];

        // An action that saw the press sees the release, wherever that happens.
        bool toActions = down ? !sunk : !_sunkPresses.Remove(inputType);

        if (down && sunk)
            _sunkPresses.Add(inputType);

        UpdateHover(L, under, Reached(L, under, isButton: false, out _));
        PressGuiStates(under, down);

        RobloxInstance input = BuildInputObject(inputType, down ? "Begin" : "End", NoKeyCode);

        // Measured: the focus moves before the press's own InputBegan.
        if (down && inputType == "MouseButton1")
        {
            PressFocus(L, reached, input, x, y);
            GrabScrollBar(L, under, x, y);
            StartGuiDrag(L, reached, x, y);
        }
        else if (!down && inputType == "MouseButton1")
        {
            EndSelect(L);
            _barDrag = null;
            EndGuiDrag(L, x, y);
        }

        foreach (RobloxInstance target in reached)
            Fire(L, target, down ? "InputBegan" : "InputEnded", input);

        foreach (RobloxInstance button in buttons)
            Fire(L, button, inputType + (down ? "Down" : "Up"), Math.Round(x), Math.Round(y));

        foreach (RobloxInstance button in clicked)
            Click(L, button, inputType, input);

        RaiseInput(L, inputType, down ? "Begin" : "End", NoKeyCode, processed: sunk, toActions: toActions);

        if (toActions && inputType != "MouseButton3")
            Fire(L, _mouse, $"Button{inputType[^1]}{(down ? "Down" : "Up")}");
    }

    private void Click(Lua L, RobloxInstance button, string inputType, RobloxInstance input)
    {
        Fire(L, button, inputType + "Click");

        // Documented: Active decides whether Activated fires, and is not said to affect the rest.
        if (!ReadBoolean(button, "Active", true))
            return;

        if (inputType == "MouseButton2")
        {
            Fire(L, button, "SecondaryActivated", input);
        }
        else if (inputType == "MouseButton1")
        {
            double now = Lua.Clock();
            bool again = _lastClick.Button == button && now - _lastClick.At <= RapidClickSeconds;
            _lastClick = (button, now, again ? _lastClick.Count + 1 : 0);
            Fire(L, button, "Activated", input, _lastClick.Count);
        }
    }

    private void TurnWheel(Lua L, double x, double y, bool forward)
    {
        PlacePointer(x, y);
        _input.LastInputType = "MouseWheel";

        List<RobloxInstance> under = ObjectsAt(L, x, y);
        List<RobloxInstance> reached = Reached(L, under, isButton: false, out bool sunk);
        sunk |= StartWheelScroll(L, under, forward);
        UpdateHover(L, under, reached);

        // Roblox reports the wheel in Position.Z, not in the delta, which is easy to get
        // wrong because every other axis of Position is a screen coordinate.
        double positionZ = forward ? 1 : -1;
        string direction = forward ? "WheelForward" : "WheelBackward";
        RobloxInstance input = BuildInputObject("MouseWheel", "Change", NoKeyCode, positionZ);

        foreach (RobloxInstance target in reached)
            Fire(L, target, "InputChanged", input);

        foreach (RobloxInstance target in under)
            Fire(L, target, "Mouse" + direction, Math.Round(x), Math.Round(y));

        RaiseInput(L, "MouseWheel", "Change", NoKeyCode, positionZ, processed: sunk, toActions: !sunk);

        if (!sunk)
            Fire(L, _mouse, direction);
    }

    private void PlacePointer(double x, double y)
    {
        _input.MouseX = x;
        _input.MouseY = y;

        // Documented as measured from under the top bar, which GetMouseLocation is not.
        _mouse.Properties["X"] = Math.Round(x);
        _mouse.Properties["Y"] = Math.Round(y - TopBarHeight);
    }

    /// <summary>Tells objects that the mouse has come onto them or left them.</summary>
    private void UpdateHover(Lua L, List<RobloxInstance> under, List<RobloxInstance> reached)
    {
        RobloxInstance[] left = [.. _hovered.Except(under)], entered = [.. under.Except(_hovered)];
        RobloxInstance[] ended = [.. _hoverReached.Except(reached)], began = [.. reached.Except(_hoverReached)];
        _hovered = under;
        _hoverReached = reached;
        RefreshGuiStates(left.Concat(entered));

        double x = Math.Round(_input.MouseX), y = Math.Round(_input.MouseY);

        foreach (RobloxInstance target in ended)
            Fire(L, target, "InputEnded", BuildInputObject("MouseMovement", "End", NoKeyCode));

        foreach (RobloxInstance target in left)
            Fire(L, target, "MouseLeave", x, y);

        foreach (RobloxInstance target in began)
            Fire(L, target, "InputBegan", BuildInputObject("MouseMovement", "Begin", NoKeyCode));

        foreach (RobloxInstance target in entered)
            Fire(L, target, "MouseEnter", x, y);
    }

    private void Fire(Lua L, RobloxInstance instance, string name, params object[] arguments)
    {
        if (instance.Signals.GetValueOrDefault(name) is not { ConnectionCount: > 0 } signal)
            return;

        int top = L.Top;
        L.RawCheckStack(arguments.Length);

        foreach (object argument in arguments)
            _bridge.PushValue(L, argument);

        FireInline(L, signal, top + 1, arguments.Length);
        L.Top = top;
    }

    // --------------------------------------------------------- hit testing

    /// <summary>Every visible object under a point, nearest first, by the walk that paints them.</summary>
    private List<RobloxInstance> ObjectsAt(Lua L, double x, double y)
    {
        UpdateLayout(L);
        _sceneItems = 0;

        var point = new Vector2((float)x, (float)y);
        var found = new List<RobloxInstance>();

        RobloxInstance? Hit(PlacedObject placed) =>
            Contains(placed.Clip, point) &&
            Matrix3x2.Invert(placed.Transform, out Matrix3x2 back) &&
            Contains(placed.Box, Vector2.Transform(point, back))
                ? placed.Instance
                : null;

        AddScreens(L, found, _localPlayer.FindFirstChildOfClass("PlayerGui"), Hit);
        AddScreens(L, found, DataModel.FindFirstChildOfClass("CoreGui"), Hit);
        found.Reverse();
        return found;
    }

    private static bool Contains(GuiBox box, Vector2 point) =>
        point.X >= box.X && point.X < box.Right && point.Y >= box.Y && point.Y < box.Bottom;

    /// <summary>The objects an input gets to before one of them keeps it from those behind.</summary>
    private List<RobloxInstance> Reached(Lua L, List<RobloxInstance> under, bool isButton, out bool sunk)
    {
        int last = under.FindIndex(target => SinkOf(L, target) is var sink && (sink == "All" || (isButton && sink == "Activate")));
        sunk = last >= 0;
        return sunk ? under[..(last + 1)] : under;
    }

    /// <summary>
    /// InputSink where a script set it, or what the older Active stands for. The database has
    /// no default for InputSink.
    /// </summary>
    private string SinkOf(Lua L, RobloxInstance instance)
    {
        if (instance.Properties.ContainsKey("InputSink"))
            return ReadEnum(L, instance, "InputSink");

        bool activates = instance.IsA("GuiButton") || instance.ClassName == "TextBox";

        if (!ReadBoolean(instance, "Active", activates))
            return "None";

        return activates ? "Activate" : "All";
    }
}
