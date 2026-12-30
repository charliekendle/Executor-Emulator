using System.Text.Json;
using System.Text.Json.Serialization;

namespace Emulator.Core.Data;

public sealed record LibraryScript(string Name, string Source, DateTime SavedAt);

public sealed record RunRecord(
    string ChunkName,
    string Source,
    string Outcome,
    string? Error,
    double DurationSeconds,
    DateTime RanAt);

/// <summary>
/// Persists the script library, run history and settings as files on disk.
/// </summary>
/// <remarks>
/// This was SQLite. Three tables of a few rows each did not need a database, and the
/// price was out of proportion: <c>SQLitePCLRaw.lib.e_sqlite3</c> ships native builds for
/// 30 runtime identifiers - android, ios, browser-wasm, linux-riscv64 - and the SDK copies
/// every one of them into every build output, which was 84 MB per project and most of the
/// repository's size on disk. It also carried a pinned-forward package reference to get
/// past a security advisory in the bundled SQLite.
/// <para>
/// The library is a directory of <c>.luau</c> files rather than rows, which is the part
/// worth keeping: a saved script is now a real file that can be opened, diffed and edited
/// outside the app, and the timestamp is the file's own.
/// </para>
/// <para>
/// Reads go to disk each time instead of being held in a connection. The files are small
/// and the callers are UI actions, so there is nothing to gain from caching - and it means
/// a script dropped into the library directory by hand shows up.
/// </para>
/// Run history stores the source as it was executed rather than a reference to a library
/// entry, because editing a library script must not retroactively change what the history
/// says was run.
/// </remarks>
public sealed class EmulatorStore : IDisposable
{
    /// <summary>
    /// Bounds <c>runs.json</c>. The UI asks for 100; this keeps a few sessions of scroll-back
    /// without the file growing for the life of the install.
    /// </summary>
    private const int MaxRuns = 500;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _settingsPath;
    private readonly string _runsPath;
    private readonly string _libraryPath;

    /// <summary>The directory holding the library, run history and settings.</summary>
    public string StorePath { get; }

    public EmulatorStore(string storePath)
    {
        StorePath = storePath;
        _settingsPath = Path.Combine(storePath, "settings.json");
        _runsPath = Path.Combine(storePath, "runs.json");
        _libraryPath = Path.Combine(storePath, "library");

        Directory.CreateDirectory(storePath);
        Directory.CreateDirectory(_libraryPath);
    }

    public static EmulatorStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExecutorEmulator"));

    // ------------------------------------------------------------- library

    public IReadOnlyList<LibraryScript> GetLibrary()
    {
        var scripts = new List<LibraryScript>();

        foreach (string file in Directory.EnumerateFiles(_libraryPath, "*.luau"))
        {
            scripts.Add(new LibraryScript(
                Path.GetFileNameWithoutExtension(file),
                File.ReadAllText(file),
                File.GetLastWriteTime(file)));
        }

        scripts.Sort(static (left, right) =>
            string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));

