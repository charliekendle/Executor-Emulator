using Emulator.Core.Roblox;
using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// Environment and introspection globals: <c>getgenv</c>, <c>getrenv</c>, <c>getgc</c>,
/// <c>identifyexecutor</c>, the raw-metatable helpers and the read-only helpers.
/// </summary>
/// <remarks>
/// <c>getfenv</c> and <c>setfenv</c> are not installed here - Luau's own base library
/// already provides them and its versions are the real thing, so overriding them would
/// only make them worse.
///
/// What cannot be faithful, and why:
///
/// * <c>getgc</c> needs to walk the VM's garbage-collector object list, which Luau does
///   not expose through any public API. The version here walks everything *reachable*
///   from the registry, the globals and the executor environment instead. That finds
///   the tables and functions a script is realistically looking for, but it cannot see
///   objects that are allocated yet unreferenced, and it will not see objects reachable
///   only from a C closure's upvalues. It is labelled as such in the console the first
///   time it is called.
/// * <c>hookfunction</c>, <c>getcallingscript</c> and <c>checkcaller</c> depend on the
///   Roblox client's own script security model. There is no such model here, so they
///   are not pretended: see <see cref="UnsupportedApi"/>.
/// </remarks>
public sealed partial class EnvironmentApi : IApiModule
{
    public string Name => "environment";

    /// <summary>
    /// Where <c>setclipboard</c> delivers what a script wrote. Set by the host.
    /// </summary>
    /// <remarks>
    /// The host is not expected to hand this to the operating system. The desktop app
    /// shows it in a pane instead and leaves putting it on the real clipboard to the user,
    /// because a script silently replacing what someone was about to paste is behaviour
    /// this emulator exists to make visible rather than to reproduce. Called on the script
    /// thread, so a UI host must marshal.
    /// </remarks>
    public Action<string>? ClipboardWriter { get; set; }

    public void Install(Lua L, ExecutorContext context)
    {
        L.SetGlobalHostFunction("getgenv", lua =>
        {
            context.Vm.PushGlobalEnv(lua);
            return 1;
        });

        L.SetGlobalHostFunction("getrenv", lua =>
        {
            // The real Luau globals, which getgenv's table reads through to.
            lua.PushValue(Lua.GlobalsIndex);
            return 1;
        });

        L.SetGlobalHostFunction("getreg", lua =>
        {
            lua.PushValue(Lua.RegistryIndex);
            return 1;
        });

        L.SetGlobalHostFunction("getgc", lua => GetGc(lua, context));
        L.SetGlobalHostFunction("filtergc", lua => FilterGc(lua, context));

        L.SetGlobalHostFunction("identifyexecutor", lua =>
        {
            lua.PushString(context.Settings.ExecutorName);
            lua.PushString(context.Settings.ExecutorVersion);
            return 2;
        });

        L.SetGlobalHostFunction("getexecutorname", lua =>
        {
            lua.PushString(context.Settings.ExecutorName);
            return 1;
        });

        L.SetGlobalHostFunction("gethwid", lua =>
        {
            context.NoteSensitive("gethwid: the script read the emulated hardware id");
            lua.PushString(context.Settings.Hwid);
            return 1;
        });

        // These are exact: Luau exposes raw metatable and read-only access directly.
        L.SetGlobalHostFunction("getrawmetatable", lua =>
        {
            if (!lua.GetMetatable(1))
                lua.PushNil();

            return 1;
        });

        L.SetGlobalHostFunction("setrawmetatable", lua =>
        {
            lua.CheckTable(2);
            lua.PushValue(2);
            lua.SetMetatable(1);
            lua.PushValue(1);
            return 1;
        });

        L.SetGlobalHostFunction("isreadonly", lua =>
        {
            lua.CheckTable(1);
            lua.PushBoolean(lua.GetReadOnly(1));
            return 1;
        });

        L.SetGlobalHostFunction("setreadonly", lua =>
        {
            lua.CheckTable(1);
            lua.SetReadOnly(1, lua.CheckBoolean(2));
            return 0;
        });

        L.SetGlobalHostFunction("make_writeable", lua =>
        {
            lua.CheckTable(1);
            lua.SetReadOnly(1, false);
            return 0;
        });

        L.SetGlobalHostFunction("make_readonly", lua =>
        {
            lua.CheckTable(1);
            lua.SetReadOnly(1, true);
            return 0;
        });

        L.SetGlobalHostFunction("setclipboard", lua => SetClipboard(lua, context));
        L.SetGlobalHostFunction("toclipboard", lua => SetClipboard(lua, context));

        // hookfunction, hookmetamethod, checkcaller, getcallingscript and
        // getnamecallmethod are installed by HookApi: they work by manipulating Luau's
        // own closure and metatable machinery, which this emulator has full access to.

        L.SetGlobalHostFunction("saveinstance", lua => SaveInstance(lua, context));
        L.SetGlobalHostFunction("queue_on_teleport", lua => QueueOnTeleport(lua, context));
        L.SetGlobalHostFunction("getqueuedscripts", lua =>
        {
            IReadOnlyList<string> queued = context.TeleportQueue;

            lua.CreateTable(queued.Count, 0);
            for (int i = 0; i < queued.Count; i++)
            {
                lua.PushString(queued[i]);
                lua.RawSetI(-2, i + 1);
            }

            return 1;
        });
    }

