using Emulator.Core.Api;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// The input services: <c>VirtualInputManager</c>, <c>UserInputService</c> and
/// <c>ContextActionService</c>.
/// </summary>
/// <remarks>
/// <para><strong>What drives the input.</strong> Nothing here was driving it, and there
/// were two candidates: the app's own window, or a queue a script writes. It is the queue,
/// reached through <c>VirtualInputManager</c>, and the reasoning is the same one that put
/// <c>setclipboard</c> behind a pane instead of the system clipboard.</para>
///
/// <para>The window is the wrong source because it conflates two different people. The
/// person typing into this app is operating a tool for reading untrusted scripts; the
/// player whose input a script wants is a fiction inside the emulated client. Wiring the
/// first to the second means a script that connects <c>InputBegan</c> starts receiving the
/// keystrokes of whoever is editing it - which is not emulation, it is a keylogger with
/// the editor's focus. It would also be untestable, unreproducible, and dependent on which
/// WPF control had focus, while the VM runs on a thread of its own.</para>
///
/// <para><c>VirtualInputManager</c> is the queue's door because Roblox already defines it
/// for exactly this: it is the service Studio's own automated tests inject input through.
/// Using it means the emulator invents no API of its own - a script or a test drives input
/// with the same four calls it would use in Studio, and anything built on top (a UI pane
/// with arrow buttons, if one is ever wanted) writes to the same model rather than becoming
/// a second source of truth.</para>
///
/// <para><strong>What is honest and what is not.</strong> The state in
/// <see cref="InputState"/> is real: a key sent down is down until it is sent up, and
/// <c>IsKeyDown</c> reads it. The events are real and carry a real InputObject. What is not
/// emulated is everything that needs a window or a renderer - <c>MouseBehavior</c> is
/// recorded rather than enforced, there is nothing to lock a pointer to, and
/// <c>gameProcessedEvent</c> is always false because no emulated UI consumes input ahead of
/// a script. Each of those says so once rather than being inferred from silence.</para>
/// </remarks>
public sealed partial class RobloxApi
{
    private readonly InputState _input = new();

    /// <summary>
    /// The KeyCode a non-keyboard InputObject carries.
    /// </summary>
    /// <remarks>
    /// Roblox's own API dump calls item 0 of <c>Enum.KeyCode</c> <c>Unknown</c>, and that
    /// is the name every script and every piece of documentation uses. The reflection
    /// database calls it <c>None</c>, because rbx-dom records it that way - so
    /// <c>Enum.KeyCode.Unknown</c> does not exist in this emulator and
    /// <c>Enum.KeyCode.None</c> does. Both are value 0.
    /// <para>
    /// It has to be the database's name rather than Roblox's here, and not merely for
    /// consistency: <see cref="PushEnumItem"/> resolves an item by indexing the enum's
    /// table, that table carries an <c>__index</c> that <em>raises</em> for an unknown
    /// member, and raising there would unwind a Luau error straight through this managed
    /// frame. Pushing a name the database does not have is therefore not a wrong value,
    /// it is landmine 1.
    /// </para>
    /// <para>
    /// What a script sees: <c>input.KeyCode == Enum.KeyCode.None</c> is true for a mouse
    /// event, and <c>Enum.KeyCode.Unknown</c> raises "Unknown is not a valid member of
    /// Enum.KeyCode". That is honest - the item really is absent here - but it is a
    /// difference from Roblox, and the only fix is in the database rather than in this
    /// file.
    /// </para>
    /// </remarks>
    private const string NoKeyCode = "None";

    /// <summary>Bound ContextActionService actions, newest binding of a name winning.</summary>
    private readonly Dictionary<string, BoundAction> _boundActions = new(StringComparer.Ordinal);

    /// <summary>
    /// One <c>ContextActionService:BindAction</c>.
    /// </summary>
    /// <param name="HandlerRef">
    /// A registry reference, so the handler stays alive while bound. Released by
    /// <c>UnbindAction</c> and by a rebinding of the same name, which is the only thing
    /// that can drop the last reference to it.
    /// </param>
    /// <param name="Sequence">Rises with each binding, so it orders them on the stack.</param>
    private sealed record BoundAction(
        string Name,
        int HandlerRef,
        bool OnExecutorThread,
        int Priority,
        int Sequence,
        bool CreateTouchButton,
        IReadOnlyList<string> KeyCodes,
        IReadOnlyList<string> InputTypes);

