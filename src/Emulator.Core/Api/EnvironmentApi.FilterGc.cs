using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// <c>filtergc</c>, which is <c>getgc</c> with the search written down instead of left to
/// the caller's loop.
/// </summary>
/// <remarks>
/// It inherits <c>getgc</c>'s one real limitation - the candidates are what is
/// <em>reachable</em>, not what the collector holds - and nothing here hides that; the
/// same note goes to the console.
/// <para>
/// Three things the published documentation does not settle, decided here and written
/// down because a caller has to be able to tell a miss from a mistake:
/// </para>
/// <list type="bullet">
/// <item><description>An option key the filter does not define <b>raises</b>. Ignoring it
/// would leave every remaining criterion satisfied, so a typo like <c>Constant</c> would
/// not narrow the search at all and would answer with whatever the walk reached first - a
/// wrong answer wearing the shape of a right one.</description></item>
/// <item><description>An option of the wrong type raises for the same reason, naming the
/// type it wanted.</description></item>
/// <item><description><c>returnOne</c> with nothing matching gives <b>nil</b>, for tables
/// as well as functions. The docs declare the table overload as a table of one, but every
/// example on the page compares the result against a table directly, so one value is what
/// callers are written against.</description></item>
/// </list>
/// <para>
/// <c>Constants</c>, <c>Upvalues</c> and <c>Hash</c> exclude C closures rather than
/// erroring on them: a C closure has no constants or instructions, so it cannot satisfy
/// those filters, and the documentation says as much.
/// </para>
/// </remarks>
public sealed partial class EnvironmentApi
{
    private static readonly string[] FunctionFilterOptions =
        ["Name", "IgnoreExecutor", "Hash", "Constants", "Upvalues"];

    private static readonly string[] TableFilterOptions =
        ["Keys", "Values", "KeyValuePairs", "Metatable"];

    private static int FilterGc(Lua L, ExecutorContext context)
    {
        string filterType = L.CheckString(1);

        bool wantFunctions = filterType == "function";
        if (!wantFunctions && filterType != "table")
            return L.RaiseError($"filtergc: filter type must be \"function\" or \"table\", got \"{filterType}\"");

        L.CheckTable(2);
        bool returnOne = L.OptBoolean(3, false);

        int optionsIdx = L.AbsIndex(2);
        if (ValidateFilterOptions(L, optionsIdx, wantFunctions) < 0)
            return -1;

        context.NoteApproximated(
            "filtergc",
            "searches the objects reachable from the registry, globals and executor environment, " +
            "as getgc does. Luau exposes no API to walk the collector itself.");

        // Candidates first, as one table on the stack: the walk is recursive and must not
        // be interleaved with the filtering, which pushes and pops around the stack.
        var visited = new HashSet<IntPtr>();
        var collected = new List<int>();

        L.CreateTable(64, 0);
        int candidatesIdx = L.AbsIndex(-1);

        L.PushValue(Lua.RegistryIndex);
        Walk(L, candidatesIdx, visited, collected, includeTables: true, depth: 0);
        L.Pop();

        L.PushValue(Lua.GlobalsIndex);
        Walk(L, candidatesIdx, visited, collected, includeTables: true, depth: 0);
        L.Pop();

        context.Vm.PushGlobalEnv(L);
        Walk(L, candidatesIdx, visited, collected, includeTables: true, depth: 0);
        L.Pop();

        L.CreateTable(8, 0);
        int resultIdx = L.AbsIndex(-1);
        int matches = 0;

        for (int i = 1; i <= collected.Count; i++)
        {
            L.RawGetI(candidatesIdx, i);
            int candidate = L.AbsIndex(-1);

            bool rightType = wantFunctions ? L.IsFunction(candidate) : L.IsTable(candidate);
            bool matched = rightType && (wantFunctions
                ? MatchesFunctionFilter(L, candidate, optionsIdx, context)
                : MatchesTableFilter(L, candidate, optionsIdx));

            if (!matched)
            {
                L.Pop();
                continue;
            }

            if (returnOne)
                return 1;

            matches++;
            L.RawSetI(resultIdx, matches);
        }

        if (returnOne)
        {
            L.PushNil();
            return 1;
        }

        return 1;
    }

