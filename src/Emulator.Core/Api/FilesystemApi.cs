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
/// <c>loadfile</c> and <c>dofile</c> are intentionally absent: this emulator does not
/// execute downloaded code on a script's say-so.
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
