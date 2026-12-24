using System.Reflection;

namespace Emulator.Core;

/// <summary>
/// The build's version, read from assembly metadata rather than retyped.
/// </summary>
/// <remarks>
/// <c>Version</c> in <c>Directory.Build.props</c> is the single source. It used to be
/// repeated as a literal in the About box and in
/// <see cref="EmulatorSettings.ExecutorVersion"/>, which <c>identifyexecutor()</c>
/// reports - so a release could tag one number and tell scripts another, and the
/// script-visible one is the copy nobody would think to update.
/// </remarks>
public static class BuildInfo
{
    /// <summary>The three-part version, such as <c>0.1.0</c>.</summary>
    public static string Version { get; } = Read();

    private static string Read()
    {
        string? informational = typeof(BuildInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        // SourceLink and CI builds append "+<commit>"; the version is the part before it.
        if (informational is { Length: > 0 })
            return informational.Split('+')[0];

        // AssemblyVersion is always present, but is four-part and loses any pre-release
        // suffix, so it is the fallback rather than the first choice.
        return typeof(BuildInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
