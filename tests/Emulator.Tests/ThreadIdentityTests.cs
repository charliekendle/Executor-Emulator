using Xunit;

namespace Emulator.Tests;

/// <summary>
/// What a thread's identity lets it reach.
/// </summary>
/// <remarks>
/// The errors are Roblox's own words, read in Studio from a LocalScript, which runs at
/// identity 2. Each test that lowers an identity also shows the same line working at 8, so
/// that none passes because the member never worked at all.
/// </remarks>
public sealed class ThreadIdentityTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void EachRestrictedOperationFailsAsRobloxHasItAndOnlyBelowItsLevel()
    {
        (string Code, string Error)[] refused =
        [
            ("workspace:GetDebugId()", "call 'GetDebugId' (lacking capability Plugin)"),
            ("workspace.GetDebugId()", "call 'GetDebugId' (lacking capability Plugin)"),
            ("game:GetService('Players'):ResetLocalPlayer()", "call 'ResetLocalPlayer' (lacking capability LocalUser)"),
            ("game:GetService('ContentProvider'):GetFailedRequests()", "call 'GetFailedRequests' (lacking capability RobloxScript)"),
            ("game:GetService('VirtualInputManager'):SendMouseMoveEvent(0, 0, game)", "call 'SendMouseMoveEvent' (lacking capability RobloxScript)"),
            ("Instance.new('Path2D'):GetSegmentCount()", "call 'GetSegmentCount' (lacking capability RobloxScript)"),
            ("game:GetService('Players').LocalPlayer:GetGameSessionID()", "call 'GetGameSessionID' (lacking capability RobloxEngine)"),
            ("return workspace.RobloxLocked", "read 'RobloxLocked' (lacking capability Plugin)"),
            ("return workspace.DataCost", "read 'DataCost' (lacking capability LocalUser)"),
            ("return workspace.UniqueId", "read 'UniqueId' (lacking capability RobloxScript)"),
            ("return Instance.new('Script').Source", "read 'Source' (lacking capability PluginOrOpenCloud)"),
            ("workspace:GetPropertyChangedSignal('DataCost')", "read 'DataCost' (lacking capability LocalUser)"),
            ("Instance.new('TextBox').ManualFocusRelease = true", "write 'ManualFocusRelease' (lacking capability RobloxScript)"),
            ("Instance.new('MaterialVariant').BaseMaterial = Enum.Material.Grass", "write 'BaseMaterial' (lacking capability Plugin)"),
            ("game:GetService('HttpService').HttpEnabled = true", "write 'HttpEnabled' (lacking capability LocalUser)"),
            ("Instance.new('MeshPart').MeshId = 'x'", "write 'MeshId' (lacking capability NotAccessible)"),
            ("Instance.new('LocalScript').Source = 'x'", "write 'Source' (lacking capability PluginOrOpenCloud)"),
            ("game:GetService('Players').LocalPlayer.Name = game:GetService('Players').LocalPlayer.Name", "set 'Player's name' (lacking capability WritePlayer)"),
            ("game:GetService('Players').LocalPlayer.UserId = game:GetService('Players').LocalPlayer.UserId", "set 'Player's ID' (lacking capability WritePlayer)"),
            ("Instance.new('Player')", "create 'Player' (lacking capability WritePlayer)"),
            ("Instance.new('StudioCallout')", "create 'StudioCallout' (lacking capability RobloxScript)"),
            ("game:GetService('Players').PlayerChatted:Connect(print)", "connect 'PlayerChatted' (lacking capability LocalUser)"),
            ("game:GetService('ScriptContext').ErrorDetailed:Once(print)", "connect 'ErrorDetailed' (lacking capability RobloxScript)"),
            ("game:GetService('GuiService').SendCoreUiNotification = print", "assign 'SendCoreUiNotification' (lacking capability RobloxScript)"),
        ];

        foreach ((string code, string error) in refused)
        {
            // Not at 8, where the call may still fail for a reason of the emulator's own. The
            // position is luaL_error's, which a client's refusal carries like any engine error.
            Assert.Equal([$"Test:1: The current thread cannot {error}", "nil"], fixture.Output($$"""
                local function try() {{code}} end
                setthreadidentity(2)
                print(select(2, pcall(try)))
                setthreadidentity(8)
                print(string.match(tostring((select(2, pcall(try)))), "lacking capability"))
                """));
        }
    }

    /// <summary>
    /// Reading a restricted method or event is allowed; only using it is not. And what Roblox
    /// does not restrict, or the executor itself added, works at any identity.
    /// </summary>
    [Fact]
    public void WhatIsNotRestrictedStillWorksAtIdentityTwo()
    {
        Assert.Equal(["function RBXScriptSignal", "Grass Plastic", "true", "changed", "function"], fixture.Output("""
            setthreadidentity(2)
            print(typeof(workspace.GetDebugId), typeof(game:GetService("ScriptContext").ErrorDetailed))

            local part = Instance.new("Part", workspace)
            part.Material = Enum.Material.Grass
            print(part.Material.Name, Instance.new("MaterialVariant").BaseMaterial.Name)
            print(workspace:FindFirstChild("Part") == part)

            part:GetPropertyChangedSignal("Transparency"):Connect(function() print("changed") end)
            part.Transparency = 1
            task.wait()
            part:Destroy()
            print(typeof(game.HttpGetAsync))
            """));
    }

    /// <summary>sUNC's own example, and the other ways to the same instance.</summary>
    [Fact]
    public void AnInstanceTheIdentityCannotSeeIsNil()
    {
        const string Look = """
            local held = Instance.new("ObjectValue")
            held.Value = game:GetService("CoreGui")
            local inside = Instance.new("Folder", held.Value)

            local function look()
                local listed = 0
                for _, child in game:GetChildren() do
                    if child.ClassName == "CoreGui" then listed += 1 end
                end
                -- A hole would stop ipairs short of the end.
                local whole, reached = game:GetChildren(), 0
                for _ in ipairs(whole) do reached += 1 end
                print(game:GetService("CoreGui"), game.CoreGui, game:FindFirstChildOfClass("CoreGui"),
                    held.Value, game:GetService("CorePackages"), listed, reached == #whole and reached > 10)
            end
            """;

        Assert.Equal(
            [
                "nil nil nil nil nil 0 true",
                "CoreGui CoreGui CoreGui CoreGui nil 1 true",
                "CoreGui CoreGui CoreGui CoreGui CorePackages 1 true",
            ],
            fixture.Output(Look + """

                for _, identity in {2, 5, 8} do
                    setthreadidentity(identity)
                    look()
                end
                inside:Destroy()
                """));
    }

    /// <summary>
    /// A reference taken while elevated is still a value, but nothing can be done with it.
    /// </summary>
    [Fact]
    public void AHeldReferenceCannotBeUsed()
    {
        string[] uses =
        [
            "return gui.Name", "gui.Enabled = false", "gui:GetChildren()", "gui.GetChildren(gui)", "tostring(gui)",
            "gui.Parent = workspace", "Instance.new('Folder').Parent = gui", "Instance.new('Folder', gui)",
            "workspace:IsDescendantOf(gui)", "Instance.new('ObjectValue').Value = gui", "gui:Destroy()",
        ];

        foreach (string use in uses)
        {
            // luaL_where names the frame that called the refusing function. For tostring that
            // is tostring itself, a C function, so there is no position - in a client as here.
            string position = use.StartsWith("tostring", StringComparison.Ordinal) ? "" : "Test:6: ";

            Assert.Equal(
                [$"{position}The current thread cannot access 'Instance' (lacking capability Plugin)", "Instance true", "HeldGui"],
                fixture.Output($$"""
                    local gui = Instance.new("ScreenGui")
                    gui.Name = "HeldGui"
                    gui.Parent = game:GetService("CoreGui")

                    setthreadidentity(2)
                    print(select(2, pcall(function() {{use}} end)))
                    print(typeof(gui), gui == gui)

                    setthreadidentity(8)
                    print(gui.Name)
                    gui:Destroy()
                    """));
        }
    }

    /// <summary>The capability each identity has, by what each can do.</summary>
    [Fact]
    public void EachIdentityHasItsOwnCapabilities()
    {
        Assert.Equal(
            [
                "1 PL...C", "2 ......", "3 PL.R.C", "4 PL...C", "5 P....C", "6 PL.R.C", "7 PLWREC",
                "8 PLWREC", "9 ..WR..", "10 PL...C", "11 .....C", "12 ......", "13 ..WR..",
            ],
            fixture.Output("""
                local players = game:GetService("Players")
                local name = players.LocalPlayer.Name
                local probes = {
                    {"P", function() return workspace.RobloxLocked end},
                    {"L", function() return workspace.DataCost end},
                    {"W", function() players.LocalPlayer.Name = name end},
                    {"R", function() return workspace.UniqueId end},
                    {"E", function() return players.LocalPlayer.InputLatency end},
                    {"C", function() return Instance.new("Script").Source end},
                }

                for identity = 1, 13 do
                    setthreadidentity(identity)
                    local has = ""
                    for _, probe in probes do
                        local _, err = pcall(probe[2])
                        local lacking = string.find(tostring(err), "lacking capability", 1, true)
                        has ..= if lacking then "." else probe[1]
                    end
                    print(identity, has)
                end
                """));

        foreach (int unknown in new[] { 0, -1, 14, 300 })
            Assert.Contains("is not a thread identity", fixture.Error($"setthreadidentity({unknown})"));
    }

    /// <summary>
    /// An identity is the thread's own: a new thread starts with its creator's, and changing
    /// either afterwards does not reach the other.
    /// </summary>
    [Fact]
    public void AThreadStartsWithItsCreatorsIdentity()
    {
        Assert.Equal(["coroutine 2 5", "spawn 2", "main 8", "defer 2", "event 3 nil", "event 8 CoreGui"], fixture.Output("""
            local event = Instance.new("BindableEvent")
            setthreadidentity(3)
            setthreadidentity(2)
            local thread = coroutine.create(function()
                local before = getthreadidentity()
                setthreadidentity(5)
                coroutine.yield(before, getthreadidentity())
            end)
            task.defer(function() print("defer", getthreadidentity()) end)
            setthreadidentity(8)

            local _, before, after = coroutine.resume(thread)
            print("coroutine", before, after)

            task.spawn(function()
                setthreadidentity(2)
                task.spawn(function() print("spawn", getthreadidentity()) end)
            end)
            print("main", getthreadidentity())
            task.wait()

            -- A handler has the identity its connection was made at, whoever fires it, and an
            -- argument it cannot see arrives as nil.
            setthreadidentity(3)
            event.Event:Connect(function(a, b) print("event", getthreadidentity(), b) end)
            setthreadidentity(8)
            event:Fire(1, game:GetService("CorePackages") and nil)
            event:Destroy()

            local second = Instance.new("BindableEvent")
            second.Event:Connect(function(core) print("event", getthreadidentity(), core) end)
            local core = game:GetService("CoreGui")
            second:Fire(core)
            """));

        // The engine's queued events are pushed by whichever thread is waiting. Its identity
        // must not decide what an elevated handler is given, nor the other way round.
        Assert.Equal(["8 CoreGui", "2 nil"], fixture.Output("""
            local folder = Instance.new("Folder")
            local function watch(identity)
                setthreadidentity(identity)
                folder.AncestryChanged:Connect(function(_, parent) print(getthreadidentity(), parent) end)
            end
            watch(8)
            watch(2)
            setthreadidentity(8)
            folder.Parent = game:GetService("CoreGui")
            setthreadidentity(2)
            task.wait()
            """));
    }

    /// <summary>
    /// checkcaller asks who made the thread, which an identity does not change.
    /// </summary>
    [Fact]
    public void ChangingIdentityLeavesTheThreadTheExecutors()
    {
        Assert.Equal(["true true", "Current identity is 2", "now: 2", "false"], fixture.Output("""
            setthreadidentity(2)
            print(checkcaller(), coroutine.wrap(checkcaller)())
            printidentity()
            printidentity("now:")
            print(isexecutorclosure(printidentity))
            """));
    }

    /// <summary>
    /// A property Roblox binds but restricts is read by a thread that may, from the same
    /// defaults as any other. One with no recorded default still says so.
    /// </summary>
    [Fact]
    public void AnElevatedThreadReadsARestrictedProperty()
    {
        Assert.Equal(["true", "false"], fixture.Output("""
            print(game:GetService("DataStoreService").AutomaticRetry)
            print(game:GetService("AssetService").AllowInsertFreeAssets)
            """));

        Assert.Contains("is not implemented", fixture.Error("return workspace.DataCost"));
        Assert.Contains("is not implemented", fixture.Error("return workspace.UniqueId"));
    }
}
