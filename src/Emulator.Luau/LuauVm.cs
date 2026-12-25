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
    /// </remarks>
    private void CreateGlobalEnv()
    {
        Lua L = Main;

        L.CreateTable(0, 32);

        L.CreateTable(0, 1);
        L.PushValue(Lua.GlobalsIndex);
        L.SetField(-2, "__index");
        L.SetMetatable(-2);

        _globalEnvRef = L.Ref(-1);
        L.Pop();
    }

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
    /// Clears any pending stop request and timeout, and re-arms the VM interrupt.
    /// Must be called before each run.
    /// </summary>
    /// <remarks>
    /// Re-arming is not optional. When the interrupt fires it clears itself before
    /// raising, so that the error it throws cannot re-enter the interrupt while the VM is
    /// unwinding. The consequence is that after any stop or timeout the state has no
    /// safepoint check at all, and the next runaway script would spin with nothing able
    /// to interrupt it. Re-attaching here restores it.
    ///
    /// Safe only between runs: Luau permits changing callbacks other than the interrupt
    /// pointer only while the VM is not executing, and this runs on the VM's own thread.
    /// </remarks>
    public void ResetControl()
    {
        if (_control == IntPtr.Zero || _state == IntPtr.Zero)
            return;

        LuauNative.ControlReset(_control);
        LuauNative.AttachControl(_state, _control);
    }

    /// <summary>Arms a wall-clock execution limit. Zero or less disables it.</summary>
    public void SetTimeout(TimeSpan timeout)
    {
        if (_control != IntPtr.Zero)
            LuauNative.ControlSetTimeout(_control, timeout.TotalSeconds);
    }

    public bool TimedOut => _control != IntPtr.Zero && LuauNative.ControlTimedOut(_control) != 0;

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
    public ScriptResult Execute(string source, string chunkName = "Script", TimeSpan? timeout = null)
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
            LuaStatus status = thread.Resume(L, 0);
            double elapsed = Lua.Clock() - started;

            return status switch
            {
                LuaStatus.Ok => ScriptResult.Success(elapsed),

                // A script that is still suspended has yielded on something the
                // emulator does not drive (a real wait, a pending signal). Report it
                // plainly rather than pretending it finished.
                LuaStatus.Yield => ScriptResult.Failure(
                    ScriptOutcome.Completed,
                    "script yielded and was not resumed (the emulator does not run a task scheduler beyond task.wait)",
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

        ScriptOutcome outcome = TimedOut ? ScriptOutcome.TimedOut
            : message.Contains("execution stopped", StringComparison.Ordinal) ? ScriptOutcome.Stopped
            : ScriptOutcome.RuntimeError;

        return ScriptResult.Failure(outcome, message, traceback, elapsed);
    }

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
