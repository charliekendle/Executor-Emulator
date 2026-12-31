using System.Security.Cryptography;
using System.Text;

namespace Emulator.Core.Data;

/// <summary>
/// The user's own Roblox Open Cloud API key, encrypted on disk.
/// </summary>
/// <remarks>
/// Encrypted with DPAPI for the current Windows account, so the file is no use to another
/// account or on another machine. That is the whole of the protection: a program running as
/// the same user can decrypt it too.
/// <para>
/// It has a file of its own rather than a line in <c>settings.json</c>, which is plain text
/// and the kind of file people paste when asking for help. The key is not on
/// <see cref="EmulatorSettings"/> either: that object reaches every executor API, and nothing
/// a script can call should be holding it.
/// </para>
/// </remarks>
public sealed class OpenCloudKeyStore
{
    public const string FileName = "open-cloud-key.bin";

    private readonly string _path;

    public OpenCloudKeyStore(string storePath)
        : this(storePath, FileName)
    {
    }

    /// <param name="fileName">
    /// The file to keep it in, for another secret of the user's kept the same way: the
    /// script key is <c>script-key.bin</c>.
    /// </param>
    public OpenCloudKeyStore(string storePath, string fileName)
    {
        _path = Path.Combine(storePath, fileName);
    }

    /// <summary>The file the script key is kept in, beside the Open Cloud key.</summary>
    public const string ScriptKeyFileName = "script-key.bin";

    public bool HasKey => File.Exists(_path);

    public void Save(string key)
    {
        key = key.Trim();

        if (key.Length == 0)
            throw new ArgumentException("the key is empty", nameof(key));

        // A header value cannot hold these, and a key that was pasted with a line break in
        // the middle would otherwise be saved and then dropped from every request.
        if (key.Any(char.IsControl))
            throw new ArgumentException("the key contains a line break or control character", nameof(key));

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("the key is encrypted with Windows' DPAPI");

        byte[] encrypted = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(key), optionalEntropy: null, DataProtectionScope.CurrentUser);

        string temporary = _path + ".tmp";
        File.WriteAllBytes(temporary, encrypted);
        File.Move(temporary, _path, overwrite: true);
    }

    /// <summary>The saved key, or null if there is none.</summary>
    /// <exception cref="CryptographicException">
    /// The file was written by another Windows account or on another machine.
    /// </exception>
    public string? Load()
    {
        if (!HasKey)
            return null;

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("the key is encrypted with Windows' DPAPI");

        return Encoding.UTF8.GetString(ProtectedData.Unprotect(
            File.ReadAllBytes(_path), optionalEntropy: null, DataProtectionScope.CurrentUser));
    }

    public void Delete() => File.Delete(_path);
}
