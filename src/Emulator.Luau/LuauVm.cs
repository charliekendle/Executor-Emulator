using System.Text;

namespace Emulator.Luau;

/// <summary>
/// Owns a Luau state: creation, library setup, compilation, execution and teardown.
/// </summary>
/// <remarks>
/// A Luau state is not thread-safe. Every method here other than <see cref="Stop"/>
/// must be called from the one thread that owns the VM; <see cref="Stop"/> is the
/// deliberate exception, because stopping a runaway script has to be possible from
/// the UI thread while the VM is busy. It only writes the cancel flag the VM polls
/// at safepoints, which is why it is safe.
/// </remarks>
public sealed class LuauVm : IDisposable
{
    private IntPtr _state;
    private IntPtr _control;
    private int _globalEnvRef = -1;
    private bool _disposed;

    /// <summary>The shared table returned by <c>getgenv()</c> and used as each script's environment.</summary>
    public int GlobalEnvRef => _globalEnvRef;

    public Lua Main => new(_state);

    /// <summary>
    /// Applied to each thread created to run a user script.
    /// </summary>
    /// <remarks>
    /// A callback rather than a direct call so the VM layer stays unaware of what the
    /// tag means; the executor layer owns that.
    /// </remarks>
    public Action<Lua>? ThreadTag { get; set; }

    public static string NativeVersion => Lua.NativeVersion;

    public LuauVm()
    {
        _state = LuauNative.NewState();
        if (_state == IntPtr.Zero)
            throw new LuauException("failed to create a Luau state");

        LuauNative.OpenLibs(_state);

        _control = LuauNative.ControlCreate();
        if (_control == IntPtr.Zero)
        {
            LuauNative.Close(_state);
            _state = IntPtr.Zero;
            throw new LuauException("failed to allocate the Luau execution control block");
        }

        LuauNative.AttachControl(_state, _control);

        CreateGlobalEnv();
    }

    /// <summary>
    /// Builds the shared executor environment table.
    /// </summary>
    /// <remarks>
    /// Real executors give every script an environment that reads through to the
    /// standard globals but shares one writable table, so that a bare <c>x = 1</c> in
    /// one script is visible as <c>getgenv().x</c> in the next. That is modelled here
    /// as a table whose <c>__index</c> and <c>__newindex</c> behaviour is plain: reads
    /// fall back to the real globals, writes land in this table.
    ///
    /// <c>__index</c> is a function rather than the globals table itself, which is the
    /// only difference from a real executor and buys <see cref="UndefinedGlobalRead"/>:
    /// the read that returns nothing is reported instead of vanishing. It costs a
    /// managed call per *miss* only - a hit never reaches it, because the key is found
    /// in this table or the metamethod resolves it on the first lookup.
    /// </remarks>
    /// <summary>
    /// The names the shared environment's own metamethods are registered under.
    /// </summary>
    /// <remarks>
    /// Named rather than called <c>__index</c> so that a reader of an error message, or of
    /// the environment log, can tell these apart from the identically named metamethods on
    /// an instance - and so that a tracer can recognise the two calls it is already told
    /// about through <see cref="IEnvironmentTracer.GlobalRead"/> and
    /// <see cref="IEnvironmentTracer.GlobalWrite"/> and not report them twice.
    /// </remarks>
    public const string GlobalEnvIndex = "globalenv.__index";

    /// <inheritdoc cref="GlobalEnvIndex"/>
    public const string GlobalEnvNewIndex = "globalenv.__newindex";

    /// <summary>
    /// Watches calls into the emulated environment, or null for the default of watching
    /// nothing. See <see cref="IEnvironmentTracer"/> for what an implementation may do.
    /// </summary>
    /// <summary>
    /// The reason <see cref="IEnvironmentTracer.ThreadResuming"/> is given for a script's
    /// own chunk, which the log counts as thread 0 rather than a handler.
    /// </summary>
    public const string MainChunkReason = "script";

    public IEnvironmentTracer? Tracer
    {
        set => HostFunctionRegistry.SetTracer(_state, value);
    }