        return scripts;
    }

    public void SaveToLibrary(string name, string source) =>
        WriteAtomic(LibraryFile(name), source);

    public void DeleteFromLibrary(string name) =>
        File.Delete(LibraryFile(name));

    /// <summary>
    /// The file a library entry lives in.
    /// </summary>
    /// <remarks>
    /// The name comes from a prompt the user typed into, so it is checked rather than
    /// trusted: a name carrying a separator or a device name would otherwise write outside
    /// the library directory. This refuses rather than silently rewriting the name,
    /// because a script saved under a name the user did not choose is worse than a refusal
    /// they can act on.
    /// </remarks>
    private string LibraryFile(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("a library script needs a name", nameof(name));

        if (name.AsSpan().ContainsAny(Path.GetInvalidFileNameChars()))
            throw new ArgumentException(
                $"'{name}' cannot be a file name; avoid \\ / : * ? \" < > |", nameof(name));

        string file = Path.Combine(_libraryPath, name + ".luau");

        // Catches the reserved device names, which are legal characters but not legal
        // names, and anything else the checks above let through.
        if (Path.GetDirectoryName(Path.GetFullPath(file)) != Path.GetFullPath(_libraryPath))
            throw new ArgumentException($"'{name}' is not a usable library name", nameof(name));

        return file;
    }

    // --------------------------------------------------------- run history

    public void RecordRun(string chunkName, string source, string outcome, string? error, double durationSeconds)
    {
        List<RunRecord> runs = ReadRuns();

        runs.Add(new RunRecord(chunkName, source, outcome, error, durationSeconds, DateTime.Now));

        if (runs.Count > MaxRuns)
            runs.RemoveRange(0, runs.Count - MaxRuns);

        WriteAtomic(_runsPath, JsonSerializer.Serialize(runs, Json));
    }

    /// <summary>The most recent runs, newest first.</summary>
    public IReadOnlyList<RunRecord> GetRuns(int limit = 200)
    {
        List<RunRecord> runs = ReadRuns();
        runs.Reverse();

        return limit < runs.Count ? runs.GetRange(0, limit) : runs;
    }

    public void ClearRuns() => File.Delete(_runsPath);

    private List<RunRecord> ReadRuns()
    {
        if (!File.Exists(_runsPath))
            return [];

        return JsonSerializer.Deserialize<List<RunRecord>>(File.ReadAllText(_runsPath), Json) ?? [];
    }

    // ------------------------------------------------------------ settings

    public string? GetSetting(string key) =>
        ReadSettings().TryGetValue(key, out string? value) ? value : null;

    public void SetSetting(string key, string value)
    {
        Dictionary<string, string> settings = ReadSettings();
        settings[key] = value;

        WriteAtomic(_settingsPath, JsonSerializer.Serialize(settings, Json));
    }

    private Dictionary<string, string> ReadSettings()
    {
        if (!File.Exists(_settingsPath))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        return JsonSerializer.Deserialize<Dictionary<string, string>>(
                   File.ReadAllText(_settingsPath), Json)
               ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Writes through a temporary file, so an interrupted write cannot leave a half-written
    /// settings or history file where the next launch will try to parse it.
    /// </summary>
    private static void WriteAtomic(string path, string contents)
    {
        string temporary = path + ".tmp";

        File.WriteAllText(temporary, contents);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Saves the settings that should survive a restart.</summary>
    public void SaveSettings(EmulatorSettings settings, Roblox.GameIdentity identity)
    {
        SetSetting("allowHttp", settings.AllowHttp ? "1" : "0");
        SetSetting("promptPerHost", settings.PromptPerHost ? "1" : "0");
        SetSetting("followRedirects", settings.FollowRedirects ? "1" : "0");
        SetSetting("httpTimeout", settings.HttpTimeout.TotalSeconds.ToString("R"));
        SetSetting("maxResponseBytes", settings.MaxResponseBytes.ToString());
        SetSetting("scriptTimeout", settings.ScriptTimeout.TotalSeconds.ToString("R"));
        SetSetting("warnDangerous", settings.WarnOnDangerousCalls ? "1" : "0");
        SetSetting("allowLoadstring", settings.AllowLoadstring ? "1" : "0");
        SetSetting("playSounds", settings.PlaySounds ? "1" : "0");
        SetSetting("logEnvironment", settings.LogEnvironment ? "1" : "0");
        SetSetting("logDefinedGlobalReads", settings.LogDefinedGlobalReads ? "1" : "0");
        SetSetting("logReturns", settings.LogReturns ? "1" : "0");
        SetSetting("executorName", settings.ExecutorName);
        SetSetting("hwid", settings.Hwid);
        SetSetting("userIdentifier", settings.UserIdentifier);

        // The emulator's own version is never saved, or an upgrade would go on reporting the
        // version it replaced.
        SetSetting("executorVersion",
            settings.ExecutorVersion == BuildInfo.Version ? "" : settings.ExecutorVersion);

        SetSetting("placeId", identity.PlaceId.ToString());
        SetSetting("gameId", identity.GameId.ToString());
        SetSetting("placeName", identity.PlaceName);
        SetSetting("creatorId", identity.CreatorId.ToString());
        SetSetting("creatorName", identity.CreatorName);
        SetSetting("creatorType", identity.CreatorType);
        SetSetting("localUserName", identity.LocalUserName);
        SetSetting("localUserId", identity.LocalUserId.ToString());
    }

    /// <summary>
    /// Restores saved settings.
    /// </summary>
    /// <remarks>
    /// <see cref="EmulatorSettings.AllowHttp"/> is deliberately restored - a user who
    /// enabled network access should not have to re-enable it every launch - but the
    /// per-host approvals are not persisted, so each session still asks about each host.
    /// </remarks>
    public void LoadSettings(EmulatorSettings settings, Roblox.GameIdentity identity)
    {
        if (GetSetting("allowHttp") is { } allowHttp)
            settings.AllowHttp = allowHttp == "1";

        if (GetSetting("promptPerHost") is { } prompt)
            settings.PromptPerHost = prompt == "1";

        if (GetSetting("followRedirects") is { } redirects)
            settings.FollowRedirects = redirects == "1";

        if (GetSetting("httpTimeout") is { } httpTimeout && double.TryParse(httpTimeout, out double ht) && ht > 0)
            settings.HttpTimeout = TimeSpan.FromSeconds(ht);

        if (GetSetting("maxResponseBytes") is { } maxResponse && long.TryParse(maxResponse, out long mr) && mr > 0)
            settings.MaxResponseBytes = mr;

        if (GetSetting("scriptTimeout") is { } scriptTimeout && double.TryParse(scriptTimeout, out double st) && st > 0)
            settings.ScriptTimeout = TimeSpan.FromSeconds(st);

        if (GetSetting("warnDangerous") is { } warn)
            settings.WarnOnDangerousCalls = warn == "1";

        if (GetSetting("allowLoadstring") is { } allowLoadstring)
            settings.AllowLoadstring = allowLoadstring == "1";

        if (GetSetting("playSounds") is { } playSounds)
            settings.PlaySounds = playSounds == "1";

        if (GetSetting("logEnvironment") is { } logEnvironment)
            settings.LogEnvironment = logEnvironment == "1";

        if (GetSetting("logDefinedGlobalReads") is { } logReads)
            settings.LogDefinedGlobalReads = logReads == "1";

        if (GetSetting("logReturns") is { } logReturns)
            settings.LogReturns = logReturns == "1";

        if (GetSetting("executorName") is { Length: > 0 } executorName)
            settings.ExecutorName = executorName;

        if (GetSetting("executorVersion") is { Length: > 0 } executorVersion)
            settings.ExecutorVersion = executorVersion;

        // Saved the first time it is needed, or it would be a different machine every launch
        // until the user happened to change some other setting.
        if (GetSetting("hwid") is { Length: > 0 } hwid)
            settings.Hwid = hwid;
        else
            SetSetting("hwid", settings.Hwid);

        if (GetSetting("userIdentifier") is { Length: > 0 } userIdentifier)
            settings.UserIdentifier = userIdentifier;
        else
            SetSetting("userIdentifier", settings.UserIdentifier);

        if (GetSetting("placeId") is { } placeId && long.TryParse(placeId, out long pid))
            identity.PlaceId = pid;

        if (GetSetting("gameId") is { } gameId && long.TryParse(gameId, out long gid))
            identity.GameId = gid;

        if (GetSetting("placeName") is { Length: > 0 } placeName)
            identity.PlaceName = placeName;

        // Without the creator a restored place reads CreatorId 0, which no published place has.
        if (GetSetting("creatorId") is { } creatorId && long.TryParse(creatorId, out long cid))
            identity.CreatorId = cid;

        if (GetSetting("creatorName") is { Length: > 0 } creatorName)
            identity.CreatorName = creatorName;

        if (GetSetting("creatorType") is { Length: > 0 } creatorType)
            identity.CreatorType = creatorType;

        if (GetSetting("localUserName") is { Length: > 0 } userName)
            identity.LocalUserName = userName;

        if (GetSetting("localUserId") is { } userId && long.TryParse(userId, out long uid))
            identity.LocalUserId = uid;
    }

    /// <summary>Nothing is held open; the files are read and written per call.</summary>
    public void Dispose()
    {
    }
}
