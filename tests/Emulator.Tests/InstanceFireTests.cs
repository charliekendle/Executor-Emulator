using Xunit;

namespace Emulator.Tests;

/// <summary>
/// sUNC's Instances group: the three <c>fire*</c> functions, <c>getcallbackvalue</c>
/// and the refusal that sits beside them.
/// </summary>
/// <remarks>
/// Each of these asserts that a handler <em>ran and received the right argument</em>,
/// not that the call returned. A test that only called the function would pass against a
/// no-op, which is exactly the shape of stub this project forbids: all three return
/// nothing, so the handler's own output is the only evidence the call did anything.
///
/// The handlers are connected before the call in every test, which is also the only
/// ordering that proves anything - a handler connected afterwards could not have received
/// the firing however the function were written.
/// </remarks>
public sealed class InstanceFireTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // ------------------------------------------------------- fireclickdetector

    [Fact]
    public void FireClickDetectorFiresMouseClickByDefault()
    {
        // No event argument at all: the documented default is MouseClick, and the handler
        // receives the player.
        Assert.Equal($"clicked by {fixture.Identity.LocalUserName}", fixture.Single("""
            local detector = Instance.new("ClickDetector")
            detector.MouseClick:Connect(function(player)
                print("clicked by " .. player.Name)
            end)
            fireclickdetector(detector)
            """));
    }

    [Fact]
    public void FireClickDetectorFiresEachNamedEvent()
    {
        // All four names, each reaching its own handler and no other. Printing the event
        // name from inside the handler is what distinguishes "fired the right one" from
        // "fired MouseClick four times", which is what a fallback would do.
        Assert.Equal(
            "MouseClick RightMouseClick MouseHoverEnter MouseHoverLeave",
            fixture.Single("""
                local detector = Instance.new("ClickDetector")
                local seen = {}

                for _, name in ipairs({"MouseClick", "RightMouseClick", "MouseHoverEnter", "MouseHoverLeave"}) do
                    detector[name]:Connect(function()
                        table.insert(seen, name)
                    end)
                end

                for _, name in ipairs({"MouseClick", "RightMouseClick", "MouseHoverEnter", "MouseHoverLeave"}) do
                    fireclickdetector(detector, 0, name)
                end

                print(table.concat(seen, " "))
                """));
    }

    [Fact]
    public void FireClickDetectorRunsTheHandlerBeforeReturning()
    {
        // sUNC's own examples print from the handler and read the result on the next line
        // with no wait, so the firing cannot be queued for the next frame. This fails
        // against a Queue()-based implementation, where the order would be "after before".
        Assert.Equal("during after", fixture.Single("""
            local detector = Instance.new("ClickDetector")
            local log = {}
            detector.MouseClick:Connect(function() table.insert(log, "during") end)
            fireclickdetector(detector)
            table.insert(log, "after")
            print(table.concat(log, " "))
            """));
    }

    [Fact]
    public void FireClickDetectorRejectsAnUnknownEvent()
    {
        // Must not quietly fire MouseClick instead: the caller named an event deliberately.
        string error = fixture.Error("""
            fireclickdetector(Instance.new("ClickDetector"), 0, "MouseDoubleClick")
            """);

        Assert.Contains("'MouseDoubleClick' is not an event of ClickDetector", error);
        Assert.Contains("MouseHoverEnter", error);
    }

    [Fact]
    public void FireClickDetectorRejectsSomethingThatIsNotAClickDetector()
    {
        Assert.Contains(
            "fireclickdetector expects a ClickDetector, got a Part",
            fixture.Error("fireclickdetector(Instance.new(\"Part\"))"));
    }

    // ------------------------------------------------------- fireproximityprompt

    [Fact]
    public void FireProximityPromptTriggersThePrompt()
    {
        Assert.Equal($"{fixture.Identity.LocalUserName} triggered the prompt", fixture.Single("""
            local part = Instance.new("Part")
            part.Parent = workspace
            local prompt = Instance.new("ProximityPrompt")
            prompt.ActionText = "Click Me"
            prompt.Parent = part

            prompt.Triggered:Connect(function(player)
                print(player.Name .. " triggered the prompt")
            end)

            fireproximityprompt(prompt)
            """));
    }

    [Fact]
    public void FireProximityPromptDoesNotEmulateTheHold()
    {
        // Documented as bypassing HoldDuration, so the hold events are the one thing it
        // must not raise - firing them would be emulating the hold it skips.
        Assert.Equal("triggered", fixture.Single("""
            local prompt = Instance.new("ProximityPrompt")
            prompt.HoldDuration = 2

            prompt.PromptButtonHoldBegan:Connect(function() print("hold began") end)
            prompt.PromptButtonHoldEnded:Connect(function() print("hold ended") end)
            prompt.Triggered:Connect(function() print("triggered") end)

            fireproximityprompt(prompt)
            """));
    }

    [Fact]
    public void FireProximityPromptRejectsSomethingThatIsNotAPrompt()
    {
        Assert.Contains(
            "fireproximityprompt expects a ProximityPrompt, got a Part",
            fixture.Error("fireproximityprompt(Instance.new(\"Part\"))"));
    }

    // ------------------------------------------------------- firetouchinterest

    [Fact]
    public void FireTouchInterestTouchesWithBooleans()
    {
        // The documented pairing: true starts the touch, false ends it. The handler
        // receives the initiating part, so printing its name proves the direction as well
        // as the firing.
        Assert.Equal("touched by Initiator | ended by Initiator", fixture.Single("""
            local initiator = Instance.new("Part")
            initiator.Name = "Initiator"
            local target = Instance.new("Part")
            target.Name = "Target"

            local log = {}
            target.Touched:Connect(function(other) table.insert(log, "touched by " .. other.Name) end)
            target.TouchEnded:Connect(function(other) table.insert(log, "ended by " .. other.Name) end)

            firetouchinterest(initiator, target, true)
            firetouchinterest(initiator, target, false)

            print(table.concat(log, " | "))
            """));
    }

    [Fact]
    public void FireTouchInterestTouchesWithTheNumericForm()
    {
        // 0 and 1 are inverted with respect to true and false, which is the detail most
        // likely to be implemented backwards: 0 touches, 1 un-touches.
        Assert.Equal("touched ended", fixture.Single("""
            local initiator = Instance.new("Part")
            local target = Instance.new("Part")

            local log = {}
            target.Touched:Connect(function() table.insert(log, "touched") end)
            target.TouchEnded:Connect(function() table.insert(log, "ended") end)

            firetouchinterest(initiator, target, 0)
            firetouchinterest(initiator, target, 1)

            print(table.concat(log, " "))
            """));
    }

    [Fact]
    public void FireTouchInterestDoesNotFireTheReciprocalEvent()
    {
        // Pins the documented asymmetry rather than leaving it to be rediscovered: part2
        // is the part that is touched, part1 only the initiator. Real Roblox physics
        // raises both; the documentation describes one, and a script connected to both
        // parts must not see one call arrive twice.
        Assert.Equal("target only", fixture.Single("""
            local initiator = Instance.new("Part")
            local target = Instance.new("Part")

            initiator.Touched:Connect(function() print("initiator also fired") end)
            target.Touched:Connect(function() print("target only") end)

            firetouchinterest(initiator, target, true)
            """));
    }

    [Fact]
    public void FireTouchInterestRejectsAToggleThatIsNeitherZeroNorOne()
    {
        Assert.Contains(
            "firetouchinterest's toggle must be 0 (touch) or 1 (un-touch)",
            fixture.Error("firetouchinterest(Instance.new(\"Part\"), Instance.new(\"Part\"), 2)"));
    }

    [Fact]
    public void FireTouchInterestRejectsSomethingThatIsNotABasePart()
    {
        // Named per position, because getting the two the wrong way round is the mistake
        // this error exists to catch.
        Assert.Contains(
            "firetouchinterest expects a BasePart as part2, got a Folder",
            fixture.Error("firetouchinterest(Instance.new(\"Part\"), Instance.new(\"Folder\"), true)"));
    }

    // ------------------------------------------------------- getcallbackvalue

    [Fact]
    public void GetCallbackValueReturnsTheVeryFunctionThatWasAssigned()
    {
        // sUNC's example, then identity and the class of callback nothing here ever calls.
        Assert.Equal(["Hello from callback!", "nil", "true", "true true", "nil"], fixture.Output("""
            local bindable, remote = Instance.new("BindableFunction"), Instance.new("RemoteFunction")
            local function callback() print("Hello from callback!") end

            bindable.OnInvoke = callback
            getcallbackvalue(bindable, "OnInvoke")()
            print(getcallbackvalue(remote, "OnClientInvoke"))
            print(getcallbackvalue(bindable, "OnInvoke") == callback)

            local market = game:GetService("MarketplaceService")
            market.ProcessReceipt = callback
            game.OnClose = callback
            print(getcallbackvalue(market, "ProcessReceipt") == callback, getcallbackvalue(game, "OnClose") == callback)
            market.ProcessReceipt = nil
            game.OnClose = nil

            bindable.OnInvoke = nil
            print(getcallbackvalue(bindable, "OnInvoke"))
            """));
    }

    [Fact]
    public void GetCallbackValueRaisesForAnythingThatIsNotACallback()
    {
        // nil would read as a callback nobody set. The second name is real, on another class.
        foreach (string arguments in new[] { "'Name'", "'OnClientInvoke'", "'OnInvok'" })
        {
            Assert.Contains(
                "is not a callback member of BindableFunction",
                fixture.Error($"getcallbackvalue(Instance.new('BindableFunction'), {arguments})"));
        }

        fixture.Error("getcallbackvalue(5, 'OnInvoke')");
        fixture.Error("getcallbackvalue(Instance.new('BindableFunction'))");
    }

    /// <summary>What a callback member does in a real client, measured in Studio.</summary>
    [Fact]
    public void ACallbackIsWriteOnlyAndIsNotCloned()
    {
        Assert.Equal(["false true", "0", "nil", "called 1", "false true"], fixture.Output("""
            local bindable = Instance.new("BindableFunction")
            local changes = 0
            bindable.Changed:Connect(function() changes += 1 end)
            bindable.OnInvoke = function() end

            local child = Instance.new("Folder")
            child.Name = "OnInvoke"
            child.Parent = bindable

            local ok, message = pcall(function() return bindable.OnInvoke end)
            print(ok, string.find(message, "you can only set the callback value", 1, true) ~= nil)
            task.wait()
            print(changes)
            print(getcallbackvalue(bindable:Clone(), "OnInvoke"))

            bindable.OnInvoke = setmetatable({}, { __call = function(_, a) return "called " .. a end })
            print(bindable:Invoke(1))

            bindable.OnInvoke = 5
            ok, message = pcall(function() return bindable:Invoke(1) end)
            print(ok, string.find(message, "attempt to call a number value", 1, true) ~= nil)
            """));
    }

    // ------------------------------------------------------- the refusal

    [Fact]
    public void ReplicateSignalRefusesAndDistinguishesItselfFromFireSignal()
    {
        string error = fixture.Error("""
            local detector = Instance.new("ClickDetector")
            replicatesignal(detector.MouseClick)
            """);

        Assert.Contains("replicatesignal is not supported by this emulator", error);
        Assert.Contains("no server", error);
    }
}
