using System.Collections.Concurrent;
using System.Diagnostics;
using Emulator.Core.Http;
using Emulator.Core.Logging;
using Emulator.Core.Roblox;
using Emulator.Luau;

namespace Emulator.Core;

/// <summary>
/// Owns the thread the Luau VM lives on and serialises all work onto it.
/// </summary>
/// <remarks>
/// A Luau state is not thread-safe, and emulated APIs block that thread freely -
/// <c>HttpGet</c> waits on a socket, <c>task.wait</c> sleeps. Running the VM on the UI
/// thread would freeze the window for the duration of either, so it gets a thread of its
/// own and callers hand it work as tasks.
///
/// The one thing that crosses threads is <see cref="Stop"/>, which writes the flags the
/// VM polls at its safepoints. That is safe by design and is the only way to interrupt a
/// script that is mid-loop.
/// </remarks>
public sealed class ScriptHost : IDisposable
{
    private readonly BlockingCollection<WorkItem> _queue = new(new ConcurrentQueue<WorkItem>());
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ConsoleSink _console;

    private ExecutorEnvironment? _environment;
    private Exception? _startupFailure;
    private volatile bool _disposed;
    private volatile bool _running;
    private volatile bool _handlingInput;
    private int _inputPosted;

    private sealed record WorkItem(Action<ExecutorEnvironment> Work, TaskCompletionSource Completion);

    public EmulatorSettings Settings { get; }

    public EmulatorWorkspace Workspace { get; }

    public HttpInterceptor Http { get; }

    public GameIdentity Identity { get; }

    /// <summary>True while a script is executing.</summary>
    public bool IsRunning => _running;

    /// <summary>
    /// True while a finished script's handlers are running because of the mouse.
    /// <see cref="Stop"/> ends them, and so does starting a run.
    /// </summary>
    public bool IsHandlingInput => _handlingInput;

    public event Action<ScriptRunCompleted>? RunCompleted;

    public event Action? RunStarted;

    public ScriptHost(
        EmulatorSettings settings,
        EmulatorWorkspace workspace,
        ConsoleSink console,
        HttpInterceptor http,
        GameIdentity identity)
    {
        Settings = settings;
        Workspace = workspace;
        Http = http;
        Identity = identity;
        _console = console;

        _thread = new Thread(ThreadMain)
        {
            Name = "LuauScriptHost",
            IsBackground = true,
        };

        _thread.Start();

        // Surface a construction failure to the caller rather than at first execute.
        _ready.Wait();

        if (_startupFailure is not null)
            throw new InvalidOperationException("the script environment failed to start", _startupFailure);
    }

