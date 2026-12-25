using System.Diagnostics;
using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Emulator.Tests;

/// <summary>
/// Volume and adversarial-shape tests: the same APIs the other files cover, driven hard
/// enough that anything which accumulates, recurses or iterates a collection it is
/// mutating shows up.
/// </summary>
/// <remarks>
/// Each of these asserts an invariant rather than "it did not crash": a count that must
/// come back exact, a registry that must stay flat, XML that must still parse, an error
/// that must name itself. A test that only proves the emulator survived would pass just
/// as well with the work silently skipped.
/// <para>
/// The numbers are chosen so the whole file runs in a few seconds. They are large enough
/// that a quadratic or leaking implementation is visibly slow, not so large that the
/// suite becomes something nobody runs.
/// </para>
/// </remarks>
public sealed class StressTests(EmulatorFixture fixture, ITestOutputHelper output)
    : IClassFixture<EmulatorFixture>
{
    // ------------------------------------------------------------- the tree

    [Fact]
    public void AThousandDeepChainWalksAndDestroysCleanly()
    {
        // GetDescendants is a recursive iterator, so a deep chain is where its cost and
        // its stack depth both show. GetFullName walks the same ancestry upwards.
        // Workspace.ChainRoot.N1 ... N1000 is 1,002 components, so 1,001 separators.
        Assert.Equal("1000 1001 true 0", fixture.Single("""
            local root = Instance.new("Folder")
            root.Name = "ChainRoot"
            root.Parent = workspace

            local node = root
            for i = 1, 1000 do
                local child = Instance.new("Folder")
                child.Name = "N" .. i
                child.Parent = node
                node = child
            end

            local descendants = root:GetDescendants()
            local depth = select(2, node:GetFullName():gsub("%.", ""))

            root:Destroy()

            print(#descendants, depth, node.Parent == nil, #root:GetDescendants())
            """));
    }

    [Fact]
    public void AWideTreeFindsEveryChild()
    {
        Assert.Equal("5000 true true", fixture.Single("""
            local root = Instance.new("Folder")

            for i = 1, 5000 do
                local child = Instance.new("Part")
                child.Name = "Wide" .. i
                child.Parent = root
            end

            local children = root:GetChildren()

            print(#children,
                  root:FindFirstChild("Wide4999") ~= nil,
                  root:FindFirstChild("Wide5001") == nil)
            """));
    }

    [Fact]
    public void FiveThousandValueTypeWritesDoNotGrowTheRegistry()
    {
        // The 50-write version of this caught the original leak. At 5,000 a per-write
        // reference would be unmistakable; flat is the only correct answer, because the
        // released slot is reused by the next write.
        Assert.Equal("0", fixture.Single("""
            local function registrySize()
                local count = 0
                for _ in pairs(getreg()) do count += 1 end
                return count
            end

            local part = Instance.new("Part")
            part.Size = Vector3.new(1, 1, 1)

            local before = registrySize()

            for i = 1, 5000 do
                part.Size = Vector3.new(i, i, i)
            end

            print(registrySize() - before)
            """));
    }

    [Fact]
    public void TenThousandInstancesStayDistinctAndComparable()
    {
        // Identity is the whole reason instances are tagged userdata caching one userdata
        // per handle: == and table keys have to agree with each other at volume.
        Assert.Equal("10000 10000 true", fixture.Single("""
            local made = table.create(10000)
            local seen = {}

            for i = 1, 10000 do
                local part = Instance.new("Part")
                made[i] = part
                seen[part] = i
            end

            local distinct = 0
            for _ in pairs(seen) do distinct += 1 end

            local sameObject = true
            for i = 1, 10000 do
                if seen[made[i]] ~= i or made[i] ~= made[i] then
                    sameObject = false
                    break
                end
            end

            print(#made, distinct, sameObject)
            """));
    }

    // ---------------------------------------------------------------- events

    [Fact]
    public void FiveHundredConnectionsAllReceiveOneFiring()
    {
        Assert.Equal("500 500", fixture.Single("""
            local part = Instance.new("Part")
            local calls = 0

            for _ = 1, 500 do
                part.ChildAdded:Connect(function() calls += 1 end)
            end

            local child = Instance.new("Part")
            child.Parent = part

            task.wait(0.05)

            print(#getconnections(part.ChildAdded), calls)
            """));
    }

    [Fact]
    public void AHandlerThatErrorsDoesNotStopTheRest()
    {
        // Roblox runs each connection on its own thread, so one failing handler must not
        // take the others with it. Half of these raise.
        Assert.Equal("100", fixture.Single("""
            local part = Instance.new("Part")
            local ran = 0

            for i = 1, 200 do
                part.ChildAdded:Connect(function()
                    if i % 2 == 0 then
                        error("handler " .. i .. " failed on purpose")
                    end
                    ran += 1
                end)
            end

            local child = Instance.new("Part")
            child.Parent = part

            task.wait(0.1)
            print(ran)
            """));
    }

    [Fact]
    public void DisconnectingEverythingFromInsideAHandlerIsSafe()
    {
        // The dispatcher takes a snapshot of what to deliver, so a handler that tears the
        // signal down mid-dispatch must neither crash nor resurrect anything.
        Assert.Equal("0 true", fixture.Single("""
            local part = Instance.new("Part")
            local connections = {}
            local calls = 0

            for i = 1, 200 do
                connections[i] = part.ChildAdded:Connect(function()
                    calls += 1
                    for _, connection in ipairs(connections) do
                        connection:Disconnect()
                    end
                end)
            end

            local child = Instance.new("Part")
            child.Parent = part
            task.wait(0.05)

            print(#getconnections(part.ChildAdded), calls >= 1)
            """));
    }

    [Fact]
    public void AThousandQueuedFiringsAllArrive()
    {
        Assert.Equal("1000", fixture.Single("""
            local part = Instance.new("Part")
            local calls = 0

            part:GetPropertyChangedSignal("Transparency"):Connect(function()
                calls += 1
            end)

            for i = 1, 1000 do
                part.Transparency = i / 1000
            end

            task.wait(0.1)
            print(calls)
            """));
    }

    // ------------------------------------------------------------- scheduler

    [Fact]
    public void FiveThousandDeferredCallbacksAllRun()
    {
        Assert.Equal("5000", fixture.Single("""
            local ran = 0

            for _ = 1, 5000 do
                task.defer(function() ran += 1 end)
            end

            task.wait(0.2)
            print(ran)
            """));
    }

    [Fact]
    public void DelayedCallbacksRunInDueOrder()
    {
        // The queue is not a FIFO: the soonest due runs first however it was added.
        Assert.Equal("1 2 3 4 5", fixture.Single("""
            local order = {}

            for i = 5, 1, -1 do
                task.delay(i * 0.02, function() table.insert(order, i) end)
            end

            task.wait(0.3)
            print(table.concat(order, " "))
            """));
    }

    // ---------------------------------------------------------------- tweens

    [Fact]
    public void TwoHundredTweensAllReachTheirGoals()
    {
        // The stepper iterates a snapshot and removes finished tweens from the live list;
        // doing that wrong drops the tail of the list quietly.
        Assert.Equal("200 200", fixture.Single("""
            local ts = game:GetService("TweenService")
            local info = TweenInfo.new(0.1, Enum.EasingStyle.Linear)
            local tweens = table.create(200)
            local parts = table.create(200)

            for i = 1, 200 do
                local part = Instance.new("Part")
                part.Transparency = 0
                parts[i] = part

                local tween = ts:Create(part, info, { Transparency = 1 })
                tweens[i] = tween
                tween:Play()
            end

            task.wait(0.4)

            local arrived, completed = 0, 0
            for i = 1, 200 do
                if parts[i].Transparency == 1 then arrived += 1 end
                if tweens[i].PlaybackState.Name == "Completed" then completed += 1 end
            end

            print(arrived, completed)
            """));
    }

    [Fact]
    public void ATweenedValueTypeDoesNotGrowTheRegistryPerStep()
    {
        // Every step of a Vector3 tween builds a new prelude value and stores it, which is
        // a registry reference each time. The property owns exactly one; the rest have to
        // come back.
        Assert.Equal("true", fixture.Single("""
            local function registrySize()
                local count = 0
                for _ in pairs(getreg()) do count += 1 end
                return count
            end

            local part = Instance.new("Part")
            part.Size = Vector3.new(0, 0, 0)

            local before = registrySize()

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.2, Enum.EasingStyle.Linear),
                        { Size = Vector3.new(50, 50, 50) })

            tween:Play()
            task.wait(0.45)

            -- The tween object, its TweenInfo and the property's own reference account
            -- for a handful; a per-step leak would be dozens.
            local growth = registrySize() - before
            if growth > 8 then print("grew by " .. growth) end

            print(growth <= 8 and tostring(part.Size) == "50, 50, 50")
            """));
    }

    [Fact]
    public void ManyTweensOnOnePropertyLeaveOneSurvivor()
    {
        // Every Play cancels the previous tween of the same property, so after fifty of
        // them exactly one is running and the other forty-nine report Cancelled.
        Assert.Equal("1 49", fixture.Single("""
            local ts = game:GetService("TweenService")
            local part = Instance.new("Part")
            part.Transparency = 0

            local tweens = table.create(50)
            for i = 1, 50 do
                tweens[i] = ts:Create(part, TweenInfo.new(2), { Transparency = 1 })
                tweens[i]:Play()
            end

            task.wait(0.05)

            local playing, cancelled = 0, 0
            for _, tween in ipairs(tweens) do
                local state = tween.PlaybackState.Name
                if state == "Playing" then playing += 1 end
                if state == "Cancelled" then cancelled += 1 end
            end

            tweens[50]:Cancel()
            print(playing, cancelled)
            """));
    }

    // -------------------------------------------------------- collections

    [Fact]
    public void TwoThousandTaggedInstancesComeBackFromGetTagged()
    {
        Assert.Equal("2000 2000 true", fixture.Single("""
            local tags = game:GetService("CollectionService")
            local root = Instance.new("Folder")
            root.Name = "TagStressRoot"
            root.Parent = workspace

            for i = 1, 2000 do
                local part = Instance.new("Part")
                part.Parent = root
                tags:AddTag(part, "StressTag")
                tags:AddTag(part, "Tag" .. (i % 10))
            end

            local tagged = tags:GetTagged("StressTag")
            local decade = tags:GetTagged("Tag3")

            root:Destroy()

            print(#tagged, #decade * 10, #tags:GetTagged("StressTag") == 0)
            """));
    }

    [Fact]
    public void ADebrisQueueOfAThousandItemsAllExpires()
    {
        Assert.Equal("1000 0", fixture.Single("""
            local debris = game:GetService("Debris")
            local root = Instance.new("Folder")
            root.Name = "DebrisStressRoot"
            root.Parent = workspace

            for i = 1, 1000 do
                local part = Instance.new("Part")
                part.Parent = root
                debris:AddItem(part, 0.01)
            end

            local before = #root:GetChildren()
            task.wait(0.5)

            print(before, #root:GetChildren())
            """));
    }

    // ------------------------------------------------------------ payloads

    [Fact]
    public void AMegabyteRoundTripsThroughBase64AndLz4()
    {
        Assert.Equal("true true true", fixture.Single("""
            local chunk = string.rep("The quick brown fox jumps over the lazy dog. ", 24000)

            local encoded = base64encode(chunk)
            local decoded = base64decode(encoded)

            local compressed = lz4compress(chunk)
            local expanded = lz4decompress(compressed)

            print(#chunk > 1000000,
                  decoded == chunk,
                  expanded == chunk and #compressed < #chunk)
            """));
    }

    [Fact]
    public void AWideJsonDocumentRoundTrips()
    {
        Assert.Equal("5000 true", fixture.Single("""
            local http = game:GetService("HttpService")
            local payload = {}

            for i = 1, 5000 do
                payload["key" .. i] = { index = i, name = "value " .. i, flag = i % 2 == 0 }
            end

            local text = http:JSONEncode(payload)
            local parsed = http:JSONDecode(text)

            local count = 0
            for _ in pairs(parsed) do count += 1 end

            print(count, parsed.key4321.index == 4321 and parsed.key4321.flag == false)
            """));
    }

    [Fact]
    public void ATableDeeperThanJsonAllowsRaisesRatherThanOverflowing()
    {
        // 64 is the documented limit. Past it the encoder has to refuse: a stack overflow
        // inside the VM is not something a script can catch.
        string error = fixture.Error("""
            local root = {}
            local node = root
            for _ = 1, 200 do
                node.child = {}
                node = node.child
            end

            game:GetService("HttpService"):JSONEncode(root)
            """);

        Assert.Contains("nested too deeply", error);
    }

    [Fact]
    public void RunawayLuauRecursionErrorsAndLeavesTheVmUsable()
    {
        // The VM surviving is the point: a stack overflow must come back as an ordinary
        // Luau error, not take the host with it.
        Assert.Contains("stack", fixture.Error("""
            local function recurse(n)
                return 1 + recurse(n + 1)
            end

            recurse(1)
            """), StringComparison.OrdinalIgnoreCase);

        Assert.Equal("still alive", fixture.Single("print('still alive')"));
    }

    // --------------------------------------------------------- serialisation

    [Fact]
    public void ABigTreeSerialisesToXmlThatStillParses()
    {
        // Parsed with a real XML reader rather than searched with find: the writer's job
        // is a file Studio can open, and malformed output at volume is exactly what a
        // substring assertion misses.
        string path = fixture.Single("""
            local root = Instance.new("Folder")
            root.Name = "SerialiseStress"

            for i = 1, 400 do
                local part = Instance.new("Part")
                part.Name = "Part" .. i
                part.Transparency = i / 400
                part.Size = Vector3.new(i, i + 1, i + 2)
                part.Color = Color3.new(1, 0, 0)
                part.CFrame = CFrame.new(i, 0, 0)
                part.Parent = root

                local tag = Instance.new("StringValue")
                tag.Name = "Label" .. i
                tag.Value = "<unescaped & dangerous> \"quoted\" 'text'"
                tag.Parent = part
            end

            print(saveinstance({ Object = root, FileName = "stress.rbxmx" }))
            """);

        string xml = File.ReadAllText(fixture.Workspace.Resolve(Path.GetFileName(path)));
        XDocument document = XDocument.Parse(xml);

        Assert.Equal("roblox", document.Root!.Name.LocalName);
        Assert.Equal(801, document.Descendants("Item").Count());
        Assert.Equal(400, document.Descendants("Vector3").Count());
        Assert.Equal(400, document.Descendants("CoordinateFrame").Count());
        Assert.DoesNotContain("LuaValueRef", xml);
    }

    [Fact]
    public void TheWholeDataModelSerialises()
    {
        // Every service, with whatever properties the emulator has put on them. This is
        // the one that would catch a value the writer cannot spell.
        string path = fixture.Single("print(saveinstance({ FileName = 'datamodel.rbxlx' }))");

        string xml = File.ReadAllText(fixture.Workspace.Resolve(Path.GetFileName(path)));
        XDocument document = XDocument.Parse(xml);

        Assert.Contains(
            document.Descendants("Item"),
            item => item.Attribute("class")?.Value == "Workspace");

        Assert.DoesNotContain("LuaValueRef", xml);
    }

    // ------------------------------------------------------------- reflection

    [Fact]
    public void EveryDefaultOfTheCommonClassesEitherConvertsOrNamesItself()
    {
        // The rule this emulator holds itself to: a property it cannot answer raises, and
        // the error names the property. Never nil, which would read as "unset".
        Assert.Equal("true", fixture.Single("""
            local classes = {
                "Part", "MeshPart", "Model", "Folder", "Humanoid", "Camera", "Beam",
                "ParticleEmitter", "PointLight", "SpotLight", "Sound", "Decal", "Texture",
                "Frame", "TextLabel", "TextButton", "ImageLabel", "ScrollingFrame",
                "UIListLayout", "UICorner", "Attachment", "WeldConstraint", "Motor6D",
                "StringValue", "IntValue", "BoolValue", "CFrameValue", "Vector3Value",
                "ClickDetector", "ProximityPrompt", "Highlight", "SurfaceGui", "BillboardGui",
            }

            local names = {
                "Transparency", "Size", "Color", "CFrame", "Position", "Name", "Material",
                "Anchored", "CanCollide", "Brightness", "Range", "Value", "Text", "Visible",
                "BackgroundColor3", "ZIndex", "Enabled", "MaxDistance", "Volume", "Texture",
                "NotAProperty", "Transparency2",
            }

            local unnamed = 0

            for _, class in ipairs(classes) do
                local instance = Instance.new(class)

                for _, name in ipairs(names) do
                    local ok, result = pcall(function() return instance[name] end)

                    -- nil is allowed and documented: a few canonical properties have no
                    -- recorded default, and nil is the honest answer for those. What is
                    -- not allowed is a failure that does not say which property failed.
                    if not ok and not tostring(result):find(name, 1, true) then
                        unnamed += 1
                        print("unnamed", class, name, result)
                    end
                end
            end

            print(unnamed == 0)
            """));
    }

    [Fact]
    public void EveryEnumAndItemIsReachableAndStable()
    {
        Assert.Equal("682 3877 682 3877", fixture.Single("""
            local function census()
                local enums, items = 0, 0

                for name, enum in pairs(Enum) do
                    enums += 1
                    for _, item in ipairs(enum:GetEnumItems()) do
                        items += 1
                        assert(Enum[name][item.Name].Value == item.Value, name .. "." .. item.Name)
                    end
                end

                return enums, items
            end

            local firstEnums, firstItems = census()
            local secondEnums, secondItems = census()

            print(firstEnums, firstItems, secondEnums, secondItems)
            """));
    }

    // ------------------------------------------------------------- closures

    [Fact]
    public void FiveHundredNewCClosuresStayCallableAndDistinct()
    {
        Assert.Equal("500 500 true", fixture.Single("""
            local wrapped = table.create(500)
            local distinct = {}

            for i = 1, 500 do
                local closure = newcclosure(function(value) return value + i end)
                wrapped[i] = closure
                distinct[closure] = true
            end

            local count = 0
            for _ in pairs(distinct) do count += 1 end

            local allWork = true
            for i = 1, 500 do
                if wrapped[i](10) ~= 10 + i or not iscclosure(wrapped[i]) then
                    allWork = false
                    break
                end
            end

            print(#wrapped, count, allWork)
            """));
    }

    [Fact]
    public void RepeatedHookingAndRestoringKeepsTheOriginalBehaviour()
    {
        // Both closures are built by the same factory, so they have the same upvalue
        // count: a replacement needing more than the target was allocated with is refused,
        // because a Luau closure's upvalue array is fixed when it is created.
        Assert.Equal("original 100 original", fixture.Single("""
            local function tagged(tag)
                return function() return tag end
            end

            local target = tagged("original")
            local first = target()

            for i = 1, 100 do
                local original = hookfunction(target, tagged("hooked"))
                assert(target() == "hooked", "the hook did not take at " .. i)
                assert(original() == "original", "the captured original changed at " .. i)

                restorefunction(target)
                assert(target() == "original", "the restore did not take at " .. i)
            end

            print(first, 100, target())
            """));
    }

    // ------------------------------------------------------------ heap walks

    [Fact]
    public void GetGcFindsThousandsOfClosuresWithoutStalling()
    {
        // getgc is a real heap walk. With a few thousand live closures it has to stay
        // usable, and it has to find the ones that are actually there.
        var clock = Stopwatch.StartNew();

        // Reachable from getgenv, because that is one of getgc's roots. A closure held
        // only in a local is not reachable from any root and is not listed - Luau exposes
        // no way to walk the collector itself, which the API says out loud - so the last
        // line of this holds that limit in place rather than leaving it to be rediscovered.
        string result = fixture.Single("""
            getgenv().stress_closures = table.create(2000)
            local closures = getgenv().stress_closures

            for i = 1, 2000 do
                closures[i] = function(value) return value + i end
            end

            local marker = closures[1234]
            local unrooted = function() return "local only" end

            local found, foundLocal, functions = false, false, 0

            for _, value in ipairs(getgc()) do
                if type(value) == "function" then
                    functions += 1
                    if value == marker then found = true end
                    if value == unrooted then foundLocal = true end
                end
            end

            getgenv().stress_closures = nil

            print(found and not foundLocal, functions >= 2000)
            """);

        clock.Stop();
        output.WriteLine($"getgc over 2,000 live closures: {clock.ElapsedMilliseconds} ms");

        Assert.Equal("true true", result);
        Assert.True(clock.ElapsedMilliseconds < 5000, $"getgc took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void GetInstancesSeesEverythingTheBridgeHasHandedOut()
    {
        // The bridge holds every instance Luau has been given, which is what getinstances
        // answers from. This file has created tens of thousands of them by now.
        Assert.Equal("true true", fixture.Single("""
            local before = #getinstances()

            local made = table.create(3000)
            for i = 1, 3000 do
                made[i] = Instance.new("Part")
            end

            local after = #getinstances()
            print(after - before >= 3000, after > 3000)
            """));
    }

    // ---------------------------------------------------------------- input

    [Fact]
    public void ThousandsOfInputEventsLeaveOneInputObjectPerDistinctInput()
    {
        // The invariant is an exact count, not "it did not crash". InputObjects are pooled
        // per (UserInputType, KeyCode) precisely because the bridge registers every
        // instance Luau is handed and never forgets one: a fresh object per event would
        // put 4,000 spent InputObjects into getinstances() and a registry slot behind each.
        // Three distinct inputs are exercised 4,000 times and must leave three objects.
        Assert.Equal("3", fixture.Single("""
            local vim = game:GetService("VirtualInputManager")
            local uis = game:GetService("UserInputService")

            local seen = {}
            local connection = uis.InputBegan:Connect(function(input)
                seen[input] = true
            end)

            for i = 1, 2000 do
                vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)
                vim:SendKeyEvent(false, Enum.KeyCode.E, false, nil)
                vim:SendKeyEvent(true, Enum.KeyCode.W, false, nil)
                vim:SendKeyEvent(false, Enum.KeyCode.W, false, nil)
                vim:SendMouseButtonEvent(i, i, 0, true, nil, false)
                vim:SendMouseButtonEvent(i, i, 0, false, nil, false)
            end

            connection:Disconnect()

            local count = 0
            for _ in pairs(seen) do count = count + 1 end
            print(count)
            """));
    }

    [Fact]
    public void APooledInputObjectReportsTheStateOfTheEventThatCarriedIt()
    {
        // The other half of pooling, and the part that would be a silent wrong answer
        // rather than a leak: the object handed to a handler is the live one, so its
        // UserInputState is whatever the current event set - not whatever it was built as.
        // A script that stores one and reads it later sees the newer state, which is what
        // Roblox does and is why this is pinned rather than left implicit.
        Assert.Equal("Begin End true", fixture.Single("""
            local vim = game:GetService("VirtualInputManager")
            local uis = game:GetService("UserInputService")

            local fromBegan, fromEnded

            local began = uis.InputBegan:Connect(function(input) fromBegan = input end)
            local ended = uis.InputEnded:Connect(function(input) fromEnded = input end)

            vim:SendKeyEvent(true, Enum.KeyCode.Space, false, nil)
            local stateWhileDown = fromBegan.UserInputState.Name

            vim:SendKeyEvent(false, Enum.KeyCode.Space, false, nil)
            local stateAfterUp = fromEnded.UserInputState.Name

            began:Disconnect()
            ended:Disconnect()

            print(stateWhileDown, stateAfterUp, fromBegan == fromEnded)
            """));
    }

    // --------------------------------------------------------------- timing

    [Fact]
    public void TheWholeFileStaysWithinASensibleBudget()
    {
        // A guard on the guards: if one of these grows quadratic, the suite should say so
        // rather than quietly taking a minute.
        var clock = Stopwatch.StartNew();

        fixture.Single("""
            local root = Instance.new("Folder")
            for i = 1, 2000 do
                local part = Instance.new("Part")
                part.Name = "Budget" .. i
                part.Size = Vector3.new(i, i, i)
                part.Parent = root
            end
            print(#root:GetDescendants())
            """);

        clock.Stop();
        output.WriteLine($"2,000 instances with value-type properties: {clock.ElapsedMilliseconds} ms");

        Assert.True(clock.ElapsedMilliseconds < 5000,
            $"building 2,000 instances took {clock.ElapsedMilliseconds} ms");
    }
}