    private int _nextActionSequence;

    private void ConfigureInputServices(
        RobloxInstance userInputService,
        RobloxInstance contextActionService)
    {
        _bridge.ConstructedValuePusher = (lua, value) =>
            CallConstructor(lua, value.Global, value.Member, value.Arguments);

        ConfigureVirtualInputManager();
        ConfigureUserInputService(userInputService);
        ConfigureContextActionService(contextActionService);
    }

    // --------------------------------------------------- VirtualInputManager

    /// <summary>
    /// The four <c>SendXEvent</c> calls, with Roblox's own parameter order.
    /// </summary>
    /// <remarks>
    /// The signatures are Roblox's, including the trailing <c>pluginGui</c> that is
    /// meaningless here: a script written against Studio has to work unchanged, and a
    /// shorter signature would be a different API wearing the same name. It is accepted and
    /// ignored, which is what passing nil for it does in Studio too.
    /// </remarks>
    private void ConfigureVirtualInputManager()
    {
        RobloxInstance manager = AddService("VirtualInputManager");

        // SendKeyEvent(isPressed, keyCode, isRepeatedKey, pluginGui)
        CustomMethod(manager, "SendKeyEvent", lua =>
        {
            bool pressed = lua.ToBoolean(2);

            if (ResolveEnumArgument(lua, 3, "KeyCode") is not { } keyCode)
                return -1;

            // A repeated key is a key already down being reported again by the OS's
            // auto-repeat. Roblox raises InputBegan once and nothing afterwards, so a
            // repeat raises no event at all rather than a second InputBegan.
            bool repeated = lua.ToBoolean(4);

            if (pressed)
            {
                bool wasDown = !_input.PressedKeys.Add(keyCode);
                if (wasDown || repeated)
                    return 0;
            }
            else if (!_input.PressedKeys.Remove(keyCode))
            {
                // Up for a key that was not down: nothing changed, so nothing is raised.
                return 0;
            }

            _input.LastInputType = "Keyboard";

            RaiseInput(
                lua,
                userInputType: "Keyboard",
                userInputState: pressed ? "Begin" : "End",
                keyCode: keyCode);

            return 0;
        });

        // SendMouseButtonEvent(x, y, mouseButton, isDown, pluginGui, isRepeatedKey)
        CustomMethod(manager, "SendMouseButtonEvent", lua =>
        {
            _input.MouseX = lua.CheckNumber(2);
            _input.MouseY = lua.CheckNumber(3);

            // The button arrives as 0/1/2 rather than an enum item, which is the one place
            // VirtualInputManager does not take an Enum.
            int button = (int)lua.CheckNumber(4);
            string inputType = button switch
            {
                0 => "MouseButton1",
                1 => "MouseButton2",
                2 => "MouseButton3",
                _ => "",
            };

            if (inputType.Length == 0)
            {
                return lua.RaiseError(
                    $"SendMouseButtonEvent's mouseButton must be 0, 1 or 2, got {button}");
            }

            bool down = lua.ToBoolean(5);

            if (down ? !_input.PressedButtons.Add(inputType) : !_input.PressedButtons.Remove(inputType))
                return 0;

            _input.LastInputType = inputType;

            RaiseInput(
                lua,
                userInputType: inputType,
                userInputState: down ? "Begin" : "End",
                keyCode: NoKeyCode);

            return 0;
        });

        // SendMouseMoveEvent(x, y, pluginGui)
        CustomMethod(manager, "SendMouseMoveEvent", lua =>
        {
            double x = lua.CheckNumber(2);
            double y = lua.CheckNumber(3);

            _input.MouseDeltaX = x - _input.MouseX;
            _input.MouseDeltaY = y - _input.MouseY;
            _input.MouseX = x;
            _input.MouseY = y;
            _input.LastInputType = "MouseMovement";

            // Movement is a Change, not a Begin: it reaches InputChanged.
            RaiseInput(
                lua,
                userInputType: "MouseMovement",
                userInputState: "Change",
                keyCode: NoKeyCode);

            return 0;
        });

        // SendMouseWheelEvent(x, y, isForwardScroll, pluginGui)
        CustomMethod(manager, "SendMouseWheelEvent", lua =>
        {
            _input.MouseX = lua.CheckNumber(2);
            _input.MouseY = lua.CheckNumber(3);
            bool forward = lua.ToBoolean(4);
            _input.LastInputType = "MouseWheel";

            // Roblox reports the wheel in Position.Z, not in the delta, which is easy to
            // get wrong because every other axis of Position is a screen coordinate.
            RaiseInput(
                lua,
                userInputType: "MouseWheel",
                userInputState: "Change",
                keyCode: NoKeyCode,
                positionZ: forward ? 1 : -1);

            return 0;
        });
    }

