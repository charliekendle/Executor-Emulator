using System.Reflection;
using System.Runtime.InteropServices;

namespace Emulator.Luau;

/// <summary>
/// Teaches the runtime where to find LuauHost.dll.
/// </summary>
/// <remarks>
/// In a published build the DLL sits next to the managed assemblies and the default
/// probing finds it. During development it lives in the CMake output directory, so
/// the resolver also walks up looking for <c>native/build/bin</c>. Without this,
/// running tests from the repo requires copying the DLL by hand.
/// </remarks>
internal static class NativeLibraryResolver
{
    private static int _registered;

    internal static void Register()
    {
        // Static constructors already guarantee single entry, but Register is public
        // enough within the assembly that an explicit guard costs nothing.
        if (Interlocked.Exchange(ref _registered, 1) == 1)
            return;

        NativeLibrary.SetDllImportResolver(typeof(NativeLibraryResolver).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LuauNative.Library, StringComparison.Ordinal))
            return IntPtr.Zero;

        foreach (string candidate in CandidatePaths())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr handle))
                return handle;
        }

        // Fall through to default probing so the error message names the library.
        return IntPtr.Zero;
    }

    private static IEnumerable<string> CandidatePaths()
    {
        string fileName = OperatingSystem.IsWindows() ? "LuauHost.dll"
            : OperatingSystem.IsMacOS() ? "libLuauHost.dylib"
            : "libLuauHost.so";

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, fileName);
        yield return Path.Combine(baseDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", fileName);

        // Development layout: <repo>/native/build/bin/LuauHost.dll
        for (DirectoryInfo? dir = new(baseDir); dir is not null; dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "native", "build", "bin", fileName);
        }
    }
}