    private void ThreadMain()
    {
        try
        {
            _environment = new ExecutorEnvironment(Settings, Workspace, _console, Http, Identity);
        }
        catch (Exception ex)
        {
            _startupFailure = ex;
            _ready.Set();
            return;
        }

        _ready.Set();

        try
        {
            foreach (WorkItem item in _queue.GetConsumingEnumerable())
            {
                try
                {
                    item.Work(_environment);
                    item.Completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    item.Completion.TrySetException(ex);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // The queue was disposed while we were blocked on it; normal shutdown.
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding raced with GetConsumingEnumerable; also normal shutdown.
        }
        finally
        {
            _environment?.Dispose();
            _environment = null;
        }
    }

    /// <summary>Queues work onto the VM thread and completes when it has run.</summary>
    public Task InvokeAsync(Action<ExecutorEnvironment> work)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(new WorkItem(work, completion));
        return completion.Task;
    }

    public Task<T> InvokeAsync<T>(Func<ExecutorEnvironment, T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = InvokeAsync(env =>
        {
            result.SetResult(work(env));
        }).ContinueWith(
            t => result.TrySetException(t.Exception!.InnerExceptions),
            TaskContinuationOptions.OnlyOnFaulted);

        return result.Task;
    }

    /// <summary>
    /// Runs a script on the VM thread.
    /// </summary>
    /// <remarks>
    /// Declining to start a second run while one is in flight is deliberate: queuing it
    /// would leave the user waiting with no indication why, and executors do not run two
    /// scripts at once either.
    /// </remarks>
    /// <param name="key">The user's script key to set before the run, or null (<see cref="ScriptKey"/>).</param>
    public async Task<ScriptRunCompleted> ExecuteAsync(string source, string chunkName = "Script", ScriptKey? key = null)
    {
        if (_running)
        {
            return new ScriptRunCompleted(
                ScriptResult.Failure(ScriptOutcome.RuntimeError, "a script is already running; stop it first", ""),
                chunkName,
                TimeSpan.Zero);
        }

        _running = true;
        RunStarted?.Invoke();

        // A handler may be in a loop of its own, and the run would wait for it. If it has just
        // finished instead, the run clears the request before it starts.
        if (_handlingInput)
            Stop();

        long startedAt = Stopwatch.GetTimestamp();

        try
        {
            (ScriptResult result, int waits) = await InvokeAsync(env =>
            {
                env.ResetRunState();
                ScriptResult outcome = env.Execute(source, chunkName, Settings.ScriptTimeout, key);

                // Read on the VM thread, before anything else can reset it.
                return (outcome, env.Tasks.Waits);
            }).ConfigureAwait(false);

            var completed = new ScriptRunCompleted(
                result, chunkName, Stopwatch.GetElapsedTime(startedAt), waits);
            RunCompleted?.Invoke(completed);
            return completed;
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>
    /// Asks the running script to stop. Safe from any thread, including while the VM
    /// thread is blocked in a host function.
    /// </summary>
    public void Stop()
    {
        _environment?.Stop();
    }

    /// <summary>
    /// The last picture of the emulated screen, or null. Unlike <see cref="QueryAsync"/> this
    /// does not wait for a running script.
    /// </summary>
    public GuiScene? Scene => _environment?.Roblox.Scene;

    /// <summary>
    /// The environment log. Like <see cref="Scene"/> this does not wait for a running
    /// script: the log is written by the VM thread and drained by the UI, so reading it
    /// here is the point rather than a shortcut.
    /// </summary>
    public EnvironmentLog? Log => _environment?.Log;

    /// <summary>
    /// Turns the environment log on or off.
    /// </summary>
    /// <remarks>
    /// Queued onto the VM thread rather than written across threads, because attaching a
    /// tracer touches the Luau state. It therefore waits for a running script, so a switch
    /// flipped mid-run takes effect at the next one.
    /// </remarks>
    public Task SetEnvironmentLogging(bool recording)
    {
        Settings.LogEnvironment = recording;
        return InvokeAsync(env => env.LogEnvironment = recording);
    }

    /// <summary>
    /// Passes on something the mouse did over the emulated screen. A running script gets it at
    /// its next frame; otherwise its handlers run by themselves.
    /// </summary>
    public Task SendPointer(PointerInput input)
    {
        if (_disposed || _environment is not { } environment)
            return Task.CompletedTask;

        environment.Roblox.QueuePointer(input);

        // One at a time is enough, as it takes everything queued by then. Posted during a run
        // too, for what arrives after the run's last frame.
        if (Interlocked.Exchange(ref _inputPosted, 1) == 1)
            return Task.CompletedTask;

        return InvokeAsync(env =>
        {
            Interlocked.Exchange(ref _inputPosted, 0);
            _handlingInput = true;

            try
            {
                env.HandleInput(Settings.ScriptTimeout);
            }
            finally
            {
                _handlingInput = false;
            }
        });
    }

    /// <summary>Whether to keep <see cref="Scene"/> up to date while scripts run.</summary>
    public bool SceneWanted
    {
        set
        {
            if (_environment is { } environment)
                environment.Roblox.SceneWanted = value;
        }
    }

    /// <summary>Reads something out of the environment, such as the instance tree.</summary>
    public Task<T> QueryAsync<T>(Func<ExecutorEnvironment, T> query) => InvokeAsync(query);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        Stop();
        _queue.CompleteAdding();

        // Give the thread a chance to finish the current item and dispose the VM. If a
        // script is wedged in something uninterruptible, abandon it: the thread is a
        // background thread and will not keep the process alive.
        if (!_thread.Join(TimeSpan.FromSeconds(5)))
            _console.Warning("the script thread did not shut down cleanly within 5 seconds");

        _queue.Dispose();
        _ready.Dispose();
    }
}

/// <summary>The outcome of one script run, with the wall-clock time the host measured.</summary>
public sealed record ScriptRunCompleted(ScriptResult Result, string ChunkName, TimeSpan Duration, int Waits = 0);
