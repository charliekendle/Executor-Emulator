using Emulator.Core;
using Emulator.Core.Roblox;
using Emulator.Luau;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The mouse over a script's GUI. Most of these send input the way the Viewport tab does,
/// after the script has finished, which is when a GUI is usually clicked.
/// </summary>
public sealed class PointerTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    /// <summary>One VM serves the class, so what the last test connected to the services goes first.</summary>
    private const string Setup = """
        local uis = game:GetService("UserInputService")
        local cas = game:GetService("ContextActionService")
        local vim = game:GetService("VirtualInputManager")
        for _, name in { "InputBegan", "InputChanged", "InputEnded" } do
            for _, connection in getconnections(uis[name]) do connection:Disconnect() end
        end
        cas:UnbindAllActions()
        local playerGui = game:GetService("Players").LocalPlayer:WaitForChild("PlayerGui")
        playerGui:ClearAllChildren()
        local function make(class, parent, properties)
            local object = Instance.new(class)
            for key, value in pairs(properties or {}) do object[key] = value end
            object.Parent = parent
            return object
        end
        local function log(object, ...)
            for _, name in { ... } do
                object[name]:Connect(function(a, b)
                    if typeof(a) == "Instance" then a = a.UserInputType.Name .. "/" .. a.UserInputState.Name end
                    print(object.Name .. "." .. name, a, b)
                end)
            end
        end
        local screen = make("ScreenGui", playerGui, { IgnoreGuiInset = true, ZIndexBehavior = Enum.ZIndexBehavior.Sibling })

        """;

    private static PointerInput Move(double x, double y) => new(PointerAction.Move, x, y);

    private static PointerInput Down(double x, double y, int button = 0) => new(PointerAction.Down, x, y, button);

    private static PointerInput Up(double x, double y, int button = 0) => new(PointerAction.Up, x, y, button);

    /// <summary>Sends input with no script running, and returns what the handlers printed.</summary>
    private string Send(params PointerInput[] inputs)
    {
        fixture.Console.Clear();

        foreach (PointerInput input in inputs)
            fixture.Host.SendPointer(input);

        fixture.Host.QueryAsync(_ => 0).GetAwaiter().GetResult();
        return string.Join(" | ", fixture.Drain());
    }

    [Fact]
    public void AClickAfterTheScriptHasFinishedRaisesTheEventsOfAButton()
    {
        fixture.Output(Setup + """
            local button = make("TextButton", screen, { Name = "b", Size = UDim2.fromOffset(100, 100) })
            log(button, "MouseEnter", "MouseLeave", "MouseMoved", "InputBegan", "InputEnded", "MouseButton1Down",
                "MouseButton1Up", "MouseButton1Click", "MouseButton2Click", "Activated", "SecondaryActivated")
            """);

        Assert.Equal(
            "b.InputBegan MouseMovement/Begin nil | b.MouseEnter 10 20 | b.MouseMoved 10 20", Send(Move(10, 20)));
        Assert.Equal("b.InputBegan MouseButton1/Begin nil | b.MouseButton1Down 10 20", Send(Down(10, 20)));
        Assert.Equal(
            "b.InputEnded MouseButton1/End nil | b.MouseButton1Up 11 20 | b.MouseButton1Click nil nil | " +
            "b.Activated MouseButton1/End 0", Send(Up(11, 20)));
        Assert.EndsWith("b.Activated MouseButton1/End 1", Send(Down(10, 20), Up(10, 20)));
        Assert.EndsWith(
            "b.MouseButton2Click nil nil | b.SecondaryActivated MouseButton2/End nil",
            Send(Down(10, 20, 1), Up(10, 20, 1)));

        // Let go somewhere else, or pressed somewhere else, is not a click.
        Assert.DoesNotContain("Click", Send(Down(10, 20), Up(500, 500), Down(500, 500), Up(10, 20)));
        Assert.Equal(
            "b.InputEnded MouseMovement/End nil | b.MouseLeave 10 20", Send(new PointerInput(PointerAction.Leave, 0, 0)));

        fixture.Output(Setup + """
            for _, properties in { { Active = false }, { Interactable = false } } do
                log(make("TextButton", screen, { Name = next(properties), Position = UDim2.fromOffset(0, 200),
                    Size = UDim2.fromOffset(9, 9), InputSink = Enum.InputSink.None, [next(properties)] = false }),
                    "MouseButton1Click", "Activated")
            end
            """);
        Assert.Equal("Active.MouseButton1Click nil nil", Send(Down(5, 205), Up(5, 205)));
    }

    [Fact]
    public void AnInputGoesDownThroughTheObjectsUntilOneSinksIt()
    {
        fixture.Output(Setup + """
            local full = UDim2.fromScale(1, 1)
            local panel = make("Frame", screen, { Name = "panel", Size = UDim2.fromOffset(300, 300) })
            make("Frame", panel, { Name = "label", Size = full })
            make("TextButton", panel, { Name = "button", Size = UDim2.fromOffset(50, 50), ZIndex = 2 })
            make("Frame", panel, { Name = "active", Position = UDim2.fromOffset(100, 0), Size = UDim2.fromOffset(50, 50), Active = true })
            for _, object in panel:GetChildren() do log(object, "InputBegan", "MouseEnter") end
            log(panel, "InputBegan")
            uis.InputBegan:Connect(function(input, processed) print("uis", processed) end)
            uis.InputChanged:Connect(function(input, processed) print("moved", processed) end)
            cas:BindAction("act", function(_, state) print("action", state.Name) end, false, Enum.UserInputType.MouseButton1)
            """);

        // Over the button alone moving passes through, and pressing does not.
        Assert.Equal(
            "button.InputBegan MouseMovement/Begin nil | label.InputBegan MouseMovement/Begin nil | " +
            "panel.InputBegan MouseMovement/Begin nil | button.MouseEnter 5 5 | label.MouseEnter 5 5 | moved false",
            Send(Move(5, 5)));
        Assert.Equal("button.InputBegan MouseButton1/Begin nil | uis true", Send(Down(5, 5)));

        // The action did not see the press, so it does not see the release either.
        Assert.Equal("", Send(Up(200, 200)));
        Assert.EndsWith(
            "label.InputBegan MouseButton1/Begin nil | panel.InputBegan MouseButton1/Begin nil | uis false | " +
            "action Begin", Send(Down(200, 200)));
        Assert.EndsWith("action End", Send(Up(5, 5)));

        // An Active frame keeps movement too, but MouseEnter is raised however deep an object is.
        Assert.EndsWith("active.MouseEnter 120 5 | moved true", Send(Move(120, 5)));
        Assert.Contains("label.MouseEnter", Send(new PointerInput(PointerAction.Leave, 0, 0), Move(120, 5)));
    }

    /// <summary>What is clicked has to be what is seen, so each of these is a way the two could differ.</summary>
    [Fact]
    public void OnlyWhatIsSeenAtThePointIsUnderTheMouse()
    {
        fixture.Output(Setup + """
            local function button(name, parent, x, y, properties)
                local object = make("TextButton", parent, { Name = name, Position = UDim2.fromOffset(x, y), Size = UDim2.fromOffset(100, 20) })
                for key, value in properties or {} do object[key] = value end
                log(object, "MouseButton1Down")
                return object
            end
            button("inset", make("ScreenGui", playerGui), 0, 0)
            button("turned", screen, 200, 200, { Rotation = 90 })
            local clip = make("Frame", screen, { Position = UDim2.fromOffset(400, 0), Size = UDim2.fromOffset(50, 50), ClipsDescendants = true })
            button("clipped", clip, 0, 0)
            button("hidden", screen, 600, 0, { Visible = false })
            button("below", screen, 700, 0)
            button("above", make("ScreenGui", playerGui, { DisplayOrder = 5, IgnoreGuiInset = true }), 700, 0)
            """);

        foreach ((double x, double y, string hit) in new[]
        {
            (5.0, 57.0, ""), (5, 58, "inset"), (99, 77, "inset"), (100, 60, ""),
            (205, 205, ""), (250, 165, "turned"), (430, 10, "clipped"), (470, 10, ""), (605, 5, ""), (705, 5, "above"),
        })
        {
            string expected = hit.Length == 0 ? "" : $"{hit}.MouseButton1Down {x} {y}";
            Assert.Equal((x, y, expected), (x, y, Send(Down(x, y), Up(x, y))));
        }
    }

    /// <summary>
    /// The drag script most published GUIs carry. It needs movement to arrive as the same
    /// object each time, and the press to report its own end through Changed.
    /// </summary>
    [Fact]
    public void TheUsualDragScriptDragsAndLetsGo()
    {
        fixture.Output(Setup + """
            local frame = make("Frame", screen, { Name = "frame", Size = UDim2.fromOffset(100, 100) })
            local dragging, dragInput, dragStart, startPos
            frame.InputBegan:Connect(function(input)
                if input.UserInputType == Enum.UserInputType.MouseButton1 then
                    dragging, dragStart, startPos = true, input.Position, frame.Position
                    input.Changed:Connect(function()
                        if input.UserInputState == Enum.UserInputState.End then dragging = false print("let go") end
                    end)
                end
            end)
            frame.InputChanged:Connect(function(input)
                if input.UserInputType == Enum.UserInputType.MouseMovement then dragInput = input end
            end)
            uis.InputChanged:Connect(function(input)
                if input == dragInput and dragging then
                    local delta = input.Position - dragStart
                    frame.Position = UDim2.new(startPos.X.Scale, startPos.X.Offset + delta.X, startPos.Y.Scale, startPos.Y.Offset + delta.Y)
                end
            end)
            getgenv().where = function() return tostring(frame.AbsolutePosition) end
            getgenv().offset = function(input) return input.Position.Y - frame.AbsolutePosition.Y end
            """);

        // Sent apart, as one move replaces another that nobody has seen.
        Send(Move(10, 10));
        Send(Down(10, 10));
        Send(Move(50, 40));
        Send(Move(210, 110));
        Assert.Equal("let go", Send(Up(210, 110)));
        Send(Move(900, 900));
        Assert.Equal("200, 42", fixture.Single("print(where())"));

        // The second press hears its own release once, and not through the first one's connection.
        Assert.Equal("let go", Send(Down(210, 110), Up(210, 110)));
    }

    [Fact]
    public async Task ASecondClickEndsTheLoopTheFirstOneStarted()
    {
        const string Toggle = """
            local button = make("TextButton", screen, { Size = UDim2.fromOffset(100, 100) })
            local on = false
            button.MouseButton1Click:Connect(function()
                on = not on
                print(on and "on" or "off")
                while on do task.wait() end
                print("done")
            end)
            """;

        fixture.Output(Setup + Toggle);
        fixture.Console.Clear();
        _ = fixture.Host.SendPointer(Down(5, 5));
        _ = fixture.Host.SendPointer(Up(5, 5));
        Assert.True(SpinWait.SpinUntil(() => fixture.Host.IsHandlingInput, 5000));
        Thread.Sleep(100);
        Assert.True(fixture.Host.IsHandlingInput);
        _ = fixture.Host.SendPointer(Down(5, 5));
        _ = fixture.Host.SendPointer(Up(5, 5));
        await fixture.Host.QueryAsync(_ => 0);
        Assert.Equal(["on", "off", "done", "done"], fixture.Drain());

        // While the script is still running, its own frames take the input. It is found in the
        // middle of a wait, and none of this may hold up the run that follows.
        fixture.Console.Clear();
        Task<ScriptRunCompleted> run = fixture.Host.ExecuteAsync(Setup + Toggle + "\nprint('ready') task.wait(1) print('end')");
        var seen = new List<string>();
        Assert.True(SpinWait.SpinUntil(() => { seen.AddRange(fixture.Drain()); return seen.Contains("ready"); }, 5000));

        foreach (PointerInput input in new[] { Down(5, 5), Up(5, 5), Down(5, 5), Up(5, 5) })
            _ = fixture.Host.SendPointer(input);

        Assert.Equal(ScriptOutcome.Completed, (await run).Result.Outcome);
        seen.AddRange(fixture.Drain());
        Assert.Equal(["ready", "on", "off", "done", "done", "end"], seen);
    }

    [Fact]
    public async Task AHandlerThatNeverEndsIsStoppedByStopByARunAndByTheTimeout()
    {
        const string Endless = Setup + """
            make("TextButton", screen, { Size = UDim2.fromOffset(100, 100) }).MouseButton1Down:Connect(function()
                while true do pcall(task.wait) end
            end)
            """;

        void Press()
        {
            _ = fixture.Host.SendPointer(Down(5, 5));
            Assert.True(SpinWait.SpinUntil(() => fixture.Host.IsHandlingInput, 5000));
            Thread.Sleep(50);
        }

        fixture.Output(Endless);
        Press();
        fixture.Host.Stop();
        _ = fixture.Host.SendPointer(Up(5, 5));
        await fixture.Host.QueryAsync(_ => 0);
        Assert.False(fixture.Host.IsHandlingInput);

        // Well inside the ten seconds the handler would otherwise have been given.
        Press();
        double started = Lua.Clock();
        Assert.Equal(["ran"], fixture.Output("print('ran')"));
        Assert.True(Lua.Clock() - started < 5);
        Send(Up(5, 5));

        TimeSpan before = fixture.Settings.ScriptTimeout;
        fixture.Settings.ScriptTimeout = TimeSpan.FromSeconds(0.3);

        try
        {
            Send(Down(5, 5));
            Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("input handlers: execution timed out"));
        }
        finally
        {
            fixture.Settings.ScriptTimeout = before;
        }

        Send(Up(5, 5));
        Assert.Equal(["still here"], fixture.Output("print('still here')"));
    }

    /// <summary>A handler that waits is on the thread's stack until it is done, so there is a limit.</summary>
    [Fact]
    public void HandlersWaitingInsideOneAnotherDoNotRunTheStackOut()
    {
        fixture.Output(Setup + """
            getgenv().waiting, getgenv().deepest = 0, 0
            make("TextButton", screen, { Size = UDim2.fromOffset(100, 100) }).MouseButton1Down:Connect(function()
                waiting += 1
                deepest = math.max(deepest, waiting)
                task.wait(0.1)
                waiting -= 1
            end)
            """);

        Send([.. Enumerable.Range(0, 24).Select(i => i % 2 == 0 ? Down(5, 5) : Up(5, 5))]);
        Assert.Equal("0 8", fixture.Single("print(waiting, deepest)"));
    }

    [Fact]
    public void VirtualInputManagerAndTheMouseObjectShareTheSameMouse()
    {
        Assert.Equal(["at 30 12", "wheel 30 70 -1", "b.MouseWheelBackward 30 70", "clicked", "30 70 30 12"], fixture.Output(Setup + """
            local mouse = game:GetService("Players").LocalPlayer:GetMouse()
            local moved = mouse.Move:Connect(function() print("at", mouse.X, mouse.Y) end)
            local pressed = mouse.Button1Down:Connect(function() print("reached the world") end)
            local button = make("TextButton", screen, { Name = "b", Size = UDim2.fromOffset(100, 100) })
            button.MouseButton1Click:Connect(function() print("clicked") end)
            button.InputChanged:Connect(function(input)
                if input.UserInputType == Enum.UserInputType.MouseWheel then
                    print("wheel", uis:GetMouseLocation().X, uis:GetMouseLocation().Y, input.Position.Z)
                end
            end)
            log(button, "MouseWheelBackward")
            vim:SendMouseMoveEvent(30, 70, nil)
            vim:SendMouseWheelEvent(30, 70, false, nil)
            vim:SendMouseButtonEvent(30, 70, 0, true, nil, false)
            vim:SendMouseButtonEvent(30, 70, 0, false, nil, false)
            moved:Disconnect()
            pressed:Disconnect()
            print(uis:GetMouseLocation().X, uis:GetMouseLocation().Y, mouse.X, mouse.Y)
            """));
    }

    /// <summary>
    /// The wheel scrolls the nearest ScrollingFrame that can move, by the rules measured in a
    /// Studio playtest: 100 pixels a notch, animated, clamped, passed outwards at an end.
    /// </summary>
    /// <remarks>
    /// The same two frames the measurement used: a 300-pixel frame holding a 200 by 150 one
    /// at its corner. <c>gameProcessed</c> follows an enabled ScrollingFrame under the
    /// pointer, not <c>Active</c>, which is false on all of these.
    /// </remarks>
    [Fact]
    public void TheWheelScrollsTheNearestScrollingFrameThatCanMove()
    {
        Assert.Equal(
            "0 mid 100 true | 250 0 true | 250 100 true | 0 0 true | 0 false | 100 true | 40 | none false",
            fixture.Single(Setup + """
                local outer = make("ScrollingFrame", screen, { Position = UDim2.fromOffset(100, 100),
                    Size = UDim2.fromOffset(300, 300), CanvasSize = UDim2.fromOffset(0, 2000) })
                local inner = make("ScrollingFrame", outer, { Size = UDim2.fromOffset(200, 150),
                    CanvasSize = UDim2.fromOffset(0, 400) })
                make("Frame", screen, { Position = UDim2.fromOffset(500, 100), Size = UDim2.fromOffset(100, 100) })
                local processed
                uis.InputChanged:Connect(function(input, gameProcessed)
                    if input.UserInputType == Enum.UserInputType.MouseWheel then processed = gameProcessed end
                end)
                local function notch(x, y, forward)
                    vim:SendMouseWheelEvent(x, y, forward, nil)
                    task.wait(0.4)
                end
                local results = {}

                -- One notch over the outer frame only. Nothing moves before the next frame.
                vim:SendMouseWheelEvent(300, 300, false, nil)
                local before = outer.CanvasPosition.Y
                task.wait(0.05)
                local during = outer.CanvasPosition.Y
                task.wait(0.4)
                table.insert(results, `{before} {if during > 0 and during < 100 then "mid" else during} {outer.CanvasPosition.Y} {processed}`)

                -- Over the inner frame: it takes the notch and stops at its end, then the
                -- outer one takes the next.
                outer.CanvasPosition, inner.CanvasPosition = Vector2.zero, Vector2.new(0, 200)
                notch(200, 120, false)
                table.insert(results, `{inner.CanvasPosition.Y} {outer.CanvasPosition.Y} {processed}`)
                notch(200, 120, false)
                table.insert(results, `{inner.CanvasPosition.Y} {outer.CanvasPosition.Y} {processed}`)

                -- Up at the top: nothing can move, and the wheel is still the GUI's.
                outer.CanvasPosition, inner.CanvasPosition = Vector2.zero, Vector2.zero
                notch(200, 120, true)
                table.insert(results, `{inner.CanvasPosition.Y} {outer.CanvasPosition.Y} {processed}`)

                -- Both disabled: nothing moves and the wheel is not processed.
                outer.ScrollingEnabled, inner.ScrollingEnabled = false, false
                notch(300, 300, false)
                table.insert(results, `{outer.CanvasPosition.Y} {processed}`)

                -- Sideways when Y has no room, as an XY frame that overflows only in X does.
                outer.ScrollingEnabled, inner.Visible = true, false
                outer.CanvasSize = UDim2.fromOffset(2000, 0)
                notch(300, 300, false)
                table.insert(results, `{outer.CanvasPosition.X} {processed}`)

                -- A script that sets CanvasPosition mid-scroll keeps what it set.
                outer.CanvasPosition = Vector2.zero
                vim:SendMouseWheelEvent(300, 300, false, nil)
                task.wait(0.05)
                outer.CanvasPosition = Vector2.new(40, 0)
                task.wait(0.4)
                table.insert(results, `{outer.CanvasPosition.X}`)

                -- A plain frame does not take the wheel.
                processed = nil
                notch(550, 150, false)
                table.insert(results, `none {processed}`)
                getgenv().wheelFrame = outer
                print(table.concat(results, " | "))
                """));

        // From the Viewport, after the script has finished: the pass that handles the input
        // runs the scroll to its end.
        Send(new PointerInput(PointerAction.Wheel, 300, 300, Forward: false));
        Assert.Equal("140", fixture.Single("print(wheelFrame.CanvasPosition.X)"));
    }

    /// <summary>
    /// A scroll bar's thumb is dragged with the mouse and its track does nothing, the numbers
    /// read off a Studio playtest with the same frame: 300 pixels on a 1,400-pixel canvas.
    /// </summary>
    [Fact]
    public void AScrollBarThumbIsDraggedAndItsTrackIgnoresAPress()
    {
        fixture.Output(Setup + """
            getgenv().barFrame = make("ScrollingFrame", screen, { Position = UDim2.fromOffset(100, 100),
                Size = UDim2.fromOffset(300, 300), CanvasSize = UDim2.fromOffset(0, 1400), ScrollBarThickness = 16 })
            """);

        string Canvas() => fixture.Single("print(math.round(barFrame.CanvasPosition.Y * 10) / 10)");

        Send(Down(392, 132), Move(392, 182));
        Assert.Equal("233.3", Canvas());

        // Across the bar changes nothing; the release lets go.
        Send(Move(450, 182), Up(450, 182), Move(392, 300));
        Assert.Equal("233.3", Canvas());

        Send(Down(392, 350), Move(392, 380), Up(392, 380));
        Assert.Equal("233.3", Canvas());
    }

    /// <summary>
    /// A UIDragDetector and the deprecated Draggable move their object, each check against the
    /// same press, move of (50, 30) and release in a Studio playtest.
    /// </summary>
    [Fact]
    public void UIDragDetectorAndDraggableMoveTheirObject()
    {
        fixture.Output(Setup + """
            getgenv().drags = {}
            local function add(s) table.insert(drags, s) end
            local function frame(name, x, y, detector)
                local object = make("Frame", screen, { Name = name, Position = UDim2.fromOffset(x, y), Size = UDim2.fromOffset(90, 90) })
                if detector then
                    local d = make("UIDragDetector", object, detector)
                    for _, event in { "DragStart", "DragContinue", "DragEnd" } do
                        d[event]:Connect(function(p) add(`{name} {event} {p.X},{p.Y} {object.Position.X.Offset}`) end)
                    end
                end
                return object
            end
            frame("Plain", 100, 100, {})
            frame("Scale", 100, 300, { ResponseStyle = Enum.UIDragDetectorResponseStyle.Scale })
            frame("Line", 100, 500, { DragStyle = Enum.UIDragDetectorDragStyle.TranslateLine })
            frame("Rot", 300, 100, { DragStyle = Enum.UIDragDetectorDragStyle.Rotate })
            local bound = make("Frame", screen, { Name = "Bound", Position = UDim2.fromOffset(600, 100), Size = UDim2.fromOffset(200, 200) })
            local inner = make("Frame", bound, { Name = "Inner", Position = UDim2.fromOffset(50, 50), Size = UDim2.fromOffset(90, 90) })
            make("UIDragDetector", inner, { BoundingUI = bound })
            local legacy = frame("Legacy", 1000, 100)
            legacy.Draggable = true
            legacy.DragBegin:Connect(function(p) add(`DragBegin {p}`) end)
            legacy.DragStopped:Connect(function(x, y) add(`DragStopped {x} {y}`) end)
            """);

        string Drag(double x, double y, string name)
        {
            Send(Down(x, y), Move(x + 50, y + 30), Up(x + 50, y + 30));
            return fixture.Single($$"""
                local object = game.Players.LocalPlayer.PlayerGui.ScreenGui:FindFirstChild("{{name}}", true)
                print(table.concat(drags, " | ") .. " :: " .. tostring(object.Position) .. " " .. object.Rotation) table.clear(drags)
                """);
        }

        Assert.Equal(
            "Plain DragStart 145,145 100 | Plain DragContinue 195,175 100 | Plain DragEnd 195,175 150 :: {0, 150}, {0, 130} 0",
            Drag(145, 145, "Plain"));
        Assert.EndsWith(":: {0.0260417, 100}, {0.0277778, 300} 0", Drag(145, 345, "Scale"));
        Assert.EndsWith(":: {0, 150}, {0, 500} 0", Drag(145, 545, "Line"));
        // A drag of (200, 200) stops where the object meets its bound's edge, 60 each way.
        Send(Down(695, 195), Move(895, 395), Up(895, 395));
        Assert.Equal("{0, 110}, {0, 110}", fixture.Single("print(game.Players.LocalPlayer.PlayerGui.ScreenGui.Bound.Inner.Position)"));

        // About the corner: from (80, 45) off it to (45, 80). Studio read 31.1, its pointer about
        // a pixel from where it was sent, as the caret measurements also found; the centre would be 90.
        Send(Down(380, 145), Move(345, 180), Up(345, 180));
        Assert.Equal("31.3", fixture.Single("print(math.round(game.Players.LocalPlayer.PlayerGui.ScreenGui.Rot.Rotation * 10) / 10) table.clear(drags)"));

        Assert.Equal("DragBegin {0, 1000}, {0, 100} | DragStopped 1095 117 :: {0, 1050}, {0, 130} 0", Drag(1045, 145, "Legacy"));
    }

    private static PointerInput Key(string name, bool down = true) =>
        new(down ? PointerAction.KeyDown : PointerAction.KeyUp, 0, 0, Key: name);

    private static PointerInput[] Press(string name) => [Key(name), Key(name, down: false)];

    private static PointerInput Type(string text) => new(PointerAction.Text, 0, 0, Text: text);

    private const string TypingSetup = Setup + """
        for _, name in { "TextBoxFocused", "TextBoxFocusReleased" } do
            for _, connection in getconnections(uis[name]) do connection:Disconnect() end
        end
        local box = make("TextBox", screen, { Name = "Box", Position = UDim2.fromOffset(100, 100),
            Size = UDim2.fromOffset(300, 50), Text = "hello" })
        getgenv().box = box
        getgenv().typed = {}
        local function add(s) table.insert(typed, s) end
        box.Focused:Connect(function() add(`Focused {box.Text} {box.CursorPosition} {uis:GetFocusedTextBox() == box}`) end)
        box.FocusLost:Connect(function(enter, input)
            add(`FocusLost {enter} {if input then input.UserInputType.Name .. "/" .. input.KeyCode.Name else "nil"} {box.CursorPosition}`)
        end)
        uis.TextBoxFocused:Connect(function(b) add("TextBoxFocused " .. b.Name) end)
        uis.TextBoxFocusReleased:Connect(function(b) add("TextBoxFocusReleased " .. b.Name) end)
        uis.InputBegan:Connect(function(input, gp)
            if input.UserInputType == Enum.UserInputType.Keyboard then add(`Began {input.KeyCode.Name} {gp}`) end
        end)
        uis.InputEnded:Connect(function(input, gp)
            if input.UserInputType == Enum.UserInputType.Keyboard then add(`Ended {input.KeyCode.Name} {gp}`) end
        end)
        """;

    /// <summary>What the handlers recorded since last asked, then the box's text, caret and focus.</summary>
    private string Typed() =>
        fixture.Single("print(table.concat(typed, ' | ') .. ' :: ' .. box.Text .. ' ' .. box.CursorPosition .. ' ' .. tostring(box:IsFocused())) table.clear(typed)");

    /// <summary>
    /// A TextBox is focused and typed in as a Studio playtest showed, and keys reach nothing
    /// while no box has the focus.
    /// </summary>
    /// <remarks>
    /// Every expected line here was read off a playtest driven by the Studio MCP's mouse and
    /// keyboard, in that order: the focus moves before a key's own <c>InputBegan</c> is heard,
    /// Return's release is not processed once it has let the box go and Escape's still is, and
    /// the caret reads -1 once the focus is lost.
    /// </remarks>
    [Fact]
    public void ATextBoxIsTypedInOnlyWhileItHasTheFocus()
    {
        fixture.Output(TypingSetup);

        // No box has the focus, so a key reaches nothing at all.
        Send([.. Press("A"), Type("a")]);
        Assert.Equal(" :: hello 1 false", Typed());

        Send(Down(200, 125), Up(200, 125));
        Send([Key("A"), Type("a"), Key("A", down: false), Key("B"), Type("b"), Key("B", down: false), .. Press("Backspace")]);
        Assert.Equal(
            "Focused  1 true | TextBoxFocused Box | Began A true | Ended A true | Began B true | Ended B true | " +
            "Began Backspace true | Ended Backspace true :: a 2 true", Typed());

        Send(Press("Return"));
        Assert.Equal(
            "FocusLost true Keyboard/Return -1 | TextBoxFocusReleased Box | Began Return true | Ended Return false :: a -1 false",
            Typed());

        // Kept text, the caret at its end, and Escape lets go without submitting.
        fixture.Output("box.ClearTextOnFocus = false");
        Send(Down(390, 125), Up(390, 125));
        Send(Press("Escape"));
        Assert.Equal(
            "Focused a 2 true | TextBoxFocused Box | FocusLost false Keyboard/Escape -1 | TextBoxFocusReleased Box | " +
            "Began Escape true | Ended Escape true :: a -1 false", Typed());

        // A press anywhere else lets go too, handing over that press.
        Send(Down(200, 125), Up(200, 125), Down(700, 500), Up(700, 500));
        Assert.Equal(
            "Focused a 2 true | TextBoxFocused Box | FocusLost false MouseButton1/None -1 | TextBoxFocusReleased Box :: a -1 false",
            Typed());

        // From a script: IsFocused at once, the caret at the end, then editing keys and a
        // selection typed over.
        fixture.Output("box.Text = 'world' box:CaptureFocus() print(box:IsFocused())");
        Send([.. Press("Home"), Type("1"), .. Press("End"), .. Press("Left"), .. Press("Delete"), Type("2")]);
        Assert.EndsWith(":: 1worl2 7 true", Typed());

        Send([new PointerInput(PointerAction.KeyDown, 0, 0, Key: "A", Control: true), Key("A", down: false), Type("é!")]);
        Assert.EndsWith(":: é! 4 true", Typed());

        // MultiLine takes Return as a newline; a box that is not editable takes no text.
        fixture.Output("box.MultiLine = true");
        Send(Press("Return"));
        Assert.EndsWith(":: é!\n 5 true", Typed());

        fixture.Output("box.TextEditable = false");
        Send([Type("x"), .. Press("Backspace")]);
        Assert.EndsWith(":: é!\n 5 true", Typed());

        fixture.Output("box.MultiLine, box.TextEditable = false, true box:ReleaseFocus(true)");
        Assert.Equal("FocusLost true nil -1 | TextBoxFocusReleased Box :: é!\n -1 false", Typed());
    }

    /// <summary>
    /// The caret goes where a click lands, a drag or Shift selects, and Up and Down move between
    /// lines, in the order a Studio playtest changed the two properties.
    /// </summary>
    /// <remarks>
    /// The window lays the letters out, so the test stands in for it with ten pixels a letter
    /// and twenty a line. Studio's measured rules: the nearest letter boundary to the click; a
    /// press sets SelectionStart to the caret and a release with no drag sets it back to -1;
    /// Shift moves CursorPosition and then sets SelectionStart; Up and Down go to the nearest
    /// x on the next line and do nothing at either end; Home and End keep to the line.
    /// </remarks>
    [Fact]
    public void ATextBoxCaretFollowsTheMouseAndShiftSelects()
    {
        static IReadOnlyList<GuiBox> Monospace(GuiText text)
        {
            var stops = new List<GuiBox>();
            int line = 0, column = 0;

            for (int index = 0; index <= text.Text.Length; index++)
            {
                stops.Add(new GuiBox(text.Area.X + (column * 10), text.Area.Y + (line * 20), 0, 20));

                if (index < text.Text.Length)
                    (line, column) = text.Text[index] == '\n' ? (line + 1, 0) : (line, column + 1);
            }

            return stops;
        }

        SetCaretLocator(Monospace);

        try
        {
            fixture.Output(TypingSetup + """
                box.ClearTextOnFocus = false
                box.Text = "hello world"
                box:GetPropertyChangedSignal("CursorPosition"):Connect(function() add(`C={box.CursorPosition} S={box.SelectionStart}`) end)
                box:GetPropertyChangedSignal("SelectionStart"):Connect(function() add(`S={box.SelectionStart} C={box.CursorPosition}`) end)
                """);

            // 32 px into the text is nearer the boundary at 30 than the one at 40.
            Send(Down(132, 110), Up(132, 110));
            Assert.Equal("Focused hello world 4 true | TextBoxFocused Box | C=4 S=-1 | S=-1 C=4 | S=-1 C=4 :: hello world 4 true", Typed());

            Send(Down(132, 110), Move(150, 112), Move(167, 112), Up(167, 112));
            Assert.Equal("S=4 C=8 | C=8 S=4 :: hello world 8 true", Typed());

            string State() => fixture.Single(
                "print(box.Text .. ' ' .. box.CursorPosition .. ' ' .. box.SelectionStart) table.clear(typed)");

            // Shift+Left keeps the anchor; typing replaces the selection.
            Send([Key("LeftShift"), Key("Left") with { Shift = true }, Key("Left", down: false), Key("LeftShift", down: false)]);
            Assert.Equal("hello world 7 4", State());
            Send(Type("Z"));
            Assert.Equal("helZworld 5 -1", State());

            // Shift+Home anchors at the caret; Right collapses to the selection's end.
            Send([Key("Home") with { Shift = true }, Key("Home", down: false)]);
            Assert.Equal("helZworld 1 5", State());
            Send(Press("Right"));
            Assert.Equal("helZworld 5 -1", State());

            Send([Key("Home") with { Shift = true }, Key("Home", down: false), Key("X") with { Control = true }, Key("X", down: false)]);
            Assert.Equal("world 1 -1", State());

            fixture.Output("""box.MultiLine = true box.Text = "line one\nline two\nline three" table.clear(typed)""");
            Send(Down(160, 125), Up(160, 125));
            Assert.EndsWith(":: line one\nline two\nline three 16 true", Typed());

            // Studio's sequence from there, except that its proportional font put the last Down at 28.
            string Moves(params string[] keys) => string.Join(" ", keys.Select(key =>
            {
                Send(Press(key));
                return fixture.Single("print(box.CursorPosition)");
            }));

            Assert.Equal("7 7 16 25 29 18 27 27 19", Moves("Up", "Up", "Down", "Down", "End", "Up", "Down", "Down", "Home"));
        }
        finally
        {
            SetCaretLocator(null);
            fixture.Output("box:ReleaseFocus()");
        }
    }

    /// <summary>
    /// GuiState follows the mouse on every GuiObject, and AutoButtonColor and the image swap
    /// draw from it, as a Studio playtest's pixels showed.
    /// </summary>
    [Fact]
    public void GuiStateFollowsTheMouseAndTheButtonIsDrawnFromIt()
    {
        fixture.Output(Setup + """
            make("TextButton", screen, { Name = "Auto", Size = UDim2.fromOffset(100, 100), BackgroundColor3 = Color3.fromRGB(60, 110, 200) })
            make("TextButton", screen, { Name = "Off", Position = UDim2.fromOffset(200, 0), Size = UDim2.fromOffset(100, 100),
                AutoButtonColor = false, BackgroundColor3 = Color3.fromRGB(60, 110, 200) })
            make("Frame", screen, { Name = "Plain", Position = UDim2.fromOffset(400, 0), Size = UDim2.fromOffset(100, 100) })
            make("ImageButton", screen, { Name = "Img", Position = UDim2.fromOffset(600, 0), Size = UDim2.fromOffset(100, 100),
                Image = "rbxassetid://1", HoverImage = "rbxassetid://2", PressedImage = "rbxassetid://3" })
            getgenv().states = {}
            for _, object in screen:GetChildren() do
                object:GetPropertyChangedSignal("GuiState"):Connect(function() table.insert(states, object.Name) end)
            end
            """);

        string States() => fixture.Single("""
            local out, screen = {}, game.Players.LocalPlayer.PlayerGui.ScreenGui
            for _, name in { "Auto", "Off", "Plain", "Img" } do table.insert(out, screen[name].GuiState.Name) end
            print(table.concat(out, " ") .. " / " .. table.concat(states, " ")) table.clear(states)
            """);

        Assert.Equal("Idle Idle Idle Idle / ", States());

        Send(Move(50, 50));
        Assert.Equal("Hover Idle Idle Idle / Auto", States());
        Assert.Equal(Rgb(0.7 * 60 / 255, 0.7 * 110 / 255, 0.7 * 200 / 255), Background("Auto"));

        Send(Down(50, 50));
        Assert.Equal("Press Idle Idle Idle / Auto", States());
        Assert.Equal(Rgb(0.3 + (0.7 * 60 / 255), 0.3 + (0.7 * 110 / 255), 0.3 + (0.7 * 200 / 255)), Background("Auto"));

        // Held and dragged off it is Idle, and Press again on the way back.
        Send(Move(50, 300));
        Send(Move(50, 50));
        Send(Up(50, 50));
        Assert.Equal("Hover Idle Idle Idle / Auto Auto Auto", States());

        Send(Move(250, 50), Down(250, 50));
        Assert.Equal("Idle Press Idle Idle / Auto Off Off", States());
        Assert.Equal(Rgb(60 / 255.0, 110 / 255.0, 200 / 255.0), Background("Off"));

        Send(Up(250, 50), Move(450, 50), Down(450, 50));
        Assert.Equal("Idle Idle Press Idle / Off Off Plain Plain", States());

        Send(Up(450, 50), Move(650, 50));
        Assert.Equal("rbxassetid://2", Picture("Img"));
        Send(Down(650, 50));
        Assert.Equal("rbxassetid://3", Picture("Img"));
        Send(Up(650, 50), Move(900, 500));
        Assert.Equal("rbxassetid://1", Picture("Img"));

        fixture.Output("game.Players.LocalPlayer.PlayerGui.ScreenGui.Off.Interactable = false table.clear(states)");
        Assert.Equal("Idle NonInteractable Idle Idle / Off", States());
    }

    private GuiItem SceneItem(string name) =>
        fixture.Host.QueryAsync(env => env.CaptureScene()).GetAwaiter().GetResult().Items.Single(item => item.Name == name);

    private (double, double, double) Background(string name)
    {
        GuiColor color = SceneItem(name).Background;
        return Rgb(color.R, color.G, color.B);
    }

    private static (double, double, double) Rgb(double r, double g, double b) =>
        (Math.Round(r, 6), Math.Round(g, 6), Math.Round(b, 6));

    private string? Picture(string name) => SceneItem(name).Picture?.Uri;

    private void SetCaretLocator(Func<GuiText, IReadOnlyList<GuiBox>>? locator) =>
        fixture.Host.InvokeAsync(env => env.Roblox.TextCaretLocator = locator).GetAwaiter().GetResult();

    /// <summary>Landmine 10: whatever an event makes is kept for the life of the VM.</summary>
    [Fact]
    public void ClickingDoesNotAddInstances()
    {
        fixture.Output(Setup + """
            local button = make("TextButton", screen, { Size = UDim2.fromOffset(100, 100) })
            for _, name in { "InputBegan", "InputChanged", "InputEnded" } do
                button[name]:Connect(function(input) input.Changed:Connect(function() end) end)
            end
            """);

        PointerInput[] once = [Move(5, 5), Down(5, 5), Up(5, 5), Move(500, 500)];
        Send(once);
        string before = fixture.Single("print(#getinstances())");

        for (int i = 0; i < 20; i++)
            Send(once);

        Assert.Equal(before, fixture.Single("print(#getinstances())"));
    }
}