    // ------------------------------------------------------ UserInputService

    private void ConfigureUserInputService(RobloxInstance service)
    {
        CustomMethod(service, "IsKeyDown", lua =>
        {
            if (ResolveEnumArgument(lua, 2, "KeyCode") is not { } keyCode)
                return -1;

            lua.PushBoolean(_input.PressedKeys.Contains(keyCode));
            return 1;
        });

        CustomMethod(service, "IsMouseButtonPressed", lua =>
        {
            if (ResolveEnumArgument(lua, 2, "UserInputType") is not { } inputType)
                return -1;

            lua.PushBoolean(_input.PressedButtons.Contains(inputType));
            return 1;
        });

        CustomMethod(service, "GetKeysPressed", lua =>
        {
            // Roblox hands back InputObjects, not KeyCodes - a detail scripts get wrong and
            // then index .KeyCode on, which only works if these really are InputObjects.
            string[] keys = [.. _input.PressedKeys.Order(StringComparer.Ordinal)];

            lua.CreateTable(keys.Length, 0);

            for (int i = 0; i < keys.Length; i++)
            {
                _bridge.PushInstance(lua, BuildInputObject("Keyboard", "Begin", keys[i]));
                lua.RawSetI(-2, i + 1);
            }

            return 1;
        });

        CustomMethod(service, "GetMouseButtonsPressed", lua =>
        {
            string[] buttons = [.. _input.PressedButtons.Order(StringComparer.Ordinal)];

            lua.CreateTable(buttons.Length, 0);

            for (int i = 0; i < buttons.Length; i++)
            {
                _bridge.PushInstance(lua, BuildInputObject(buttons[i], "Begin", NoKeyCode));
                lua.RawSetI(-2, i + 1);
            }

            return 1;
        });

        CustomMethod(service, "GetMouseLocation", lua =>
        {
            CallConstructor(lua, "Vector2", "new", [_input.MouseX, _input.MouseY]);
            return 1;
        });

        CustomMethod(service, "GetMouseDelta", lua =>
        {
            _context.NoteApproximated(
                "UserInputService:GetMouseDelta",
                "reports the movement of the last SendMouseMoveEvent. Roblox reports zero " +
                "unless the pointer is locked, and there is no pointer here to lock");

            CallConstructor(lua, "Vector2", "new", [_input.MouseDeltaX, _input.MouseDeltaY]);
            return 1;
        });

        CustomMethod(service, "GetLastInputType", lua =>
        {
            PushEnumItem(lua, "UserInputType", _input.LastInputType);
            return 1;
        });

        CustomMethod(service, "GetFocusedTextBox", lua =>
        {
            // Genuinely nothing is focused: there is no emulated UI to focus. nil is the
            // value Roblox gives for "no text box has focus", so this is the rare case
            // where nil is the answer rather than a missing one.
            lua.PushNil();
            return 1;
        });

        CustomMethod(service, "GetSupportedGamepadKeyCodes", lua =>
        {
            // Empty because GamepadEnabled is false, which is the consistent pair. A
            // non-empty list would contradict the property next to it.
            lua.CreateTable(0, 0);
            return 1;
        });

        CustomMethod(service, "GamepadSupports", lua =>
        {
            lua.PushBoolean(false);
            return 1;
        });

        CustomMethod(service, "GetConnectedGamepads", lua =>
        {
            lua.CreateTable(0, 0);
            return 1;
        });

        // The device properties. Keyboard and mouse are true because
        // VirtualInputManager drives both; the rest are false because nothing drives them
        // and a script branching on TouchEnabled must take the desktop branch.
        DynamicProperty(service, "KeyboardEnabled", lua => PushTrue(lua));
        DynamicProperty(service, "MouseEnabled", lua => PushTrue(lua));
        DynamicProperty(service, "TouchEnabled", lua => PushFalse(lua));
        DynamicProperty(service, "GamepadEnabled", lua => PushFalse(lua));
        DynamicProperty(service, "VREnabled", lua => PushFalse(lua));
        DynamicProperty(service, "AccelerometerEnabled", lua => PushFalse(lua));
        DynamicProperty(service, "GyroscopeEnabled", lua => PushFalse(lua));

        DynamicProperty(service, "MouseIconEnabled", lua =>
        {
            lua.PushBoolean(_input.MouseIconEnabled);
            return 1;
        });

        DynamicProperty(service, "MouseBehavior", lua =>
        {
            _context.NoteApproximated(
                "UserInputService.MouseBehavior",
                "is recorded but not enforced: there is no pointer to lock or centre, so " +
                "setting it changes what this property reads back and nothing else");

            PushEnumItem(lua, "MouseBehavior", _input.MouseBehavior);
            return 1;
        });

        // The three input signals, created now rather than on demand, so that
        // getconnections and firesignal see the same objects RaiseInput fires.
        service.GetOrCreateSignal("InputBegan");
        service.GetOrCreateSignal("InputChanged");
        service.GetOrCreateSignal("InputEnded");
    }

