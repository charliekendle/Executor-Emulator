namespace Emulator.Core.Roblox;

/// <summary>Reads the files <c>rbxasset://</c> names, out of the installed Roblox.</summary>
/// <remarks>The paths come from an untrusted script, so nothing outside the folders is opened.</remarks>
internal static class RobloxContent
{
    /// <summary>The file, or why there is none.</summary>
    /// <param name="folders">Where to look, best first.</param>
    /// <param name="path">What follows <c>rbxasset://</c>.</param>
    public static (byte[]? Bytes, string? Reason) Read(IReadOnlyList<string> folders, string path, int maxBytes)
    {
        if (folders.Count == 0)
            return (null, "rbxasset:// needs Roblox installed on this PC");

        // A colon would name a drive or an alternate stream of a file.
        if (path.Contains(':') || path.Contains('\0'))
            return (null, "not a path inside Roblox's content folder");

        foreach (string folder in folders)
        {
            string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            string file = Path.GetFullPath(Path.Combine(root, path.TrimStart('/', '\\')));

            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return (null, "not a path inside Roblox's content folder");

            var info = new FileInfo(file);

            if (!info.Exists)
                continue;

            if (info.Length > maxBytes)
                return (null, "the file is too large");

            try
            {
                return (File.ReadAllBytes(file), null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, ex.Message);
            }
        }

        return (null, "no such file in the installed Roblox");
    }

    /// <summary>The content folders of every installed version, newest first.</summary>
    public static IReadOnlyList<string> FindFolders()
    {
        var versions = new DirectoryInfo(RobloxInstall.VersionsRoot);

        if (!versions.Exists)
            return [];

        return [.. versions.EnumerateDirectories()
            .OrderByDescending(version => version.LastWriteTimeUtc)
            .SelectMany(version => new[] { "content", "ExtraContent" }
                .Select(name => Path.Combine(version.FullName, name)))
            .Where(Directory.Exists)];
    }
}