    /// <summary>
    /// Checks every key of the options table against the filter's own set, and every
    /// value against the type that option takes. Returns -1 having raised.
    /// </summary>
    private static int ValidateFilterOptions(Lua L, int optionsIdx, bool wantFunctions)
    {
        string[] known = wantFunctions ? FunctionFilterOptions : TableFilterOptions;
        string filterType = wantFunctions ? "function" : "table";

        L.PushNil();
        while (L.Next(optionsIdx))
        {
            // Only read the key as a string once its type says it is one: lua_tolstring
            // rewrites a number key in place, which would lose lua_next its place.
            string? key = L.TypeOf(-2) == LuaType.String ? L.ToStringValue(-2) : null;

            if (key is null || Array.IndexOf(known, key) < 0)
            {
                string shown = key ?? L.TypeName(-2);
                L.Pop(2);
                return L.RaiseError(
                    $"filtergc: '{shown}' is not a {filterType} filter option " +
                    $"(expected one of {string.Join(", ", known)})");
            }

            LuaType expected = key switch
            {
                "Name" or "Hash" => LuaType.String,
                "IgnoreExecutor" => LuaType.Boolean,
                _ => LuaType.Table,
            };

            if (L.TypeOf(-1) != expected)
            {
                string got = L.TypeName(-1);
                L.Pop(2);
                return L.RaiseError(
                    $"filtergc: filter option '{key}' must be a {L.TypeNameOfType(expected)}, got {got}");
            }

            L.Pop();
        }

        return 0;
    }