    private int SetClipboard(Lua L, ExecutorContext context)
    {
        string text = L.CheckString(1);

        Action<string>? writer = ClipboardWriter;
        if (writer is null)
            return L.RaiseError("setclipboard: this host has nowhere to put clipboard text");

        writer(text);

        context.NoteSensitive(
            $"setclipboard wrote {text.Length:N0} character(s). The text is held in the emulator, " +
            "not on the system clipboard.");

        return 0;
    }


    /// <summary>
    /// <c>saveinstance([options])</c> - writes the instance tree as Roblox XML.
    /// </summary>
    /// <remarks>
    /// The emulator holds the whole tree as managed objects, so this is a genuine
    /// serialisation rather than a stand-in. What it cannot contain is anything the
    /// emulator never had: a real place's unreplicated server content, meshes, scripts
    /// whose source the client never received. It saves what is actually here.
    /// </remarks>
    private static int SaveInstance(Lua L, ExecutorContext context)
    {
        RobloxInstance? target = null;
        string fileName = "saveinstance.rbxlx";

        // saveinstance() | saveinstance(instance) | saveinstance{ Object = x, FileName = y }
        if (L.IsTable(1))
        {
            if (LuaTableHelpers.GetStringField(L, 1, "FileName") is { Length: > 0 } named)
                fileName = named;

            L.GetField(1, "Object");
            target = context.ResolveInstance?.Invoke(L, -1);
            L.Pop();
        }
        else if (!L.IsNoneOrNil(1))
        {
            target = context.ResolveInstance?.Invoke(L, 1);

            if (target is null)
                return L.RaiseError("saveinstance: the argument is not an Instance");
        }

        target ??= context.DataModel;

        if (target is null)
            return L.RaiseError("saveinstance: there is no instance tree to save");

        if (!fileName.EndsWith(".rbxlx", StringComparison.OrdinalIgnoreCase) &&
            !fileName.EndsWith(".rbxmx", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".rbxlx";
        }

        // A property holding a Roblox value type holds a registry reference, so the values
        // are read back here, on the VM thread, rather than converted when they are
        // stored: a stored property stays the live Luau value, which is what lets a script
        // read back the same table with the same methods.
        var unencodable = new SortedSet<string>(StringComparer.Ordinal);

        RobloxValue? ReadValue(string property, LuaValueRef reference)
        {
            RobloxValue? value = context.ReadRobloxValue?.Invoke(L, reference);

            if (value is null)
                unencodable.Add(property);

            return value;
        }

        string xml = RbxlxWriter.Save(
            target,
            includeRoot: !ReferenceEquals(target, context.DataModel),
            resolveValue: ReadValue);

        string path;
        try
        {
            path = context.Workspace.Resolve(fileName);
        }
        catch (SandboxViolationException ex)
        {
            return L.RaiseError($"saveinstance: sandbox: {ex.Message}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, xml);

        context.NoteSensitive(
            $"saveinstance wrote {xml.Length:N0} bytes to {context.Workspace.ToScriptPath(path)}");

        if (unencodable.Count > 0)
        {
            // Said once per run, naming the properties, because a silently thinner file is
            // exactly the kind of quiet wrongness this tool exists to avoid.
            context.NoteApproximated(
                "saveinstance",
                $"omitted {unencodable.Count} propert{(unencodable.Count == 1 ? "y" : "ies")} " +
                $"holding a value type the writer cannot encode: {string.Join(", ", unencodable)}");
        }

        L.PushString(context.Workspace.ToScriptPath(path));
        return 1;
    }

    /// <summary>
    /// <c>queue_on_teleport(source)</c> - queues source to run after the next place change.
    /// </summary>
    /// <remarks>
    /// Roblox runs the queued script once the client lands in the new place. There is no
    /// real teleport here, so the emulator treats changing the place id as the
    /// equivalent event. The queue is honoured, inspectable via getqueuedscripts, and
    /// the console says when something is queued so it is never a silent no-op.
    /// </remarks>
    private static int QueueOnTeleport(Lua L, ExecutorContext context)
    {
        string source = L.CheckString(1);

        context.QueueOnTeleport(source);
        context.Console.Info(
            $"queue_on_teleport stored {source.Length:N0} characters; it runs when the place id changes " +
            $"({context.TeleportQueue.Count} queued)");

        return 0;
    }

    /// <summary>
    /// Collects objects reachable from the registry, the globals and the executor
    /// environment. See the class remarks for why this is reachability rather than a
    /// true GC walk.
    /// </summary>
    private static int GetGc(Lua L, ExecutorContext context)
    {
        context.NoteApproximated(
            "getgc",
            "returns objects reachable from the registry, globals and executor environment. " +
            "Luau exposes no API to walk the collector itself, so unreferenced objects are not listed.");

        bool includeTables = L.OptBoolean(1, false);

        // Identity set of visited objects, so a cyclic graph terminates.
        var visited = new HashSet<IntPtr>();
        var collected = new List<int>();

        L.CreateTable(64, 0);
        int resultIdx = L.AbsIndex(-1);

        // Roots: registry first (it holds every lua_ref, which is where most live
        // objects an executor script cares about end up), then globals and genv.
        L.PushValue(Lua.RegistryIndex);
        Walk(L, resultIdx, visited, collected, includeTables, depth: 0);
        L.Pop();

        L.PushValue(Lua.GlobalsIndex);
        Walk(L, resultIdx, visited, collected, includeTables, depth: 0);
        L.Pop();

        context.Vm.PushGlobalEnv(L);
        Walk(L, resultIdx, visited, collected, includeTables, depth: 0);
        L.Pop();

        return 1;
    }

    private const int MaxGcDepth = 12;
    private const int MaxGcResults = 50_000;

    /// <summary>
    /// Depth-first walk of the value on top of the stack, appending matches to the
    /// result table at <paramref name="resultIdx"/>. The value is left on the stack.
    /// </summary>
    private static void Walk(
        Lua L, int resultIdx, HashSet<IntPtr> visited, List<int> collected, bool includeTables, int depth)
    {
        if (depth > MaxGcDepth || collected.Count >= MaxGcResults)
            return;

        LuaType type = L.TypeOf(-1);
        if (type is not (LuaType.Table or LuaType.Function or LuaType.Userdata))
            return;

        IntPtr identity = L.ToPointer(-1);
        if (identity == IntPtr.Zero || !visited.Add(identity))
            return;

        // getgc(false) yields functions only, which is the common case - scripts use it
        // to find a function to inspect. getgc(true) adds tables.
        bool wanted = type == LuaType.Function || (includeTables && type is LuaType.Table or LuaType.Userdata);
        if (wanted)
        {
            collected.Add(collected.Count);
            L.PushValue(-1);
            L.RawSetI(resultIdx, collected.Count);
        }

        if (type != LuaType.Table)
            return;

        if (!L.CheckStack(4))
            return;

        int tableIdx = L.AbsIndex(-1);

        L.PushNil();
        while (L.Next(tableIdx))
        {
            Walk(L, resultIdx, visited, collected, includeTables, depth + 1);
            L.Pop(); // value, leaving the key for lua_next
        }

        // Metatables hold the interesting functions on emulated Roblox objects.
        if (L.GetMetatable(tableIdx))
        {
            Walk(L, resultIdx, visited, collected, includeTables, depth + 1);
            L.Pop();
        }
    }
}

/// <summary>
/// Installs a global that fails with a clear explanation instead of returning a
/// plausible-looking value.
/// </summary>
/// <remarks>
/// A stub returning nil or true is worse than an error: the script carries on and
/// misbehaves far from the cause. Erroring names the API and the reason at the point of
/// the call, which is what someone analysing a script needs.
/// </remarks>
internal static class UnsupportedApi
{
    public static void Install(Lua L, ExecutorContext context, string name, string reason)
    {
        L.SetGlobalHostFunction(name, lua =>
        {
            context.NoteApproximated(name, $"not supported: {reason}");
            return lua.RaiseError($"{name} is not supported by this emulator: {reason}");
        });
    }
}
