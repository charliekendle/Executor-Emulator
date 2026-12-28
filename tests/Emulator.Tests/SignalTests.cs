using Xunit;

namespace Emulator.Tests;

/// <summary>
/// Which events fire, and how often.
/// </summary>
/// <remarks>
/// An environment per test, since a handler left on workspace by one would report what
/// the next one does. Queued events keep their order within a signal but not between two,
/// so tests that watch several compare the lines sorted.
/// </remarks>
public sealed class SignalTests : IDisposable
{
    private readonly EmulatorFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private IEnumerable<string> Sorted(string source) =>
        _fixture.Output(source).Order(StringComparer.Ordinal);

    /// <summary>
    /// An instance has exactly the events Roblox's API dump gives its class, inherited ones
    /// included. Before the dump was vendored a hand-written list answered for every class
    /// alike: a Frame had Touched and a TextBox had no Focused.
    /// </summary>
    [Fact]
    public void AnInstanceHasExactlyItsClassesEvents()
    {
        Assert.Equal("ok", _fixture.Single("""
            local uis = game:GetService("UserInputService")
            local cases = {
                { Instance.new("TextBox"), "Focused", true },
                { Instance.new("TextBox"), "FocusLost", true },
                { Instance.new("TextBox"), "ReturnPressedFromOnScreenKeyboard", true },
                { Instance.new("TextBox"), "MouseEnter", true },
                { Instance.new("TextButton"), "MouseButton1Click", true },
                { Instance.new("Part"), "Touched", true },
                { Instance.new("Folder"), "Changed", true },
                { Instance.new("Folder"), "Destroying", true },
                { uis, "TextBoxFocused", true },
                { Instance.new("Frame"), "Touched", false },
                { Instance.new("Folder"), "MouseButton1Click", false },
                { Instance.new("Part"), "Focused", false },
            }

            local bad = {}
            for i, case in cases do
                local instance, name, exists = case[1], case[2], case[3]
                local ok, result = pcall(function() return instance[name] end)
                if exists and not (ok and typeof(result) == "RBXScriptSignal") then
                    table.insert(bad, `{instance.ClassName}.{name}: {tostring(result)}`)
                elseif not exists and (ok or not string.find(tostring(result), `{name} is not a valid member of {instance.ClassName}`, 1, true)) then
                    table.insert(bad, `{instance.ClassName}.{name} should not exist: {tostring(result)}`)
                end
            end

            print(#bad == 0 and "ok" or table.concat(bad, " | "))
            """));
    }

    [Theory]
    [InlineData("Size", "Vector3.new(1, 2, 3)", "Vector3.new(4, 5, 6)")]
    [InlineData("Color", "Color3.new(1, 0, 0)", "Color3.new(0, 1, 0)")]
    public void ReassigningAValueTypeFiresChanged(string property, string first, string second)
    {
        Assert.Equal([$"changed {property}", "signal"], _fixture.Output(
            $$"""
            local part = Instance.new("Part")
            part.{{property}} = {{first}}
            part.Changed:Connect(function(name) print("changed " .. name) end)
            part:GetPropertyChangedSignal("{{property}}"):Connect(function() print("signal") end)
            part.{{property}} = {{second}}
            """));
    }

    /// <summary>
    /// A part's CFrame is not a property of its own - Position, Orientation and Rotation
    /// are views on it - so moving a part raises Changed five times.
    /// </summary>
    /// <remarks>
    /// CFrame was a row in the theory above, asserting that a write to it fired "changed
    /// CFrame" and nothing else. That was wrong and was holding the derived properties
    /// out: measured against a real client, writing either the CFrame or the Position
    /// raises Changed for CFrame, Position, AssemblyCenterOfMass, Orientation and
    /// Rotation, and fires the property signal of the CFrame and of the Position.
    /// </remarks>
    [Fact]
    public void MovingAPartFiresChangedForEveryViewOnItsCFrame()
    {
        string[] expected =
        [
            "changed AssemblyCenterOfMass", "changed CFrame", "changed Orientation",
            "changed Position", "changed Rotation", "signal CFrame", "signal Position",
        ];

        Assert.Equal(expected, Sorted("""
            local part = Instance.new("Part")
            part.CFrame = CFrame.new(1, 2, 3)
            part.Changed:Connect(function(name) print("changed " .. name) end)
            part:GetPropertyChangedSignal("CFrame"):Connect(function() print("signal CFrame") end)
            part:GetPropertyChangedSignal("Position"):Connect(function() print("signal Position") end)
            part.CFrame = CFrame.new(4, 5, 6)
            """));

        // The same five for a write to the Position, which is the same move.
        Assert.Equal(expected, Sorted("""
            local part = Instance.new("Part")
            part.CFrame = CFrame.new(1, 2, 3)
            part.Changed:Connect(function(name) print("changed " .. name) end)
            part:GetPropertyChangedSignal("CFrame"):Connect(function() print("signal CFrame") end)
            part:GetPropertyChangedSignal("Position"):Connect(function() print("signal Position") end)
            part.Position = Vector3.new(4, 5, 6)
            """));
    }