    private static int PushTrue(Lua L)
    {
        L.PushBoolean(true);
        return 1;
    }

    private static int PushFalse(Lua L)
    {
        L.PushBoolean(false);
        return 1;
    }

    // -------------------------------------------------- ContextActionService

    private void ConfigureContextActionService(RobloxInstance service)
    {
        // BindAction(actionName, functionToBind, createTouchButton, ...inputTypes)
        CustomMethod(service, "BindAction", lua => BindAction(lua, priority: 2000));

        // BindActionAtPriority(actionName, functionToBind, createTouchButton, priority, ...inputTypes)
        CustomMethod(service, "BindActionAtPriority", lua => BindAction(lua, priority: null));

        CustomMethod(service, "UnbindAction", lua =>
        {
            string name = lua.CheckString(2);

            if (_boundActions.Remove(name, out BoundAction? removed))
                lua.Unref(removed.HandlerRef);

            return 0;
        });

        CustomMethod(service, "UnbindAllActions", lua =>
        {
            foreach (BoundAction action in _boundActions.Values)
                lua.Unref(action.HandlerRef);

            _boundActions.Clear();
            return 0;
        });

        CustomMethod(service, "GetBoundActionInfo", lua =>
        {
            string name = lua.CheckString(2);

            if (!_boundActions.TryGetValue(name, out BoundAction? action))
            {
                lua.PushNil();
                return 1;
            }

            PushBoundActionInfo(lua, action);
            return 1;
        });

        CustomMethod(service, "GetAllBoundActionInfo", lua =>
        {
            lua.CreateTable(0, _boundActions.Count);
            int table = lua.AbsIndex(-1);

            foreach (BoundAction action in _boundActions.Values)
            {
                PushBoundActionInfo(lua, action);
                lua.SetField(table, action.Name);
            }

            return 1;
        });

        // CallFunction is how Roblox invokes a bound action by hand, and is the one member
        // of this service that needs no input at all.
        CustomMethod(service, "CallFunction", lua =>
        {
            string name = lua.CheckString(2);

            if (!_boundActions.TryGetValue(name, out BoundAction? action))
                return lua.RaiseError($"no action named '{name}' is bound");

            RobloxInstance inputObject = BuildInputObject("Keyboard", "Begin", NoKeyCode);
            CallBoundAction(lua, action, "Begin", inputObject);

            return 0;
        });
    }

