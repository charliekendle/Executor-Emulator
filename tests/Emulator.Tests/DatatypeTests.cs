using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The datatypes that were absent globals: the parameter holders, curve keys, SharedTable,
/// Content and the small value types. DateTime has its own file.
/// </summary>
/// <remarks>
/// Expected values come from Roblox's datatype pages - its defaults, its worked examples
/// and its stated errors. Where a page is silent the decision is in the prelude's comments.
/// </remarks>
public sealed class DatatypeTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Theory]
    [InlineData("RaycastParams", "RaycastParams.new()")]
    [InlineData("OverlapParams", "OverlapParams.new()")]
    [InlineData("CatalogSearchParams", "CatalogSearchParams.new()")]
    [InlineData("FloatCurveKey", "FloatCurveKey.new(0, 1)")]
    [InlineData("RotationCurveKey", "RotationCurveKey.new(0, CFrame.new())")]
    [InlineData("ValueCurveKey", "ValueCurveKey.new(0, 'x')")]
    [InlineData("SharedTable", "SharedTable.new()")]
    [InlineData("InstanceHandle", "InstanceHandle.new(nil)")]
    [InlineData("SecurityCapabilities", "SecurityCapabilities.new()")]
    [InlineData("Content", "Content.none")]
    [InlineData("PathWaypoint", "PathWaypoint.new()")]
    [InlineData("DockWidgetPluginGuiInfo", "DockWidgetPluginGuiInfo.new()")]
    [InlineData("Vector2int16", "Vector2int16.new()")]
    [InlineData("Region3int16", "Region3int16.new()")]
    [InlineData("DateTime", "DateTime.now()")]
    public void TypeofNamesItAndTheReadIsNotReported(string name, string expression)
    {
        Assert.Equal(name, fixture.Single($"print(typeof({expression}))"));
        Assert.DoesNotContain(fixture.Diagnostics, e => e.Text.Contains("does not define"));
    }

    [Fact]
    public void TheConstructorsAreNotTheExecutorsOwn()
    {
        Assert.Equal("false false false", fixture.Single("""
            print(isexecutorclosure(RaycastParams.new), isexecutorclosure(DateTime.now), isexecutorclosure(SharedTable.new))
            """));
    }

    // ------------------------------------------------------------ query params

    [Fact]
    public void RaycastParamsStartsAtTheDocumentedDefaults()
    {
        Assert.Equal("Enum.RaycastFilterType.Exclude 0 false Default false false 0 0 nil nil", fixture.Single("""
            local p = RaycastParams.new()
            print(p.FilterType, #p.FilterDescendantsInstances, p.IgnoreWater, p.CollisionGroup,
                p.RespectCanCollide, p.BruteForceAllSlow, p.Margin, p.SizeGradient,
                p.IncludeInstances, p.ExcludeInstances)
            """));
    }

    [Fact]
    public void QueryParamsKeepWhatIsAssigned()
    {
        Assert.Equal("true true Include true Players", fixture.Single("""
            local p = RaycastParams.new()
            p.FilterDescendantsInstances = { workspace }
            p.FilterType = Enum.RaycastFilterType.Include
            p.IgnoreWater = true
            p.CollisionGroup = "Players"
            p.IncludeInstances = {}
            print(p.FilterDescendantsInstances[1] == workspace, p.IncludeInstances ~= nil,
                p.FilterType.Name, p.IgnoreWater, p.CollisionGroup)
            """));
    }

    [Fact]
    public void TheFilterArrayIsACopyAndAddToFilterIsHowItGrows()
    {
        Assert.Equal("1 1 4", fixture.Single("""
            local source = { workspace }
            local p = OverlapParams.new()
            p.FilterDescendantsInstances = source

            table.insert(source, game)
            local afterSource = #p.FilterDescendantsInstances

            table.insert(p.FilterDescendantsInstances, game)
            local afterRead = #p.FilterDescendantsInstances

            p:AddToFilter(game)
            p:AddToFilter({ Instance.new("Part"), Instance.new("Part") })
            print(afterSource, afterRead, #p.FilterDescendantsInstances)
            """));
    }

    [Fact]
    public void ToleranceIsClampedToItsDocumentedRange()
    {
        Assert.Equal("0.05 0", fixture.Single("""
            local p = OverlapParams.new()
            p.Tolerance = 3
            local high = p.Tolerance
            p.Tolerance = -1
            print(high, p.Tolerance)
            """));
    }

    [Theory]
    [InlineData("RaycastParams.new().Nope = 1", "Nope is not a valid member of RaycastParams")]
    [InlineData("print(RaycastParams.new().Nope)", "Nope is not a valid member of RaycastParams")]
    [InlineData("RaycastParams.new().IgnoreWater = 1", "boolean expected, got number")]
    [InlineData("RaycastParams.new().FilterType = Enum.KeyCode.A", "Enum.RaycastFilterType item expected")]
    [InlineData("RaycastParams.new().FilterDescendantsInstances = { 'Part' }", "element 1 is a string")]
    [InlineData("RaycastParams.new().Margin = -1", "at least 0 expected")]
    [InlineData("RaycastParams.new().SizeGradient = math.huge", "at least -1 expected")]
    [InlineData("RaycastParams.new():AddToFilter(5)", "array of Instances expected")]
    public void QueryParamsRejectWhatTheyCannotHold(string source, string expected)
    {
        string error = fixture.Error(source);
        Assert.Contains(expected, error);

        // Blamed on the script's own line, not on the prelude's.
        Assert.DoesNotContain("RobloxPrelude", error);
    }

    [Theory]
    [InlineData("workspace:Raycast(Vector3.new(), Vector3.new(0, -10, 0), RaycastParams.new())")]
    [InlineData("workspace:GetPartBoundsInRadius(Vector3.new(), 5, OverlapParams.new())")]
    [InlineData("Instance.new('WorldModel'):Raycast(Vector3.new(), Vector3.new())")]
    public void TheQueryItselfRefusesForWantOfGeometry(string source)
    {
        // It read as "Raycast is not a valid member of Workspace", which is a typo's error
        // on a member that is plainly real.
        Assert.Contains("no geometry or physics", fixture.Error(source));
    }

    // --------------------------------------------------------- catalog search

    [Fact]
    public void CatalogSearchParamsStartsAtTheDocumentedDefaults()
    {
        Assert.Equal("[] 0 2147483647 Relevance AllTime None All 0 0 false [] All 0 30", fixture.Single("""
            local p = CatalogSearchParams.new()
            print("[" .. p.SearchKeyword .. "]", p.MinPrice, p.MaxPrice, p.SortType.Name,
                p.SortAggregation.Name, p.CategoryFilter.Name, p.SalesTypeFilter.Name,
                #p.BundleTypes, #p.AssetTypes, p.IncludeOffSale, "[" .. p.CreatorName .. "]",
                p.CreatorType.Name, p.CreatorId, p.Limit)
            """));
    }

    [Fact]
    public void ItsTypeArraysReadBackReadOnly()
    {
        Assert.Equal("2 true false 2", fixture.Single("""
            local p = CatalogSearchParams.new()
            p.BundleTypes = { Enum.BundleType.Animations, Enum.BundleType.BodyParts }
            local types = p.BundleTypes
            print(#types, table.isfrozen(types), (pcall(table.insert, types, Enum.BundleType.Shoes)), #p.BundleTypes)
            """));
    }

    // -------------------------------------------------------------- curve keys

    [Fact]
    public void CurveKeysDefaultAsDocumented()
    {
        Assert.Equal("Cubic Cubic Constant nil nil", fixture.Single("""
            local f = FloatCurveKey.new(1, 2)
            print(f.Interpolation.Name, RotationCurveKey.new(0, CFrame.new()).Interpolation.Name,
                ValueCurveKey.new(0, "x").Interpolation.Name, f.LeftTangent, f.RightTangent)
            """));
    }

    [Fact]
    public void LeavingCubicClearsOnlyTheRightTangent()
    {
        Assert.Equal("3 4 | 3 nil", fixture.Single("""
            local k = FloatCurveKey.new(0, 1)
            k.LeftTangent = 3
            k.RightTangent = 4
            local before = k.LeftTangent .. " " .. k.RightTangent
            k.Interpolation = Enum.KeyInterpolationMode.Linear
            print(before .. " | " .. k.LeftTangent .. " " .. tostring(k.RightTangent))
            """));
    }

    [Fact]
    public void ARightTangentOnANonCubicKeyRaises()
    {
        Assert.Contains("only a key with Cubic interpolation", fixture.Error("""
            FloatCurveKey.new(0, 1, Enum.KeyInterpolationMode.Linear).RightTangent = 1
            """));
    }

    // ------------------------------------------------------------- SharedTable

    [Fact]
    public void SharedTableConvertsNestedTables()
    {
        Assert.Equal("1 2 a c SharedTable userdata", fixture.Single("""
            local t = { x = 1, y = 2, z = { "a", "b", "c" } }
            local st = SharedTable.new(t)
            print(st.x, st.y, st.z[1], st.z[3], typeof(st.z), type(st))
            """));
    }

    [Fact]
    public void ATableShapedLikeAValueTypeIsStillConverted()
    {
        // typeof answers "Vector2" for a bare {X, Y}, so a check through it would store the
        // Luau table itself.
        Assert.Equal("SharedTable 1", fixture.Single("""
            local st = SharedTable.new({ point = { X = 1, Y = 2 } })
            print(typeof(st.point), st.point.X)
            """));
    }

    [Fact]
    public void SizeFollowsRemovalAndClear()
    {
        Assert.Equal("3 2 0", fixture.Single("""
            local st = SharedTable.new({ "a", "b", "c" })
            local full = SharedTable.size(st)
            st[2] = nil
            local fewer = SharedTable.size(st)
            SharedTable.clear(st)
            print(full, fewer, SharedTable.size(st))
            """));
    }

    [Fact]
    public void IteratingSurvivesTheBodyRemovingElements()
    {
        Assert.Equal("6 0", fixture.Single("""
            local st = SharedTable.new({ 1, 2, 3 })
            local sum = 0
            for key, value in st do
                sum += value
                st[key] = nil
            end
            print(sum, SharedTable.size(st))
            """));
    }

    [Fact]
    public void AShallowCloneSharesNestedTablesAndADeepOneDoesNot()
    {
        Assert.Equal("true false changed original", fixture.Single("""
            local st = SharedTable.new({ inner = { value = "original" } })
            local shallow = SharedTable.clone(st)
            local deep = SharedTable.clone(st, true)
            local shared, separate = shallow.inner == st.inner, deep.inner == st.inner
            st.inner.value = "changed"
            print(shared, separate, shallow.inner.value, deep.inner.value)
            """));
    }

    [Fact]
    public void ADeepCloneOfACyclicTableKeepsTheCycle()
    {
        Assert.Equal("true false", fixture.Single("""
            local st = SharedTable.new()
            st.self = st
            local copy = SharedTable.clone(st, true)
            print(copy.self == copy, copy == st)
            """));
    }

    [Fact]
    public void FreezingAppliesToTheCloneAndDeepFreezesTheNested()
    {
        Assert.Equal("false true true false", fixture.Single("""
            local st = SharedTable.new({ inner = {} })
            local frozen = SharedTable.cloneAndFreeze(st, true)
            print(SharedTable.isFrozen(st), SharedTable.isFrozen(frozen), SharedTable.isFrozen(frozen.inner),
                SharedTable.isFrozen(SharedTable.clone(frozen)))
            """));
    }

    [Fact]
    public void IncrementAnswersTheOldValueAndUpdateStoresTheNew()
    {
        Assert.Equal("1 3 30", fixture.Single("""
            local st = SharedTable.new({ x = 1 })
            local old = SharedTable.increment(st, "x", 2)
            local between = st.x
            SharedTable.update(st, "x", function(v) return v * 10 end)
            print(old, between, st.x)
            """));
    }

    [Theory]
    [InlineData("SharedTable.cloneAndFreeze(SharedTable.new({ 1 }))[1] = 2", "frozen SharedTable")]
    [InlineData("SharedTable.clear(SharedTable.cloneAndFreeze(SharedTable.new()))", "frozen SharedTable")]
    [InlineData("SharedTable.increment(SharedTable.cloneAndFreeze(SharedTable.new({ 1 })), 1, 1)", "frozen SharedTable")]
    [InlineData("SharedTable.update(SharedTable.cloneAndFreeze(SharedTable.new({ 1 })), 1, function() end)", "frozen SharedTable")]
    [InlineData("SharedTable.increment(SharedTable.new(), 'x', 1)", "must be a number, got nil")]
    [InlineData("SharedTable.new({ [-1] = 1 })", "nonnegative integer")]
    [InlineData("SharedTable.new()[1.5] = 1", "nonnegative integer")]
    [InlineData("SharedTable.new({ f = print })", "cannot hold a value of type function")]
    [InlineData("SharedTable.new({ workspace })", "cannot hold a value of type Instance")]
    [InlineData("local t = {} t.t = t SharedTable.new(t)", "contains itself")]
    [InlineData("SharedTable.size({})", "SharedTable expected, got table")]
    public void SharedTableRejectsWhatRobloxDoes(string source, string expected)
    {
        string error = fixture.Error(source);
        Assert.Contains(expected, error);
        Assert.DoesNotContain("RobloxPrelude", error);
    }

    // ---------------------------------------------------------- InstanceHandle

    [Fact]
    public void HandlesAreEqualByTarget()
    {
        Assert.Equal("true false true Target Target nil", fixture.Single("""
            local one, two = Instance.new("Part"), Instance.new("Part")
            one.Name = "Target"
            local a, b, c = InstanceHandle.new(one), InstanceHandle.new(one), InstanceHandle.new(two)
            print(a == b, a == c, InstanceHandle.new(nil) == InstanceHandle.new(nil),
                a:Get().Name, a:Wait(1).Name, InstanceHandle.new(nil):Wait())
            """));
    }

    [Theory]
    [InlineData("InstanceHandle.new(5)")]
    [InlineData("InstanceHandle.new(nil):Wait(0)")]
    [InlineData("InstanceHandle.new(nil):Wait('1')")]
    public void HandlesRejectABadTargetOrTimeout(string source) =>
        Assert.Contains("InstanceHandle", fixture.Error(source));

    // ---------------------------------------------------- SecurityCapabilities

    [Fact]
    public void CapabilitySetsAreImmutableValues()
    {
        Assert.Equal("false true true false true", fixture.Single("""
            local C = Enum.SecurityCapability
            local basic = SecurityCapabilities.new(C.Basic)
            local more = basic:Add(C.Audio, C.Basic)
            print(basic:Contains(C.Audio), more:Contains(C.Audio, C.Basic), more:Contains(basic),
                basic:Contains(more), more:Remove(C.Audio) == basic)
            """));
    }

    // ----------------------------------------------------------------- Content

    [Fact]
    public void ContentCarriesTheMemberItsSourceTypeNames()
    {
        Assert.Equal("Uri rbxassetid://123 nil | Object nil true | None nil nil", fixture.Single("""
            local uri, object, none = Content.fromAssetId(123), Content.fromObject(workspace), Content.none
            print(uri.SourceType.Name, uri.Uri, uri.Object, "|",
                object.SourceType.Name, object.Uri, object.Object == workspace, "|",
                none.SourceType.Name, none.Uri, none.Object)
            """));
    }

    [Fact]
    public void AnEmptyUriAndAZeroIdAreContentNone()
    {
        Assert.Equal("true true true", fixture.Single("""
            print(Content.fromUri("") == Content.none, Content.fromAssetId(0) == Content.none,
                Content.fromUri("a") == Content.fromUri("a"))
            """));
    }

    [Theory]
    [InlineData("Content.fromAssetId(math.huge)")]
    [InlineData("Content.fromAssetId(0/0)")]
    [InlineData("Content.fromObject(nil)")]
    [InlineData("Content.none.Uri = 'x'")]
    public void ContentRaisesAsDocumented(string source) =>
        Assert.Contains("Content", fixture.Error(source));

    [Fact]
    public void AContentPropertyDefaultIsAContent()
    {
        // The Content default was pushed as a string while there was no Content to push.
        Assert.Equal("Content None", fixture.Single("""
            local animation = Instance.new("Animation")
            print(typeof(animation.AnimationContent), animation.AnimationContent.SourceType.Name)
            """));
    }

    // ------------------------------------------------------------------ refusals

    [Theory]
    [InlineData("User.fromId(1)", "does not publish where that range ends")]
    [InlineData("User.fromString('x')", "its format is not published")]
    [InlineData("SecurityCapabilities.fromCurrent()", "no capability sandbox")]
    public void WhatCannotBeAnsweredRefusesWithItsReason(string source, string reason) =>
        Assert.Contains(reason, fixture.Error(source));

    // -------------------------------------------------------- small value types

    [Fact]
    public void PathWaypointDefaultsAndKeepsItsArguments()
    {
        Assert.Equal("0, 0, 0 Walk [] | 1, 2, 3 Jump Door true", fixture.Single("""
            local d = PathWaypoint.new()
            local w = PathWaypoint.new(Vector3.new(1, 2, 3), Enum.PathWaypointAction.Jump, "Door")
            print(d.Position, d.Action.Name, "[" .. d.Label .. "]", "|", w.Position, w.Action.Name, w.Label,
                w == PathWaypoint.new(Vector3.new(1, 2, 3), Enum.PathWaypointAction.Jump, "Door"))
            """));
    }

    [Fact]
    public void DockWidgetArgumentsLandInDocumentedOrder()
    {
        Assert.Equal("true false 200 300 150 100", fixture.Single("""
            local i = DockWidgetPluginGuiInfo.new(Enum.InitialDockState.Float, true, false, 200, 300, 150, 100)
            print(i.InitialEnabled, i.InitialEnabledShouldOverrideRestore, i.FloatingXSize, i.FloatingYSize,
                i.MinWidth, i.MinHeight)
            """));
    }

    [Fact]
    public void Vector2int16RoundsDownAndOverflows()
    {
        Assert.Equal("1, -2 -32768, 32767", fixture.Single("""
            print(Vector2int16.new(1.9, -1.1), Vector2int16.new(32768, -32769))
            """));
    }

    [Fact]
    public void Vector2int16DividesDownByAVectorAndTowardZeroByANumber()
    {
        Assert.Equal("-4, 3 | -3, 3 | -14, 14 | -14, 14", fixture.Single("""
            local v = Vector2int16.new(-7, 7)
            print(v / Vector2int16.new(2, 2), "|", v / 2, "|", v * 2, "|", 2 * v)
            """));
    }

    [Fact]
    public void Vector3int16RoundsDownAndOverflows()
    {
        Assert.Equal("1, -2, 0 -32768, 32767, 0", fixture.Single("""
            print(Vector3int16.new(1.9, -1.1), Vector3int16.new(32767, -32768) + Vector3int16.new(1, -1))
            """));
    }

    [Fact]
    public void Vector3int16DividesDownByAVectorAndTowardZeroByANumber()
    {
        Assert.Equal("-4, 3, 4 | -3, 3, 4 | -14, 14, 16 | -14, 14, 16", fixture.Single("""
            local v = Vector3int16.new(-7, 7, 8)
            print(v / Vector3int16.new(2, 2, 2), "|", v / 2, "|", v * 2, "|", 2 * v)
            """));
    }

    [Fact]
    public void Region3int16HoldsItsBounds()
    {
        Assert.Equal("4, 4, 7 0, 0, 0", fixture.Single("""
            local r = Region3int16.new(Vector3int16.new(0, 0, -3), Vector3int16.new(4, 4, 4))
            print(r.Max - r.Min, Region3int16.new().Min)
            """));
    }
}
