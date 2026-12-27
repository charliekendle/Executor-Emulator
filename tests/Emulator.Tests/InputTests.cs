using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The input services: <c>VirtualInputManager</c> drives, <c>UserInputService</c> answers
/// and raises, <c>ContextActionService</c> binds.
/// </summary>
/// <remarks>
/// Every test here sends input through <c>VirtualInputManager</c> and observes the result
/// somewhere else - a query, a signal, a bound action - because that pairing is the whole
/// design: the queue is the only source of input and nothing else can produce any. A test
/// that called a query without sending anything first would pass against a service that
/// returned constants.
/// </remarks>
public sealed class InputTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    /// <summary>
    /// Opens every test: the three services, and a <c>listen</c> that records its
    /// connection so <see cref="Teardown"/> can take it back.
    /// </summary>
    private const string Setup = """
        local vim = game:GetService("VirtualInputManager")
        local uis = game:GetService("UserInputService")
        local cas = game:GetService("ContextActionService")

        local connections = {}
        local function listen(signal, handler)
            table.insert(connections, signal:Connect(handler))
        end
        """;

    /// <summary>
    /// Closes every test: disconnect, unbind, release.
    /// </summary>
    /// <remarks>
    /// Not housekeeping - without it this class cannot pass. The fixture is one VM shared
    /// by the whole class, and UserInputService is a service, so it is never destroyed and
    /// a handler connected to <c>InputBegan</c> stays connected for the life of the VM.
    /// Every later test that sends a key would then run every earlier test's handler, and
    /// the extra output is what fails them. That is faithful - a real client's service
    /// persists too - so the tests clean up after themselves rather than the state being
    /// reset underneath them, which would also hide a leak.
    /// <para>
    /// The disconnects come first, so the releases that follow reach nothing. Releasing a
    /// key or a button that is not down raises nothing anyway, which is why all three
    /// buttons can be sent up unconditionally.
    /// </para>
    /// </remarks>
    private const string Teardown = """
        for _, connection in ipairs(connections) do
            connection:Disconnect()
        end

        cas:UnbindAllActions()

        for _, key in ipairs(uis:GetKeysPressed()) do
            vim:SendKeyEvent(false, key.KeyCode, false, nil)
        end

        for button = 0, 2 do
            vim:SendMouseButtonEvent(0, 0, button, false, nil, false)
        end
        """;

    /// <summary>Wraps a body in <see cref="Setup"/> and <see cref="Teardown"/>.</summary>
    private string Run(string body) => fixture.Single($"{Setup}\n{body}\n{Teardown}");

    // ------------------------------------------------------- the state

    [Fact]
    public void AKeySentDownIsDownUntilItIsSentUp()
    {
        Assert.Equal("false true false", Run("""
            local before = uis:IsKeyDown(Enum.KeyCode.E)
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            local during = uis:IsKeyDown(Enum.KeyCode.E)
            vim:SendKeyEvent(false, Enum.KeyCode.E, false, nil)
            local after = uis:IsKeyDown(Enum.KeyCode.E)

            print(before, during, after)
            """));
    }

    [Fact]
    public void KeysAreTrackedIndependently()
    {
        Assert.Equal("true false", Run("""
            vim:SendKeyEvent(true, Enum.KeyCode.W, false, nil)
            print(uis:IsKeyDown(Enum.KeyCode.W), uis:IsKeyDown(Enum.KeyCode.Space))
            """));
    }

    [Fact]
    public void GetKeysPressedReturnsInputObjectsRatherThanKeyCodes()
    {
        // The distinction matters: scripts index .KeyCode on each element, which only works
        // if these are InputObjects. Returning the KeyCodes directly would make
        // key.KeyCode nil and the script would compare nil against an enum item forever.
        Assert.Equal("2 Instance E Space", Run("""
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            vim:SendKeyEvent(true, Enum.KeyCode.Space, false, nil)

            local pressed = uis:GetKeysPressed()
            print(#pressed, typeof(pressed[1]), pressed[1].KeyCode.Name, pressed[2].KeyCode.Name)
            """));
    }

    [Fact]
    public void AMouseButtonIsTrackedAndLocatedSeparatelyFromKeys()
    {
        Assert.Equal("true false 640 360", Run("""
            vim:SendMouseButtonEvent(640, 360, 0, true, nil, false)

            local location = uis:GetMouseLocation()
            print(
                uis:IsMouseButtonPressed(Enum.UserInputType.MouseButton1),
                uis:IsMouseButtonPressed(Enum.UserInputType.MouseButton2),
                location.X,
                location.Y)
            """));
    }

    [Fact]
    public void AMouseMoveUpdatesTheLocationAndTheDelta()
    {
        // Two moves, because the delta is the difference between them - a single move from
        // wherever the pointer happened to be would depend on what ran before.
        Assert.Equal("100 50 | 30 -10", Run("""
            vim:SendMouseMoveEvent(70, 60, nil)
            vim:SendMouseMoveEvent(100, 50, nil)

            local at = uis:GetMouseLocation()
            local delta = uis:GetMouseDelta()
            print(at.X .. " " .. at.Y .. " | " .. delta.X .. " " .. delta.Y)
            """));
    }

    [Fact]
    public void GetLastInputTypeFollowsTheMostRecentEvent()
    {
        Assert.Equal("Keyboard MouseMovement", Run("""
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            local afterKey = uis:GetLastInputType().Name

            vim:SendMouseMoveEvent(10, 10, nil)
            local afterMove = uis:GetLastInputType().Name

            print(afterKey, afterMove)
            """));
    }

    // ------------------------------------------------------- the signals

    [Fact]
    public void InputBeganCarriesAnInputObjectAndGameProcessedEvent()
    {
        Assert.Equal("Keyboard E Begin false", Run("""
            listen(uis.InputBegan, function(input, gameProcessed)
                print(
                    input.UserInputType.Name,
                    input.KeyCode.Name,
                    input.UserInputState.Name,
                    gameProcessed)
            end)

            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            """));
    }

    [Fact]
    public void InputEndedFiresOnRelease()
    {
        Assert.Equal("ended E", Run("""
            listen(uis.InputEnded, function(input)
                print("ended", input.KeyCode.Name)
            end)

            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            vim:SendKeyEvent(false, Enum.KeyCode.E, false, nil)
            """));
    }

    [Fact]
    public void TheSignalRunsBeforeTheNextLine()
    {
        // The input pipeline is inline, like the fire* functions: a script that sends a key
        // and reads the result on the next line has not yielded. A queued firing would
        // print "after during".
        Assert.Equal("during after", Run("""
            local log = {}
            listen(uis.InputBegan, function() table.insert(log, "during") end)

            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            table.insert(log, "after")

            print(table.concat(log, " "))
            """));
    }

    [Fact]
    public void MouseMovementReachesInputChangedRatherThanInputBegan()
    {
        Assert.Equal("changed MouseMovement Change", Run("""
            listen(uis.InputBegan, function() print("began - wrong signal") end)
            listen(uis.InputChanged, function(input)
                print("changed", input.UserInputType.Name, input.UserInputState.Name)
            end)

            vim:SendMouseMoveEvent(5, 5, nil)
            """));
    }

    [Fact]
    public void TheWheelReportsItsDirectionInPositionZ()
    {
        // Roblox puts the wheel in Position.Z, not in Delta, which is the detail most
        // likely to be implemented on the wrong field - every other axis of Position is a
        // screen coordinate.
        Assert.Equal("1 -1", Run("""
            local seen = {}

            listen(uis.InputChanged, function(input)
                if input.UserInputType == Enum.UserInputType.MouseWheel then
                    table.insert(seen, input.Position.Z)
                end
            end)

            vim:SendMouseWheelEvent(0, 0, true, nil)
            vim:SendMouseWheelEvent(0, 0, false, nil)

            print(seen[1], seen[2])
            """));
    }

    [Fact]
    public void ARepeatedKeyDoesNotRaiseASecondInputBegan()
    {
        // The OS repeats a held key; Roblox raises InputBegan once. Both the explicit
        // isRepeatedKey flag and a plain second press of a key already down are covered,
        // because a script can produce either.
        Assert.Equal("1", Run("""
            local count = 0
            listen(uis.InputBegan, function() count = count + 1 end)

            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            vim:SendKeyEvent(true, Enum.KeyCode.E, true, nil)
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)

            print(count)
            """));
    }

    [Fact]
    public void ReleasingAKeyThatWasNeverDownRaisesNothing()
    {
        Assert.Equal("0", Run("""
            local count = 0
            listen(uis.InputEnded, function() count = count + 1 end)

            vim:SendKeyEvent(false, Enum.KeyCode.Space, false, nil)

            print(count)
            """));
    }

    [Fact]
    public void AnInputObjectHoldsNoRegistryReference()
    {
        // One InputObject is built per event, and a Vector3 held as a registry reference
        // would accumulate one per event for the life of the VM - the leak the value-type
        // property fix closed, arriving through a different door. 500 move events must
        // leave the registry where they found it.
        Assert.Equal("true", Run("""
            local before = #getreg()

            for i = 1, 500 do
                vim:SendMouseMoveEvent(i, i, nil)
            end

            print(#getreg() - before < 50)
            """));
    }

    // ------------------------------------------------- ContextActionService

    [Fact]
    public void ABoundActionReceivesItsNameStateAndInputObject()
    {
        Assert.Equal("jump Begin Space", Run("""
            cas:BindAction("jump", function(name, state, input)
                print(name, state.Name, input.KeyCode.Name)
            end, false, Enum.KeyCode.Space)

            vim:SendKeyEvent(true, Enum.KeyCode.Space, false, nil)
            """));
    }

    [Fact]
    public void AnActionFiresForBothBeginAndEnd()
    {
        Assert.Equal("Begin End", Run("""
            local states = {}

            cas:BindAction("probe", function(_, state)
                table.insert(states, state.Name)
                return Enum.ContextActionResult.Pass
            end, false, Enum.KeyCode.E)

            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            vim:SendKeyEvent(false, Enum.KeyCode.E, false, nil)

            print(table.concat(states, " "))
            """));
    }

    [Fact]
    public void AnUnboundActionStopsReceivingInput()
    {
        // Two while bound - an action fires for Begin and for End - and the count must not
        // move once it is unbound. Printing both numbers rather than only the total is what
        // separates "stopped receiving" from "never received anything".
        Assert.Equal("2 2", Run("""
            local count = 0

            cas:BindAction("counted", function() count = count + 1 end, false, Enum.KeyCode.E)
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            vim:SendKeyEvent(false, Enum.KeyCode.E, false, nil)
            local whileBound = count

            cas:UnbindAction("counted")
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            vim:SendKeyEvent(false, Enum.KeyCode.E, false, nil)

            print(whileBound, count)
            """));
    }

    [Fact]
    public void SinkingStopsALowerPriorityActionAndPassingDoesNot()
    {
        // Roblox treats anything that is not an explicit Pass as sinking, nil included,
        // which is the opposite of what the name suggests. "high" returns nothing on the
        // first key and Pass on the second, so the same pair of bindings gives both answers
        // and a Pass-by-default implementation would print "high low high low".
        // Three keys: down sinks, up sinks, then down passes and reaches "low". So "high"
        // appears once per event and "low" only for the third.
        Assert.Equal("high high high low", Run("""
            local log = {}
            local pass = false

            cas:BindActionAtPriority("high", function()
                table.insert(log, "high")
                if pass then return Enum.ContextActionResult.Pass end
            end, false, 3000, Enum.KeyCode.E)

            cas:BindActionAtPriority("low", function()
                table.insert(log, "low")
            end, false, 1000, Enum.KeyCode.E)

            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            vim:SendKeyEvent(false, Enum.KeyCode.E, false, nil)

            pass = true
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)

            print(table.concat(log, " "))
            """));
    }

    [Fact]
    public void TheMostRecentlyBoundActionWinsAtEqualPriority()
    {
        Assert.Equal("newer", Run("""
            cas:BindAction("older", function() print("older") end, false, Enum.KeyCode.E)
            cas:BindAction("newer", function() print("newer") end, false, Enum.KeyCode.E)
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            cas:UnbindAction("older")
            cas:UnbindAction("newer")
            """));
    }

    [Fact]
    public void GetBoundActionInfoReportsThePriorityAndInputs()
    {
        Assert.Equal("3000 1 Space", Run("""
            cas:BindActionAtPriority("inspect", function() end, false, 3000, Enum.KeyCode.Space)

            local info = cas:GetBoundActionInfo("inspect")
            print(info.priorityLevel, #info.inputTypes, info.inputTypes[1].Name)
            """));
    }

    [Fact]
    public void BindActionDefaultsToRobloxsOwnPriority()
    {
        Assert.Equal("2000", Run("""
            cas:BindAction("defaulted", function() end, false, Enum.KeyCode.E)
            print(cas:GetBoundActionInfo("defaulted").priorityLevel)
            """));
    }

    [Fact]
    public void RebindingANameReplacesTheHandler()
    {
        Assert.Equal("second", Run("""
            cas:BindAction("same", function() print("first") end, false, Enum.KeyCode.E)
            cas:BindAction("same", function() print("second") end, false, Enum.KeyCode.E)

            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            """));
    }

    [Fact]
    public void AnActionBoundToAUserInputTypeFiresForTheMouse()
    {
        // The two enums are not interchangeable: a UserInputType binding matches the mouse
        // button, a KeyCode binding would not.
        Assert.Equal("clicked", Run("""
            cas:BindAction("click", function() print("clicked") end, false, Enum.UserInputType.MouseButton1)

            vim:SendMouseButtonEvent(0, 0, 0, true, nil, false)
            """));
    }

    [Fact]
    public void GetAllBoundActionInfoIsKeyedByActionName()
    {
        Assert.Equal("2000 3000", Run("""
            cas:BindAction("alpha", function() end, false, Enum.KeyCode.E)
            cas:BindActionAtPriority("beta", function() end, false, 3000, Enum.KeyCode.W)

            local all = cas:GetAllBoundActionInfo()
            print(all.alpha.priorityLevel, all.beta.priorityLevel)
            """));
    }

    [Fact]
    public void UnbindAllActionsClearsEveryBinding()
    {
        Assert.Equal("nil nil", Run("""
            cas:BindAction("one", function() end, false, Enum.KeyCode.E)
            cas:BindAction("two", function() end, false, Enum.KeyCode.W)
            cas:UnbindAllActions()

            print(tostring(cas:GetBoundActionInfo("one")), tostring(cas:GetBoundActionInfo("two")))
            """));
    }

    [Fact]
    public void AFailingActionDoesNotStopTheScriptThatSentTheKey()
    {
        // Each handler is called protected, like every other handler in the emulator: a
        // broken action must not fail the send.
        Assert.Equal("still here", Run("""
            cas:BindAction("broken", function() error("deliberate") end, false, Enum.KeyCode.E)
            vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
            print("still here")
            """));
    }

    [Fact]
    public void CallFunctionInvokesABoundActionWithNoInput()
    {
        Assert.Equal("called by hand", Run("""
            cas:BindAction("manual", function() print("called by hand") end, false, Enum.KeyCode.E)
            cas:CallFunction("manual")
            """));
    }

    // ------------------------------------------------------- the refusals

    [Fact]
    public void AnEnumItemOfTheWrongEnumIsRefused()
    {
        // Enum.UserInputType.MouseButton1 is not a KeyCode, and taking its name would make
        // this quietly answer about a key that does not exist.
        Assert.Contains(
            "expected an Enum.KeyCode item, got an Enum.UserInputType item",
            fixture.Error("""
                game:GetService("UserInputService"):IsKeyDown(Enum.UserInputType.MouseButton1)
                """));
    }

    [Fact]
    public void BindActionRefusesSomethingThatIsNotAnInputEnum()
    {
        Assert.Contains(
            "BindAction takes Enum.KeyCode or Enum.UserInputType items",
            fixture.Error("""
                game:GetService("ContextActionService")
                    :BindAction("bad", function() end, false, Enum.Material.Plastic)
                """));
    }

    [Fact]
    public void BindActionRefusesAHandlerThatIsNotAFunction()
    {
        Assert.Contains(
            "BindAction expects a function for 'notafunction'",
            fixture.Error("""
                game:GetService("ContextActionService")
                    :BindAction("notafunction", "nope", false, Enum.KeyCode.E)
                """));
    }

    [Fact]
    public void AnInvalidMouseButtonIsRefused()
    {
        Assert.Contains(
            "SendMouseButtonEvent's mouseButton must be 0, 1 or 2, got 7",
            fixture.Error("""
                game:GetService("VirtualInputManager"):SendMouseButtonEvent(0, 0, 7, true, nil, false)
                """));
    }

    [Fact]
    public void CallFunctionRefusesAnActionThatIsNotBound()
    {
        Assert.Contains(
            "no action named 'never-bound' is bound",
            fixture.Error("""
                game:GetService("ContextActionService"):CallFunction("never-bound")
                """));
    }

    // ------------------------------------------------------- the honest gaps

    [Fact]
    public void TheDevicePropertiesAgreeWithWhatCanActuallyDriveInput()
    {
        // Keyboard and mouse are true because VirtualInputManager drives both; the rest are
        // false because nothing drives them. A script branching on TouchEnabled has to take
        // the desktop branch, and GetSupportedGamepadKeyCodes being empty is the pair of
        // GamepadEnabled being false - the two must not contradict each other.
        Assert.Equal("true true false false false 0", fixture.Single("""
            local uis = game:GetService("UserInputService")
            print(
                uis.KeyboardEnabled,
                uis.MouseEnabled,
                uis.TouchEnabled,
                uis.GamepadEnabled,
                uis.VREnabled,
                #uis:GetSupportedGamepadKeyCodes())
            """));
    }

    [Fact]
    public void UserInputServiceIsNoLongerABareService()
    {
        // It was one of the services that raised "is emulated as a bare service" for
        // everything. This is the regression that pins the change itself.
        string error = fixture.Error("""
            local _ = game:GetService("UserInputService").NoSuchMember
            """);

        Assert.DoesNotContain("emulated as a bare service", error);
        Assert.Contains("NoSuchMember is not a valid member of UserInputService", error);
    }

    [Fact]
    public void AMouseEventCarriesTheDatabasesNameForKeyCodeZero()
    {
        // Roblox calls item 0 of Enum.KeyCode "Unknown"; the reflection database calls it
        // "None", and this emulator answers from the database. Pinned rather than left to
        // be rediscovered, because a script comparing against Enum.KeyCode.Unknown raises
        // here - the item genuinely does not exist - and that is a real difference.
        Assert.Equal("None true", Run("""
            local name, matches

            listen(uis.InputChanged, function(input)
                name = input.KeyCode.Name
                matches = input.KeyCode == Enum.KeyCode.None
            end)

            vim:SendMouseMoveEvent(3, 3, nil)

            print(name, matches)
            """));
    }
}