    private void CreateGlobalEnv()
    {
        Lua L = Main;

        L.CreateTable(0, 32);

        L.CreateTable(0, 1);

        L.PushHostFunction(GlobalEnvIndex, lua =>
        {
            // Never raises. A metamethod that raised would unwind a Luau error through
            // this managed frame on every undefined global, which is landmine 1 at its
            // most reachable - and an undefined global is not an error in Lua.
            if (lua.TypeOf(2) != LuaType.String)
            {
                lua.PushNil();
                return 1;
            }

            string key = lua.ToStringValue(2) ?? string.Empty;
            bool defined = lua.GetGlobal(key) != LuaType.Nil;

            // The place costs a native call, so work it out once for whoever needs it.
            IEnvironmentTracer? tracer = HostFunctionRegistry.TracerFor(lua.State);
            bool report = !defined && _reportedUndefinedGlobals.Add(key);

            string? where = tracer is not null || report ? DescribeReader(lua) : null;

            tracer?.GlobalRead(lua, key, defined, where);

            if (report)
                UndefinedGlobalRead?.Invoke(key, where);

            return 1;
        });

        L.SetField(-2, "__index");

        // Writes land in the table exactly as they did when there was no __newindex at
        // all: this rawsets and reports, and Lua's own rule means a key that is already
        // present never reaches it, so the cost is one managed call per *new* global.
        // Which is also what makes it worth having - the first write of a name is the
        // event worth seeing, and seeing what a script installs into the shared
        // environment is half of what the environment log is for.
        L.PushHostFunction(GlobalEnvNewIndex, lua =>
        {
            if (lua.TypeOf(2) == LuaType.String
                && HostFunctionRegistry.TracerFor(lua.State) is { } tracer)
            {
                tracer.GlobalWrite(lua, lua.ToStringValue(2) ?? string.Empty, DescribeReader(lua));
            }

            lua.PushValue(2);
            lua.PushValue(3);
            lua.RawSet(1);
            return 0;
        });

        L.SetField(-2, "__newindex");
        L.SetMetatable(-2);

        _globalEnvRef = L.Ref(-1);
        L.Pop();
    }

    /// <summary>
    /// Raised the first time a script reads a global this emulator does not define.
    /// </summary>
    /// <remarks>
    /// Lua answers an undefined global with nil and says nothing, so the failure
    /// surfaces one line later as "attempt to index nil with 'new'" - which names the
    /// member but never the global, and in a minified chunk reports line 1 for the whole
    /// file. That was unreadable on exactly the scripts this tool exists to read. The
    /// name is reported once per name per run; <see cref="ResetControl"/> clears the set.
    ///
    /// Reads of a global that *is* defined never reach this. Feature detection
    /// (<c>if syn then</c>) does, and is reported, which is noise rather than error -
    /// hence a note rather than a warning at the far end.
    /// </remarks>
    public Action<string, string?>? UndefinedGlobalRead { get; set; }

    /// <summary>
    /// Where a global was read from: the nearest Luau frame's source and line, or null
    /// when there is no Luau frame to name.
    /// </summary>
    /// <remarks>
    /// The name on its own stopped being enough the first time a script reached for a
    /// global nobody recognised. `scratch` named nothing and sent the reading in the wrong
    /// direction twice: at a guess about what the global was for, and then at poking a value
    /// into the environment to find out, which changed which branch the script took and
    /// broke the run.
    ///
    /// Native throughout. <c>lh_getinfo</c> reads the call info and runs none of the
    /// script's code, so it cannot raise - which is the requirement here, because this is
    /// reached from the one host function that must never raise (landmine 13).
    ///
    /// Level 0 is that host function, a C closure, so the walk starts at 1 and skips any
    /// further C frame: a global read from inside another host function has no Luau line to
    /// name, and saying so is better than naming the wrong one.
    /// </remarks>
    private static string? DescribeReader(Lua lua)
    {
        for (int level = 1; level <= MaxReaderLevels; level++)
        {
            if (!lua.GetInfo(level, out string source, out _, out int line))
                return null;

            if (source.Length == 0 || source == "[C]")
                continue;

            return line > 0 ? $"{source}:{line}" : source;
        }

        return null;
    }

    private const int MaxReaderLevels = 8;

    private readonly HashSet<string> _reportedUndefinedGlobals = [];