    private static bool MatchesFunctionFilter(Lua L, int fIdx, int optionsIdx, ExecutorContext context)
    {
        bool isCClosure = L.IsCClosure(fIdx);

        bool ignoreExecutor = true;
        if (L.RawGetField(optionsIdx, "IgnoreExecutor") != LuaType.Nil)
            ignoreExecutor = L.ToBoolean(-1);
        L.Pop();

        if (ignoreExecutor && HookApi.IsExecutorClosure(L, fIdx, context))
            return false;

        if (L.RawGetField(optionsIdx, "Name") != LuaType.Nil)
        {
            string wanted = L.ToStringValue(-1)!;
            L.Pop();

            // A negative level is "the function at this stack index", as in
            // isexecutorclosure; the name is the proto's own debug name.
            if (!L.GetInfo(-(L.Top - fIdx + 1), out _, out string name, out _) || name != wanted)
                return false;
        }
        else
        {
            L.Pop();
        }

        if (L.RawGetField(optionsIdx, "Hash") != LuaType.Nil)
        {
            string wanted = L.ToStringValue(-1)!;
            L.Pop();

            if (isCClosure)
                return false;

            byte[]? bytes = L.ProtoBytes(fIdx);
            if (bytes is null)
                return false;

            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA384.HashData(bytes)) != wanted)
                return false;
        }
        else
        {
            L.Pop();
        }

        if (L.RawGetField(optionsIdx, "Constants") != LuaType.Nil)
        {
            bool all = !isCClosure && AllPresentAmongConstants(L, fIdx, L.AbsIndex(-1));
            L.Pop();

            if (!all)
                return false;
        }
        else
        {
            L.Pop();
        }

        if (L.RawGetField(optionsIdx, "Upvalues") != LuaType.Nil)
        {
            bool all = !isCClosure && AllPresentAmongUpvalues(L, fIdx, L.AbsIndex(-1));
            L.Pop();

            if (!all)
                return false;
        }
        else
        {
            L.Pop();
        }

        return true;
    }

    /// <summary>
    /// Whether every value in the array at <paramref name="wantedIdx"/> appears among the
    /// constants of the Lua closure at <paramref name="fIdx"/>.
    /// </summary>
    private static bool AllPresentAmongConstants(Lua L, int fIdx, int wantedIdx)
    {
        int count = L.ConstantCount(fIdx);
        if (count <= 0)
            return false;

        for (int i = 1; ; i++)
        {
            if (L.RawGetI(wantedIdx, i) == LuaType.Nil)
            {
                L.Pop();
                return true;
            }

            int wanted = L.AbsIndex(-1);
            bool found = false;

            for (int n = 1; n <= count && !found; n++)
            {
                if (L.PushConstant(fIdx, n) != 1)
                    continue;

                // Raw: a constant can be any value, and __eq on somebody else's table
                // would be a Luau call from inside this managed frame.
                found = L.RawEqual(-1, wanted);
                L.Pop();
            }

            L.Pop();

            if (!found)
                return false;
        }
    }

    /// <summary>
    /// Whether every value in the array at <paramref name="wantedIdx"/> appears among the
    /// upvalues of the function at <paramref name="fIdx"/>.
    /// </summary>
    private static bool AllPresentAmongUpvalues(Lua L, int fIdx, int wantedIdx)
    {
        for (int i = 1; ; i++)
        {
            if (L.RawGetI(wantedIdx, i) == LuaType.Nil)
            {
                L.Pop();
                return true;
            }

            int wanted = L.AbsIndex(-1);
            bool found = false;

            for (int n = 1; L.PushUpvalue(fIdx, n); n++)
            {
                found = found || L.RawEqual(-1, wanted);
                L.Pop();
            }

            L.Pop();

            if (!found)
                return false;
        }
    }

    private static bool MatchesTableFilter(Lua L, int tableIdx, int optionsIdx)
    {
        if (L.RawGetField(optionsIdx, "Keys") != LuaType.Nil)
        {
            bool all = AllKeysPresent(L, tableIdx, L.AbsIndex(-1));
            L.Pop();

            if (!all)
                return false;
        }
        else
        {
            L.Pop();
        }

        if (L.RawGetField(optionsIdx, "Values") != LuaType.Nil)
        {
            bool all = AllValuesPresent(L, tableIdx, L.AbsIndex(-1));
            L.Pop();

            if (!all)
                return false;
        }
        else
        {
            L.Pop();
        }

        if (L.RawGetField(optionsIdx, "KeyValuePairs") != LuaType.Nil)
        {
            bool all = AllPairsPresent(L, tableIdx, L.AbsIndex(-1));
            L.Pop();

            if (!all)
                return false;
        }
        else
        {
            L.Pop();
        }

        if (L.RawGetField(optionsIdx, "Metatable") != LuaType.Nil)
        {
            int wanted = L.AbsIndex(-1);
            bool same = false;

            // Raw, which is what the documentation specifies: the metatable a script set,
            // not whatever __metatable reports.
            if (L.GetMetatable(tableIdx))
            {
                same = L.RawEqual(-1, wanted);
                L.Pop();
            }

            L.Pop();

            if (!same)
                return false;
        }
        else
        {
            L.Pop();
        }

        return true;
    }

    private static bool AllKeysPresent(Lua L, int tableIdx, int wantedIdx)
    {
        for (int i = 1; ; i++)
        {
            if (L.RawGetI(wantedIdx, i) == LuaType.Nil)
            {
                L.Pop();
                return true;
            }

            bool present = L.RawGet(tableIdx) != LuaType.Nil; // pops the key
            L.Pop();

            if (!present)
                return false;
        }
    }

    private static bool AllValuesPresent(Lua L, int tableIdx, int wantedIdx)
    {
        for (int i = 1; ; i++)
        {
            if (L.RawGetI(wantedIdx, i) == LuaType.Nil)
            {
                L.Pop();
                return true;
            }

            int wanted = L.AbsIndex(-1);
            bool found = false;

            L.PushNil();
            while (L.Next(tableIdx))
            {
                if (L.RawEqual(-1, wanted))
                {
                    found = true;
                    L.Pop(2); // value and key, abandoning the traversal
                    break;
                }

                L.Pop();
            }

            L.Pop();

            if (!found)
                return false;
        }
    }

    private static bool AllPairsPresent(Lua L, int tableIdx, int wantedIdx)
    {
        L.PushNil();
        while (L.Next(wantedIdx))
        {
            // Stack: key, value. The key is needed twice - once to look up in the
            // candidate and once for lua_next - so push a copy.
            L.PushValue(-2);

            bool same = false;
            if (L.RawGet(tableIdx) != LuaType.Nil)
                same = L.RawEqual(-1, -2);

            L.Pop(2); // the looked-up value and the wanted value

            if (!same)
            {
                L.Pop(); // the key
                return false;
            }
        }

        return true;
    }
}
