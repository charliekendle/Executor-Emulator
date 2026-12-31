namespace Emulator.Core.Logging;

/// <summary>
/// Picks, from the strings a run left alive that were not alive when it started, the ones
/// worth a line: text, whole, and not one of a hundred of the same shape.
/// </summary>
/// <remarks>
/// <para>Why it is needed at all: an obfuscated script decodes its strings at run time, so
/// a URL or a key check is nowhere in its source and reaches the log only if something hands
/// it to the environment. The heap has it regardless.</para>
///
/// <para>The rules, each against a kind of noise a decoder makes. A string built a character
/// at a time leaves every prefix behind, so a string that another one starts with is dropped
/// as a piece of it. A loop leaves <c>Part1</c> to <c>Part500</c>, so strings that differ only
/// in their digits are kept three to a shape. A key or a buffer is not text, so a string with
/// an invalid UTF-8 sequence or control characters is dropped. What is left is ranked
/// addresses first, then longest first, and cut at a limit with a count of the rest.</para>
///
/// <para>The emulator's own design; LeakD does something similar and none of its code is
/// here.</para>
/// </remarks>
public static class DecodedStrings
{
    public const int MinLength = 3;
    public const int MaxLength = 4096;
    public const int DefaultLimit = 200;
    private const int PerShape = 3;

    /// <summary>What was kept, in report order, and how many were left out and why.</summary>
    public sealed record Picked(List<string> Kept, int NotListed, int Pieces, int Alike);

    public static Picked Pick(IEnumerable<string> candidates, int limit = DefaultLimit)
    {
        var sorted = candidates
            .Where(IsText)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        // In ordinal order every string that starts with s comes straight after s.
        var whole = new List<string>(sorted.Count);
        int pieces = 0;

        for (int i = 0; i < sorted.Count; i++)
        {
            if (i + 1 < sorted.Count && sorted[i + 1].StartsWith(sorted[i], StringComparison.Ordinal))
                pieces++;
            else
                whole.Add(sorted[i]);
        }

        var shapes = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = new List<string>(whole.Count);
        int alike = 0;

        foreach (string s in whole)
        {
            string shape = Shape(s);
            int seen = shapes.GetValueOrDefault(shape);
            shapes[shape] = seen + 1;

            if (seen >= PerShape && !s.Contains("://", StringComparison.Ordinal))
                alike++;
            else
                kept.Add(s);
        }

        List<string> ranked = [.. kept
            .OrderByDescending(s => s.Contains("://", StringComparison.Ordinal))
            .ThenByDescending(s => s.Length)
            .ThenBy(s => s, StringComparer.Ordinal)];

        int notListed = Math.Max(0, ranked.Count - limit);
        if (notListed > 0)
            ranked.RemoveRange(limit, notListed);

        return new Picked(ranked, notListed, pieces, alike);
    }

    /// <summary>Text a reader can use: valid UTF-8, and no control characters but whitespace.</summary>
    private static bool IsText(string s)
    {
        foreach (char c in s)
        {
            if (c == '\uFFFD' || (char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
                return false;
        }

        return true;
    }

    /// <summary>A string with each run of digits as one <c>#</c>, so <c>Part7</c> and <c>Part17</c> are alike.</summary>
    private static string Shape(string s)
    {
        var shape = new System.Text.StringBuilder(s.Length);

        for (int i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i]))
                shape.Append(s[i]);
            else if (i == 0 || !char.IsAsciiDigit(s[i - 1]))
                shape.Append('#');
        }

        return shape.ToString();
    }
}
