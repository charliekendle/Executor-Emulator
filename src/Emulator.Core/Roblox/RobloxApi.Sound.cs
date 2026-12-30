using Emulator.Core.Http;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>An audio file that was found, and how long it plays.</summary>
/// <param name="Format">Its extension without the dot, from its contents and not its name.</param>
public sealed record SoundAsset(byte[] Bytes, string Format, double Length);

/// <summary>One sound that should be heard now.</summary>
/// <param name="Key">New whenever playback starts or jumps, so the same key is still the same playback.</param>
/// <param name="Position">Where in the file it was when it got this key.</param>
/// <param name="End">Where in the file it ends, or goes back to <paramref name="LoopFrom"/>.</param>
/// <param name="LoopFrom">Null when it does not loop.</param>
public sealed record SoundVoice(
    long Key, SoundAsset Asset, double Position, double End, double? LoopFrom, double Speed, double Volume);

/// <summary>Sound's playback: Play, Pause, Resume, Stop, and what the clock does to them.</summary>
/// <remarks>
/// The rules and the order of the events were measured in Studio 0.751; docs/fidelity.md has them.
/// Three are easy to get wrong. A sound that has not loaded still says it is playing, and never
/// moves. Play goes back to the last TimePosition a script set, not to 0. Reaching the end fires
/// Ended without Changed.
/// <para>
/// A position is worked out from the clock when it is read. <see cref="StepSounds"/> only has to
/// notice the end. What should be heard goes to the window through <see cref="SoundOutput"/>;
/// nothing here waits for it or asks it anything.
/// </para>
/// </remarks>
public sealed partial class RobloxApi
{
    private const int MaxSoundBytes = 20 * 1024 * 1024;

    private const long MaxCachedSoundBytes = 128L * 1024 * 1024;

    /// <summary>The most voices heard at once. Each is a player with a file open in the window.</summary>
    private const int MaxVoices = 32;

    /// <summary>More than the window's player takes to open a file, which was 0.6 s at first and 0.1 after.</summary>
    private const double PlayerDelay = 2;

    /// <summary>A very short loop goes round more often than anybody can count.</summary>
    private const int MaxLoopEventsPerStep = 16;

    private const string WhatFailedMeans =
        "The sound says it is playing but does not move, end or make a sound, as when Roblox cannot load one";

    private sealed class SoundState : IInstanceState
    {
        /// <summary>Where Play begins: the last TimePosition a script set.</summary>
        public double Start { get; set; }

        /// <summary>The position at <see cref="Anchor"/>.</summary>
        public double Base { get; set; }

        public double Anchor { get; set; }

        public double Speed { get; set; } = 1;

        /// <summary>Playing and loaded, so that the clock moves it.</summary>
        public bool Moving { get; set; }

        public SoundAsset? Asset { get; set; }

        public int Loops { get; set; }

        public long VoiceKey { get; set; }

        /// <summary>The position when it got <see cref="VoiceKey"/>.</summary>
        public double VoiceFrom { get; set; }

        public (double Min, double Max) Region { get; set; }

        public (double Min, double Max) LoopRegion { get; set; }

        public double Position => Moving ? Base + ((Lua.Clock() - Anchor) * Speed) : Base;

        /// <summary>A copy starts out of the game, so not loaded, at the position of the original.</summary>
        public IInstanceState Clone() => new SoundState
        {
            Start = Position, Base = Position, Speed = Speed, Region = Region, LoopRegion = LoopRegion,
        };
    }

    /// <summary>
    /// Given what should be heard whenever that changes. Called on the VM thread, so it must not
    /// wait for the window. Null in the tests.
    /// </summary>
    public Action<IReadOnlyList<SoundVoice>>? SoundOutput { get; set; }

    /// <summary>Fetches audio by asset id, given by the window. Null in the tests.</summary>
    public SoundDownloads? SoundDownloads { get; set; }

    /// <summary>By normalised address, what has been asked for and has not arrived.</summary>
    private readonly Dictionary<string, Task<SoundDownloads.Result>> _soundsArriving = new(StringComparer.Ordinal);

    /// <summary>The sounds in the game that are waiting for one of those.</summary>
    private readonly List<RobloxInstance> _waitingSounds = [];