    /// <summary>
    /// Shared body of <c>BindAction</c> and <c>BindActionAtPriority</c>.
    /// </summary>
    /// <param name="priority">
    /// The fixed priority for <c>BindAction</c>, or null to read one from argument 4 as
    /// <c>BindActionAtPriority</c> does. 2000 is Roblox's own default.
    /// </param>
    private int BindAction(Lua L, int? priority)
    {
        string name = L.CheckString(2);

        if (L.TypeOf(3) != LuaType.Function)
            return L.RaiseError($"BindAction expects a function for '{name}'");

        // createTouchButton is accepted and ignored rather than refused: there is no touch
        // UI to create, and a script passing true is not making a mistake - it is asking
        // for something this emulator has nothing to draw on. Refusing would stop a script
        // that would otherwise run fine on keyboard input.
        if (L.ToBoolean(4))
        {
            _context.NoteApproximated(
                "ContextActionService:BindAction",
                "createTouchButton is ignored: there is no touch UI to create one on, and " +
                "TouchEnabled is false, so no script should be relying on it here");
        }

        int firstInput = 5;

        if (priority is null)
        {
            priority = (int)L.CheckNumber(5);
            firstInput = 6;
        }

        var keyCodes = new List<string>();
        var inputTypes = new List<string>();

        // The input types arrive as Enum.KeyCode or Enum.UserInputType items, mixed, and
        // which enum an item came from decides what it matches against.
        for (int i = firstInput; i <= L.Top; i++)
        {
            if (L.IsNoneOrNil(i))
                continue;

            (string? enumType, string? itemName) = ReadEnumItem(L, i);

            switch (enumType)
            {
                case "KeyCode":
                    keyCodes.Add(itemName!);
                    break;
                case "UserInputType":
                    inputTypes.Add(itemName!);
                    break;
                default:
                    return L.RaiseError(
                        $"BindAction takes Enum.KeyCode or Enum.UserInputType items as input " +
                        $"types; argument {i - 1} of '{name}' is " +
                        (enumType is null ? "not an EnumItem" : $"an Enum.{enumType} item"));
            }
        }

        L.PushValue(3);
        int handlerRef = L.Ref(-1);
        L.Pop();

        // Rebinding a name replaces the binding, as Roblox does, so the reference the old
        // one held has to go back - it is the last thing holding that handler alive.
        if (_boundActions.Remove(name, out BoundAction? previous))
            L.Unref(previous.HandlerRef);

        _boundActions[name] = new BoundAction(
            name,
            handlerRef,
            ThreadTagger.IsExecutorThread(L),
            priority.Value,
            _nextActionSequence++,
            L.ToBoolean(4),
            keyCodes,
            inputTypes);

        return 0;
    }

    private void PushBoundActionInfo(Lua L, BoundAction action)
    {
        L.CreateTable(0, 4);
        int table = L.AbsIndex(-1);

        L.PushInteger(action.Priority);
        L.SetField(table, "priorityLevel");

        L.PushBoolean(action.CreateTouchButton);
        L.SetField(table, "createTouchButton");

        // "The index of the action on the stack (increasing)": how many were bound before
        // it and still are.
        L.PushInteger(_boundActions.Values.Count(other => other.Sequence < action.Sequence));
        L.SetField(table, "stackOrder");

        L.CreateTable(action.KeyCodes.Count + action.InputTypes.Count, 0);
        int inputs = L.AbsIndex(-1);
        int next = 1;

        foreach (string keyCode in action.KeyCodes)
        {
            PushEnumItem(L, "KeyCode", keyCode);
            L.RawSetI(inputs, next++);
        }

        foreach (string inputType in action.InputTypes)
        {
            PushEnumItem(L, "UserInputType", inputType);
            L.RawSetI(inputs, next++);
        }

        L.SetField(table, "inputTypes");
    }

    // ------------------------------------------------------- the dispatch

    /// <summary>
    /// Delivers one input event: the UserInputService signal first, then every
    /// ContextActionService action bound to it.
    /// </summary>
    /// <remarks>
    /// The order is Roblox's. UserInputService's signals see everything, and
    /// ContextActionService sits above them in the stack - so an action that sinks the
    /// input sinks it from other <em>actions</em>, never from the signals, which have
    /// already run. Getting that backwards would let a bound action hide input from a
    /// script that connected <c>InputBegan</c>, which Roblox does not do.
    ///
    /// Inline, for the same reason the <c>fire*</c> functions are: a script that sends a
    /// key and then asks what happened has not yielded, so a queued firing would look like
    /// the event never arrived.
    /// </remarks>
    private void RaiseInput(
        Lua L,
        string userInputType,
        string userInputState,
        string keyCode,
        double positionZ = 0)
    {
        RobloxInstance inputObject = BuildInputObject(userInputType, userInputState, keyCode, positionZ);

        string signalName = userInputState switch
        {
            "Begin" => "InputBegan",
            "End" => "InputEnded",
            _ => "InputChanged",
        };

        RobloxInstance service = DataModel.FindFirstChildOfClass("UserInputService")!;

        _bridge.PushInstance(L, inputObject);

        // gameProcessedEvent, always false: it means "an emulated UI consumed this before
        // your script saw it", and there is no emulated UI to consume anything.
        L.PushBoolean(false);

        FireInline(L, service.GetOrCreateSignal(signalName), L.Top - 1, 2);

        L.Pop(2);

        DispatchBoundActions(L, userInputType, userInputState, keyCode, inputObject);
    }