    /// <summary>Pushes the shared executor environment table onto the stack.</summary>
    public void PushGlobalEnv(Lua L) => L.GetRef(_globalEnvRef);

    /// <summary>
    /// Declares whether the host functions installed next are the executor's own rather
    /// than stand-ins for the Roblox engine. Read only by <c>isexecutorclosure</c>.
    /// </summary>
    public bool HostFunctionsAreExecutorApi
    {
        set => HostFunctionRegistry.SetOrigin(_state, value);
    }

    /// <summary>
    /// The table the host functions registered next live in - "debug", "task", "Instance"
    /// - or null for the globals.
    /// </summary>
    /// <remarks>
    /// Only the environment log reads it, and only to write a line that would run:
    /// <c>Instance.new("Part")</c> rather than <c>new("Part")</c>. The name the function is
    /// pushed under is untouched, because that is its Luau debug name and a real client's
    /// is bare.
    ///
    /// Set around the block that installs a table and cleared after it, the way
    /// <see cref="HostFunctionsAreExecutorApi"/> is. A module that forgets to clear it
    /// mislabels whatever registers next, which is why the install loop clears it between
    /// modules.
    /// </remarks>
    public string? HostFunctionScope
    {
        set => HostFunctionRegistry.SetScope(_state, value);
    }


    private readonly HashSet<string> _loadedChunks = new(StringComparer.Ordinal);

    /// <summary>
    /// The chunk names this VM has compiled, which is how a Lua closure can be
    /// recognised as one the emulator produced.
    /// </summary>
    /// <remarks>
    /// There is no flag on a Luau closure saying where it came from, and its body tells
    /// you nothing. What a closure does carry is its proto's source, and every chunk this
    /// VM loads goes through <see cref="TryLoad"/>, so the set of names loaded here is an
    /// exact answer rather than a heuristic. <c>isexecutorclosure</c> is built on it.
    /// </remarks>
    public bool WasChunkLoadedHere(string chunkName) => _loadedChunks.Contains(chunkName);

    // --------------------------------------------------------------- control

    /// <summary>
    /// Requests that the running script stop at its next safepoint.
    /// Safe to call from any thread, including while a script is executing.
    /// </summary>
    public void Stop()
    {
        IntPtr control = _control;
        if (control != IntPtr.Zero)
            LuauNative.ControlCancel(control);
    }

    /// <summary>
    /// Clears any pending stop request and timeout. Must be called before each run, and
    /// after it.
    /// </summary>
    /// <remarks>
    /// Neither call is optional. A stop or a timeout stays in force until it is cleared
    /// here, raising at every safepoint, which is what stops a script that catches the
    /// error and carries on. So the next run has to start by clearing the last one's, and
    /// a finished run has to clear its own, or Luau run on the emulator's behalf between
    /// runs would be stopped by a limit that was never about it.
    /// </remarks>
    /// <param name="newRun">
    /// False for handlers called between runs, which would otherwise report the same missing
    /// global each time the mouse moves.
    /// </param>
    public void ResetControl(bool newRun = true)
    {
        if (_control == IntPtr.Zero || _state == IntPtr.Zero)
            return;

        LuauNative.ControlReset(_control);

        // Per run, not per VM: the same missing global is worth reporting again the next
        // time the script is run, because the reader is diagnosing that run.
        if (newRun)
            _reportedUndefinedGlobals.Clear();
    }

    /// <summary>Arms a wall-clock execution limit. Zero or less disables it.</summary>
    public void SetTimeout(TimeSpan timeout)
    {
        if (_control != IntPtr.Zero)
            LuauNative.ControlSetTimeout(_control, timeout.TotalSeconds);
    }

    /// <summary>
    /// Whether the run has been stopped or has outlived its limit, checked against the
    /// clock now.
    /// </summary>
    /// <remarks>
    /// The VM asks this for itself at every safepoint. Host code that sleeps has to ask,
    /// because no Luau runs while it does and so no safepoint is reached.
    /// </remarks>
    public RunLimit Limit => (RunLimit)LuauNative.ControlPoll(_control);

