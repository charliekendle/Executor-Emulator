using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// Conversions between Luau tables and .NET dictionaries, for APIs that take or return
/// option tables (<c>request{...}</c> and friends).
/// </summary>
internal static class LuaTableHelpers
{
    /// <summary>
    /// Reads a string field, accepting either capitalisation.
    /// </summary>
    /// <remarks>
    /// Executors are inconsistent here - Synapse documents <c>Url</c> while a great deal
    /// of published code writes <c>url</c>, and both work in practice. Accepting both
    /// avoids scripts failing on a detail that is not really part of the API.
    /// </remarks>
    public static string? GetStringField(Lua L, int tableIdx, string name)
    {
        int idx = L.AbsIndex(tableIdx);

        foreach (string candidate in Variants(name))
        {
            L.GetField(idx, candidate);
            if (L.IsString(-1))
            {
                string? value = L.ToStringValue(-1);
                L.Pop();
                return value;
            }

            L.Pop();
        }

        return null;
    }

    public static bool TryGetTableField(Lua L, int tableIdx, string name)
    {
        int idx = L.AbsIndex(tableIdx);

        foreach (string candidate in Variants(name))
        {
            L.GetField(idx, candidate);
            if (L.IsTable(-1))
                return true;

            L.Pop();
        }

        return false;
    }

    private static IEnumerable<string> Variants(string name)
    {
        yield return name;

        if (name.Length > 0 && char.IsUpper(name[0]))
            yield return char.ToLowerInvariant(name[0]) + name[1..];
        else if (name.Length > 0)
            yield return char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Reads a table of string keys to string values, as used for HTTP headers.
    /// Non-string values are coerced with tostring, matching how executors treat them.
    /// </summary>
    public static Dictionary<string, string> ReadStringMap(Lua L, int tableIdx)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int idx = L.AbsIndex(tableIdx);

        if (!L.IsTable(idx))
            return result;

        L.PushNil();
        while (L.Next(idx))
        {
            // Read the key without coercing it in place: converting a numeric key to a
            // string would corrupt the iteration state that lua_next depends on.
            if (L.TypeOf(-2) == LuaType.String)
            {
                string key = L.ToStringValue(-2) ?? "";
                string value = L.TypeOf(-1) switch
                {
                    LuaType.String => L.ToStringValue(-1) ?? "",
                    LuaType.Number => L.ToNumber(-1).ToString("R"),
                    LuaType.Boolean => L.ToBoolean(-1) ? "true" : "false",
                    _ => L.ToDisplayString(-1),
                };

                if (key.Length > 0)
                    result[key] = value;
            }

            L.Pop(); // value; key stays for the next iteration
        }

        return result;
    }

    /// <summary>Pushes a dictionary as a Luau table of string keys to string values.</summary>
    public static void PushStringMap(Lua L, IReadOnlyDictionary<string, string> map)
    {
        L.CreateTable(0, map.Count);

        foreach (KeyValuePair<string, string> kvp in map)
        {
            L.PushString(kvp.Value);
            L.SetField(-2, kvp.Key);
        }
    }
}
