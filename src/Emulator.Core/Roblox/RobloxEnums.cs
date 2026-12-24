namespace Emulator.Core.Roblox;

/// <summary>One item of an enum: its name and Roblox's own numeric value.</summary>
public readonly record struct RobloxEnumItem(string Name, int Value);

/// <summary>
/// Every enum Roblox defines, read from the reflection database.
/// </summary>
/// <remarks>
/// This was a hand-written table of 34 enums whose item values were positional, so
/// <c>Enum.KeyCode.Space.Value</c> was 7 where Roblox says 32 - a script comparing
/// <c>.Value</c> against a hardcoded number got a wrong answer and no error. The database
/// carries all 682 enums with their real values, which is the whole reason to prefer it.
/// <para>
/// Items are ordered by value, because that is the order <c>GetEnumItems</c> returns them
/// in and a dictionary has no order of its own. Values are unique within an enum
/// throughout the database, so the order is total.
/// </para>
/// Reading an undefined member of a defined enum raises an error rather than yielding
/// nil, so a typo surfaces at the point of use.
/// </remarks>
internal static class RobloxEnums
{
    private static readonly Lazy<IReadOnlyDictionary<string, RobloxEnumItem[]>> LazyDefinitions =
        new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyDictionary<string, RobloxEnumItem[]> Definitions => LazyDefinitions.Value;

    private static IReadOnlyDictionary<string, RobloxEnumItem[]> Build()
    {
        var result = new Dictionary<string, RobloxEnumItem[]>(
            RobloxReflection.Enums.Count,
            StringComparer.Ordinal);

        foreach ((string enumName, IReadOnlyDictionary<string, int> items) in RobloxReflection.Enums)
        {
            RobloxEnumItem[] ordered = new RobloxEnumItem[items.Count];
            int next = 0;

            foreach ((string itemName, int value) in items)
                ordered[next++] = new RobloxEnumItem(itemName, value);

            Array.Sort(ordered, static (left, right) => left.Value.CompareTo(right.Value));
            result[enumName] = ordered;
        }

        return result;
    }
}
