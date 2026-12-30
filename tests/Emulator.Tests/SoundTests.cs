using Emulator.Core.Http;
using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// Sound playback, on silent WAV files the scripts write themselves. The expected events, their
/// order and the positions are what Studio 0.751 answered for the same calls.
/// </summary>
public sealed class SoundTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    /// <summary><c>wav(seconds)</c> is an address, <c>sound(id, parent)</c> logs into <c>log</c>.</summary>
    private const string Setup = """
        local made = 0
        local function wav(seconds)
            local size = math.floor(seconds * 8000)
            made += 1
            writefile("s" .. made .. ".wav", "RIFF" .. string.pack("<I4", 36 + size) .. "WAVEfmt "
                .. string.pack("<I4I2I2I4I4I2I2", 16, 1, 1, 8000, 8000, 1, 8) .. "data" .. string.pack("<I4", size)
                .. string.rep("\128", size))
            return getcustomasset("s" .. made .. ".wav")
        end
        local log = {}
        local function flush()
            task.wait(0.03)
            local text = table.concat(log, " ")
            table.clear(log)
            return text
        end
        local function sound(id, parent)
            local made = Instance.new("Sound")
            for _, event in { "Played", "Paused", "Resumed", "Stopped", "Ended", "DidLoop", "Loaded" } do
                made[event]:Connect(function(from, times)
                    assert(from == made.SoundId, event)
                    table.insert(log, event .. (times or ""))
                end)
            end
            made.Changed:Connect(function(name)
                if name ~= "SoundId" and name ~= "Parent" then table.insert(log, "." .. name) end
            end)
            made.SoundId = id
            made.Parent = parent
            return made
        end
        local function at(made) return string.format("%s %.1f", tostring(made.Playing), made.TimePosition) end

        """;

    [Fact]
    public void EachMethodRaisesWhatTheEngineRaises() =>
        Assert.Equal(
            [
                "true 10 false true", ".IsLoaded .TimeLength Loaded",
                "true 0.0", "true false", "Played .Playing",
                "Paused .Playing", "", "Resumed .Playing", "",
                "Stopped .Playing .TimePosition", "", "false 0.0",
                ".Playing", ".Playing",
            ],
            fixture.Output(Setup + """
                local s = sound(wav(10), workspace)
                print(s.IsLoaded, s.TimeLength, s.IsPlaying, s.IsPaused) print(flush())
                s:Play() print(at(s)) print(s.IsPlaying, s.IsPaused) print(flush())
                s:Pause() print(flush()) s:Pause() print(flush())
                s:Resume() print(flush()) s:Resume() print(flush())
                s:Stop() print(flush()) s:Stop() print(flush()) print(at(s))
                s.Playing = true print(flush()) s.Playing = false print(flush())
                """));

    /// <summary>Play goes back to the last position a script set, which only Stop forgets.</summary>
    [Fact]
    public void PlayStartsWhereTheScriptLastPutIt() =>
        Assert.Equal(
            ["true 4.0", "true 4.0", ".TimePosition", "false 4.0", "true 0.0", "true 6.0", "true 6.0"],
            fixture.Output(Setup + """
                local s = sound(wav(10), workspace) flush()
                s.TimePosition = 4 s:Play() print(at(s)) task.wait(0.1) table.clear(log)
                assert(s.TimePosition > 4.05, "it moves")
                s:Play() print(at(s)) print(flush())
                s:Pause() s.TimePosition = 4 s:Stop() print(at(s))
                s:Resume() s:Stop() s:Play() print(at(s))
                s.TimePosition = 6 s:Pause() s:Resume() print(at(s))
                local copy = s:Clone() copy.Parent = workspace print(at(copy))
                s:Destroy() copy:Destroy()
                """));

    [Fact]
    public void ReachingTheEndRaisesEndedAlone() =>
        Assert.Equal(["true", "Played .Playing Ended", "false 0.0 true", "true 0.1", "Ended"], fixture.Output(Setup + """
            local s = sound(wav(0.2), workspace) flush()
            local began = os.clock()
            s:Play() s.Ended:Wait() print(math.abs(os.clock() - began - 0.2) < 0.15)
            print(flush()) print(at(s), s.IsLoaded)

            s.TimePosition = 0.1 s:Play() task.wait(0.25) table.clear(log) s:Play() print(at(s)) task.wait(0.2)
            table.remove(log, 1) table.remove(log, 1) table.remove(log, 1) print(flush())
            """));

    /// <summary>Nothing is loaded outside the game, and a sound that is not loaded plays without moving.</summary>
    [Fact]
    public void ASoundThatIsNotLoadedPlaysAndDoesNotMove()
    {
        Assert.Equal(
            ["true 0.0 false 0", ".Playing", "true 0", ".IsLoaded .TimeLength Loaded", "true", "false true", "Played .Playing .IsLoaded"],
            fixture.Output(Setup + """
                local s = sound(wav(10), nil) flush()
                s:Play() task.wait(0.1) print(at(s), s.IsLoaded, s.TimeLength) print(flush())
                s.Parent = workspace print(s.IsLoaded, math.floor(s.TimePosition)) print(flush())
                print(s.TimePosition > 0)
                s:Destroy() print(s.IsLoaded, s.Playing)

                local gone = sound(wav(10), workspace) flush()
                gone:Play() gone:Destroy() print(flush())
                """));

        Assert.Equal("true 0 false 0", fixture.Single(
            "local s = Instance.new('Sound') s.SoundId = 'rbxassetid://1' s.Parent = workspace s:Play() task.wait(0.1) " +
            "print(s.Playing, s.TimePosition, s.IsLoaded, s.TimeLength)"));
        Assert.Contains(fixture.Diagnostics, entry => entry.Text.Contains("this host has none"));
        Assert.Contains("would yield forever", fixture.Error("Instance.new('Sound').Ended:Wait()"));
    }

    [Fact]
    public void LoopsRegionsAndSpeed() =>
        Assert.Equal(
            ["Played .Playing DidLoop1 DidLoop2", "Played .Playing DidLoop1", "2.0", "true", "2.2 true", "20 20 0 10 0.5", "true"],
            fixture.Output(Setup + """
                local s = sound(wav(0.2), workspace) s.Looped = true flush()
                s:Play() task.wait(0.45) print(flush()) s:Stop() flush()
                s:Play() task.wait(0.25) print(flush()) s:Destroy()

                local r = sound(wav(10), workspace)
                r.PlaybackRegionsEnabled = true r.PlaybackRegion = NumberRange.new(2, 2.3)
                r:Play() print(string.format("%.1f", r.TimePosition))
                r.Ended:Wait() print(not r.Playing)
                r.Looped = true r.LoopRegion = NumberRange.new(2.2, 2.3) r:Play()
                r.DidLoop:Wait() print(string.format("%.1f", math.floor(r.TimePosition * 10) / 10), r.Playing) r:Destroy()

                local v = Instance.new("Sound")
                v.PlaybackSpeed = 100 local fast, pitch = v.PlaybackSpeed, v.Pitch v.Pitch = -1
                local slow = v.PlaybackSpeed v.Volume = 11 local loud = v.Volume v.Volume = 0.5 v.Volume = 0/0
                print(fast, pitch, slow, loud, v.Volume)

                local d = sound(wav(10), workspace) d.PlaybackSpeed = 4 d:Play() task.wait(0.2)
                print(d.TimePosition > 0.7 and d.TimePosition < 1.6)
                """));

    [Fact]
    public void TheFunctionsLookLikeTheEngines()
    {
        Assert.Equal("false true Play play 0 false", fixture.Single("""
            local s = Instance.new("Sound")
            print(s.Play == s.play, s.Play == s.Play, debug.info(s.Play, "n"), debug.info(s.play, "n"), select("#", s:Stop()),
                isexecutorclosure(s.Play))
            """));

        Assert.Contains("Expected ':' not '.' calling member function Play", fixture.Error("Instance.new('Sound').Play()"));
        Assert.Contains("Argument 1 missing or nil", fixture.Error("game.SoundService:PlayLocalSound()"));
        Assert.Contains("expects a Sound object", fixture.Error("game.SoundService:PlayLocalSound(workspace)"));
    }

    /// <summary>A run waits for a sound's end when something listens, and not for music that outlasts it.</summary>
    [Fact]
    public void ARunWaitsForAnEndSomethingListensTo()
    {
        Assert.Equal(["ended"], fixture.Output(Setup + "local s = sound(wav(0.2), workspace) s.Ended:Connect(function() print('ended') end) s:Play()"));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        fixture.Output(Setup + "local s = sound(wav(60), workspace) s.Ended:Connect(print) s:Play()");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"{clock.Elapsed}");
    }

    /// <summary>What the window is told to play: one voice for each playback, gone when it stops.</summary>
    [Fact]
    public async Task TheWindowIsToldWhatIsHeard()
    {
        using var own = new EmulatorFixture();
        var told = new List<IReadOnlyList<SoundVoice>>();
        await own.Host.InvokeAsync(env => env.Roblox.SoundOutput = told.Add);

        own.Output(Setup + """
            local group = Instance.new("SoundGroup") group.Volume = 0.5
            local s = sound(wav(10), workspace) s.SoundGroup = group s.Volume = 0.8 s.TimePosition = 3
            s:Play() task.wait(0.05) s.Volume = 0.4 task.wait(0.05) s:Play() task.wait(0.05) s:Stop() task.wait(0.05)
            local gone = sound(wav(5), workspace) gone.PlayOnRemove = true gone:Destroy() task.wait(0.05)
            game.SoundService:PlayLocalSound(s)
            local short = sound(wav(0.1), workspace) short:Play() task.wait(0.2) assert(not short.Playing)
            """);

        SoundVoice[] heard = [.. told.Where(voices => voices.Count == 1).Select(voices => voices[0])];
        Assert.Equal([0.4, 0.2, 0.2, 0.5], heard.Take(4).Select(voice => Math.Round(voice.Volume, 3)));
        Assert.Equal(heard[0].Key, heard[1].Key);
        Assert.NotEqual(heard[1].Key, heard[2].Key);
        Assert.Equal((3.0, 10.0, "wav"), (Math.Round(heard[2].Position, 1), heard[2].End, heard[2].Asset.Format));
        Assert.Contains(told, voices => voices.Count == 0);

        // The last has ended, and is left for the window to finish, as its player starts late.
        Assert.Equal([5.0, 10.0, 0.1], told[^1].Select(voice => voice.End));
        Assert.Equal(0, told[^1][2].Position, 3);
    }

    /// <summary>Two MP3 frames of 1152 samples after an encoder's note, an Ogg Vorbis file, and what is neither.</summary>
    [Fact]
    public void AFilesLengthIsReadFromItsHeaders()
    {
        byte[] Mp3Frame(string note = "")
        {
            byte[] frame = new byte[417];
            new byte[] { 0xFF, 0xFB, 0x90, 0 }.CopyTo(frame, 0);
            System.Text.Encoding.ASCII.GetBytes(note).CopyTo(frame, 36);
            return frame;
        }

        byte[] ogg = new byte[80];
        "OggS"u8.CopyTo(ogg);
        "\u0001vorbis"u8.CopyTo(ogg.AsSpan(28));
        BitConverter.GetBytes(48000).CopyTo(ogg, 40);
        "OggS"u8.CopyTo(ogg.AsSpan(60));
        BitConverter.GetBytes(72000L).CopyTo(ogg, 66);

        Assert.Equal(("mp3", Math.Round(2 * 1152 / 44100.0, 6)),
            AudioHeader.Read([.. Mp3Frame("Info"), .. Mp3Frame(), .. Mp3Frame()]) is var (format, seconds) ? (format, Math.Round(seconds, 6)) : default);
        Assert.Equal(("ogg", 1.5), AudioHeader.Read(ogg));

        foreach (byte[] bad in new byte[][] { [], "RIFF"u8.ToArray(), "OggS"u8.ToArray(), "fLaC"u8.ToArray(), "not audio at all"u8.ToArray(), Mp3Frame(), ogg[..70] })
            Assert.Null(AudioHeader.Read(bad));
    }
}
