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
    /// Follow HTTP redirects. Off by default so the HTTP Inspector shows the 301/302
    /// rather than hiding it behind the final response.
    /// </summary>
    public bool FollowRedirects { get; set; }

    /// <summary>
    /// User-Agent sent with emulated requests. Not a Roblox string: pretending to be
    /// the Roblox client would misrepresent this tool to the servers it talks to.
    /// </summary>
    public string UserAgent { get; set; } = "ExecutorEmulator/1.0 (+local script analysis)";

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
}