    /// <summary>The message a script sees for <paramref name="limit"/>.</summary>
    public static string DescribeLimit(RunLimit limit) =>
        limit == RunLimit.Stopped ? "execution stopped" : "execution timed out";

    // --------------------------------------------------------------- compile

    /// <summary>
    /// Compiles Luau source to bytecode.
    /// </summary>
    /// <remarks>
    /// A compile failure is not thrown here: Luau encodes the diagnostic into the
    /// bytecode stream itself, and it surfaces when the bytecode is loaded. That keeps
    /// one error path instead of two.
    /// </remarks>
    public static unsafe byte[] Compile(string source, int optimizationLevel = 1, int debugLevel = 1)
    {
        byte[] sourceBytes = Encoding.UTF8.GetBytes(source);

        fixed (byte* p = sourceBytes)
        {
            IntPtr result = LuauNative.Compile(p, (nuint)sourceBytes.Length, optimizationLevel, debugLevel, out nuint size);
            if (result == IntPtr.Zero)
                throw new LuauException("the Luau compiler returned no bytecode");

            try
            {
                var bytecode = new byte[(int)size];
                new ReadOnlySpan<byte>((void*)result, (int)size).CopyTo(bytecode);
                return bytecode;
            }
            finally
            {
                LuauNative.Free(result);
            }
        }
    }

    /// <summary>
    /// Compiles and loads <paramref name="source"/>, leaving the resulting function on
    /// the stack of <paramref name="L"/>. Returns false with the error message on the
    /// stack if compilation or loading failed.
    /// </summary>
    /// <param name="quoteChunkName">
    /// Pass the name unprefixed, so Luau quotes it as a string chunk and diagnostics read
    /// <c>[string "name"]:1:</c> rather than <c>name:1:</c>. That is the form
    /// <c>loadstring</c> is specified to produce; everything else wants the plain name.
    /// </param>
    /// <param name="registerChunk">
    /// Whether the chunk counts as the executor's own, which is what
    /// <c>isexecutorclosure</c> answers from. False for code the emulator compiles on the
    /// emulated client's behalf - a required ModuleScript - because a real executor hands
    /// that compilation to Roblox's own loader and the resulting closures are the game's.
    /// </param>
    public unsafe bool TryLoad(
        Lua L,
        string source,
        string chunkName,
        out string error,
        bool quoteChunkName = false,
        bool registerChunk = true)
    {
        byte[] bytecode = Compile(source);

        // A leading '=' tells Luau to use the name verbatim in diagnostics instead of
        // quoting it as a literal chunk, which is what makes errors read "Script:3:".
        using Utf8Buffer name = new(quoteChunkName ? chunkName : "=" + chunkName);

        fixed (byte* bc = bytecode)
        {
            int status = LuauNative.Load(L.State, name.Pointer, bc, (nuint)bytecode.Length, 0);
            if (status != 0)
            {
                error = L.ToStringValue(-1) ?? "unknown load error";
                L.Pop();
                return false;
            }
        }

        // Record what the chunk will actually call itself, by asking the function that
        // was just loaded, rather than reconstructing it. Luau quotes and truncates a
        // chunk name on its way to short_src, and isexecutorclosure compares against
        // short_src, so anything reconstructed here would have to match that formatting
        // exactly and would drift the first time it changed.
        if (registerChunk && L.GetInfo(-1, out string shortSource, out _, out _))
            _loadedChunks.Add(shortSource);

        error = "";
        return true;
    }

    // ------------------------------------------------------------- execution

