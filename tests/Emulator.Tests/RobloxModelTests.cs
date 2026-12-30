using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>The Roblox object model: instances, the DataModel, value types and enums.</summary>
public sealed class RobloxModelTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // ------------------------------------------------------------- identity

    [Fact]
    public void GameReportsTheConfiguredPlaceId()
    {
        fixture.Identity.PlaceId = 1234567890;
        fixture.Identity.GameId = 987654321;

        Assert.Equal("1234567890 987654321", fixture.Single("print(game.PlaceId, game.GameId)"));
    }

    [Fact]
    public void PlaceIdChangesBetweenRunsWithoutRebuildingTheTree()
    {
        fixture.Identity.PlaceId = 111;
        Assert.Equal("111", fixture.Single("print(game.PlaceId)"));

        fixture.Identity.PlaceId = 222;
        Assert.Equal("222", fixture.Single("print(game.PlaceId)"));
    }

    [Fact]
    public void JobIdIsAWellFormedGuid()
    {
        string jobId = fixture.Single("print(game.JobId)");
        Assert.True(Guid.TryParse(jobId, out _), $"'{jobId}' is not a GUID");
    }

    // ------------------------------------------------------------ services

    [Fact]
    public void GetServiceReturnsTheSameInstanceEachTime()
    {
        Assert.Equal("true true", fixture.Single("""
            local a = game:GetService("Players")
            local b = game:GetService("Players")
            print(a == b, a == game.Players)
            """));
    }

    /// <summary>
    /// A name Roblox has no class for, and a real class that is not a service, fail for
    /// different stated reasons - they call for different fixes from whoever is reading.
    /// </summary>
    /// <remarks>
    /// This used to enumerate the services that did exist, which was worth doing when
    /// there were 25 of them. The database tags 363, so the list stopped being an
    /// explanation and the reason took its place.
    /// </remarks>
    [Fact]
    public void AFailedGetServiceSaysWhichKindOfFailureItWas()
    {
        Assert.Contains(
            "Roblox defines no class by that name",
            fixture.Error("game:GetService('NotARealService')"));

        Assert.Contains(
            "that class exists but is not a service",
            fixture.Error("game:GetService('Part')"));
    }

    /// <summary>
    /// A service nobody pre-created is still reachable, because the database says it is
    /// one. <c>MemoryStoreService</c> is not among the 25 the emulator builds at startup.
    /// </summary>
    [Fact]
    public void AServiceTheEmulatorDoesNotPreCreateIsStillAService()
    {
        Assert.Equal("MemoryStoreService true true", fixture.Single("""
            local service = game:GetService("MemoryStoreService")
            print(service.ClassName, service:IsA("Instance"), service.Parent == game)
            """));
    }

    /// <summary>
    /// A service with nothing wired onto it says so, rather than reporting its members as
    /// invalid.
    /// </summary>
    /// <remarks>
    /// Resolving every service Roblox defines means most of them are containers with a
    /// correct name and ancestry and no behaviour. "GetSortedMap is not a valid member of
    /// MemoryStoreService" would read as a typo; the truth is that nothing on it is
    /// implemented, and
    /// an error that does not say so is the plausible-looking stub this emulator is
    /// supposed not to hand back. Contrast <c>HttpService</c>, which is wired, and whose
    /// genuinely-wrong members still report as invalid.
    /// </remarks>
    [Fact]
    public void ABareServiceSaysItsMembersAreNotImplemented()
    {
        // A server-side service, so that implementing more of the client's surface does
        // not keep moving this test: CollectionService, Debris and TweenService have all
        // been wired since it was written.
        string bare = fixture.Error("game:GetService('MemoryStoreService'):GetSortedMap('scores')");

        Assert.Contains("is not implemented", bare);
        Assert.Contains("emulated as a bare service", bare);

        // A wired service still distinguishes a typo from an unimplemented member, and so does
        // a bare one: the dump says which names are real.
        Assert.Contains(
            "not a valid member of HttpService",
            fixture.Error("game:GetService('HttpService'):NoSuchMethod()"));
        Assert.Contains(
            "not a valid member of MemoryStoreService",
            fixture.Error("game:GetService('MemoryStoreService'):GetSortedMapp('scores')"));
    }

    /// <summary>
    /// A member Roblox's API dump declares, and the emulator does not build, says it is not
    /// implemented rather than giving the typo error.
    /// </summary>
    /// <remarks>
    /// <c>TextBox:CaptureFocus</c> read as "is not a valid member of TextBox" before it was
    /// built, which sends the reader looking for a misspelling on a member that is plainly real. A function is still
    /// a function to read, as Roblox's is, and fails only when called.
    /// </remarks>
    [Fact]
    public void ARealMemberTheEmulatorLacksSaysItIsNotImplemented()
    {
        (string Script, string Expected)[] cases =
        [
            ("Instance.new('Part'):GetConnectedParts()", "Part:GetConnectedParts is not implemented"),
            ("Instance.new('TextBox'):SetTextFromInput('x')", "Roblox restricts it to RobloxScriptSecurity"),
            ("print(Instance.new('TextBox').ManualFocusRelease)", "TextBox.ManualFocusRelease is not implemented"),
            ("print(Instance.new('BindableFunction').OnInvoke)",
                "OnInvoke is a callback member of BindableFunction; you can only set the callback value"),
            ("print(Instance.new('TextBox').CaptureFocuss)", "CaptureFocuss is not a valid member of TextBox"),
            ("print(Instance.new('Frame').CaptureFocus)", "CaptureFocus is not a valid member of Frame"),
        ];

        foreach ((string script, string expected) in cases)
            Assert.Contains(expected, fixture.Error(script));

        Assert.Equal("function", fixture.Single("print(typeof(Instance.new('Part').GetConnectedParts))"));
    }

    /// <summary>A lazily created service is the same object on every lookup.</summary>
    [Fact]
    public void AlazilyCreatedServiceKeepsItsIdentity()
    {
        Assert.Equal("true true", fixture.Single("""
            local first = game:GetService("AssetService")
            print(first == game:GetService("AssetService"),
                  first == game:FindService("AssetService"))
            """));
    }

    [Fact]
    public void RunServiceReportsAClientContext()
    {
        Assert.Equal("true false false", fixture.Single("""
            local rs = game:GetService("RunService")
            print(rs:IsClient(), rs:IsServer(), rs:IsStudio())
            """));
    }

    /// <summary>
    /// The reporting methods write to the console rather than doing nothing.
    /// </summary>
    [Fact]
    public void TestServiceMessageReachesTheOutput()
    {
        Assert.Equal("from the test harness", fixture.Single("""
            game:GetService("TestService"):Message("from the test harness")
            """));
    }

    /// <summary>
    /// <c>Check</c> takes the condition first and keeps the counts the harness reads back.
    /// </summary>
    [Fact]
    public void TestServiceCheckCountsPassesAndFailures()
    {
        // Counted as deltas: the service lives as long as the fixture, so another test
        // in this class may have run checks against it already.
        IReadOnlyList<string> lines = fixture.Output("""
            local ts = game:GetService("TestService")
            local tests, errors = ts.TestCount, ts.ErrorCount

            ts:Check(true, "first")
            ts:Check(true, "second")
            ts:Check(false, "third")

            print(ts.TestCount - tests, ts.ErrorCount - errors)
            """);

        Assert.Equal("3 1", lines[^1]);
    }

    /// <summary><c>Warn</c> reports only when its condition is false.</summary>
    [Fact]
    public void TestServiceWarnOnlyCountsAFalseCondition()
    {
        Assert.Equal("0 1", fixture.Single("""
            local ts = game:GetService("TestService")
            local before = ts.WarnCount

            ts:Warn(true, "a true condition is not a warning")
            local afterTrue = ts.WarnCount - before

            ts:Warn(false, "a false condition is")
            print(afterTrue, ts.WarnCount - before)
            """));
    }

    /// <summary>
    /// <c>Require</c> is the one that stops the test rather than recording and going on.
    /// </summary>
    [Fact]
    public void TestServiceRequireRaisesOnAFailedCondition()
    {
        string error = fixture.Error("""
            game:GetService("TestService"):Require(false, "the thing was missing")
            """);

        Assert.Contains("the thing was missing", error);
    }

    [Fact]
    public void LocalPlayerAndCharacterResolve()
    {
        Assert.Equal("EmulatorUser true true", fixture.Single("""
            local p = game:GetService("Players").LocalPlayer
            print(p.Name, p.Character ~= nil, p.Character:FindFirstChild("Humanoid") ~= nil)
            """));
    }

    [Fact]
    public void KickShowsItsMessageAndTheScriptCarriesOn()
    {
        Assert.Equal("carried on", fixture.Single("""
            local p = game:GetService("Players").LocalPlayer
            p:Kick("executor not supported")
            p:Kick()
            print("carried on")
            """));

        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("kicked the player: executor not supported"));
        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("with no message"));

        Assert.Contains("only kick the local player", fixture.Error("""
            local other = game:GetService("Players").LocalPlayer.Kick
            other(Instance.new("Part"))
            """));
    }

    [Fact]
    public void AHookOnKickReachesEveryCall()
    {
        Assert.Equal("true hooked hooked", fixture.Single("""
            local p = game:GetService("Players").LocalPlayer
            local before = p.Kick
            local seen = {}

            hookfunction(p.Kick, function(_, message) table.insert(seen, message) end)

            p:Kick("hooked")
            before(p, "hooked")
            restorefunction(p.Kick) -- the fixture's VM is shared with the other tests here
            print(before == p.Kick, seen[1], seen[2])
            """));
    }

    [Fact]
    public void CollectionServiceTagsRoundTrip()
    {
        Assert.Equal("false true Alpha, Beta true false", fixture.Single("""
            local tags = game:GetService("CollectionService")
            local part = Instance.new("Part")

            local before = tags:HasTag(part, "Alpha")

            tags:AddTag(part, "Alpha")
            tags:AddTag(part, "Beta")
            tags:AddTag(part, "Alpha")

            local listed = table.concat(tags:GetTags(part), ", ")

            tags:RemoveTag(part, "Beta")

            print(before, tags:HasTag(part, "Alpha"), listed,
                  #tags:GetTags(part) == 1, tags:HasTag(part, "Beta"))
            """));
    }

    [Fact]
    public void GetTaggedAnswersFromTheDataModel()
    {
        // Roblox answers with what is in the data model, so an unparented instance is not
        // listed however it is tagged. GetAllTags is the same walk.
        Assert.Equal("1 TaggedInTree true", fixture.Single("""
            local tags = game:GetService("CollectionService")

            local inTree = Instance.new("Part")
            inTree.Name = "TaggedInTree"
            inTree.Parent = workspace
            tags:AddTag(inTree, "GetTaggedProbe")

            local loose = Instance.new("Part")
            loose.Name = "TaggedButLoose"
            tags:AddTag(loose, "GetTaggedProbe")

            local found = tags:GetTagged("GetTaggedProbe")
            local allTags = table.concat(tags:GetAllTags(), ",")

            inTree:Destroy()

            print(#found, found[1].Name, allTags:find("GetTaggedProbe") ~= nil)
            """));
    }

    [Fact]
    public void TaggingFiresTheInstanceAddedSignal()
    {
        // The signal is obtained and connected before the tag is added, which is the only
        // ordering that proves anything: a signal built at AddTag time would miss this.
        Assert.Equal(["added TaggedLater", "removed TaggedLater"], fixture.Output("""
            local tags = game:GetService("CollectionService")

            tags:GetInstanceAddedSignal("SignalProbe"):Connect(function(instance)
                print("added", instance.Name)
            end)

            tags:GetInstanceRemovedSignal("SignalProbe"):Connect(function(instance)
                print("removed", instance.Name)
            end)

            local part = Instance.new("Part")
            part.Name = "TaggedLater"

            tags:AddTag(part, "SignalProbe")
            tags:RemoveTag(part, "SignalProbe")
            """));
    }

    /// <summary>
    /// The other trigger: an instance that is already tagged entering or leaving the
    /// DataModel. This is the prefab pattern - tag it out of the tree, clone it in - and
    /// nothing fired for it until the thirtieth round.
    /// </summary>
    [Fact]
    public void ParentingATaggedInstanceIntoAndOutOfTheDataModelFiresTheSignals()
    {
        Assert.Equal(["added Prefab", "added Child", "removed Prefab", "removed Child"], fixture.Output("""
            local tags = game:GetService("CollectionService")

            local prefab = Instance.new("Folder")
            prefab.Name = "Prefab"
            local child = Instance.new("Part")
            child.Name = "Child"
            child.Parent = prefab

            tags:AddTag(prefab, "MoveProbe")
            tags:AddTag(child, "MoveProbe")

            tags:GetInstanceAddedSignal("MoveProbe"):Connect(function(instance)
                print("added", instance.Name)
            end)

            tags:GetInstanceRemovedSignal("MoveProbe"):Connect(function(instance)
                print("removed", instance.Name)
            end)

            -- Into the DataModel, then within it, then out of it. The move within fires
            -- nothing: Roblox treats entering the DataModel as the event, not reparenting.
            prefab.Parent = workspace
            task.wait()
            prefab.Parent = game:GetService("ReplicatedStorage")
            task.wait()
            prefab.Parent = nil
            """));
    }

    [Fact]
    public void DebrisDestroysAnItemAfterItsLifetime()
    {
        // The item is still in the tree while the body runs, because the scheduler drains
        // after the chunk returns; the second run reads the tree afterwards.
        Assert.Equal("true", fixture.Single("""
            local part = Instance.new("Part")
            part.Name = "DebrisDoomed"
            part.Parent = workspace

            game:GetService("Debris"):AddItem(part, 0.05)

            print(part.Parent == workspace)
            """));

        Assert.Equal("nil", fixture.Single(
            "print(typeof(workspace:FindFirstChild('DebrisDoomed')))"));
    }

    // ------------------------------------------------------------ instances

    [Fact]
    public void InstanceNewParentsAndFinds()
    {
        Assert.Equal("Folder Thing true", fixture.Single("""
            local f = Instance.new("Folder")
            f.Name = "Thing"
            f.Parent = workspace
            local found = workspace:FindFirstChild("Thing")
            print(f.ClassName, f.Name, found == f)
            """));
    }

    /// <summary>
    /// The name a new instance starts with, which is not always the class name. Measured
    /// against a real client for every creatable class the database lists; 84 differ, and
    /// the six an anti-tamper payload reads are among them.
    /// </summary>
    [Theory]
    [InlineData("WedgePart", "Wedge")]
    [InlineData("ObjectValue", "Value")]
    [InlineData("IntValue", "Value")]
    [InlineData("Hint", "Message")]
    [InlineData("TrussPart", "Truss")]
    [InlineData("BindableFunction", "Function")]
    [InlineData("BodyColors", "Body Colors")]
    [InlineData("ShirtGraphic", "Shirt Graphic")]
    [InlineData("UnionOperation", "Union")]
    [InlineData("DataStoreGetOptions", "Instance")]
    // And the ones that really are their class name, so the table is not applied to all.
    [InlineData("Part", "Part")]
    [InlineData("Frame", "Frame")]
    [InlineData("Folder", "Folder")]
    public void ANewInstanceStartsWithTheNameARealClientGivesIt(string className, string expected) =>
        Assert.Equal(expected, fixture.Single($"print(Instance.new('{className}').Name)"));

    /// <summary>
    /// A string property ends at its first NUL, because a real client puts it through a C
    /// string. An attribute does not, which is why the cut is on the property path only.
    /// </summary>
    [Fact]
    public void AStringPropertyEndsAtItsFirstNul() =>
        Assert.Equal("Kc 2 | a 1 | a 1 |  0 | a\0b 3", fixture.Single("""
            local part = Instance.new("Part")
            part.Name = "Kc\0it"

            local label = Instance.new("TextLabel")
            label.Text = "a\0b"

            local value = Instance.new("StringValue")
            value.Value = "a\0b"

            local lead = Instance.new("Part")
            lead.Name = "\0lead"

            part:SetAttribute("k", "a\0b")

            print(table.concat({
                part.Name, #part.Name, "|",
                label.Text, #label.Text, "|",
                value.Value, #value.Value, "|",
                lead.Name, #lead.Name, "|",
                part:GetAttribute("k"), #part:GetAttribute("k"),
            }, " "))
            """));

    /// <summary>
    /// <c>GetPivot</c>, <c>PivotTo</c> and the properties that are views on a part's
    /// CFrame. Every expected number was measured against a real client.
    /// </summary>
    [Fact]
    public void PivotsAndTheViewsOnACFrameMatchARealClient() =>
        Assert.Equal("ok", fixture.Single("""
            local bad = {}
            local function check(name, got, want)
                local text = string.format("(%.4g,%.4g,%.4g)", got.X, got.Y, got.Z)
                if text ~= want then table.insert(bad, name .. ": " .. text .. " wanted " .. want) end
            end

            -- The CFrame and the Position are the same fact, whichever is written.
            local part = Instance.new("Part")
            part.CFrame = CFrame.new(1, 2, 3)
            check("Position from CFrame", part.Position, "(1,2,3)")
            part.Position = Vector3.new(4, 5, 6)
            check("CFrame from Position", part.CFrame.Position, "(4,5,6)")

            -- GetPivot is CFrame * PivotOffset, so PivotTo takes the offset back out.
            check("pivot with no offset", part:GetPivot().Position, "(4,5,6)")
            part.PivotOffset = CFrame.new(0, 10, 0)
            check("pivot with an offset", part:GetPivot().Position, "(4,15,6)")
            part:PivotTo(CFrame.new(20, 0, 0))
            check("PivotTo moves the CFrame", part.CFrame.Position, "(20,-10,0)")
            check("PivotTo lands the pivot", part:GetPivot().Position, "(20,0,0)")

            -- The whole subtree moves with it.
            local parent = Instance.new("Part")
            parent.Position = Vector3.new(0, 0, 0)
            local child = Instance.new("Part")
            child.Position = Vector3.new(0, 0, 5)
            child.Parent = parent
            parent:PivotTo(CFrame.new(10, 0, 0))
            check("the part itself", parent.Position, "(10,0,0)")
            check("its descendant", child.Position, "(10,0,5)")

            -- A model with no PrimaryPart pivots about its bounding box, not the average
            -- of its parts' positions: 2.5 rather than 2 once the second part is wider.
            local function model(secondSize)
                local m = Instance.new("Model")
                local a = Instance.new("Part")
                a.Size = Vector3.new(2, 2, 2)
                a.Position = Vector3.new(0, 0, 0)
                a.Parent = m
                local b = Instance.new("Part")
                b.Size = Vector3.new(secondSize, secondSize, secondSize)
                b.Position = Vector3.new(4, 0, 0)
                b.Parent = m
                return m, a, b
            end

            local even, evenA, evenB = model(2)
            check("box of equal parts", even:GetPivot().Position, "(2,0,0)")
            check("WorldPivot reads it back", even.WorldPivot.Position, "(2,0,0)")
            check("box of uneven parts", (model(4)):GetPivot().Position, "(2.5,0,0)")

            even:PivotTo(CFrame.new(0, 20, 0))
            check("model moves its first part", evenA.Position, "(-2,20,0)")
            check("model moves its second", evenB.Position, "(2,20,0)")
            check("model remembers the target", even.WorldPivot.Position, "(0,20,0)")

            -- A PrimaryPart wins over the box, and an empty model is the origin.
            local primed = Instance.new("Model")
            local only = Instance.new("Part")
            only.Position = Vector3.new(7, 0, 0)
            only.Parent = primed
            primed.PrimaryPart = only
            check("PrimaryPart", primed:GetPivot().Position, "(7,0,0)")
            check("empty model", Instance.new("Model"):GetPivot().Position, "(0,0,0)")

            -- Orientation is Y-X-Z and Rotation is the legacy X-Y-Z, for one matrix.
            local turned = Instance.new("Part")
            turned.CFrame = CFrame.new(1, 2, 3) * CFrame.fromEulerAnglesYXZ(0.3, 0.7, -0.4)
            check("Orientation", turned.Orientation, "(17.19,40.11,-22.92)")
            check("Rotation", turned.Rotation, "(22.02,37.98,-36.9)")
            turned.Orientation = Vector3.new(10, 20, 30)
            check("Orientation written back", turned.Orientation, "(10,20,30)")
            check("and the position kept", turned.Position, "(1,2,3)")

            -- A rotation about Y alone is (0, 90, 0), not (-0, 90, 0).
            local spun = Instance.new("Part")
            spun:PivotTo(CFrame.new(5, 0, 0) * CFrame.fromEulerAnglesYXZ(0, math.pi / 2, 0))
            check("no negative zero", spun.Orientation, "(0,90,0)")

            print(#bad == 0 and "ok" or table.concat(bad, " | "))
            """));

    /// <summary>
    /// The pivot methods are a real client's, down to the error text and the fact that
    /// every part shares one closure - <c>hookfunction(part.PivotTo, ...)</c> has to hook
    /// the function everything else reads (landmine 20).
    /// </summary>
    [Fact]
    public void ThePivotMethodsRefuseWhatARealClientRefuses()
    {
        Assert.Contains("GetPivot is not a valid member of Folder",
            fixture.Error("Instance.new('Folder'):GetPivot()"));

        Assert.Contains("Argument 1 missing or nil",
            fixture.Error("Instance.new('Part'):PivotTo()"));

        Assert.Contains("Unable to cast string to CoordinateFrame",
            fixture.Error("Instance.new('Part'):PivotTo('x')"));

        Assert.Contains("Unable to cast Vector3 to CoordinateFrame",
            fixture.Error("Instance.new('Part'):PivotTo(Vector3.new())"));

        Assert.Equal("true true", fixture.Single("""
            local a, b = Instance.new("Part"), Instance.new("Model")
            print(a.PivotTo == Instance.new("Part").PivotTo, a.GetPivot == b.GetPivot)
            """));
    }

    [Fact]
    public void IsAWalksTheClassHierarchy()
    {
        Assert.Equal("true true true false", fixture.Single("""
            local p = Instance.new("Part")
            print(p:IsA("Part"), p:IsA("BasePart"), p:IsA("Instance"), p:IsA("Model"))
            """));
    }

    /// <summary>
    /// The two classes <c>Instance.new</c> refuses, each naming its own reason. Until the
    /// thirtieth round it created both: an undefined class became an object whose every
    /// member then reported itself invalid somewhere else, and a NotCreatable one became a
    /// second, parentless copy of something the DataModel already holds.
    /// </summary>
    [Fact]
    public void InstanceNewRefusesAnUndefinedClassAndANotCreatableOne()
    {
        string undefined = fixture.Error("Instance.new('NotARobloxClass')");
        Assert.Contains("Unable to create an Instance of type \"NotARobloxClass\"", undefined);
        Assert.Contains("reflection database does not define that class", undefined);

        string notCreatable = fixture.Error("Instance.new('Terrain')");
        Assert.Contains("Roblox tags Terrain NotCreatable", notCreatable);
        Assert.DoesNotContain("GetService", notCreatable);

        // A service says where it is reached instead.
        Assert.Contains("game:GetService(\"Players\")", fixture.Error("Instance.new('Players')"));

        // The eight services Roblox does not tag NotCreatable are still created, which is
        // the case a blanket refusal on the Service tag would have got wrong.
        Assert.Equal("TestService", fixture.Single("print(Instance.new('TestService').ClassName)"));
    }

    [Fact]
    public void GetChildrenAndDescendants()
    {
        Assert.Equal("2 3", fixture.Single("""
            local root = Instance.new("Folder")
            local a = Instance.new("Folder"); a.Parent = root
            local b = Instance.new("Folder"); b.Parent = root
            local c = Instance.new("Folder"); c.Parent = a
            print(#root:GetChildren(), #root:GetDescendants())
            """));
    }

    [Fact]
    public void DestroyUnparentsAndClearsDescendants()
    {
        Assert.Equal("nil 0", fixture.Single("""
            local f = Instance.new("Folder")
            f.Name = "Doomed"
            f.Parent = workspace
            local child = Instance.new("Part"); child.Parent = f
            f:Destroy()
            print(tostring(workspace:FindFirstChild("Doomed")), #f:GetChildren())
            """));
    }

    [Fact]
    public void CloneCopiesPropertiesAndChildren()
    {
        Assert.Equal("Original 1 false", fixture.Single("""
            local f = Instance.new("Folder")
            f.Name = "Original"
            f.CustomValue = 42
            local child = Instance.new("Part"); child.Parent = f
            local copy = f:Clone()
            print(copy.Name, #copy:GetChildren(), copy == f)
            """));
    }

    [Fact]
    public void GetFullNameWalksToTheRoot()
    {
        Assert.Equal("Workspace.Holder.Leaf", fixture.Single("""
            local holder = Instance.new("Folder"); holder.Name = "Holder"; holder.Parent = workspace
            local leaf = Instance.new("Part"); leaf.Name = "Leaf"; leaf.Parent = holder
            print(leaf:GetFullName())
            """));
    }

    [Fact]
    public void InvalidMemberRaisesTheRobloxError()
    {
        string error = fixture.Error("print(workspace.TotallyNotAThing)");

        Assert.Contains("is not a valid member of", error);
        Assert.Contains("TotallyNotAThing", error);
    }

    [Fact]
    public void CircularParentingIsRefused()
    {
        string error = fixture.Error("""
            local a = Instance.new("Folder")
            local b = Instance.new("Folder")
            b.Parent = a
            a.Parent = b
            """);

        Assert.Contains("circular", error);
    }

    [Fact]
    public void ServicesCannotBeDestroyed()
    {
        Assert.Contains("cannot be destroyed", fixture.Error("game:GetService('Players'):Destroy()"));
    }

    [Fact]
    public void AttributesRoundTrip()
    {
        Assert.Equal("hello 7", fixture.Single("""
            local p = Instance.new("Part")
            p:SetAttribute("Greeting", "hello")
            p:SetAttribute("Count", 7)
            print(p:GetAttribute("Greeting"), p:GetAttribute("Count"))
            """));
    }

    /// <summary>
    /// A clone's value-type properties survive the original being overwritten.
    /// </summary>
    /// <remarks>
    /// The copy cannot share the original's registry reference: releasing it on the next
    /// write to the original would leave the copy reading a slot that has since been
    /// handed to something else.
    /// </remarks>
    [Fact]
    public void ACloneKeepsItsOwnCopyOfAValueTypeProperty()
    {
        Assert.Equal("1, 2, 3 9, 9, 9", fixture.Single("""
            local part = Instance.new("Part")
            part.Size = Vector3.new(1, 2, 3)

            local copy = part:Clone()
            part.Size = Vector3.new(9, 9, 9)

            print(tostring(copy.Size), tostring(part.Size))
            """));
    }

    // -------------------------------------------------------------- signals

    [Fact]
    public void ChangedFiresAfterTheScriptBody()
    {
        // Events are dispatched after the chunk returns, not inline with the assignment.
        Assert.Equal(["during body: no", "changed: Transparency"], fixture.Output("""
            local p = Instance.new("Part")
            local seen = nil
            p.Changed:Connect(function(prop) print("changed: " .. prop) end)
            p.Transparency = 0.5
            print("during body: " .. (seen and "yes" or "no"))
            """));
    }

    [Fact]
    public void GetPropertyChangedSignalFiresForThatPropertyOnly()
    {
        Assert.Equal(["size changed"], fixture.Output("""
            local p = Instance.new("Part")
            p:GetPropertyChangedSignal("Size"):Connect(function() print("size changed") end)
            p:GetPropertyChangedSignal("Color"):Connect(function() print("color changed") end)
            p.Size = 5
            """));
    }

    [Fact]
    public void ChildAddedFiresOnParenting()
    {
        Assert.Equal(["added: Newcomer"], fixture.Output("""
            local root = Instance.new("Folder")
            root.ChildAdded:Connect(function(child) print("added: " .. child.Name) end)
            local c = Instance.new("Part")
            c.Name = "Newcomer"
            c.Parent = root
            """));
    }

    [Fact]
    public void WaitForChildOnAMissingChildExplainsItself()
    {
        string error = fixture.Error("workspace:WaitForChild('NeverArrives')");

        Assert.Contains("Infinite yield possible", error);
        Assert.Contains("no replication", error);
    }

    [Fact]
    public void WaitForChildReturnsAnExistingChildImmediately()
    {
        Assert.Equal("Camera", fixture.Single("print(workspace:WaitForChild('Camera').Name)"));
    }

    // ------------------------------------------------- executor instance API

    [Fact]
    public void CloneRefIsADifferentObjectForTheSameInstance()
    {
        // The whole point of cloneref: == must be false while the instance behind it is
        // the same one. That is why the instance __eq compares objects, not handles.
        Assert.Equal("false Camera true", fixture.Single("""
            local original = workspace.Camera
            local clone = cloneref(original)

            print(original == clone, clone.Name, compareinstances(original, clone))
            """));
    }

    [Fact]
    public void CloneRefBehavesLikeTheOriginal()
    {
        // Not just readable: a write through the clone must land on the same instance.
        Assert.Equal("Renamed Renamed", fixture.Single("""
            local part = Instance.new("Part")
            part.Parent = workspace

            local clone = cloneref(part)
            clone.Name = "Renamed"

            print(part.Name, workspace:FindFirstChild("Renamed").Name)
            """));
    }

    [Fact]
    public void CompareInstancesDistinguishesDifferentInstances()
    {
        Assert.Equal("true false true", fixture.Single("""
            print(compareinstances(game, game), compareinstances(game, workspace), compareinstances(game, cloneref(game)))
            """));
    }

    [Fact]
    public void GetInstancesIncludesAnUnparentedInstance()
    {
        // sUNC's requirement is that a nil-parented part is found by identity, not that
        // the list merely has the right length.
        Assert.Equal("true true", fixture.Single("""
            local orphan = Instance.new("Part")
            orphan.Name = "OrphanedPart"

            local foundOrphan = false
            local foundWorkspace = false

            for _, instance in getinstances() do
                if instance == orphan then foundOrphan = true end
                if instance == workspace then foundWorkspace = true end
            end

            print(foundOrphan, foundWorkspace)
            """));
    }

    [Fact]
    public void GetNilInstancesDropsAnInstanceOnceItIsParented()
    {
        Assert.Equal("true false", fixture.Single("""
            local part = Instance.new("Part")

            local function isListed()
                for _, instance in getnilinstances() do
                    if instance == part then return true end
                end
                return false
            end

            local before = isListed()
            part.Parent = workspace

            print(before, isListed())
            """));
    }

    [Fact]
    public void GetHuiIsAStableContainerOutsideThePlaceTree()
    {
        Assert.Equal("true true GUI", fixture.Single("""
            local hui = gethui()

            local gui = Instance.new("ScreenGui")
            gui.Name = "GUI"
            gui.Parent = hui

            print(gethui() == hui, workspace:FindFirstChild("GUI") == nil, hui:FindFirstChild("GUI").Name)
            """));
    }

    // ------------------------------------------------------- executor signals

    [Fact]
    public void FireSignalInvokesHandlersImmediately()
    {
        // "Immediately" is the requirement, and it is the one thing that distinguishes
        // firesignal from the emulator's own queued dispatch: the count is read on the
        // next line, before the run's event pump has had a chance to run at all.
        Assert.Equal("2 Instance", fixture.Single("""
            local part = Instance.new("Part")
            local calls = 0
            local seen = nil

            part.ChildAdded:Connect(function(child)
                calls += 1
                seen = child
            end)
            part.ChildAdded:Connect(function() calls += 1 end)

            firesignal(part.ChildAdded, workspace)

            print(calls, typeof(seen))
            """));
    }

    [Fact]
    public void FireSignalPassesNoArgumentsWhenGivenNone()
    {
        Assert.Equal("nil", fixture.Single("""
            local part = Instance.new("Part")
            local seen = "unset"

            part.ChildAdded:Connect(function(child) seen = child end)
            firesignal(part.ChildAdded)

            print(typeof(seen))
            """));
    }

    [Fact]
    public void AConnectionKnowsItHasBeenDisconnected()
    {
        // The same connection object is read both times: Connected used to be a boolean
        // written into the metatable at Connect, so it stayed true afterwards, and
        // polling it is how a script waits for a connection to drop.
        Assert.Equal("true false", fixture.Single("""
            local part = Instance.new("Part")
            local connection = part.ChildAdded:Connect(function() end)

            local before = connection.Connected
            connection:Disconnect()

            print(before, connection.Connected)
            """));
    }

    [Fact]
    public void AConnectionObjectsEnabledFollowsDisableAndDisconnect()
    {
        // sUNC documents Enabled as whether the connection is currently active, and the
        // object's own Disable, Enable and Disconnect are what change that. The object is
        // fetched once and read throughout, so a field baked in at creation fails here.
        Assert.Equal("true false true false", fixture.Single("""
            local part = Instance.new("Part")
            part.ChildAdded:Connect(function() end)

            local c = getconnections(part.ChildAdded)[1]
            local connected = c.Enabled

            c:Disable()
            local disabled = c.Enabled

            c:Enable()
            local reenabled = c.Enabled

            c:Disconnect()

            print(connected, disabled, reenabled, c.Enabled)
            """));
    }

    [Fact]
    public void GetConnectionsReportsTheDocumentedShape()
    {
        Assert.Equal("1 true false true true thread", fixture.Single("""
            local part = Instance.new("Part")
            local handler = function() end
            part.ChildAdded:Connect(handler)

            local connections = getconnections(part.ChildAdded)
            local c = connections[1]

            print(#connections, c.Enabled, c.ForeignState, c.LuaConnection, c.Function == handler, typeof(c.Thread))
            """));
    }

    [Fact]
    public void AConnectionObjectCanFireItsOwnHandler()
    {
        Assert.Equal("fired 7", fixture.Single("""
            local part = Instance.new("Part")
            local got = nil
            part.ChildAdded:Connect(function(value) got = value end)

            getconnections(part.ChildAdded)[1]:Fire(7)

            print("fired", got)
            """));
    }

    [Fact]
    public void DisablingAConnectionStopsItReceivingEventsUntilEnabled()
    {
        // Disable must not disconnect: the connection has to still be listed, and
        // enabling it again has to bring it back.
        Assert.Equal("1 1 1 2", fixture.Single("""
            local part = Instance.new("Part")
            local calls = 0
            part.ChildAdded:Connect(function() calls += 1 end)

            local c = getconnections(part.ChildAdded)[1]

            firesignal(part.ChildAdded)
            local afterFirst = calls

            c:Disable()
            firesignal(part.ChildAdded)
            local afterDisabled = calls
            local stillListed = #getconnections(part.ChildAdded)

            c:Enable()
            firesignal(part.ChildAdded)

            print(afterFirst, afterDisabled, stillListed, calls)
            """));
    }

    [Fact]
    public void DisconnectingThroughAConnectionObjectRemovesIt()
    {
        Assert.Equal("1 0 0", fixture.Single("""
            local part = Instance.new("Part")
            local calls = 0
            part.ChildAdded:Connect(function() calls += 1 end)

            local before = #getconnections(part.ChildAdded)

            getconnections(part.ChildAdded)[1]:Disconnect()
            firesignal(part.ChildAdded)

            print(before, #getconnections(part.ChildAdded), calls)
            """));
    }

    [Fact]
    public void DeferringAConnectionRunsItAfterTheBody()
    {
        // task.defer's queue is drained after the chunk returns, so the ordering here is
        // what proves Defer went through the scheduler rather than firing inline.
        Assert.Equal(["body done", "deferred 5"], fixture.Output("""
            local part = Instance.new("Part")
            part.ChildAdded:Connect(function(value) print("deferred", value) end)

            getconnections(part.ChildAdded)[1]:Defer(5)
            print("body done")
            """));
    }

    // ----------------------------------------------------------- value types

    [Fact]
    public void Vector3Arithmetic()
    {
        Assert.Equal("5, 7, 9 | 5 | 1, 0, 0", fixture.Single("""
            local a = Vector3.new(1, 2, 3)
            local b = Vector3.new(4, 5, 6)
            local m = Vector3.new(3, 4, 0)
            print(tostring(a + b) .. " | " .. tostring(m.Magnitude) .. " | " .. tostring(Vector3.new(2,0,0).Unit))
            """));
    }

    [Fact]
    public void Vector3DotAndCross()
    {
        Assert.Equal("32 0, 0, 1", fixture.Single("""
            local a = Vector3.new(1, 2, 3)
            local b = Vector3.new(4, 5, 6)
            print(a:Dot(b), tostring(Vector3.new(1,0,0):Cross(Vector3.new(0,1,0))))
            """));
    }

    [Fact]
    public void CFrameComposesAndInverts()
    {
        Assert.Equal("true", fixture.Single("""
            local c = CFrame.new(10, 20, 30) * CFrame.Angles(0.3, 0.7, 0.1)
            local back = c * c:Inverse()
            local p = back.Position
            -- c * c:Inverse() must be the identity, within floating point tolerance.
            print(math.abs(p.X) < 1e-6 and math.abs(p.Y) < 1e-6 and math.abs(p.Z) < 1e-6
                  and math.abs(back.R00 - 1) < 1e-6 and math.abs(back.R11 - 1) < 1e-6)
            """));
    }

    [Fact]
    public void CFrameLookAtPointsAtTheTarget()
    {
        Assert.Equal("true", fixture.Single("""
            local c = CFrame.lookAt(Vector3.new(0, 0, 0), Vector3.new(0, 0, -10))
            local lv = c.LookVector
            -- Looking down -Z should give a look vector of (0, 0, -1).
            print(math.abs(lv.X) < 1e-6 and math.abs(lv.Y) < 1e-6 and math.abs(lv.Z + 1) < 1e-6)
            """));
    }

    [Fact]
    public void Color3Conversions()
    {
        Assert.Equal("1, 0.501961, 0 ff8000", fixture.Single("""
            local c = Color3.fromRGB(255, 128, 0)
            print(tostring(c), c:ToHex())
            """));
    }

    [Fact]
    public void Color3HsvRoundTrips()
    {
        Assert.Equal("true", fixture.Single("""
            local original = Color3.fromRGB(32, 180, 77)
            local h, s, v = Color3.toHSV(original)
            local back = Color3.fromHSV(h, s, v)
            print(math.abs(back.R - original.R) < 0.01
                  and math.abs(back.G - original.G) < 0.01
                  and math.abs(back.B - original.B) < 0.01)
            """));
    }

    [Fact]
    public void GetScriptsFindsScriptsAndNothingElse()
    {
        Assert.Equal("true true false true", fixture.Single("""
            local localScript = Instance.new("LocalScript")
            localScript.Name = "GetScriptsLocal"
            localScript.Parent = workspace

            local moduleScript = Instance.new("ModuleScript")
            moduleScript.Name = "GetScriptsModule"
            moduleScript.Parent = workspace

            local part = Instance.new("Part")
            part.Name = "GetScriptsPart"
            part.Parent = workspace

            local sawLocal, sawModule, sawPart, allAreScripts = false, false, false, true

            for _, found in ipairs(getscripts()) do
                if found == localScript then sawLocal = true end
                if found == moduleScript then sawModule = true end
                if found == part then sawPart = true end
                if not found:IsA("LuaSourceContainer") then allAreScripts = false end
            end

            print(sawLocal, sawModule, sawPart, allAreScripts)
            """));
    }

    [Fact]
    public void TheRestOfTheScriptsGroupRefusesWithAReason()
    {
        // Present and refusing, not absent: a script calling one of these should be told
        // that nothing here runs Roblox scripts, not "attempt to call a nil value".
        Assert.Equal("function function function", fixture.Single("""
            print(type(getrunningscripts), type(getsenv), type(getscripthash))
            """));

        Assert.Contains("no Roblox script runs here", fixture.Error("getrunningscripts()"));
        Assert.Contains("does not have", fixture.Error("getscripthash(Instance.new('LocalScript'))"));
        Assert.Contains("not a running thread", fixture.Error("getsenv(Instance.new('ModuleScript'))"));
    }

    /// <summary>
    /// Not a refusal: sUNC specifies nil for a thread that belongs to the executor, and
    /// every thread here is one. It refused until the thirtieth round, which failed the
    /// check rather than passing it.
    /// </summary>
    [Fact]
    public void GetScriptFromThreadAnswersNilForAnExecutorThread()
    {
        Assert.Equal("nil nil", fixture.Single("""
            local other = coroutine.create(function() end)
            print(getscriptfromthread(coroutine.running()), getscriptfromthread(other))
            """));

        Assert.Contains("expects a thread", fixture.Error("getscriptfromthread(Instance.new('LocalScript'))"));
    }

    [Fact]
    public void RemoteMembersAreFunctionsThatRefuseWithAReason()
    {
        // The member has to resolve as a function, because in Roblox it is one: erroring on
        // the read would say the member does not exist, which is what this used to do and
        // reads as a typo on a member that is plainly real. The call is the thing that
        // cannot happen.
        Assert.Equal("function function function function", fixture.Single("""
            local event = Instance.new("RemoteEvent")
            local unreliable = Instance.new("UnreliableRemoteEvent")
            local fn = Instance.new("RemoteFunction")

            print(type(event.FireServer), type(event.FireAllClients),
                  type(unreliable.FireServer), type(fn.InvokeServer))
            """));

        Assert.Contains(
            "RemoteEvent:FireServer is not supported",
            fixture.Error("""Instance.new("RemoteEvent"):FireServer(1)"""));

        Assert.Contains(
            "no server",
            fixture.Error("""Instance.new("RemoteFunction"):InvokeServer()"""));

        // Unaffected: the signals a server would raise are still accepted, the way every
        // other never-raised signal is, so a script's initialisation reaches the logic
        // worth reading.
        Assert.Equal("RBXScriptConnection", fixture.Single("""
            print(typeof(Instance.new("RemoteEvent").OnClientEvent:Connect(function() end)))
            """));
    }

    [Fact]
    public void TypeofDistinguishesRobloxTypes()
    {
        Assert.Equal("Vector3 CFrame Color3 Instance string", fixture.Single("""
            print(typeof(Vector3.new()), typeof(CFrame.new()), typeof(Color3.new()),
                  typeof(workspace), typeof("x"))
            """));
    }

    [Fact]
    public void TypeofTellsAUDim2FromAVector2()
    {
        // Both carry X and Y; the UDim2's are UDims. Reported "Vector2" for the UDim2
        // before the metatables carried __type, which is a confidently wrong answer.
        Assert.Equal("UDim2 Vector2 UDim", fixture.Single("""
            print(typeof(UDim2.new(0.5, 10, 0.25, -5)), typeof(Vector2.new(1, 2)),
                  typeof(UDim.new(0.5, 10)))
            """));
    }

    [Fact]
    public void TypeofNamesTheValueTypesThatUsedToReadAsTable()
    {
        Assert.Equal(
            "NumberRange NumberSequence ColorSequence Region3 BrickColor Random Ray TweenInfo",
            fixture.Single("""
                print(typeof(NumberRange.new(1, 2)), typeof(NumberSequence.new(0, 1)),
                      typeof(ColorSequence.new(Color3.new(1, 0, 0))),
                      typeof(Region3.new(Vector3.new(), Vector3.new(1, 1, 1))),
                      typeof(BrickColor.new("Bright red")), typeof(Random.new(1)),
                      typeof(Ray.new(Vector3.new(), Vector3.new(0, 0, 1))),
                      typeof(TweenInfo.new(1)))
                """));
    }

    [Fact]
    public void TypeofDoesNotGuessAtATableThatCarriesAMetatable()
    {
        // The shape inference is for bare tables only. A table somebody else gave a
        // metatable is theirs, whatever its fields are called.
        Assert.Equal("table Vector3", fixture.Single("""
            local pretender = setmetatable({ X = 1, Y = 2, Z = 3 }, { __index = function() end })
            print(typeof(pretender), typeof({ X = 1, Y = 2, Z = 3 }))
            """));
    }

    // ---------------------------------------------------------------- enums

    [Fact]
    public void EnumItemsCarryNameValueAndType()
    {
        // EnumType is the Enum itself, as Roblox documents it. This asserted the string
        // "KeyCode" until the thirtieth round, and so held that decision in place.
        Assert.Equal("E Enum.KeyCode true Enum.KeyCode.E", fixture.Single("""
            local k = Enum.KeyCode.E
            print(k.Name, tostring(k.EnumType), k.EnumType == Enum.KeyCode, tostring(k))
            """));
    }

    [Fact]
    public void UnknownEnumMemberErrorsRatherThanReturningNil()
    {
        Assert.Contains("not a valid member of Enum.KeyCode",
            fixture.Error("print(Enum.KeyCode.NotAKey)"));
    }

    /// <summary>
    /// Item values are Roblox's own, not the position in a hand-written list.
    /// </summary>
    /// <remarks>
    /// These are the numbers the reflection database carries, and the reason the
    /// hand-written table was replaced: positionally, Space was 7 and Neon was 2, so a
    /// script testing <c>.Value</c> against a literal got a wrong answer and no error.
    /// </remarks>
    [Fact]
    public void EnumItemValuesAreRobloxsOwn()
    {
        Assert.Equal("32 27 288 1", fixture.Single("""
            print(Enum.KeyCode.Space.Value, Enum.KeyCode.Escape.Value,
                  Enum.Material.Neon.Value, Enum.FormFactor.Brick.Value)
            """));
    }

    /// <summary>
    /// <c>GetEnumItems</c> returns items in value order. A dictionary has no order of its
    /// own, so without sorting this would vary between runs.
    /// </summary>
    [Fact]
    public void GetEnumItemsIsOrderedByValue()
    {
        Assert.Equal("true", fixture.Single("""
            local previous = -1
            for _, item in ipairs(Enum.KeyCode:GetEnumItems()) do
                if item.Value <= previous then
                    print("out of order at " .. item.Name)
                    return
                end
                previous = item.Value
            end
            print(true)
            """));
    }

    // ----------------------------------------------------------------- JSON

    [Fact]
    public void JsonRoundTrips()
    {
        Assert.Equal("1 two true 3 false", fixture.Single("""
            local http = game:GetService("HttpService")
            local encoded = http:JSONEncode({ a = 1, b = "two", c = true, d = {1,2,3}, e = false })
            local back = http:JSONDecode(encoded)
            print(back.a, back.b, back.c, #back.d, back.e)
            """));
    }

    [Fact]
    public void JsonEncodesArraysAsArrays()
    {
        Assert.Equal("[1,2,3]", fixture.Single("""
            print(game:GetService("HttpService"):JSONEncode({1, 2, 3}))
            """));
    }

    /// <summary>
    /// Every expectation here was read off a real client, including the ones that look
    /// wrong: a table with holes is still an array, a key that is not 1..n is dropped
    /// from one, and an Instance is null rather than a refusal. A script that
    /// fingerprints the encoder reaches all of them in one call.
    /// </summary>
    [Fact]
    public void JsonEncodeMatchesTheRealEncoder()
    {
        Assert.Equal("ok", fixture.Single("""
            local http = game:GetService("HttpService")
            local nan, inf = 0/0, 1/0
            local shared = {}

            local cases = {
                { function() return nan end, '{"m":null,"t":"numeric","v":"nan"}' },
                { function() return inf end, '{"m":null,"t":"numeric","v":"inf"}' },
                { function() return -inf end, '{"m":null,"t":"numeric","v":"-inf"}' },
                { function() return { nan } end, '[{"m":null,"t":"numeric","v":"nan"}]' },
                { function() return { {}, nil, nil, nan, 1, 2, 3 } end,
                  '[[],null,null,{"m":null,"t":"numeric","v":"nan"},1,2,3]' },
                { function() return { [1] = 1, [3] = 3 } end, '[1]' },
                { function() return { 1, 2, x = "y" } end, '[1,2]' },
                { function() return {} end, '[]' },
                { function() return setmetatable({}, { __index = function() return 1 end }) end, '[]' },
                { function() return { shared, shared } end, '[[],[]]' },
                { function() return { a = 1 } end, '{"a":1}' },
                { function() return { [2] = 5 } end, '{"2":5}' },
                { function() return { [1.5] = 1 } end, '{"1":1}' },
                { function() return { [-3] = 1 } end, '{"-3":1}' },
                { function() return { [inf] = 1 } end, '{"-9223372036854775808":1}' },
                { function() return { i = workspace } end, '{"i":null}' },
                { function() return { f = print } end, '{"f":null}' },
                { function() return { d = { 1, nil, 3 } } end, '{"d":[1,null,3]}' },
                { function() return nil end, 'null' },
                { function() return "hi" end, '"hi"' },
                { function() return true end, 'true' },
                { function() return { 1.0, 1.5, 1/3, 100 } end, '[1,1.5,0.3333333333333333,100]' },
                { function() return { 1e20, 1e21, 1e22 } end, '[100000000000000000000,1e21,1e22]' },
                { function() return { 1e-6, 1e-7, 5e-324 } end, '[0.000001,1e-7,5e-324]' },
                { function() return { 2^53, -0, 1.7976931348623157e308 } end,
                  '[9007199254740992,-0,1.7976931348623157e308]' },
                { function() return { s = "caf\195\169 \240\159\152\128" } end, '{"s":"caf\195\169 \240\159\152\128"}' },
                { function() return { s = string.char(0, 1, 31) } end, '{"s":"\\u0000\\u0001\\u001F"}' },
                { function() return { s = "\t\n\r" .. string.char(8, 12) } end, '{"s":"\\t\\n\\r\\b\\f"}' },
                { function() return { s = '"\\/<>&' .. string.char(127) } end, '{"s":"\\"\\\\/<>&' .. string.char(127) .. '"}' },
                { function() return buffer.fromstring("hello") end, '{"m":null,"t":"buffer","base64":"aGVsbG8="}' },
                { function() return { b = buffer.create(0) } end, '{"b":{"m":null,"t":"buffer","base64":""}}' },
                -- zstd level 1, kept only when strictly shorter: each wanted string is Studio's.
                { function() return buffer.create(18) end, '{"m":null,"t":"buffer","base64":"AAAAAAAAAAAAAAAAAAAAAAAA"}' },
                { function() return buffer.create(19) end, '{"m":null,"t":"buffer","zbase64":"KLUv/SATRQAAEAAAAQAzwAI="}' },
                { function() return buffer.fromstring(string.rep("abc", 6)) end, '{"m":null,"t":"buffer","base64":"YWJjYWJjYWJjYWJjYWJjYWJj"}' },
                { function() return buffer.fromstring(string.rep("abc", 7)) end, '{"m":null,"t":"buffer","zbase64":"KLUv/SAVTQAAGGFiYwEAem4I"}' },
                { function() return buffer.fromstring(string.rep("hello world ", 10)) end,
                  '{"m":null,"t":"buffer","zbase64":"KLUv/SB4nQAAYGhlbGxvIHdvcmxkIAEA6WlJAg=="}' },
            }

            local bad = {}
            for i, case in cases do
                local got = http:JSONEncode(case[1]())
                if got ~= case[2] then
                    table.insert(bad, i .. ": got " .. got .. " wanted " .. case[2])
                end
            end

            print(#bad == 0 and "ok" or table.concat(bad, " | "))
            """));
    }

    [Theory]
    // The messages are the real client's own, word for word, because a script that
    // compares them is the reason any of this is here.
    [InlineData("local t = {} t.self = t return t", "tables cannot be cyclic")]
    [InlineData("return { s = string.char(0xED, 0xA0, 0x80) }", "Can't convert to JSON")]
    [InlineData("return { s = string.char(0xC0, 0x80) }", "Can't convert to JSON")]
    [InlineData("return { [true] = 1 }", "Invalid table key type used")]
    public void JsonEncodeRefusesWhatTheRealEncoderRefuses(string value, string expected)
    {
        Assert.Contains(expected, fixture.Error($$"""
            local function build() {{value}} end
            game:GetService("HttpService"):JSONEncode(build())
            """));
    }

    [Fact]
    public void JsonDecodeReadsTaggedNumbers()
    {
        Assert.Equal("inf -inf nan number", fixture.Single("""
            local http = game:GetService("HttpService")
            local d = http:JSONDecode('{"a":{"m":null,"t":"numeric","v":"inf"},'
                .. '"b":{"m":null,"t":"numeric","v":"-inf"},'
                .. '"c":{"m":null,"t":"numeric","v":"nan","extra":1}}')
            print(d.a, d.b, d.c, typeof(d.c))
            """));
    }

    [Fact]
    public void JsonDecodeReadsBufferNodes()
    {
        // The compressed form is what a protected payload handed JSONDecode. That blob is
        // not ours to commit, so this frame is made here with the same codec.
        const string text = "buffer node, compressed with zstd";
        string zbase64 = Convert.ToBase64String(
            new ZstdSharp.Compressor().Wrap(System.Text.Encoding.ASCII.GetBytes(text)).ToArray());

        Assert.Equal("buffer hello buffer 33 true true", fixture.Single($$$"""
            local http = game:GetService("HttpService")
            local d = http:JSONDecode('{"a":{"m":null,"t":"buffer","base64":"aGVsbG8="},'
                .. '"z":{"m":null,"t":"buffer","zbase64":"{{{zbase64}}}"}}')
            local source = buffer.fromstring(string.char(0, 255, 1, 128))
            local back = http:JSONDecode(http:JSONEncode(source))
            print(typeof(d.a), buffer.tostring(d.a), typeof(d.z), buffer.len(d.z),
                buffer.tostring(d.z) == "{{{text}}}",
                buffer.tostring(back) == buffer.tostring(source))
            """));
    }

    [Fact]
    public void JsonDecodeKeepsAnObjectThatIsNotTagged()
    {
        Assert.Equal("table 1", fixture.Single("""
            local d = game:GetService("HttpService"):JSONDecode('{"x":{"m":1,"t":"numeric","v":"inf"}}')
            print(typeof(d.x), d.x.m)
            """));
    }

    [Theory]
    [InlineData("{not json", "Can't parse JSON")]
    [InlineData("{\"x\":{\"m\":null,\"t\":\"numeric\",\"v\":\"NaN\"}}", "Unknown numeric value")]
    [InlineData("{\"x\":{\"m\":null,\"t\":\"numeric\"}}", "Unknown numeric value")]
    [InlineData("{\"x\":{\"m\":null}}", "Unknown engine type")]
    [InlineData("{\"x\":{\"m\":null,\"t\":\"\",\"v\":\"inf\"}}", "Unknown engine type")]
    [InlineData("{\"x\":{\"m\":null,\"t\":\"buffer\",\"v\":\"AAAA\"}}", "invalid buffer node")]
    [InlineData("{\"x\":{\"m\":null,\"t\":\"buffer\",\"base64\":\"not base64!\"}}", "invalid buffer node")]
    [InlineData("{\"x\":{\"m\":null,\"t\":\"buffer\",\"base64\":5}}", "invalid buffer node")]
    [InlineData("{\"x\":{\"m\":null,\"t\":\"buffer\",\"zbase64\":\"aGVsbG8=\"}}", "invalid buffer node")]
    public void JsonDecodeRejectsMalformedInput(string json, string expected)
    {
        Assert.Contains(expected, fixture.Error(
            $"game:GetService('HttpService'):JSONDecode([[{json}]])"));
    }

    [Fact]
    public void GenerateGuidMatchesRobloxFormat()
    {
        string guid = fixture.Single("print(game:GetService('HttpService'):GenerateGUID())");

        Assert.StartsWith("{", guid);
        Assert.EndsWith("}", guid);
        Assert.True(Guid.TryParse(guid.Trim('{', '}'), out _));
    }

    [Fact]
    public void MaterialOverridesAreStoredPerMaterial()
    {
        // The forty *Name properties behind these are NotScriptable and Roblox's own class
        // description sends a script to these two methods instead, so this pair is the whole
        // scriptable surface. Three anti-tamper suites probe it exactly this way: write
        // twice, read back, and check the second write won. The service was bare before the
        // twenty-ninth round, so the read raised rather than answering.
        Assert.Equal(
            ["", "second", "second", "", "nil"],
            fixture.Output("""
                local service = game:GetService("MaterialService")
                print(service:GetBaseMaterialOverride(Enum.Material.Basalt))
                service:SetBaseMaterialOverride(Enum.Material.SmoothPlastic, "first")
                service:SetBaseMaterialOverride(Enum.Material.SmoothPlastic, "second")
                print(service:GetBaseMaterialOverride(Enum.Material.SmoothPlastic))
                print(service:GetBaseMaterialOverride(Enum.Material.SmoothPlastic))
                print(service:GetBaseMaterialOverride(Enum.Material.Marble))
                print(tostring(service:GetMaterialVariant(Enum.Material.SmoothPlastic, "second")))
                """));
    }

    [Fact]
    public void MaterialOverridesRefuseAnEnumOfTheWrongKind()
    {
        // Each method takes an Enum.Material, and a script passing the wrong enum is making
        // a mistake rather than asking for something unsupported - so this must name the
        // type rather than fall through and store an override under a KeyCode's name.
        Assert.Contains("Enum.Material", fixture.Error("""
            game:GetService("MaterialService"):SetBaseMaterialOverride(Enum.KeyCode.A, "x")
            """));
    }

    [Fact]
    public void GetPlayerByUserIdFindsTheLocalPlayerAndNobodyElse()
    {
        Assert.Equal("true true", fixture.Single("""
            local players = game:GetService("Players")
            local me = players.LocalPlayer
            print(players:GetPlayerByUserId(me.UserId) == me, players:GetPlayerByUserId(me.UserId + 1) == nil)
            """));

        Assert.Contains("Argument 1 missing or nil", fixture.Error("game.Players:GetPlayerByUserId()"));
    }
}