    [Fact]
    public void AssigningAnEqualValueFiresNothing()
    {
        Assert.Equal(["done"], _fixture.Output(
            """
            local part = Instance.new("Part")
            part.Size = Vector3.new(1, 2, 3)
            part.Changed:Connect(print)
            part.Size = Vector3.new(1, 2, 3)
            task.defer(print, "done")
            """));
    }

    [Fact]
    public void NameAndParentFireChanged()
    {
        Assert.Equal(["Name", "Parent", "name signal"], Sorted(
            """
            local part = Instance.new("Part")
            part.Changed:Connect(print)
            part:GetPropertyChangedSignal("Name"):Connect(function() print("name signal") end)
            part.Name = "Renamed"
            part.Name = "Renamed"
            part.Parent = workspace
            """));
    }

    [Fact]
    public void AttributeChangesFireBothSignals()
    {
        Assert.Equal(["any Speed", "any Speed", "one", "one"], Sorted(
            """
            local part = Instance.new("Part")
            part.AttributeChanged:Connect(function(name) print("any " .. name) end)
            part:GetAttributeChangedSignal("Speed"):Connect(function() print("one") end)
            part:SetAttribute("Speed", 5)
            part:SetAttribute("Speed", 5)
            part:SetAttribute("Speed", nil)
            """));
    }

    [Fact]
    public void OnceFiresOnce()
    {
        Assert.Equal("1 1", _fixture.Single(
            """
            local beats, clicks = 0, 0
            game:GetService("RunService").Heartbeat:Once(function() beats += 1 end)
            local detector = Instance.new("ClickDetector", Instance.new("Part"))
            detector.MouseClick:Once(function() clicks += 1 end)
            fireclickdetector(detector)
            fireclickdetector(detector)
            task.wait(0.2)
            print(beats .. " " .. clicks)
            """));
    }

    [Fact]
    public void OnceDoesNotRecurseWhenItsHandlerFiresTheSameSignal()
    {
        Assert.Equal(["ran"], _fixture.Output(
            """
            local event = Instance.new("BindableEvent")
            event.Event:Once(function() print("ran") event:Fire() end)
            event:Fire()
            """));
    }

    [Fact]
    public void DisconnectingTwiceDoesNotDisturbAnotherConnection()
    {
        Assert.Equal(["second"], _fixture.Output(
            """
            local event = Instance.new("BindableEvent")
            local first = event.Event:Connect(function() print("first") end)
            first:Disconnect()
            event.Event:Connect(function() print("second") end)
            first:Disconnect()
            local filler = {}
            for i = 1, 10 do filler[i] = event.Event:Connect(function() end) end
            event:Fire()
            """));
    }

    [Fact]
    public void DestroyFiresItsEvents()
    {
        Assert.Equal(
            ["destroying Folder", "destroying Part", "removing Folder", "removing Part"],
            Sorted(
                """
                local folder = Instance.new("Folder", workspace)
                local part = Instance.new("Part", folder)
                workspace.DescendantRemoving:Connect(function(d) print("removing " .. d.Name) end)
                folder.Destroying:Connect(function() print("destroying Folder") end)
                part.Destroying:Connect(function() print("destroying Part") end)
                folder:Destroy()
                """));
    }

    [Fact]
    public void DescendantAddedReportsTheWholeSubtree()
    {
        Assert.Equal(["Model", "Part"], _fixture.Output(
            """
            local model = Instance.new("Model")
            Instance.new("Part", model)
            game.DescendantAdded:Connect(function(d) print(d.Name) end)
            model.Parent = workspace
            """));
    }