    /// <summary>Runs the bound actions matching this input, highest priority first.</summary>
    private void DispatchBoundActions(
        Lua L,
        string userInputType,
        string userInputState,
        string keyCode,
        RobloxInstance inputObject)
    {
        // Snapshot before calling anything: a handler is free to bind or unbind, and
        // iterating the live dictionary while it does would throw.
        BoundAction[] matching =
        [
            .. _boundActions.Values
                .Where(action =>
                    action.KeyCodes.Contains(keyCode, StringComparer.Ordinal) ||
                    action.InputTypes.Contains(userInputType, StringComparer.Ordinal))
                .OrderByDescending(action => action.Priority)
                .ThenByDescending(action => action.Sequence)
        ];

        foreach (BoundAction action in matching)
        {
            // Still bound? A higher-priority handler may have unbound this one.
            if (!_boundActions.TryGetValue(action.Name, out BoundAction? live) ||
                live.HandlerRef != action.HandlerRef)
            {
                continue;
            }

            if (CallBoundAction(L, action, userInputState, inputObject) == BoundActionResult.Sink)
                return;
        }
    }

    private enum BoundActionResult
    {
        Pass,
        Sink,
    }

    /// <summary>
    /// Calls one bound action with <c>(actionName, inputState, inputObject)</c> and reads
    /// its result.
    /// </summary>
    /// <remarks>
    /// Roblox treats <em>any</em> return other than
    /// <c>Enum.ContextActionResult.Pass</c> as sinking, including nil - which is why the
    /// default here is Pass only when the handler says so explicitly. That is the opposite
    /// of what the name suggests and is the detail most likely to be implemented backwards.
    ///
    /// Protected, like every other handler call here: an error in one action must not stop
    /// the next or fail the script that sent the key.
    /// </remarks>
    private BoundActionResult CallBoundAction(
        Lua L,
        BoundAction action,
        string userInputState,
        RobloxInstance inputObject)
    {
        int baseTop = L.Top;

        try
        {
            L.PushString(action.Name);
            PushEnumItem(L, "UserInputState", userInputState);
            _bridge.PushInstance(L, inputObject);

            Lua? thread = _bridge.StartCallback(
                L, action.HandlerRef, action.OnExecutorThread, L.Top - 2, 3, $"bound action '{action.Name}'");

            if (thread is not { } finished)
                return BoundActionResult.Pass;

            (string? enumType, string? itemName) = finished.Top > 0 ? ReadEnumItem(finished, 1) : (null, null);

            bool passed = enumType == "ContextActionResult" && itemName == "Pass";

            return passed ? BoundActionResult.Pass : BoundActionResult.Sink;
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    /// <summary>
    /// One InputObject per distinct input, keyed by the input it describes.
    /// </summary>
    /// <remarks>
    /// Pooled rather than built fresh, and this is not an optimisation - a fresh one per
    /// event is a leak that nothing ever collects. The bridge caches one userdata per
    /// instance in the Luau registry so that <c>==</c> and table-key identity work, and it
    /// keeps every instance Luau has seen in <c>KnownInstances</c> so that
    /// <c>getinstances</c> can answer. Both are permanent. A new InputObject per event
    /// therefore costs a registry slot and a list entry per keystroke for the life of the
    /// VM, and <c>getinstances()</c> would fill up with spent InputObjects.
    /// <para>
    /// Pooling is also the more faithful answer, which is what makes it the right fix
    /// rather than a workaround: Roblox carries one InputObject through a single input's
    /// whole life, mutating its state from Begin through Change to End, and a script that
    /// holds on to the one it was handed sees it change. Keying by input type and key code
    /// reproduces that and bounds the count by the number of distinct keys a script
    /// actually uses.
    /// </para>
    /// </remarks>
    private readonly Dictionary<(string InputType, string KeyCode), RobloxInstance> _inputObjects = [];

    /// <summary>
    /// The InputObject for one input, with its state and position brought up to date.
    /// </summary>
    /// <remarks>
    /// A real instance rather than a table, because scripts index <c>.KeyCode</c> on it,
    /// pass it to functions typed as taking an Instance, and call <c>IsA</c> on it.
    ///
    /// Its values are stored as managed descriptions - a <see cref="RobloxEnumValue"/> and
    /// a <see cref="RobloxConstructedValue"/> - rather than as Luau registry references.
    /// A reference per field would accumulate on every rewrite here, which is the leak the
    /// value-type property fix closed arriving by a different door. Nothing in this object
    /// needs one: every field of it is either an enum item or three numbers.
    /// </remarks>
    private RobloxInstance BuildInputObject(
        string userInputType,
        string userInputState,
        string keyCode,
        double positionZ = 0)
    {
        (string, string) key = (userInputType, keyCode);

        if (!_inputObjects.TryGetValue(key, out RobloxInstance? input))
        {
            input = new RobloxInstance("InputObject", "InputObject");
            input.Properties["UserInputType"] = new RobloxEnumValue("UserInputType", userInputType);
            input.Properties["KeyCode"] = new RobloxEnumValue("KeyCode", keyCode);
            _inputObjects[key] = input;
        }

        input.Properties["UserInputState"] = new RobloxEnumValue("UserInputState", userInputState);

        input.Properties["Position"] =
            new RobloxConstructedValue("Vector3", "new", [_input.MouseX, _input.MouseY, positionZ]);

        input.Properties["Delta"] =
            new RobloxConstructedValue("Vector3", "new", [_input.MouseDeltaX, _input.MouseDeltaY, 0]);

        return input;
    }

    // ------------------------------------------------------- enum arguments

    /// <summary>
    /// Reads argument <paramref name="index"/> as an item of <paramref name="enumType"/>,
    /// returning its name, or null having left an error object on the stack.
    /// </summary>
    /// <remarks>
    /// Null rather than a raise, and the caller must <c>return -1</c>, because
    /// <see cref="Lua.RaiseError"/> does not raise: it pushes the error object and returns
    /// -1 for the native trampoline to raise from, per landmine 1. A helper that calls it
    /// and hands back a string cannot propagate that -1, so the host function returns
    /// normally and the error is silently dropped - which is exactly what the first
    /// version of this did, and what <c>AnEnumItemOfTheWrongEnumIsRefused</c> caught.
    ///
    /// Raises for an item of the wrong enum rather than taking its name, because
    /// <c>Enum.UserInputType.Keyboard</c> and a KeyCode named Keyboard are different
    /// claims, and accepting either would make
    /// <c>IsKeyDown(Enum.UserInputType.MouseButton1)</c> quietly answer about a key that
    /// does not exist.
    /// </remarks>
    private static string? ResolveEnumArgument(Lua L, int index, string enumType)
    {
        (string? actualType, string? itemName) = ReadEnumItem(L, index);

        if (actualType is null)
        {
            L.RaiseError($"expected an Enum.{enumType} item, got {L.TypeOf(index)}");
            return null;
        }

        if (!string.Equals(actualType, enumType, StringComparison.Ordinal))
        {
            L.RaiseError($"expected an Enum.{enumType} item, got an Enum.{actualType} item");
            return null;
        }

        return itemName;
    }

    /// <summary>
    /// Reads an EnumItem's enum name and item name off the stack, or (null, null).
    /// </summary>
    /// <remarks>
    /// Raw field reads throughout. An enum item's table carries an <c>__index</c> that
    /// raises for an unknown field, and calling it from a managed frame would unwind a
    /// Luau error through one - the same trap <c>PushEncodedValue</c>'s enum branch was
    /// fixed for.
    /// </remarks>
    private static (string? EnumType, string? ItemName) ReadEnumItem(Lua L, int index)
    {
        if (L.TypeOf(index) != LuaType.Table)
            return (null, null);

        int absolute = L.AbsIndex(index);

        // EnumType is the enum's *name* as a string, not a reference to its table - which
        // is worth stating because every other Roblox-shaped API here would suggest
        // otherwise, and reading it as a table silently rejects every enum item there is.
        string? enumName = L.RawGetField(absolute, "EnumType") == LuaType.String
            ? L.ToStringValue(-1)
            : null;

        L.Pop();

        string? itemName = L.RawGetField(absolute, "Name") == LuaType.String
            ? L.ToStringValue(-1)
            : null;

        L.Pop();

        return enumName is null || itemName is null ? (null, null) : (enumName, itemName);
    }
}
