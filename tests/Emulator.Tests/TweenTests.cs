using Xunit;

namespace Emulator.Tests;

/// <summary>
/// TweenService, TweenInfo and the Tween objects.
/// </summary>
/// <remarks>
/// These are real-time tests: a tween advances with the clock, so the durations here are
/// short and the midway assertions are bands rather than exact values. The alternative -
/// a fake clock - would mean the tests exercised something other than what a script does.
/// Each duration is small enough that the whole file adds about a second.
/// </remarks>
public sealed class TweenTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // ------------------------------------------------------------ TweenInfo

    [Fact]
    public void TweenInfoCarriesRobloxsOwnDefaults()
    {
        // 1 second, Quad, Out, no repeats, no reverse, no delay.
        Assert.Equal("1 Quad Out 0 false 0", fixture.Single("""
            local info = TweenInfo.new()
            print(info.Time, info.EasingStyle.Name, info.EasingDirection.Name,
                  info.RepeatCount, info.Reverses, info.DelayTime)
            """));
    }

    [Fact]
    public void TweenInfoKeepsWhatItIsGiven()
    {
        Assert.Equal("0.25 Bounce InOut -1 true 0.5", fixture.Single("""
            local info = TweenInfo.new(0.25, Enum.EasingStyle.Bounce,
                                       Enum.EasingDirection.InOut, -1, true, 0.5)
            print(info.Time, info.EasingStyle.Name, info.EasingDirection.Name,
                  info.RepeatCount, info.Reverses, info.DelayTime)
            """));
    }

    [Fact]
    public void TweenInfoRefusesTheStylesRobloxRefuses()
    {
        // Neither is defined by alpha alone, and Roblox raises for both.
        Assert.Contains("Bezier", fixture.Error("TweenInfo.new(1, Enum.EasingStyle.Bezier)"));
        Assert.Contains("Spring", fixture.Error("TweenInfo.new(1, Enum.EasingStyle.Spring)"));
    }

    [Fact]
    public void TweenInfoIsImmutable()
    {
        // Luau's own words for a frozen table, which is what Roblox's "cannot be written
        // to after its creation" amounts to here.
        Assert.Contains("readonly", fixture.Error("""
            local info = TweenInfo.new(1)
            info.Time = 5
            """));
    }

    // ------------------------------------------------------------- GetValue

    [Fact]
    public void GetValueMatchesTheStandardCurves()
    {
        Assert.Equal("0.5 0.25 0.75 0.5", fixture.Single("""
            local ts = game:GetService("TweenService")
            print(ts:GetValue(0.5, Enum.EasingStyle.Linear, Enum.EasingDirection.Out),
                  ts:GetValue(0.5, Enum.EasingStyle.Quad, Enum.EasingDirection.In),
                  ts:GetValue(0.5, Enum.EasingStyle.Quad, Enum.EasingDirection.Out),
                  ts:GetValue(0.5, Enum.EasingStyle.Quad, Enum.EasingDirection.InOut))
            """));
    }

    [Fact]
    public void EveryCurveRunsFromZeroToOne()
    {
        // The property that makes a curve usable at all: whatever it does in between, it
        // starts at the start value and arrives at the goal.
        Assert.Equal("true", fixture.Single("""
            local ts = game:GetService("TweenService")
            local ok = true

            for _, style in ipairs(Enum.EasingStyle:GetEnumItems()) do
                if style.Name ~= "Bezier" and style.Name ~= "Spring" then
                    for _, direction in ipairs(Enum.EasingDirection:GetEnumItems()) do
                        local first = ts:GetValue(0, style, direction)
                        local last = ts:GetValue(1, style, direction)

                        if math.abs(first) > 1e-6 or math.abs(last - 1) > 1e-6 then
                            ok = false
                            print("bad", style.Name, direction.Name, first, last)
                        end
                    end
                end
            end

            print(ok)
            """));
    }

    [Fact]
    public void GetValueClampsAlpha()
    {
        Assert.Equal("0 1", fixture.Single("""
            local ts = game:GetService("TweenService")
            print(ts:GetValue(-3, Enum.EasingStyle.Linear, Enum.EasingDirection.Out),
                  ts:GetValue(7, Enum.EasingStyle.Linear, Enum.EasingDirection.Out))
            """));
    }

    [Fact]
    public void GetValueRefusesTheStylesItCannotEvaluate()
    {
        Assert.Contains("Bezier", fixture.Error(
            "game:GetService('TweenService'):GetValue(0.5, Enum.EasingStyle.Bezier, Enum.EasingDirection.Out)"));
    }

    // ---------------------------------------------------------------- state

    [Fact]
    public void ANewTweenIsInBeginAndKnowsItsInstance()
    {
        Assert.Equal("Begin true true", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(1), { Transparency = 1 })

            print(tween.PlaybackState.Name, tween.Instance == part, tween.TweenInfo.Time == 1)
            """));
    }

    [Fact]
    public void ATweenReachesItsGoalAndReportsCompleted()
    {
        Assert.Equal("Playing 1 Completed Completed", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.1, Enum.EasingStyle.Linear), { Transparency = 1 })

            local reported
            tween.Completed:Connect(function(state) reported = state.Name end)

            tween:Play()
            local playing = tween.PlaybackState.Name

            task.wait(0.25)

            print(playing, part.Transparency, tween.PlaybackState.Name, reported)
            """));
    }

    [Fact]
    public void PauseHoldsProgressAndPlayingAgainResumesIt()
    {
        Assert.Equal("Paused true true", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.3, Enum.EasingStyle.Linear), { Transparency = 1 })

            tween:Play()
            task.wait(0.1)
            tween:Pause()

            local paused = tween.PlaybackState.Name
            local heldAt = part.Transparency

            task.wait(0.1)
            local stillHeld = part.Transparency == heldAt

            tween:Play()
            task.wait(0.05)

            print(paused, stillHeld, part.Transparency > heldAt)
            """));
    }

    [Fact]
    public void CancelStopsTheTweenAndLeavesThePropertyWhereItWas()
    {
        // Roblox does not revert a cancelled tween's properties, and reports Cancelled
        // through Completed - which is the only way a script finds out.
        Assert.Equal("Cancelled Cancelled true true", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.4, Enum.EasingStyle.Linear), { Transparency = 1 })

            local reported
            tween.Completed:Connect(function(state) reported = state.Name end)

            tween:Play()
            task.wait(0.1)
            tween:Cancel()

            local stoppedAt = part.Transparency
            task.wait(0.1)

            print(tween.PlaybackState.Name, reported, stoppedAt > 0, part.Transparency == stoppedAt)
            """));
    }

    [Fact]
    public void ASecondTweenOnTheSamePropertyCancelsTheFirst()
    {
        // Documented: "the initial tween will be cancelled and overwritten by the most
        // recent tween", and Completed fires with Cancelled as the second one plays.
        Assert.Equal("Cancelled Cancelled Playing", fixture.Single("""
            local ts = game:GetService("TweenService")
            local part = Instance.new("Part")
            part.Transparency = 0

            local first = ts:Create(part, TweenInfo.new(1), { Transparency = 1 })
            local second = ts:Create(part, TweenInfo.new(1), { Transparency = 0.5 })

            local reported
            first.Completed:Connect(function(state) reported = state.Name end)

            first:Play()
            second:Play()

            task.wait(0.05)

            print(first.PlaybackState.Name, reported, second.PlaybackState.Name)
            second:Cancel()
            """));
    }

    [Fact]
    public void ATweenOnAnotherPropertyOrInstanceRunsAlongside()
    {
        Assert.Equal("Playing Playing Playing", fixture.Single("""
            local ts = game:GetService("TweenService")
            local part = Instance.new("Part")
            part.Transparency = 0
            part.Reflectance = 0

            local a = ts:Create(part, TweenInfo.new(1), { Transparency = 1 })
            local b = ts:Create(part, TweenInfo.new(1), { Reflectance = 1 })
            local elsewhere = ts:Create(Instance.new("Part"), TweenInfo.new(1), { Transparency = 1 })

            a:Play()
            b:Play()
            elsewhere:Play()
            task.wait(0.05)

            print(a.PlaybackState.Name, b.PlaybackState.Name, elsewhere.PlaybackState.Name)
            a:Cancel()
            b:Cancel()
            elsewhere:Cancel()
            """));
    }

    [Fact]
    public void ADelayedTweenWaitsBeforeItMoves()
    {
        Assert.Equal("Delayed 0 true", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local info = TweenInfo.new(0.1, Enum.EasingStyle.Linear,
                                       Enum.EasingDirection.Out, 0, false, 0.2)

            local tween = game:GetService("TweenService")
                :Create(part, info, { Transparency = 1 })

            tween:Play()
            task.wait(0.05)

            local state = tween.PlaybackState.Name
            local untouched = part.Transparency

            task.wait(0.4)

            print(state, untouched, part.Transparency == 1)
            """));
    }

    [Fact]
    public void AReversingTweenEndsWhereItStarted()
    {
        Assert.Equal("true Completed 0", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local info = TweenInfo.new(0.1, Enum.EasingStyle.Linear,
                                       Enum.EasingDirection.Out, 0, true)

            local tween = game:GetService("TweenService")
                :Create(part, info, { Transparency = 1 })

            tween:Play()
            task.wait(0.1)
            local outbound = part.Transparency > 0

            task.wait(0.3)

            print(outbound, tween.PlaybackState.Name, part.Transparency)
            """));
    }

    [Fact]
    public void ARepeatingTweenRunsLongerThanOnePass()
    {
        // RepeatCount 1 is two passes: still playing after one pass is up, finished well
        // after two.
        Assert.Equal("Playing Completed", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local info = TweenInfo.new(0.1, Enum.EasingStyle.Linear,
                                       Enum.EasingDirection.Out, 1)

            local tween = game:GetService("TweenService")
                :Create(part, info, { Transparency = 1 })

            tween:Play()
            task.wait(0.13)
            local midRepeat = tween.PlaybackState.Name

            task.wait(0.3)

            print(midRepeat, tween.PlaybackState.Name)
            """));
    }

    [Fact]
    public void AnInfiniteTweenKeepsGoing()
    {
        Assert.Equal("Playing Cancelled", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local info = TweenInfo.new(0.05, Enum.EasingStyle.Linear,
                                       Enum.EasingDirection.Out, -1)

            local tween = game:GetService("TweenService")
                :Create(part, info, { Transparency = 1 })

            tween:Play()
            task.wait(0.3)

            local state = tween.PlaybackState.Name
            tween:Cancel()

            print(state, tween.PlaybackState.Name)
            """));
    }

    // ----------------------------------------------------------- value types

    [Fact]
    public void ATweenInterpolatesAVector3()
    {
        Assert.Equal("true 10, 20, 30", fixture.Single("""
            local part = Instance.new("Part")
            part.Size = Vector3.new(0, 0, 0)

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.15, Enum.EasingStyle.Linear),
                        { Size = Vector3.new(10, 20, 30) })

            tween:Play()
            task.wait(0.07)

            local midway = part.Size
            local moving = midway.X > 1 and midway.X < 9 and midway.Z > 3 and midway.Z < 27

            task.wait(0.25)

            print(moving, tostring(part.Size))
            """));
    }

    [Fact]
    public void ATweenInterpolatesAColor3AndAUDim2()
    {
        Assert.Equal("1, 0.5, 0 {0.5, 10}, {0.25, 20}", fixture.Single("""
            local ts = game:GetService("TweenService")
            local frame = Instance.new("Frame")
            frame.BackgroundColor3 = Color3.new(0, 0, 0)
            frame.Size = UDim2.new(0, 0, 0, 0)

            local colour = ts:Create(frame, TweenInfo.new(0.05, Enum.EasingStyle.Linear),
                                     { BackgroundColor3 = Color3.new(1, 0.5, 0) })
            local size = ts:Create(frame, TweenInfo.new(0.05, Enum.EasingStyle.Linear),
                                   { Size = UDim2.new(0.5, 10, 0.25, 20) })

            colour:Play()
            size:Play()
            task.wait(0.2)

            print(tostring(frame.BackgroundColor3), tostring(frame.Size))
            """));
    }

    [Fact]
    public void ATweenedCFrameStaysARotation()
    {
        // Componentwise blending of a rotation matrix does not produce a rotation. The
        // prelude's Lerp re-orthonormalises, and the tween goes through it, so the basis
        // stays unit length throughout rather than only at the ends.
        Assert.Equal("true true", fixture.Single("""
            local part = Instance.new("Part")
            part.CFrame = CFrame.new(0, 0, 0)

            local goal = CFrame.fromAxisAngle(Vector3.new(0, 1, 0), math.pi / 2) + Vector3.new(4, 0, 0)

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.15, Enum.EasingStyle.Linear), { CFrame = goal })

            tween:Play()
            task.wait(0.07)

            local midway = part.CFrame
            local right = Vector3.new(midway.R00, midway.R10, midway.R20)
            local unit = math.abs(right.Magnitude - 1) < 1e-6

            task.wait(0.25)

            print(unit, math.abs(part.CFrame.X - 4) < 1e-6)
            """));
    }

    // -------------------------------------------------------------- snapped goals

    /// <summary>
    /// Roblox lists boolean and EnumItem among the tweenable types. Neither has a midpoint,
    /// so they hold their old value until the pass reaches the goal rather than flipping
    /// somewhere in the middle - a decision, because the docs say nothing about when.
    /// </summary>
    [Fact]
    public void ABooleanAndAnEnumItemGoalSnapAtTheEndRatherThanBeingRefused()
    {
        Assert.Equal("false Left | true Right", fixture.Single("""
            local label = Instance.new("TextLabel")
            label.Visible = false
            label.TextXAlignment = Enum.TextXAlignment.Left

            local tween = game:GetService("TweenService"):Create(
                label,
                TweenInfo.new(0.2, Enum.EasingStyle.Linear),
                { Visible = true, TextXAlignment = Enum.TextXAlignment.Right, TextTransparency = 1 })

            tween:Play()
            task.wait(0.08)

            -- Still the old values a third of the way through, while the number moved.
            local midway = string.format("%s %s", tostring(label.Visible), label.TextXAlignment.Name)

            task.wait(0.3)
            print(midway .. " | " .. tostring(label.Visible) .. " " .. label.TextXAlignment.Name)
            """));
    }

    /// <summary>
    /// A reversing tween ends where it started, snapped goals included, which is what the
    /// captured start value is for.
    /// </summary>
    [Fact]
    public void AReversingTweenPutsASnappedGoalBack()
    {
        Assert.Equal("false", fixture.Single("""
            local label = Instance.new("TextLabel")
            label.Visible = false

            local tween = game:GetService("TweenService"):Create(
                label, TweenInfo.new(0.1, Enum.EasingStyle.Linear, Enum.EasingDirection.Out, 1, true),
                { Visible = true })

            tween:Play()
            task.wait(0.4)
            print(tostring(label.Visible))
            """));
    }

    // -------------------------------------------------------------- refusals

    [Fact]
    public void APropertyTypeThatCannotBeInterpolatedRaisesAtCreate()
    {
        // Never a tween that silently drives nothing. A string, not a boolean: Roblox lists
        // boolean among the tweenable types and this accepts one since the thirtieth round.
        string error = fixture.Error("""
            game:GetService("TweenService"):Create(
                Instance.new("Part"), TweenInfo.new(1), { Name = "moved" })
            """);

        Assert.Contains("Name", error);
        Assert.Contains("cannot", error);
    }

    [Fact]
    public void AnEmptyPropertyTableRaises()
    {
        Assert.Contains("empty", fixture.Error(
            "game:GetService('TweenService'):Create(Instance.new('Part'), TweenInfo.new(1), {})"));
    }

    [Fact]
    public void APropertyWithNoValueToStartFromRaisesAtPlay()
    {
        string error = fixture.Error("""
            local tween = game:GetService("TweenService"):Create(
                Instance.new("Part"), TweenInfo.new(1), { NotARealProperty = 5 })

            tween:Play()
            """);

        Assert.Contains("NotARealProperty", error);
        Assert.Contains("no value", error);
    }

    [Fact]
    public void ATweenStartsFromADatabaseDefaultItWasNeverAssigned()
    {
        // Part.Transparency defaults to 0 in Roblox's database and the tween reads that,
        // rather than refusing because nothing was assigned.
        Assert.Equal("1", fixture.Single("""
            local part = Instance.new("Part")

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.05, Enum.EasingStyle.Linear), { Transparency = 1 })

            tween:Play()
            task.wait(0.2)

            print(part.Transparency)
            """));
    }

    // ---------------------------------------------------------- interactions

    [Fact]
    public void ATweenFiresTheInstancesChangedSignals()
    {
        // A script watching a property cannot tell who wrote it, and in Roblox a tween
        // fires these too.
        Assert.Equal("true true", fixture.Single("""
            local part = Instance.new("Part")
            part.Transparency = 0

            local changed = 0
            part:GetPropertyChangedSignal("Transparency"):Connect(function()
                changed += 1
            end)

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.1, Enum.EasingStyle.Linear), { Transparency = 1 })

            tween:Play()
            task.wait(0.25)

            print(changed > 1, part.Transparency == 1)
            """));
    }

    [Fact]
    public void DestroyingTheInstanceStopsItsTween()
    {
        Assert.Equal("Cancelled", fixture.Single("""
            local part = Instance.new("Part")
            part.Parent = workspace
            part.Transparency = 0

            local tween = game:GetService("TweenService")
                :Create(part, TweenInfo.new(0.3, Enum.EasingStyle.Linear), { Transparency = 1 })

            tween:Play()
            task.wait(0.05)
            part:Destroy()
            task.wait(0.1)

            print(tween.PlaybackState.Name)
            """));
    }
}
