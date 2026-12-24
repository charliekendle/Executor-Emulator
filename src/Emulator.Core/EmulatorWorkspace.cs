namespace Emulator.Core;

/// <summary>
/// The single directory that emulated filesystem calls are confined to.
/// </summary>
/// <remarks>
/// Every path a script supplies is resolved against <see cref="RootPath"/> and then
/// checked to still be inside it. The check is done on the fully resolved path rather
/// than on the input text, so <c>..</c> segments, absolute paths, UNC paths and
/// symlink-free tricks all collapse to the same comparison. Reparse points are
/// rejected outright, because resolving them would otherwise be a way out of the root.
/// </remarks>
public sealed class EmulatorWorkspace
{
    /// <summary>Mirrors the layout executors expose, so scripts that expect these exist find them.</summary>
    private static readonly string[] DefaultFolders = ["workspace", "autoexec", "scripts", "downloads"];

    public string RootPath { get; }

    public EmulatorWorkspace(string rootPath)
    {
        RootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        Directory.CreateDirectory(RootPath);

        foreach (string folder in DefaultFolders)
            Directory.CreateDirectory(Path.Combine(RootPath, folder));
    }

    public static EmulatorWorkspace CreateDefault()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExecutorEmulator",
            "workspace");

        return new EmulatorWorkspace(root);
    }

    /// <summary>
    /// Resolves a script-supplied path to a real path inside the workspace.
    /// </summary>
    /// <exception cref="SandboxViolationException">
    /// Thrown when the path escapes the workspace, names a reserved device, or passes
    /// through a reparse point.
    /// </exception>
    public string Resolve(string scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath))
            throw new SandboxViolationException("the path is empty");

        if (scriptPath.Contains('\0'))
            throw new SandboxViolationException("the path contains a NUL character");

        // Reject Windows device names outright; they are not files and opening one can
        // block or have side effects well outside the workspace.
        string leaf = Path.GetFileNameWithoutExtension(scriptPath);
        if (ReservedDeviceNames.Contains(leaf))
            throw new SandboxViolationException($"'{leaf}' is a reserved device name");

        // An absolute or rooted path from a script is always a mistake or an attempt to
        // escape; treat it as relative to the workspace rather than honouring the root.
        string relative = scriptPath.Replace('\\', '/').TrimStart('/');
        if (Path.IsPathRooted(relative))
            relative = relative[Path.GetPathRoot(relative)!.Length..];

        string combined = Path.GetFullPath(Path.Combine(RootPath, relative));

        if (!IsInsideRoot(combined))
            throw new SandboxViolationException($"'{scriptPath}' resolves outside the emulator workspace");

        EnsureNoReparsePoint(combined);

        return combined;
    }

    private bool IsInsideRoot(string fullPath)
    {
        if (string.Equals(fullPath, RootPath, StringComparison.OrdinalIgnoreCase))
            return true;

        // Compare with the separator attached so that a sibling directory whose name
        // merely starts with the root's name (workspace2 next to workspace) is not
        // mistaken for a child.
        string prefix = RootPath + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Walks from the workspace root down to the target looking for reparse points.
    /// </summary>
    /// <remarks>
    /// GetFullPath does not follow links, so a junction placed inside the workspace
    /// would otherwise pass the containment check while pointing anywhere on disk.
    /// </remarks>
    private void EnsureNoReparsePoint(string fullPath)
    {
        for (string? current = fullPath;
             current is not null && current.Length > RootPath.Length;
             current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                continue; // not created yet, nothing to follow
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new SandboxViolationException($"'{current}' is a link and is not followed by the sandbox");
        }
    }

    /// <summary>Renders a real path back as the workspace-relative path a script would use.</summary>
    public string ToScriptPath(string fullPath)
    {
        string relative = Path.GetRelativePath(RootPath, fullPath);
        return relative.Replace('\\', '/');
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };
}

/// <summary>Raised when a script tries to reach outside its sandbox.</summary>
public sealed class SandboxViolationException(string message) : Exception(message);
