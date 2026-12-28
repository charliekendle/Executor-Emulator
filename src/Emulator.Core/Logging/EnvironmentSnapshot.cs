using System.Text;
using Emulator.Core.Roblox;
using Emulator.Luau;

namespace Emulator.Core.Logging;

/// <summary>
/// A written dump of what the emulated environment contains right now: every global, what
/// kind of value it is, and whether it is the executor's own or a stand-in for the Roblox
/// engine.
/// </summary>
/// <remarks>
/// The log says what a script asked for; this says what there was to ask for. The pair is
/// what makes a failed run readable - a script reaching for something absent shows as a
/// miss in the log, and this says what the near misses were.
///
/// Runs between runs, on the VM thread, through <c>QueryAsync</c>. Unlike the tracer it is
/// not inside a host frame, so it may use <see cref="Lua.Next"/> and the rest; it still
/// avoids anything that would call a script's own metamethod, because a table a script
/// stored in the environment can carry one.
/// </remarks>
public static class EnvironmentSnapshot
{
    public static string Build(ExecutorEnvironment environment)
    {
        Lua L = environment.Vm.Main;
        var text = new StringBuilder();

        text.AppendLine("ENVIRONMENT SNAPSHOT");
        text.AppendLine($"Taken {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine($"Luau {LuauVm.NativeVersion}");
        text.AppendLine();

        int baseTop = L.Top;

        try
        {
            environment.Vm.PushGlobalEnv(L);
            List<Entry> shared = ReadKeys(L, L.Top);
            L.Pop();

            L.PushValue(Lua.GlobalsIndex);
            List<Entry> globals = ReadKeys(L, L.Top);
            L.Pop();

            // A name in both is the shared table's: that is the one a script reads, since
            // __index only runs when the shared table misses.
            var sharedNames = shared.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);

            Section(text, "SET BY A SCRIPT OR THE EXECUTOR (getgenv)", shared);
            Section(text, "DEFINED BY THE EMULATOR", globals.Where(e => !sharedNames.Contains(e.Name)));
        }
        finally
        {
            L.Top = baseTop;
        }

        AppendModel(text, environment);
        return text.ToString();
    }

    private sealed record Entry(string Name, string Type, string Origin)
    {
        public string Line => Origin.Length == 0
            ? $"  {Name,-28} {Type}"
            : $"  {Name,-28} {Type} ({Origin})";
    }

    /// <summary>
    /// Every key of the table at <paramref name="index"/>, with the kind of value it
    /// holds. One level deep: what is inside <c>table.concat</c>'s table is the standard
    /// library, and listing all of it would bury the executor's own names.
    /// </summary>
    private static List<Entry> ReadKeys(Lua L, int index)
    {
        var entries = new List<Entry>();

        L.PushNil();

        while (L.Next(index))
        {
            // Key at -2, value at -1. The key is read without ToStringValue, which would
            // coerce a numeric key in place and break the iteration.
            if (L.TypeOf(-2) == LuaType.String)
                entries.Add(new Entry(L.ToStringValue(-2)!, L.TypeName(-1), OriginOf(L, -1)));

            L.Pop();
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return entries;
    }

    private static string OriginOf(Lua L, int index)
    {
        if (L.TypeOf(index) != LuaType.Function)
            return "";

        if (!L.IsCClosure(index))
            return "Luau";

        return L.IsExecutorCClosure(index) ? "executor" : "engine";
    }

    private static void Section(StringBuilder text, string heading, IEnumerable<Entry> entries)
    {
        Entry[] listed = entries.ToArray();

        text.AppendLine($"{heading} - {listed.Length}");

        if (listed.Length == 0)
            text.AppendLine("  (none)");

        foreach (Entry entry in listed)
            text.AppendLine(entry.Line);

        text.AppendLine();
    }

    /// <summary>The emulated client's own state, which is not in any table of globals.</summary>
    private static void AppendModel(StringBuilder text, ExecutorEnvironment environment)
    {
        RobloxBridge bridge = environment.Roblox.Bridge;

        text.AppendLine("EMULATED CLIENT");
        text.AppendLine($"  place                        {environment.Identity.PlaceId} ({(environment.Identity.Resolved ? environment.Identity.PlaceName : "not resolved")})");
        text.AppendLine($"  instances known to the VM    {bridge.KnownInstances.Count}");
        text.AppendLine($"  DataModel children           {bridge.DataModel?.Children.Count ?? 0}");

        if (bridge.DataModel is { } dataModel)
        {
            foreach (RobloxInstance child in dataModel.Children)
                text.AppendLine($"    {child.Name} ({child.ClassName}) - {child.Children.Count} child(ren)");
        }

        text.AppendLine();

        string[] approximated = environment.Context.ApproximatedCalls.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        text.AppendLine($"APPROXIMATED THIS SESSION - {approximated.Length}");

        if (approximated.Length == 0)
            text.AppendLine("  (none)");

        foreach (string call in approximated)
            text.AppendLine($"  {call}");
    }
}