    /// <summary>PlayLocalSound and PlayOnRemove, asked for before the audio arrived.</summary>
    private readonly List<(string Id, double Speed, double Volume)> _waitingLoose = [];

    private readonly Lazy<IReadOnlyList<string>> _soundFolders = new(RobloxContent.FindFolders);
    private readonly Dictionary<string, SoundAsset> _soundAssets = new(StringComparer.Ordinal);
    private readonly List<RobloxInstance> _movingSounds = [];

    /// <summary>
    /// PlayLocalSound, PlayOnRemove and what has just ended: heard to the end, with no Sound that
    /// says it is playing.
    /// </summary>
    private readonly List<(SoundVoice Voice, double Until)> _looseVoices = [];

    private long _soundBytes;
    private long _lastVoiceKey;
    private bool _voicesChanged;
    private double _runStartedAt;
    private int _soundMethodsRef = -1;

    private static bool IsSoundMethod(RobloxInstance self, string key) =>
        self.ClassName == "Sound" && key is "Play" or "Pause" or "Resume" or "Stop" or "play" or "pause" or "stop";

    private static SoundState SoundOf(RobloxInstance sound) => (SoundState)(sound.State ??= new SoundState());

    private bool IsInGame(RobloxInstance instance) => ReferenceEquals(instance.Root, DataModel);

    private void InstallSoundMethods(Lua L)
    {
        L.NewTable();

        void Method(string name, Action<RobloxInstance> body) => L.SetHostFunction(-1, name, lua =>
        {
            if (_bridge.ToInstance(lua, 1) is not { ClassName: "Sound" } sound)
                return lua.RaiseError($"Expected ':' not '.' calling member function {name}");

            body(sound);
            return 0;
        });

        // The old names are functions of their own in Roblox, not the same ones twice.
        Method("Play", PlaySound);
        Method("play", PlaySound);
        Method("Pause", PauseSound);
        Method("pause", PauseSound);
        Method("Stop", StopSound);
        Method("stop", StopSound);
        Method("Resume", ResumeSound);

        _soundMethodsRef = L.Ref(-1);
        L.Pop();
    }

    private void ConfigureSoundService(RobloxInstance soundService) =>
        CustomMethod(soundService, "PlayLocalSound", lua =>
        {
            if (lua.IsNoneOrNil(2))
                return lua.RaiseError("Argument 1 missing or nil");

            if (_bridge.ToInstance(lua, 2) is not { ClassName: "Sound" } sound)
                return lua.RaiseError("SoundService:PlayLocalSound expects a Sound object.");

            PlayLoose(sound);
            return 0;
        });

    // ------------------------------------------------------------ methods

    private void PlaySound(RobloxInstance sound)
    {
        SoundState state = SoundOf(sound);
        bool wasPlaying = ReadBoolean(sound, "Playing", false);
        double target = Math.Max(state.Start, Bounds(sound, state).Start);
        bool jumps = state.Position != target;

        MoveTo(sound, state, target);

        if (!wasPlaying)
        {
            sound.Properties["Playing"] = true;
            Fire(sound, "Played");
        }

        if (jumps)
            sound.RaiseChanged("TimePosition");

        if (!wasPlaying)
            sound.RaiseChanged("Playing");

        SetMoving(sound, state);
    }

    private void PauseSound(RobloxInstance sound) => SwitchSound(sound, false, "Paused");

    private void ResumeSound(RobloxInstance sound) => SwitchSound(sound, true, "Resumed");

    private void StopSound(RobloxInstance sound)
    {
        // Stopping one that is only paused does nothing, not even to its position.
        if (!SwitchSound(sound, false, "Stopped"))
            return;

        SoundState state = SoundOf(sound);
        bool jumps = state.Base != 0;
        (state.Start, state.Base, state.Loops) = (0, 0, 0);

        if (jumps)
            sound.RaiseChanged("TimePosition");
    }

    private bool SwitchSound(RobloxInstance sound, bool playing, string signal)
    {
        if (ReadBoolean(sound, "Playing", false) == playing)
            return false;

        sound.Properties["Playing"] = playing;
        SetMoving(sound, SoundOf(sound));
        Fire(sound, signal);
        sound.RaiseChanged("Playing");
        return true;
    }

