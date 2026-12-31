using System.Security.Cryptography;

namespace Emulator.Core;

/// <summary>
/// How much the emulator is allowed to do on a script's behalf.
/// </summary>
/// <remarks>
/// The defaults are deliberately restrictive: network access is off until the user
/// turns it on, and downloaded code is never executed automatically. These are the
/// knobs the Settings pane edits.
/// </remarks>
public sealed class EmulatorSettings
{
    /// <summary>
    /// Master switch for outbound HTTP. With this off, every HTTP API fails with an
    /// explicit "not permitted" error instead of silently returning empty content.
    /// </summary>
    public bool AllowHttp { get; set; }

    /// <summary>
    /// When set, each distinct host must be approved once before requests to it are
    /// made. The approval callback is supplied by the UI.
    /// </summary>
    public bool PromptPerHost { get; set; } = true;

    /// <summary>Hosts the user has already approved for this session.</summary>
    public HashSet<string> ApprovedHosts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hosts the user has explicitly refused; requests fail without re-prompting.</summary>
    public HashSet<string> BlockedHosts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Cap on a single response body. A script that fetches something enormous should
    /// fail loudly rather than exhaust memory.
    /// </summary>
    public long MaxResponseBytes { get; set; } = 16 * 1024 * 1024;

    public TimeSpan ScriptTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Cap on a file written through writefile/appendfile.</summary>
    public long MaxFileBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>
    /// What <c>identifyexecutor()</c> reports. Left honest by default - claiming to be
    /// a real executor would make scripts take code paths this emulator cannot honour.
    /// </summary>
    public string ExecutorName { get; set; } = DefaultExecutorName;

    public const string DefaultExecutorName = "ExecutorEmulator";

    /// <summary>
    /// The second value <c>identifyexecutor()</c> returns: the version of the executor named
    /// by <see cref="ExecutorName"/>, or the emulator's own where that is not known.
    /// </summary>
    public string ExecutorVersion { get; set; } = BuildInfo.Version;

    /// <summary>
    /// What <c>gethwid()</c> returns. Made up, and never derived from this machine: a script
    /// that asks is usually about to send the answer somewhere.
    /// </summary>
    public string Hwid { get; set; } = NewHwid();

    /// <summary>64 random hex digits, the shape of the hashes executors return.</summary>
    public static string NewHwid() => RandomNumberGenerator.GetHexString(64, lowercase: true);

    /// <summary>
    /// Follow HTTP redirects. Off by default so the HTTP Inspector shows the 301/302
    /// rather than hiding it behind the final response.
    /// </summary>
    public bool FollowRedirects { get; set; }

    /// <summary>
    /// User-Agent sent with the emulator's <em>own</em> requests - the place lookup and the
    /// icon fetch. Not a Roblox string: those are this tool talking, not a script, and
    /// pretending otherwise would misrepresent it to the servers it talks to.
    /// </summary>
    public string UserAgent { get; set; } = "ExecutorEmulator/1.0 (+local script analysis)";

    /// <summary>
    /// User-Agent sent with a request the emulated engine makes on a script's behalf:
    /// <c>game:HttpGet</c>, <c>HttpGetAsync</c>, <c>HttpPost</c> and <c>HttpService</c>.
    /// </summary>
    /// <remarks>
    /// This one <em>is</em> the real client's string, and it has to be. It is not a claim
    /// about what this tool is - the comment on <see cref="UserAgent"/> covers that, and
    /// still does for the emulator's own traffic. It is a claim about what made the
    /// request, and in a real executor that is the engine's own HTTP stack, which sends
    /// exactly this. Script delivery services gate on it: Luarmor's CDN serves its
    /// "your executor is not supported by Luarmor" stub to every other User-Agent, which
    /// is what any loader built on it hit here. Checked with a request, not assumed -
    /// <c>Roblox/WinInet</c> returns the bootstrapper and anything else returns the stub.
    /// </remarks>
    public string ClientUserAgent { get; set; } = "Roblox/WinInet";

    /// <summary>
    /// What the <c>PREFIX-User-Identifier</c> header on <c>request</c> reports: the user
    /// behind the executor account, as against <see cref="Hwid"/>, which is the machine.
    /// Made up, like the HWID, and never derived from anything real.
    /// </summary>
    public string UserIdentifier { get; set; } = NewUserIdentifier();

    /// <summary>32 random hex digits, the shape of the identifiers executors send.</summary>
    public static string NewUserIdentifier() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>Warn in the console when a script calls an API flagged as sensitive.</summary>
    public bool WarnOnDangerousCalls { get; set; } = true;

    /// <summary>
    /// Whether <c>loadstring</c> will compile and run a string of Luau.
    /// </summary>
    /// <remarks>
    /// Off by default, and that default is the point. The rest of the sandbox - no
    /// injection, a confined filesystem, gated network, a timeout, a stop button - is
    /// what contains a script once it is running, and none of it is weakened by
    /// loadstring: a fetch still goes through the HTTP Inspector and is still recorded.
    /// What loadstring changes is the moment of decision. It collapses "fetch a script"
    /// into "run a script" in one call, so a pasted loader could be running before anyone
    /// has read what it pulled down. Requiring the user to turn it on is what keeps that
    /// a deliberate act rather than an accident.
    ///
    /// With it off, <c>loadstring</c> still exists and raises an error saying why, rather
    /// than being absent - a script calling it gets an explanation instead of "attempt to
    /// call a nil value".
    /// </remarks>
    public bool AllowLoadstring { get; set; }

    /// <summary>
    /// Whether the window plays the sounds a script starts. A script reads the same either way.
    /// </summary>
    public bool PlaySounds { get; set; } = true;

    /// <summary>
    /// Whether the Environment Log records what a script asks of the environment.
    /// </summary>
    /// <remarks>
    /// Off by default because it is not free: with it on, every call a script makes into
    /// the emulated environment allocates a line, and a script in a tight loop over
    /// instance properties can produce tens of thousands a second. With it off the
    /// dispatcher's extra cost is one check (see <see cref="ExecutorEnvironment"/>), which
    /// is why this is a switch rather than something always on and filtered afterwards.
    /// </remarks>
    public bool LogEnvironment { get; set; }

    /// <summary>
    /// Whether the log records reads of globals the emulator <em>does</em> define, as well
    /// as the misses. See <see cref="Logging.EnvironmentLog.RecordDefinedGlobalReads"/>.
    /// </summary>
    public bool LogDefinedGlobalReads { get; set; }

    /// <summary>Whether the log records what each call returned, as its own line.</summary>
    public bool LogReturns { get; set; } = true;

    /// <summary>
    /// Whether the log lists the strings each run built that its source does not hold.
    /// See <see cref="Logging.EnvironmentLog.RecordDecodedStrings"/>.
    /// </summary>
    public bool LogDecodedStrings { get; set; } = true;

    /// <summary>
    /// The global names the script key is set under before each run. The key itself is not
    /// here: it is the user's secret and is kept encrypted (<see cref="ScriptKey"/>).
    /// </summary>
    public List<string> ScriptKeyNames { get; set; } = [.. ScriptKey.DefaultNames];

    /// <summary>
    /// How the Environment Log tab shows a run: <c>Lines</c>, one action a line
    /// (<see cref="Logging.EnvironmentLines"/>), or <c>Luau</c>, the run written back out as
    /// a script (<see cref="Logging.EnvironmentScript"/>).
    /// </summary>
    public string EnvLogView { get; set; } = "Lines";

    /// <summary>Whether the Lines view folds repeated lines and blocks into one with a count.</summary>
    public bool EnvLogFold { get; set; } = true;
}
