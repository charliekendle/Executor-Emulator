using System.Text;
using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// The executor filesystem surface, confined to the emulator workspace.
/// </summary>
/// <remarks>
/// Every path goes through <see cref="EmulatorWorkspace.Resolve"/>, so there is no path
/// here that a script can craft to reach outside the workspace. A violation raises a
/// Luau error naming the offending path rather than returning nil, so the attempt is
/// visible in the console instead of looking like a missing file.
///
/// <c>loadfile</c> is here and is gated on <see cref="EmulatorSettings.AllowLoadstring"/>,
/// the same switch as <c>loadstring</c> and for the same reason: a script can write what
/// it just downloaded to the workspace and load the file instead of the string, so a gate
/// on one and not the other is no gate at all. <c>dofile</c> stays absent - sUNC does not
/// document it, and loading and calling in one step is the thing the gate exists to make
/// deliberate.
/// </remarks>
public sealed class FilesystemApi : IApiModule
{
    public string Name => "filesystem";

    public void Install(Lua L, ExecutorContext context)
    {
        L.SetGlobalHostFunction("readfile", lua => ReadFile(lua, context));
        L.SetGlobalHostFunction("writefile", lua => WriteFile(lua, context));
        L.SetGlobalHostFunction("appendfile", lua => AppendFile(lua, context));
        L.SetGlobalHostFunction("isfile", lua => IsFile(lua, context));
        L.SetGlobalHostFunction("isfolder", lua => IsFolder(lua, context));
        L.SetGlobalHostFunction("makefolder", lua => MakeFolder(lua, context));
        L.SetGlobalHostFunction("delfile", lua => DeleteFile(lua, context));
        L.SetGlobalHostFunction("delfolder", lua => DeleteFolder(lua, context));
        L.SetGlobalHostFunction("listfiles", lua => ListFiles(lua, context));
        L.SetGlobalHostFunction("loadfile", lua => LoadFile(lua, context));

        L.SetGlobalHostFunction("getcustomasset", lua => GetCustomAsset(lua, context));
    }

    /// <summary>
    /// <c>loadfile(path)</c>: compiles a file in the workspace into a function, or returns
    /// <c>nil, message</c>.
    /// </summary>
    /// <remarks>
    /// Returning the error rather than raising it is Lua's own contract for this function
    /// and sUNC's, and it applies to a missing file as well as to a syntax error - both
    /// are results valid code can get. The refusal when loadstring is off <em>is</em>
    /// raised, because no amount of valid code could have produced it.
    /// </remarks>
    private static int LoadFile(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        if (!context.Settings.AllowLoadstring)
        {
            context.Console.Security($"loadfile was refused for '{scriptPath}'");

            return L.RaiseError(
                $"loadfile is disabled. It compiles a file in the workspace into a function, which is " +
                $"the same step loadstring takes from a string - a script can write what it downloaded " +
                $"and load that - so it is behind the same switch in Settings.");
        }

        if (!File.Exists(path))
        {
            L.PushNil();
            L.PushString($"cannot open {scriptPath}");
            return 2;
        }

        string source = File.ReadAllText(path);
        context.Console.Security($"loadfile: {scriptPath}, {source.Length:N0} characters");

        // Named after the file, as Lua names it, so a runtime error inside the chunk says
        // which file it came from.
        if (!context.Vm.TryLoad(L, source, scriptPath, out string message, quoteChunkName: true))
        {
            L.PushNil();
            L.PushString(message);
            return 2;
        }

        context.Vm.PushGlobalEnv(L);
        L.SetFEnv(-2);

        return 1;
    }

    /// <summary>
    /// <c>getcustomasset(path)</c>: a content id for a workspace file, as sUNC documents it.
    /// </summary>
    /// <remarks>
    /// A real executor copies the file into Roblox's content folder. This one writes nothing
    /// to the installed Roblox: it keeps a copy of the bytes, taken now, in memory, and the
    /// image loader answers that one address from it, so the Viewport draws the file in an
    /// ImageLabel. The copy is why a later write to the file does not change the picture.
    /// Nothing here plays sound or draws meshes, so a SoundId set to one is still inert.
    /// </remarks>
    private static int GetCustomAsset(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        if (!File.Exists(path))
            return L.RaiseError($"getcustomasset: '{scriptPath}' does not exist in the workspace");

        if (new FileInfo(path).Length > context.Settings.MaxFileBytes)
            return L.RaiseError($"getcustomasset: '{scriptPath}' is larger than the {context.Settings.MaxFileBytes:N0} byte limit");

        if (context.AddCustomAsset is not { } add)
            return L.RaiseError("getcustomasset: this host has no Roblox model to give the asset to");

        if (add(context.Workspace.ToScriptPath(path), File.ReadAllBytes(path)) is not { } id)
            return L.RaiseError("getcustomasset: too many custom assets are held already in this session");

        L.PushString(id);
        return 1;
    }

    private static int ReadFile(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        if (!File.Exists(path))
            return L.RaiseError($"readfile: '{scriptPath}' does not exist in the workspace");

        byte[] bytes = File.ReadAllBytes(path);
        L.PushBytes(bytes);
        return 1;
    }

