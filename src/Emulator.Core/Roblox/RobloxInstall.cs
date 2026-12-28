namespace Emulator.Core.Roblox;

/// <summary>
/// What the Roblox client installed on this machine can answer for the emulator: where
/// its content lives, and which version it is.
/// </summary>
/// <remarks>
/// The emulator never runs or attaches to Roblox. It reads the install the way any other
/// program reads a folder: <c>rbxasset://</c> resolves to a file under
/// <c>content\</c> (see <see cref="Http.ImageAssets"/>), and <c>version()</c> answers with
/// the player's own file version. Both are facts about the machine rather than about a
/// session, which is the only kind of answer available with no client running.
/// </remarks>
public static class RobloxInstall
{
    /// <summary>Where the client keeps one folder per installed version.</summary>
    public static string VersionsRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions");

    private static readonly Lazy<string?> LazyVersion = new(FindClientVersion);

    /// <summary>
    /// The newest installed player's version in Roblox's dotted form, or null if no
    /// player is installed.
    /// </summary>
    /// <remarks>
    /// Read once; a Roblox update during a session is not worth watching for, and the
    /// alternative is a directory walk on every <c>version()</c> call.
    /// </remarks>
    public static string? ClientVersion => LazyVersion.Value;

    /// <summary>
    /// Picks by version rather than by folder timestamp.
    /// </summary>
    /// <remarks>
    /// <see cref="Http.ImageAssets"/> orders content folders by write time, which is right
    /// for "where was a texture most recently written"; it is wrong here, because a folder
    /// touched by a repair is not the newest build. Studio and partial installs have no
    /// <c>RobloxPlayerBeta.exe</c> and are skipped - on the machine this was written for,
    /// two of five version folders had none.
    ///
    /// <para>The version is parsed out of <see cref="FileVersionInfo.FileVersion"/>'s text
    /// rather than read from the four integer parts beside it, because Roblox's last part
    /// does not fit in one. <c>FilePrivatePart</c> is 16 bits, so the real 7511605 came
    /// back as 40501 and <c>version()</c> reported 0.751.0.40501 - wrong, and wrong in the
    /// shape of a plausible build number, which is the failure this whole function exists
    /// to avoid. Measured against the installed client, not assumed.</para>
    /// </remarks>
    private static string? FindClientVersion()
    {
        var root = new DirectoryInfo(VersionsRoot);

        if (!root.Exists)
            return null;

        string? best = null;
        long[]? bestParts = null;

        foreach (DirectoryInfo version in root.EnumerateDirectories())
        {
            string player = Path.Combine(version.FullName, "RobloxPlayerBeta.exe");

            if (!File.Exists(player))
                continue;

            if (ParseVersion(System.Diagnostics.FileVersionInfo.GetVersionInfo(player).FileVersion)
                is not var (text, parts))
            {
                continue;
            }

            if (bestParts is null || Compare(parts, bestParts) > 0)
                (best, bestParts) = (text, parts);
        }

        return best;
    }

    /// <summary>
    /// Turns <c>"0, 751, 0, 7511605"</c> into <c>"0.751.0.7511605"</c> and its parts.
    /// </summary>
    /// <remarks>
    /// The resource stores the four parts comma-separated; Roblox writes them with dots.
    /// Anything that is not four whole numbers is skipped rather than reported in a shape
    /// a script would read as a version.
    /// </remarks>
    private static (string Text, long[] Parts)? ParseVersion(string? fileVersion)
    {
        if (string.IsNullOrWhiteSpace(fileVersion))
            return null;

        string[] fields = fileVersion.Split([',', '.'], StringSplitOptions.TrimEntries);

        if (fields.Length != 4)
            return null;

        var parts = new long[4];

        for (int i = 0; i < 4; i++)
        {
            if (!long.TryParse(fields[i], out parts[i]))
                return null;
        }

        return (string.Join('.', parts), parts);
    }

    private static int Compare(long[] left, long[] right)
    {
        for (int i = 0; i < 4; i++)
        {
            int order = left[i].CompareTo(right[i]);

            if (order != 0)
                return order;
        }

        return 0;
    }
}
