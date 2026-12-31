using Emulator.Luau;

namespace Emulator.Core.Logging;

/// <summary>
/// Captures a value on the Luau stack as an <see cref="EnvValue"/> for the environment
/// log.
/// </summary>
/// <remarks>
/// <para>Every read here is raw. Nothing in this file may run a metamethod, because it is
/// called from inside host function frames where a Luau error would unwind through
/// managed code (landmine 1), and from the global environment's <c>__index</c>, which
/// must never raise at all (landmine 13). That rules out <c>tostring</c> and
/// <see cref="Lua.ToDisplayString"/>, so a table with a hostile <c>__tostring</c> is
/// described by what it holds and never by what it would have said.</para>
///
/// <para>It also rules out <see cref="Lua.ToStringValue"/> on a <em>number</em>: that
/// coerces the stack slot in place, which would turn an argument the host function is
/// about to read as a number into a string. Numbers are read with
/// <see cref="Lua.ToNumber"/> and formatted in managed code.</para>
///
/// <para><strong>Traversal uses <see cref="Lua.RawIter"/> and not <c>next</c>.</strong>
/// They look interchangeable and are not: <c>lua_next</c> raises on an invalid key, so
/// the project's <see cref="Lua.Next"/> is protected and throws
/// <c>LuauRaisedException</c> - out of the tracer, which has no business raising
/// anything. <c>lua_rawiter</c> cannot raise and runs no metamethod.</para>
///
/// <para>Whatever is pushed while traversing is popped before returning, because anything
/// left behind shifts the results a host function has already counted (landmine 22).</para>
/// </remarks>
public static class LuaValueText
{
    /// <summary>
    /// Where a captured string is cut. A script hands whole chunk bodies to
    /// <c>loadstring</c>, and neither a log line nor a readable script wants one inline.
    /// </summary>
    public const int MaxStringLength = 120;

    /// <summary>How deep a table is followed.</summary>
    /// <remarks>
    /// Two is what the script view needs - a request's argument table holds a headers
    /// table - and the limit is here because a script's table can be cyclic and the tracer
    /// runs on every call it makes.
    /// </remarks>
    public const int MaxTableDepth = 3;

    /// <summary>How many entries of one table are captured.</summary>
    public const int MaxTableEntries = 24;

    /// <summary>What the Roblox bridge knows about a userdata it recognises.</summary>
    /// <param name="Display">How a log line names it.</param>
    /// <param name="ClassName">Its class, where it has one.</param>
    /// <param name="Path">
    /// How a script would reach it - <c>game.ReplicatedStorage.Remote</c>,
    /// <c>workspace.Part.Touched</c> - where there is such a path. The line view writes this;
    /// <paramref name="Display"/> is what the Luau view and the older lines use.
    /// </param>
    public readonly record struct UserdataInfo(string Display, string? ClassName, string? Path = null);

    /// <summary>
    /// Names a userdata - which this layer cannot do on its own, since an instance is a
    /// handle into the Roblox bridge. Returns null for a userdata it does not recognise.
    /// </summary>
    public delegate UserdataInfo? UserdataNamer(Lua L, int index);

    public static EnvValue Capture(Lua L, int index, UserdataNamer? namer = null) =>
        Capture(L, index, namer, 0);

    /// <summary>The arguments of a call, in order.</summary>
    public static IReadOnlyList<EnvValue> CaptureRange(
        Lua L, int first, int last, UserdataNamer? namer = null)
    {
        if (last < first)
            return [];

        var values = new List<EnvValue>(last - first + 1);

        for (int i = first; i <= last; i++)
            values.Add(Capture(L, i, namer, 0));

        return values;
    }

    private static EnvValue Capture(Lua L, int index, UserdataNamer? namer, int depth)
    {
        switch (L.TypeOf(index))
        {
            case LuaType.None:
                return EnvValue.None.Instance;

            case LuaType.Nil:
                return EnvValue.Nil.Instance;

            case LuaType.Boolean:
                return new EnvValue.Bool(L.ToBoolean(index));

            case LuaType.Number:
                return new EnvValue.Number(L.ToNumber(index));

            case LuaType.Vector:
                return L.TryToVector(index, out float x, out float y, out float z)
                    ? new EnvValue.Vector(x, y, z)
                    : new EnvValue.Other("vector", 0);

            case LuaType.String:
                return CaptureString(L, index);

            case LuaType.Table:
                return CaptureTable(L, index, namer, depth);

            case LuaType.Function:
                return CaptureFunction(L, index);

            case LuaType.Userdata:
                if (namer?.Invoke(L, index) is { } info)
                    return new EnvValue.Object(Key(L, index), info.Display, info.ClassName, info.Path);

                return new EnvValue.Other("userdata", Key(L, index));

            default:
                return new EnvValue.Other(L.TypeName(index), Key(L, index));
        }
    }

    private static EnvValue CaptureString(Lua L, int index)
    {
        string value = L.ToStringValue(index) ?? "";

        return value.Length <= MaxStringLength
            ? new EnvValue.Str(value)
            : new EnvValue.Str(value[..MaxStringLength], value.Length - MaxStringLength);
    }

    /// <summary>
    /// Reads a function's shape from the call info, which needs neither the function on
    /// the stack nor any of its code to run.
    /// </summary>
    /// <remarks>
    /// <c>lua_getinfo</c> takes a negative level to mean a stack slot holding a function,
    /// so the slot's distance below the top is the level. A C closure answers "C", 0
    /// parameters and variadic, which is the VM's own description of one.
    /// </remarks>
    private static EnvValue CaptureFunction(Lua L, int index)
    {
        long key = Key(L, index);

        int level = L.AbsIndex(index) - 1 - L.Top;

        if (!L.GetInfoEx(level, out LuaFunctionInfo info))
            return new EnvValue.Function(key, 0, false, true);

        return new EnvValue.Function(key, info.Parameters, info.IsVararg, info.What == "C");
    }

    private static EnvValue CaptureTable(Lua L, int index, UserdataNamer? namer, int depth)
    {
        long key = Key(L, index);

        if (depth >= MaxTableDepth)
            return new EnvValue.Table([], key, NotFollowed: true);

        // Two slots for the key and value rawiter pushes, and room to spare: a frame's
        // worth of arguments is already on the stack.
        if (!L.CheckStack(4))
            return new EnvValue.Table([], key, NotFollowed: true);


        int absolute = L.AbsIndex(index);
        var entries = new List<KeyValuePair<EnvValue, EnvValue>>();
        int dropped = 0;

        int before = L.Top;
        int iterator = 0;

        while ((iterator = L.RawIter(absolute, iterator)) >= 0)
        {
            if (entries.Count >= MaxTableEntries)
            {
                dropped++;
                L.Pop(2);
                continue;
            }

            EnvValue entryKey = Capture(L, L.Top - 1, namer, depth + 1);
            EnvValue entryValue = Capture(L, L.Top, namer, depth + 1);

            entries.Add(new KeyValuePair<EnvValue, EnvValue>(entryKey, entryValue));

            L.Pop(2);
        }

        // Belt and braces: rawiter leaves nothing behind when it ends, but the tracer is
        // the one place where a stray value is a corrupted return rather than a leak.
        if (L.Top > before)
            L.Pop(L.Top - before);

        return new EnvValue.Table(entries, key, dropped);
    }

    private static long Key(Lua L, int index) => L.ToPointer(index).ToInt64();
}