    [Fact]
    public void MovingWithinATreeIsSilentAtItsTop()
    {
        Assert.Equal(["joined b", "left a"], Sorted(
            """
            local a, b = Instance.new("Folder", workspace), Instance.new("Folder", workspace)
            local part = Instance.new("Part", a)
            workspace.DescendantAdded:Connect(function() print("wrong") end)
            workspace.DescendantRemoving:Connect(function() print("wrong") end)
            a.DescendantRemoving:Connect(function() print("left a") end)
            b.DescendantAdded:Connect(function() print("joined b") end)
            part.Parent = b
            """));
    }

    [Fact]
    public void HeartbeatWaitReturnsTheFrameTime()
    {
        Assert.Equal("number true", _fixture.Single(
            """
            local delta = game:GetService("RunService").Heartbeat:Wait()
            print(type(delta) .. " " .. tostring(delta > 0))
            """));
    }

    [Fact]
    public void WaitReturnsWhatTheEventWasFiredWith()
    {
        Assert.Equal("a nil 3", _fixture.Single(
            """
            local event = Instance.new("BindableEvent")
            task.delay(0.02, function() event:Fire("a", nil, 3) end)
            local a, b, c = event.Event:Wait()
            print(tostring(a) .. " " .. tostring(b) .. " " .. tostring(c))
            """));
    }

    [Fact]
    public void WaitRefusesWhenNothingCouldFire()
    {
        Assert.Contains("yield forever", _fixture.Error("Instance.new('BindableEvent').Event:Wait()"));
    }

    [Fact]
    public void BindableFunctionReturnsWhatItsCallbackDoes()
    {
        Assert.Equal("3 ok", _fixture.Single(
            """
            local bindable = Instance.new("BindableFunction")
            bindable.OnInvoke = function(a, b) return a + b, "ok" end
            local sum, text = bindable:Invoke(1, 2)
            print(sum .. " " .. text)
            """));
    }

    [Fact]
    public void AnErrorInOnInvokeReachesTheCaller()
    {
        Assert.Contains("inner", _fixture.Error(
            """
            local bindable = Instance.new("BindableFunction")
            bindable.OnInvoke = function() error("inner") end
            bindable:Invoke()
            """));
    }

    [Fact]
    public void InvokeWithoutACallbackSaysWhatIsMissing()
    {
        Assert.Contains("OnInvoke", _fixture.Error("Instance.new('BindableFunction'):Invoke()"));
    }

    [Fact]
    public void StackOrderIsTheActionsPlaceOnTheStack()
    {
        Assert.Equal("0 1 true", _fixture.Single(
            """
            local cas = game:GetService("ContextActionService")
            cas:BindAction("orderA", function() end, true, Enum.KeyCode.Y)
            cas:BindAction("orderB", function() end, false, Enum.KeyCode.Y)
            local a, b = cas:GetBoundActionInfo("orderA"), cas:GetBoundActionInfo("orderB")
            cas:UnbindAction("orderA")
            cas:UnbindAction("orderB")
            print(a.stackOrder .. " " .. b.stackOrder .. " " .. tostring(a.createTouchButton))
            """));
    }

    [Fact]
    public void ArchivableIsStoredAndHonouredByClone()
    {
        Assert.Equal("true false nil 1", _fixture.Single(
            """
            local folder = Instance.new("Folder")
            local kept, skipped = Instance.new("Part", folder), Instance.new("Part", folder)
            local before = skipped.Archivable
            skipped.Archivable = false
            print(tostring(before) .. " " .. tostring(skipped.Archivable) .. " "
                .. tostring(skipped:Clone()) .. " " .. #folder:Clone():GetChildren())
            """));
    }

    [Fact]
    public void GetMouseReturnsTheSameObject()
    {
        Assert.Equal("true", _fixture.Single(
            "local p = game:GetService('Players').LocalPlayer print(p:GetMouse() == p:GetMouse())"));
    }

    [Fact]
    public void ADestroyedInstanceCannotBeReparented()
    {
        Assert.Contains("Parent property of Part is locked", _fixture.Error(
            "local part = Instance.new('Part') part:Destroy() part.Parent = workspace"));
    }
}