    private static int WriteFile(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        byte[] content = ReadContentArgument(L, 2);

        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        if (content.LongLength > context.Settings.MaxFileBytes)
        {
            return L.RaiseError(
                $"writefile: {content.LongLength:N0} bytes exceeds the {context.Settings.MaxFileBytes:N0} byte limit");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);

        context.NoteSensitive($"writefile wrote {content.LongLength:N0} bytes to {context.Workspace.ToScriptPath(path)}");
        return 0;
    }

    private static int AppendFile(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        byte[] content = ReadContentArgument(L, 2);

        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        long existing = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (existing + content.LongLength > context.Settings.MaxFileBytes)
        {
            return L.RaiseError(
                $"appendfile: the file would exceed the {context.Settings.MaxFileBytes:N0} byte limit");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(content);

        context.NoteSensitive($"appendfile added {content.LongLength:N0} bytes to {context.Workspace.ToScriptPath(path)}");
        return 0;
    }

    /// <summary>
    /// Reads the content argument as bytes.
    /// </summary>
    /// <remarks>
    /// Numbers are accepted and coerced the way Luau's own string functions do, because
    /// <c>writefile(path, 123)</c> is common enough in published scripts to be worth
    /// honouring rather than erroring on.
    /// </remarks>
    private static byte[] ReadContentArgument(Lua L, int arg)
    {
        if (L.TypeOf(arg) == LuaType.String)
            return L.ToBytes(arg) ?? [];

        if (L.IsNumber(arg))
            return Encoding.UTF8.GetBytes(L.ToNumber(arg).ToString("R"));

        throw new LuauArgumentException(arg, "string", L.TypeName(arg));
    }

    private static int IsFile(Lua L, ExecutorContext context)
    {
        string path = ResolveQuietly(context, L.CheckString(1));
        L.PushBoolean(path is not null && File.Exists(path));
        return 1;
    }

    private static int IsFolder(Lua L, ExecutorContext context)
    {
        string path = ResolveQuietly(context, L.CheckString(1));
        L.PushBoolean(path is not null && Directory.Exists(path));
        return 1;
    }

    private static int MakeFolder(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        Directory.CreateDirectory(path);
        return 0;
    }

    private static int DeleteFile(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        if (!File.Exists(path))
            return L.RaiseError($"delfile: '{scriptPath}' does not exist in the workspace");

        File.Delete(path);
        context.NoteSensitive($"delfile removed {context.Workspace.ToScriptPath(path)}");
        return 0;
    }

    private static int DeleteFolder(Lua L, ExecutorContext context)
    {
        string scriptPath = L.CheckString(1);
        string path = Resolve(L, context, scriptPath, out int error);
        if (error != 0)
            return error;

        if (!Directory.Exists(path))
            return L.RaiseError($"delfolder: '{scriptPath}' does not exist in the workspace");

        // Refuse to delete the workspace root itself; a script passing "" or "/" should
        // not be able to wipe everything.
        if (string.Equals(
                Path.TrimEndingDirectorySeparator(path),
                context.Workspace.RootPath,
                StringComparison.OrdinalIgnoreCase))
        {
            return L.RaiseError("delfolder: refusing to delete the workspace root");
        }

        Directory.Delete(path, recursive: true);
        context.NoteSensitive($"delfolder removed {context.Workspace.ToScriptPath(path)} and its contents");
        return 0;
    }

    /// <summary>
    /// Lists a folder's entries, returning workspace-relative paths.
    /// </summary>
    /// <remarks>
    /// Real executors return paths relative to the executor's own workspace, so that the
    /// result can be fed straight back into readfile. That is what is returned here;
    /// returning absolute host paths would leak where the emulator stores things and
    /// would not round-trip.
    /// </remarks>
    private static int ListFiles(Lua L, ExecutorContext context)
    {
        string scriptPath = L.OptString(1, "");
        string path = Resolve(L, context, scriptPath.Length == 0 ? "." : scriptPath, out int error);
        if (error != 0)
            return error;

        if (!Directory.Exists(path))
            return L.RaiseError($"listfiles: '{scriptPath}' is not a folder in the workspace");

        string[] entries = Directory.GetFileSystemEntries(path);
        Array.Sort(entries, StringComparer.OrdinalIgnoreCase);

        L.CreateTable(entries.Length, 0);
        for (int i = 0; i < entries.Length; i++)
        {
            L.PushString(context.Workspace.ToScriptPath(entries[i]));
            L.RawSetI(-2, i + 1);
        }

        return 1;
    }

    private static string Resolve(Lua L, ExecutorContext context, string scriptPath, out int error)
    {
        try
        {
            error = 0;
            return context.Workspace.Resolve(scriptPath);
        }
        catch (SandboxViolationException ex)
        {
            context.Console.Security($"sandbox blocked a filesystem path: {ex.Message}");
            error = L.RaiseError($"sandbox: {ex.Message}");
            return "";
        }
    }

    /// <summary>
    /// Resolves without raising, for the predicates. <c>isfile</c> on a path outside the
    /// workspace answers false rather than erroring, which is what a script testing for
    /// a file expects.
    /// </summary>
    private static string ResolveQuietly(ExecutorContext context, string scriptPath)
    {
        try
        {
            return context.Workspace.Resolve(scriptPath);
        }
        catch (SandboxViolationException)
        {
            return null!;
        }
    }
}