    /// <summary>These fire only in the game. Changed fires anywhere.</summary>
    private void Fire(RobloxInstance sound, string signal, params object?[] more)
    {
        if (IsInGame(sound))
            sound.Signals.GetValueOrDefault(signal)?.Queue([ReadString(sound, "SoundId"), .. more]);
    }

    private void PlayLoose(RobloxInstance sound) =>
        PlayLoose(ReadString(sound, "SoundId"), ReadNumber(sound, "PlaybackSpeed"), HeardVolume(sound));

    private void PlayLoose(string id, double speed, double volume)
    {
        if (speed <= 0 || _looseVoices.Count + _waitingLoose.Count >= MaxVoices)
            return;

        if (LoadSound(id) is not { } asset)
        {
            if (IsArriving(id))
                _waitingLoose.Add((id, speed, volume));

            return;
        }

        _looseVoices.Add((
            new SoundVoice(++_lastVoiceKey, asset, 0, asset.Length, null, speed, volume),
            Lua.Clock() + (asset.Length / speed) + PlayerDelay));
        _voicesChanged = true;
    }

    // --------------------------------------------------------- properties

    private bool PushSoundProperty(Lua L, RobloxInstance self, string key)
    {
        if (self.ClassName != "Sound")
            return false;

        switch (key)
        {
            case "IsLoaded":
                L.PushBoolean(SoundOf(self).Asset is not null);
                return true;
            case "TimeLength":
                L.PushNumber(SoundOf(self).Asset?.Length ?? 0);
                return true;
            case "TimePosition":
                L.PushNumber(SoundOf(self).Position);
                return true;
            case "Pitch":
                L.PushNumber(ReadNumber(self, "PlaybackSpeed"));
                return true;
            case "PlaybackLoudness":
                if (SoundOf(self).Moving)
                {
                    _context.NoteApproximated("Sound.PlaybackLoudness",
                        "it is always 0: the emulator reads a sound's length and does not decode the audio");
                }

                L.PushNumber(0);
                return true;
            case "IsPlaying" or "isPlaying":
                L.PushBoolean(ReadBoolean(self, "Playing", false));
                return true;
            case "IsPaused":
                L.PushBoolean(!ReadBoolean(self, "Playing", false));
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Before a property of a Sound or SoundGroup is stored. May push a value to store in place
    /// of the one given, for the caller to pop.
    /// </summary>
    /// <returns>False when the write is to be ignored.</returns>
    private bool PrepareSoundWrite(Lua L, RobloxInstance self, ref string key, ref int value)
    {
        if (self.ClassName is not ("Sound" or "SoundGroup"))
            return true;

        if (key == "Pitch")
            key = "PlaybackSpeed";

        if (L.TypeOf(value) == LuaType.Number && key is "Volume" or "PlaybackSpeed" or "TimePosition")
        {
            double number = L.ToNumber(value);

            if (double.IsNaN(number))
                return false;

            if (key != "TimePosition")
                number = Math.Clamp(number, 0, key == "Volume" ? 10 : 20);

            L.PushNumber(number);
            value = L.Top;

            if (key == "TimePosition")
                SoundOf(self).Start = number;
        }

        // Up to now at the old speed, and so that setting the position it had last time is a jump.
        if (self.ClassName == "Sound")
            MoveTo(self, SoundOf(self), SoundOf(self).Position, jumps: false);

        return true;
    }

    /// <summary>After a property was stored and Changed raised for it.</summary>
    private void SoundWritten(Lua L, RobloxInstance self, string key)
    {
        if (self.ClassName == "SoundGroup")
            _voicesChanged = true;

        if (self.ClassName != "Sound")
            return;

        SoundState state = SoundOf(self);
        _voicesChanged = true;

        switch (key)
        {
            case "SoundId":
                Unload(self, state);

                if (ReadBoolean(self, "Playing", false))
                    MoveTo(self, state, Math.Max(state.Start, Bounds(self, state).Start));

                if (IsInGame(self))
                    Load(self, state);
                break;

            case "Playing":
                SetMoving(self, state);
                break;

            case "PlaybackSpeed":
                state.Speed = ReadNumber(self, "PlaybackSpeed");
                self.RaiseChanged("Pitch");
                break;

            case "TimePosition":
                MoveTo(self, state, ReadNumber(self, "TimePosition"));
                break;

            case "PlaybackRegion" or "LoopRegion":
                (double, double) range = ReadSequence(L, self, key, "NumberRange") is [var min, var max] ? (min, max) : default;

                if (key == "LoopRegion")
                    state.LoopRegion = range;
                else
                    state.Region = range;

                NewVoice(state);
                break;

            case "PlaybackRegionsEnabled" or "Looped":
                NewVoice(state);
                break;
        }
    }

    // ------------------------------------------------------------ loading

    /// <summary>A sound is loaded while it is in the game, and only then.</summary>
    private void SoundsMoved(RobloxInstance moved, bool entered)
    {
        foreach (RobloxInstance sound in moved.GetDescendants().Prepend(moved).Where(member => member.ClassName == "Sound").ToList())
        {
            SoundState state = SoundOf(sound);

            if (entered)
            {
                Load(sound, state);
                continue;
            }

            if (ReadBoolean(sound, "PlayOnRemove", false))
                PlayLoose(sound);

            Unload(sound, state);
        }
    }

    private void Load(RobloxInstance sound, SoundState state)
    {
        string id = ReadString(sound, "SoundId");

        if (id.Length == 0)
            return;

        if (LoadSound(id) is not { } asset)
        {
            if (!IsArriving(id))
                sound.RaiseChanged("TimeLength");
            else if (!_waitingSounds.Contains(sound))
                _waitingSounds.Add(sound);

            return;
        }

        state.Asset = asset;
        sound.RaiseChanged("IsLoaded");
        sound.RaiseChanged("TimeLength");
        sound.Signals.GetValueOrDefault("Loaded")?.Queue(id);
        SetMoving(sound, state);
    }

    private void Unload(RobloxInstance sound, SoundState state)
    {
        _waitingSounds.Remove(sound);

        if (state.Asset is null)
            return;

        MoveTo(sound, state, state.Position, jumps: false);
        state.Asset = null;
        SetMoving(sound, state);
        sound.RaiseChanged("IsLoaded");
    }

    /// <summary>
    /// The audio an address names, or null. A local file is there at once, as it is in Roblox. An
    /// asset id starts a download, and <see cref="IsArriving"/> is then true; otherwise the
    /// console was told why there is none.
    /// </summary>
    private SoundAsset? LoadSound(string id)
    {
        id = NormalSoundId(id);

        if (id.Length == 0)
            return null;

        if (_soundAssets.TryGetValue(id, out SoundAsset? known))
            return known;

        const string scheme = "rbxasset://";

        if (!id.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            if (ImageAssets.AssetIdOf(id) is not { } number)
                SoundFailed(id, "it is not the address of a Roblox asset");
            else if (SoundDownloads is null)
                SoundFailed(id, "audio with an asset id is downloaded by the window, and this host has none");
            else
                _soundsArriving.TryAdd(id, SoundDownloads.Get(number));

            return null;
        }

        string path = id[scheme.Length..];
        (byte[]? bytes, string? reason) = path.StartsWith(CustomAssetFolder, StringComparison.Ordinal)
            ? (_customAssets.GetValueOrDefault(path), "no file was given this address by getcustomasset in this session")
            : RobloxContent.Read(_soundFolders.Value, path, MaxSoundBytes);

        return bytes is null ? SoundFailed(id, reason!) : KeepSound(id, bytes);
    }

    /// <summary>One spelling for an asset id, so that the older web address is the same sound.</summary>
    private static string NormalSoundId(string id) =>
        ImageAssets.AssetIdOf(id.Trim()) is { } number ? $"rbxassetid://{number}" : id.Trim();

    private bool IsArriving(string id) => _soundsArriving.ContainsKey(NormalSoundId(id));

    private SoundAsset? SoundFailed(string id, string reason)
    {
        _context.NoteApproximated($"Sound: failed to load \"{Shorten(id, 100)}\"", $"{reason}. {WhatFailedMeans}");
        return null;
    }

    private SoundAsset? KeepSound(string id, byte[] bytes)
    {
        if (AudioHeader.Read(bytes) is var (format, length))
        {
            // Whatever is still playing keeps its own reference.
            if (_soundBytes + bytes.Length > MaxCachedSoundBytes)
            {
                _soundAssets.Clear();
                _soundBytes = 0;
            }

            _soundBytes += bytes.Length;
            return _soundAssets[id] = new SoundAsset(bytes, format, length);
        }

        return SoundFailed(id, "the file is not MP3, OGG, WAV or FLAC audio");
    }

    /// <summary>
    /// Takes in the downloads that have finished. True while a sound that should be heard, or
    /// whose Loaded is listened to, still waits for one.
    /// </summary>
    private bool ReceiveSounds()
    {
        foreach ((string id, Task<SoundDownloads.Result> download) in _soundsArriving.Where(entry => entry.Value.IsCompleted).ToList())
        {
            _soundsArriving.Remove(id);

            (byte[]? bytes, string? reason) = download.IsCompletedSuccessfully
                ? download.Result
                : new SoundDownloads.Result(null, download.Exception?.InnerException?.Message ?? "the download was cancelled");

            SoundAsset? asset = bytes is null ? SoundFailed(id, reason!) : KeepSound(id, bytes);

            foreach (RobloxInstance sound in _waitingSounds.Where(sound => NormalSoundId(ReadString(sound, "SoundId")) == id).ToList())
            {
                _waitingSounds.Remove(sound);

                if (asset is null)
                    sound.RaiseChanged("TimeLength");
                else
                    Load(sound, SoundOf(sound));
            }

            foreach ((string Id, double Speed, double Volume) loose in _waitingLoose.Where(loose => NormalSoundId(loose.Id) == id).ToList())
            {
                _waitingLoose.Remove(loose);

                if (asset is not null)
                    PlayLoose(loose.Id, loose.Speed, loose.Volume);
            }
        }

        // Given up a little before the time limit, or a finished script would be said to time out.
        return (_waitingLoose.Count > 0 || _waitingSounds.Any(sound => ReadBoolean(sound, "Playing", false) || IsListenedTo(sound, "Loaded")))
            && Lua.Clock() < _runStartedAt + _context.Settings.ScriptTimeout.TotalSeconds - 1;
    }

    // ---------------------------------------------------------- the clock

    private void MoveTo(RobloxInstance sound, SoundState state, double position, bool jumps = true)
    {
        state.Base = position;
        state.Anchor = Lua.Clock();
        sound.Properties["TimePosition"] = position;

        if (jumps)
        {
            NewVoice(state);
        }
    }

    /// <summary>The window starts over, from where the sound is now.</summary>
    private void NewVoice(SoundState state)
    {
        (state.VoiceKey, state.VoiceFrom) = (++_lastVoiceKey, state.Position);
        _voicesChanged = true;
    }

    /// <summary>Starts or stops the clock, after Playing or what is loaded changed.</summary>
    private void SetMoving(RobloxInstance sound, SoundState state)
    {
        bool moving = state.Asset is not null && ReadBoolean(sound, "Playing", false);

        if (moving == state.Moving)
            return;

        MoveTo(sound, state, state.Position);
        state.Moving = moving;

        if (moving)
            _movingSounds.Add(sound);
        else
            _movingSounds.Remove(sound);
    }

    /// <summary>Where it plays from and to, and where it loops, with the regions if they are on.</summary>
    private static (double Start, double End, double LoopStart, double LoopEnd) Bounds(RobloxInstance sound, SoundState state)
    {
        double start = 0, end = state.Asset?.Length ?? 0;

        if (!ReadBoolean(sound, "PlaybackRegionsEnabled", false))
            return (start, end, start, end);

        // Equal ends mean the region is not used.
        if (state.Region.Min != state.Region.Max)
            (start, end) = (Math.Max(start, state.Region.Min), Math.Min(end, state.Region.Max));

        return state.LoopRegion.Min != state.LoopRegion.Max
            ? (start, end, Math.Max(start, state.LoopRegion.Min), Math.Min(end, state.LoopRegion.Max))
            : (start, end, start, end);
    }

    /// <summary>
    /// Ends and loops what has reached its end, and tells the window what is heard. True while a
    /// sound will end within this run and something is waiting to hear that.
    /// </summary>
    /// <remarks>
    /// A run is not kept going for a sound nobody listens to the end of, nor for one that would
    /// outlast the time limit: a script that starts music and finishes has finished.
    /// </remarks>
    private bool StepSounds()
    {
        bool awaited = ReceiveSounds();

        foreach (RobloxInstance sound in _movingSounds.ToArray())
        {
            SoundState state = SoundOf(sound);
            (_, double end, double loopStart, double loopEnd) = Bounds(sound, state);
            double position = state.Position;

            if (ReadBoolean(sound, "Looped", false))
            {
                if (position >= loopEnd)
                    LoopSound(sound, state, position - loopEnd, loopStart, loopEnd);

                continue;
            }

            if (position < end)
            {
                awaited |= state.Speed > 0 && IsListenedTo(sound, "Ended") &&
                    Lua.Clock() + ((end - position) / state.Speed) < _runStartedAt + _context.Settings.ScriptTimeout.TotalSeconds;
                continue;
            }

            // The window's player starts late, by longer than a short effect lasts, so it is left
            // to reach the end by itself.
            if (_looseVoices.Count < MaxVoices)
                _looseVoices.Add((VoiceOf(sound), Lua.Clock() + PlayerDelay));

            // Neither Playing nor TimePosition raises Changed here. Start is kept.
            sound.Properties["Playing"] = false;
            SetMoving(sound, state);
            MoveTo(sound, state, 0);
            Fire(sound, "Ended");
        }

        PublishVoices();
        return awaited;
    }

    private void LoopSound(RobloxInstance sound, SoundState state, double over, double start, double end)
    {
        double length = end - start;
        int times = length > 0 ? (int)Math.Min(1e6, Math.Floor(over / length) + 1) : 1;

        // The window goes round by itself, so this is not a new playback for it.
        MoveTo(sound, state, length > 0 ? start + (over % length) : start, jumps: false);

        for (int i = Math.Max(1, times - MaxLoopEventsPerStep + 1); i <= times; i++)
            Fire(sound, "DidLoop", (double)(state.Loops + i));

        state.Loops += times;
    }

    private static bool IsListenedTo(RobloxInstance sound, string signal) =>
        sound.Signals.GetValueOrDefault(signal) is { ConnectionCount: > 0 };

    /// <summary>Whether a sound will raise an event of its own that something is waiting for.</summary>
    private bool CanASoundFire() => _soundsArriving.Count > 0 || _movingSounds.Any(sound =>
        SoundOf(sound).Speed > 0 && IsListenedTo(sound, ReadBoolean(sound, "Looped", false) ? "DidLoop" : "Ended"));

    // -------------------------------------------------------- the speakers

    private void PublishVoices()
    {
        double now = Lua.Clock();
        _voicesChanged |= _looseVoices.RemoveAll(loose => loose.Until <= now) > 0;

        if (!_voicesChanged)
            return;

        _voicesChanged = false;

        SoundOutput?.Invoke([.. _movingSounds.Select(VoiceOf).Concat(_looseVoices.Select(loose => loose.Voice)).Take(MaxVoices)]);
    }

    private SoundVoice VoiceOf(RobloxInstance sound)
    {
        SoundState state = SoundOf(sound);
        (_, double end, double loopStart, double loopEnd) = Bounds(sound, state);
        bool looped = ReadBoolean(sound, "Looped", false);

        return new SoundVoice(state.VoiceKey, state.Asset!, state.VoiceFrom, looped ? loopEnd : end,
            looped ? loopStart : null, state.Speed, HeardVolume(sound));
    }

    /// <summary>Distance is left out: every sound is heard as if it were not in a part.</summary>
    private static double HeardVolume(RobloxInstance sound) => ReadNumber(sound, "Volume") *
        (sound.Properties.GetValueOrDefault("SoundGroup") is RobloxInstance group ? ReadNumber(group, "Volume") : 1);
}
