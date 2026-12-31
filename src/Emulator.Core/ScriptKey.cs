namespace Emulator.Core;

/// <summary>
/// The user's key for a paid or gated script, and the global names to put it under.
/// </summary>
/// <remarks>
/// <para>Loaders read the key from wherever their documentation told the user to put it:
/// Luarmor's <c>script_key = "..."</c> is a bare global, others say <c>getgenv().Key</c> or
/// <c>_G.key</c>. A real executor runs the user's line that sets it before the loader; this sets
/// the same names in every table a script could read them from - the executor's shared globals
/// (which a bare name and <c>getgenv()</c> both read), Luau's <c>_G</c> and Roblox's
/// <c>shared</c> - so the user does not have to edit the script.</para>
///
/// <para>Set before each run and taken out again before the next if the key or a name went, so
/// removing the key really removes it. A script that sets the name itself wins, because its line
/// runs after this.</para>
///
/// <para>It never travels on <see cref="EmulatorSettings"/>, which every executor API can reach,
/// and the environment log writes it as <see cref="Placeholder"/>.</para>
/// </remarks>
public sealed record ScriptKey(string Value, IReadOnlyList<string> Names)
{
    /// <summary>The names most loaders read, in the spellings their instructions give.</summary>
    public static readonly IReadOnlyList<string> DefaultNames =
    [
        "script_key", "scriptkey", "ScriptKey", "scriptKey", "SCRIPT_KEY",
        "key", "Key", "KEY", "_key", "UserKey", "userKey", "LicenseKey", "license_key",
    ];

    /// <summary>What the environment log writes in place of the key.</summary>
    public const string Placeholder = "<script_key>";

    /// <summary>
    /// Writes <paramref name="text"/> with the key and its URL-encoded form replaced by
    /// <see cref="Placeholder"/>. A key under four characters is left alone, since replacing
    /// it would rewrite unrelated text.
    /// </summary>
    public static string Redact(string text, string? key)
    {
        if (key is null || key.Length < 4)
            return text;

        text = text.Replace(key, Placeholder, StringComparison.Ordinal);

        string encoded = Uri.EscapeDataString(key);
        if (encoded != key)
            text = text.Replace(encoded, Placeholder, StringComparison.Ordinal);

        return text;
    }

    /// <summary>The names to use, from the user's list: trimmed, valid Luau names, each once.</summary>
    public static List<string> CleanNames(IEnumerable<string> names) =>
    [.. names
        .Select(n => n.Trim())
        .Where(n => n.Length > 0 && !char.IsAsciiDigit(n[0]) && n.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        .Distinct(StringComparer.Ordinal)];
}
