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

    [Fact]
    public void ScriptsCanGateOnPlaceId()
    {
        // The pattern this feature exists for.
        fixture.Identity.PlaceId = 606849621;

        Assert.Equal("supported place", fixture.Single("""
            local supported = { [606849621] = true, [920587237] = true }
            print(supported[game.PlaceId] and "supported place" or "unsupported place")
            """));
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

    [Fact]
    public void CommonServicesExist()
    {
        Assert.Equal("ok", fixture.Single("""
            for _, name in ipairs({
                "Players","ReplicatedStorage","Workspace","Lighting","RunService",
                "HttpService","UserInputService","TweenService","CoreGui","StarterGui",
            }) do
                assert(game:GetService(name), name .. " is missing")
            end
            print("ok")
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

        // A wired service still distinguishes a typo from an unimplemented member.
        Assert.Contains(
            "not a valid member of HttpService",
            fixture.Error("game:GetService('HttpService'):NoSuchMethod()"));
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
    /// <c>TestService</c> exists because executor test suites ask for it before running.
    /// </summary>
    [Fact]
    public void TestServiceResolvesAndIsAnInstance()
    {
        Assert.Equal("TestService true", fixture.Single("""
            local ts = game:GetService("TestService")
            print(ts.ClassName, ts:IsA("Instance"))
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

    [Fact]
    public void InstanceIdentityIsStable()
    {
        // The same instance must be the same Luau value, or table keys and == break.
        Assert.Equal("true true", fixture.Single("""
            local p = Instance.new("Part")
            p.Parent = workspace
            local t = {}
            t[p] = "stored"
            print(workspace:FindFirstChild(p.Name) == p, t[workspace:FindFirstChild(p.Name)] == "stored")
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
    /// The hierarchy is Roblox's, so intermediate classes the hand-written table skipped
    /// are now there. It recorded <c>Workspace</c> as a child of <c>Model</c>, where
    /// Roblox has <c>Workspace -> WorldRoot -> Model</c>: <c>IsA("Model")</c> was already
    /// right, <c>IsA("WorldRoot")</c> was wrong.
    /// </summary>
    [Fact]
    public void IsAKnowsTheIntermediateClassesTheOldTableSkipped()
    {
        Assert.Equal("true true true true", fixture.Single("""
            print(workspace:IsA("WorldRoot"), workspace:IsA("Model"),
                  Instance.new("Camera"):IsA("PVInstance"),
                  Instance.new("LocalScript"):IsA("Script"))
            """));
    }

    /// <summary>
    /// A class Roblox does not define has no ancestry, so <c>IsA</c> matches its own name
    /// and nothing else. <c>Instance.new</c> still accepts such a class.
    /// </summary>
    [Fact]
    public void IsAOnAClassRobloxDoesNotDefineMatchesOnlyItself()
    {
        Assert.Equal("true false", fixture.Single("""
            local made_up = Instance.new("NotARobloxClass")
            print(made_up:IsA("NotARobloxClass"), made_up:IsA("Instance"))
            """));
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
    /// Reassigning a value-type property does not accumulate registry references.
    /// </summary>
    /// <remarks>
    /// A Vector3 is a Luau table from the prelude with no managed representation, so a
    /// property holding one holds a registry reference instead. Each write takes one and
    /// nothing else ever gave it back, so a loop reassigning a property grew the registry
    /// for the life of the VM. The count is read through <c>getreg</c>, which is the only
    /// script-visible view of it; a released reference leaves its slot on the free list to
    /// be reused, so a correct implementation stays flat rather than falling.
    /// </remarks>
    [Fact]
    public void ReassigningAValueTypePropertyDoesNotGrowTheRegistry()
    {
        Assert.Equal("0", fixture.Single("""
            local function registrySize()
                local count = 0
                for _ in pairs(getreg()) do count += 1 end
                return count
            end

            -- The first write is outside the measurement: it is the one that legitimately
            -- adds a reference, and what is being tested is the fifty after it.
            local part = Instance.new("Part")
            part.Size = Vector3.new(1, 1, 1)

            local before = registrySize()

            for i = 1, 50 do
                part.Size = Vector3.new(i, i, i)
            end

            print(registrySize() - before)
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
    public void DisconnectStopsDelivery()
    {
        Assert.Empty(fixture.Output("""
            local p = Instance.new("Part")
            local conn = p.Changed:Connect(function() print("should not fire") end)
            conn:Disconnect()
            p.Transparency = 1
            """));
    }

    [Fact]
    public void WaitOnASignalFailsLoudlyRatherThanHanging()
    {
        string error = fixture.Error("Instance.new('Part').Touched:Wait()");

        Assert.Contains("yield forever", error);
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
    public void GetNilInstancesIsOnlyTheUnparentedOnes()
    {
        Assert.Equal("true false", fixture.Single("""
            local orphan = Instance.new("Part")

            local foundOrphan = false
            local foundWorkspace = false

            for _, instance in getnilinstances() do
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
    public void CFrameTransformsPoints()
    {
        Assert.Equal("11, 20, 30", fixture.Single("""
            print(tostring(CFrame.new(10, 20, 30) * Vector3.new(1, 0, 0)))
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
        Assert.Equal("1, 0.501961, 0 FF8000", fixture.Single("""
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
    public void UDim2Construction()
    {
        Assert.Equal("0.5, 10, 0.25, -5", fixture.Single("print(tostring(UDim2.new(0.5, 10, 0.25, -5)))"));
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
    public void TypeofNamesASequenceKeypoint()
    {
        Assert.Equal("NumberSequenceKeypoint ColorSequenceKeypoint", fixture.Single("""
            print(typeof(NumberSequenceKeypoint.new(0, 1)),
                  typeof(ColorSequenceKeypoint.new(0, Color3.new())))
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
        Assert.Equal("E KeyCode Enum.KeyCode.E", fixture.Single("""
            local k = Enum.KeyCode.E
            print(k.Name, k.EnumType, tostring(k))
            """));
    }

    [Fact]
    public void EnumItemsAreIdenticalAcrossLookups()
    {
        Assert.Equal("true", fixture.Single("print(Enum.KeyCode.Space == Enum.KeyCode.Space)"));
    }

    [Fact]
    public void GetEnumItemsEnumerates()
    {
        Assert.Equal("true", fixture.Single("print(#Enum.UserInputState:GetEnumItems() == 5)"));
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

    /// <summary>An enum the hand-written table omitted entirely.</summary>
    [Fact]
    public void EnumsAbsentFromTheOldTableArePresent()
    {
        Assert.Equal("Symmetric Brick Plate Custom", fixture.Single("""
            local names = {}
            for _, item in ipairs(Enum.FormFactor:GetEnumItems()) do
                table.insert(names, item.Name)
            end
            print(table.concat(names, " "))
            """));
    }

    /// <summary>
    /// A whole enum, not the subset someone catalogued: KeyCode has 292 items and F13
    /// is one of them, where the hand-written table stopped at 96 and raised on F13.
    /// </summary>
    [Fact]
    public void AnEnumCarriesEveryItemRobloxDefines()
    {
        Assert.Equal("292 294", fixture.Single("""
            print(#Enum.KeyCode:GetEnumItems(), Enum.KeyCode.F13.Value)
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

    [Fact]
    public void EveryEnumInTheDatabaseIsInstalled()
    {
        Assert.Equal(682, RobloxReflection.Enums.Count);
        Assert.Equal(RobloxReflection.Enums.Count, int.Parse(fixture.Single("""
            local count = 0
            for _ in pairs(Enum) do count = count + 1 end
            print(count)
            """)));
    }

    // ----------------------------------------------------------------- JSON

    [Fact]
    public void JsonRoundTrips()
    {
        Assert.Equal("1 two true 3", fixture.Single("""
            local http = game:GetService("HttpService")
            local encoded = http:JSONEncode({ a = 1, b = "two", c = true, d = {1,2,3} })
            local back = http:JSONDecode(encoded)
            print(back.a, back.b, back.c, #back.d)
            """));
    }

    [Fact]
    public void JsonEncodesArraysAsArrays()
    {
        Assert.Equal("[1,2,3]", fixture.Single("""
            print(game:GetService("HttpService"):JSONEncode({1, 2, 3}))
            """));
    }

    [Fact]
    public void JsonDecodeRejectsMalformedInput()
    {
        Assert.Contains("JSONDecode",
            fixture.Error("game:GetService('HttpService'):JSONDecode('{not json')"));
    }

    [Fact]
    public void GenerateGuidMatchesRobloxFormat()
    {
        string guid = fixture.Single("print(game:GetService('HttpService'):GenerateGUID())");

        Assert.StartsWith("{", guid);
        Assert.EndsWith("}", guid);
        Assert.True(Guid.TryParse(guid.Trim('{', '}'), out _));
    }
}
