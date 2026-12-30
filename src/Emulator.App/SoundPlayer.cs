using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using Emulator.Core.Roblox;

namespace Emulator.App;

/// <summary>Plays what the emulated engine says should be heard.</summary>
/// <remarks>
/// The engine keeps the time, and this only follows it: nothing here is ever asked for a position.
/// <para>
/// OGG is decoded to WAV first, as Windows' player does not open it. WPF's player opens files and
/// not memory, so each sound is written to a folder of this process's
/// own, named by the emulator and never by the script. They go when the window closes, or the next
/// time a sound plays if they were still open then.
/// </para>
/// </remarks>
internal sealed class SoundPlayer(Action<string> warn) : IDisposable
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "ExecutorEmulator-sounds");

    private sealed class Playing(MediaPlayer player, SoundVoice voice)
    {
        public MediaPlayer Player { get; } = player;

        public SoundVoice Voice { get; set; } = voice;

        public bool Opened { get; set; }
    }

    private readonly string _folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
    private readonly Dictionary<SoundAsset, Task<string>> _files = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<long, Playing> _playing = [];

    /// <summary>What Stop silenced or could not be played, until the engine drops it.</summary>
    private readonly HashSet<long> _finished = [];

    private readonly DispatcherTimer _regions = new() { Interval = TimeSpan.FromMilliseconds(15) };
    private readonly HashSet<string> _warned = [];
    private bool _muted;

    /// <summary>The host whose sounds are played. Changing it silences the last one's.</summary>
    public object? Owner
    {
        get;
        set
        {
            field = value;
            Silence();
            _finished.Clear();
        }
    }

    public bool IsPlaying => _playing.Count > 0;

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;

            foreach (Playing playing in _playing.Values)
                playing.Player.IsMuted = value;
        }
    }

    public void Show(object owner, IReadOnlyList<SoundVoice> voices)
    {
        if (!ReferenceEquals(owner, Owner))
            return;

        HashSet<long> wanted = [.. voices.Select(voice => voice.Key)];
        _finished.IntersectWith(wanted);

        foreach (long key in _playing.Keys.Where(key => !wanted.Contains(key)).ToList())
            Close(key);

        foreach (SoundVoice voice in voices)
        {
            if (_playing.TryGetValue(voice.Key, out Playing? playing))
            {
                playing.Voice = voice;
                Adjust(playing);
            }
            else if (!_finished.Contains(voice.Key))
            {
                _ = StartAsync(voice);
            }
        }

        WatchRegions();
    }

    /// <summary>Stops everything heard now. The script still believes it is playing.</summary>
    public void Silence()
    {
        foreach (long key in _playing.Keys.ToList())
            Finish(key);
    }

    /// <summary>Starts on the window's thread and comes back to it when the file is ready.</summary>
    private async Task StartAsync(SoundVoice voice)
    {
        if (voice.Asset.Format is not ("mp3" or "wav" or "ogg"))
        {
            _finished.Add(voice.Key);
            Warn($"a sound in {voice.Asset.Format.ToUpperInvariant()} format is timed but not heard: Windows' own player does not open it");
            return;
        }

        var player = new MediaPlayer { IsMuted = _muted };
        var playing = new Playing(player, voice);
        _playing[voice.Key] = playing;

        player.MediaOpened += (_, _) =>
        {
            playing.Opened = true;
            player.Position = TimeSpan.FromSeconds(Math.Max(0, playing.Voice.Position));
            Adjust(playing);
        };

        player.MediaFailed += (_, e) =>
        {
            Finish(voice.Key);
            Warn($"a sound could not be played: {e.ErrorException.Message}");
        };

        player.MediaEnded += (_, _) => AtEnd(playing);

        try
        {
            string file = await FileFor(voice.Asset);

            // Stopped meanwhile.
            if (_playing.TryGetValue(voice.Key, out Playing? current) && ReferenceEquals(current, playing))
                player.Open(new Uri(file));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The decoder is given whatever a script found, and says so with many exceptions.
            Finish(voice.Key);
            Warn($"a sound could not be played: {ex.Message}");
        }
    }

    private static void Adjust(Playing playing)
    {
        if (!playing.Opened)
            return;

        // Roblox goes up to 10. This player's loudest is the file as it is.
        playing.Player.Volume = Math.Clamp(playing.Voice.Volume, 0, 1);

        if (playing.Voice.Speed <= 0)
        {
            playing.Player.Pause();
            return;
        }

        playing.Player.SpeedRatio = playing.Voice.Speed;
        playing.Player.Play();
    }

    private void AtEnd(Playing playing)
    {
        if (playing.Voice.LoopFrom is { } from)
            playing.Player.Position = TimeSpan.FromSeconds(from);
        else
            Finish(playing.Voice.Key);
    }

    /// <summary>The player says when a file ends, but not when a part of one does.</summary>
    private void WatchRegions()
    {
        _regions.Tick -= CheckRegions;
        _regions.IsEnabled = _playing.Values.Any(HasRegion);

        if (_regions.IsEnabled)
            _regions.Tick += CheckRegions;
    }

    private static bool HasRegion(Playing playing) => playing.Voice.End < playing.Voice.Asset.Length;

    private void CheckRegions(object? sender, EventArgs e)
    {
        foreach (Playing playing in _playing.Values.Where(HasRegion).ToList())
        {
            if (playing.Opened && playing.Player.Position.TotalSeconds >= playing.Voice.End)
                AtEnd(playing);
        }
    }

    private void Finish(long key)
    {
        _finished.Add(key);
        Close(key);
    }

    private void Close(long key)
    {
        if (_playing.Remove(key, out Playing? playing))
            playing.Player.Close();
    }

    private void Warn(string message)
    {
        if (_warned.Add(message))
            warn(message);
    }

    private Task<string> FileFor(SoundAsset asset)
    {
        if (_files.TryGetValue(asset, out Task<string>? known) &&
            (!known.IsCompleted || (known.IsCompletedSuccessfully && File.Exists(known.Result))))
        {
            return known;
        }

        if (_files.Count == 0)
            DeleteFolders(Root);

        Directory.CreateDirectory(_folder);
        string file = Path.Combine(_folder, $"{_files.Count + 1}.{(asset.Format == "ogg" ? "wav" : asset.Format)}");

        return _files[asset] = Task.Run(() =>
        {
            if (asset.Format == "ogg")
                OggDecoder.WriteWave(asset.Bytes, file);
            else
                File.WriteAllBytes(file, asset.Bytes);

            return file;
        });
    }

    public void Dispose()
    {
        _regions.Stop();
        Silence();
        DeleteFolders(_folder);
    }

    /// <summary>
    /// Another window may be playing out of one of these. What it has open cannot be deleted, and
    /// what it has not is written again when it is next wanted.
    /// </summary>
    private static void DeleteFolders(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The player lets go of a file a moment after Close, so it goes the next time.
        }
    }
}