    /// <summary>
    /// Runs a script to completion on its own Luau thread using the shared executor
    /// environment, and reports how it ended.
    /// </summary>
    /// <param name="pump">
    /// Runs whatever the script scheduled, once its main chunk has returned. Called inside
    /// the run so that it is held to the same deadline, and so that a chunk it resumes is
    /// reported by how it finally ended.
    /// </param>
    public ScriptResult Execute(
        string source, string chunkName = "Script", TimeSpan? timeout = null, Action? pump = null)
    {
        ThrowIfDisposed();

        ResetControl();
        if (timeout is { } t && t > TimeSpan.Zero)
            SetTimeout(t);

        Lua L = Main;
        int baseTop = L.Top;

        try
        {
            // Each script gets its own Luau thread so that a yield or an error cannot
            // leave the main stack in a strange state between runs.
            Lua thread = L.NewThread();

            // Mark it so checkcaller can distinguish executor threads from the ones the
            // emulated engine spawns for event handlers.
            ThreadTag?.Invoke(thread);

            if (!TryLoad(thread, source, chunkName, out string loadError))
                return ScriptResult.Failure(ScriptOutcome.CompileError, loadError, "");

            // Point the chunk at the shared executor environment rather than the raw
            // globals, so getgenv() and bare global writes agree.
            PushGlobalEnv(thread);
            thread.SetFEnv(-2);

            double started = Lua.Clock();
            LuaStatus status = thread.Resume(L, 0, MainChunkReason);
            double elapsed = Lua.Clock() - started;

            // Read before the pump, which can run for much longer and is not what an
            // ordinary error in the main chunk should be measured by.
            ScriptResult? failure = status is LuaStatus.Ok or LuaStatus.Yield
                ? null
                : BuildError(thread, elapsed);

            pump?.Invoke();

            if (failure is not null)
                return failure;

            // Scheduled work can resume a chunk that yielded, so ask again.
            if (status == LuaStatus.Yield)
            {
                status = thread.Status();
                elapsed = Lua.Clock() - started;
            }

            // The chunk can return normally past a stop or a timeout by catching the error,
            // and the pump can hit either on its own. Neither is a completed run.
            RunLimit limit = Limit;
            if (limit != RunLimit.None)
                return LimitReached(limit, "", Lua.Clock() - started);

            return status switch
            {
                LuaStatus.Ok => ScriptResult.Success(elapsed),

                // A script that is still suspended has yielded on something the
                // emulator does not drive (a real wait, a pending signal). Report it
                // plainly rather than pretending it finished.
                LuaStatus.Yield => ScriptResult.Failure(
                    ScriptOutcome.Completed,
                    "script yielded and nothing resumed it (no scheduled work was left that could)",
                    "",
                    elapsed),

                _ => BuildError(thread, elapsed),
            };
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    private ScriptResult BuildError(Lua thread, double elapsed)
    {
        string message = thread.ToStringValue(-1) ?? "unknown runtime error";
        string traceback = thread.DebugTrace();

        RunLimit limit = Limit;

        return limit == RunLimit.None
            ? ScriptResult.Failure(ScriptOutcome.RuntimeError, message, traceback, elapsed)
            : LimitReached(limit, traceback, elapsed) with { Error = message };
    }

    private static ScriptResult LimitReached(RunLimit limit, string traceback, double elapsed) =>
        ScriptResult.Failure(
            limit == RunLimit.Stopped ? ScriptOutcome.Stopped : ScriptOutcome.TimedOut,
            DescribeLimit(limit),
            traceback,
            elapsed);

    // ------------------------------------------------------------------- gc

    public long TotalBytes => Main.TotalBytes();

    public void CollectGarbage() => Main.Gc(2 /* LUA_GCCOLLECT */, 0);

    // --------------------------------------------------------------- dispose

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_state != IntPtr.Zero)
        {
            HostFunctionRegistry.ReleaseAll(_state);

            // Detach the control block before closing so a concurrent Stop cannot
            // touch freed memory through the callbacks.
            LuauNative.AttachControl(_state, IntPtr.Zero);
            LuauNative.Close(_state);
            _state = IntPtr.Zero;
        }

        if (_control != IntPtr.Zero)
        {
            LuauNative.ControlFree(_control);
            _control = IntPtr.Zero;
        }
    }
}

/// <summary>How a script run ended, with timing and diagnostics.</summary>
public sealed record ScriptResult(
    ScriptOutcome Outcome,
    string? Error,
    string? Traceback,
    double ElapsedSeconds)
{
    public bool IsSuccess => Outcome == ScriptOutcome.Completed && Error is null;

    public static ScriptResult Success(double elapsed) => new(ScriptOutcome.Completed, null, null, elapsed);

    public static ScriptResult Failure(ScriptOutcome outcome, string error, string traceback, double elapsed = 0) =>
        new(outcome, error, traceback, elapsed);
}

public class LuauException(string message) : Exception(message);
