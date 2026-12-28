using Emulator.Core.Api;
using Emulator.Core.Http;
using Emulator.Core.Logging;
using Emulator.Core.Roblox;
using Emulator.Luau;

namespace Emulator.Core;

/// <summary>
/// A fully furnished Luau VM: standard libraries, the executor APIs and the Roblox
/// object model.
/// </summary>
/// <remarks>
/// Owns the VM and must be used from one thread only - <see cref="ScriptHost"/> provides
/// that thread. The split exists so the environment can be constructed and tested
/// without a host, which is what the API tests do.
/// </remarks>
public sealed class ExecutorEnvironment : IDisposable
{
    private readonly List<IApiModule> _modules = [];

    public LuauVm Vm { get; }

    public ExecutorContext Context { get; }

    public RobloxApi Roblox { get; }

    public TaskApi Tasks { get; }

    public EnvironmentApi Environment { get; }

    public GameIdentity Identity { get; }

    /// <summary>
    /// What a script asked of the environment, when <see cref="LogEnvironment"/> is on.
    /// </summary>
    public EnvironmentLog Log { get; }

    /// <summary>
    /// Whether the environment log is recording.
    /// </summary>
    /// <remarks>
    /// Attaching and detaching the tracer, rather than leaving it attached and testing a
    /// flag, is what keeps the off state free: with nothing attached the dispatcher spends
    /// one check per call instead of a dictionary lookup and a virtual call.
    /// </remarks>
    public bool LogEnvironment
    {
        get => _logging;
        set
        {
            _logging = value;
            Vm.Tracer = value ? Log : null;
        }
    }

    private bool _logging;

    public ExecutorEnvironment(
        EmulatorSettings settings,
        EmulatorWorkspace workspace,
        ConsoleSink console,
        HttpInterceptor http,
        GameIdentity identity)
    {
        Identity = identity;

        Vm = new LuauVm();
        Vm.ThreadTag = Api.ThreadTagger.MarkExecutorThread;
        Context = new ExecutorContext(Vm, settings, workspace, console, http);

        // An undefined global is legal Lua and not an error, so this is a note rather
        // than a warning. It exists because the error it precedes - "attempt to index
        // nil with 'new'", a line later and at line 1 of a minified chunk - names the
        // member and never the global, which made the common failure on a downloaded
        // script unreadable.
        // The place is part of the note, not a nicety: a name with no place is what made
        // 'scratch' unreadable, and in a minified chunk the name is all there is to go on.
        Vm.UndefinedGlobalRead = (name, where) => console.Info(
            where is null
                ? $"script read the global '{name}', which this emulator does not define"
                : $"script read the global '{name}' at {where}, which this emulator does not define");

        Roblox = new RobloxApi(identity);
        Tasks = new TaskApi();
        Environment = new EnvironmentApi();

        Log = new EnvironmentLog();

        _modules.Add(new BaseApi());
        _modules.Add(Tasks);
        _modules.Add(new HttpApi());
        _modules.Add(new FilesystemApi());
        _modules.Add(new EncodingApi());
        _modules.Add(new LoadStringApi());
        _modules.Add(Environment);
        _modules.Add(new HookApi());
        _modules.Add(new DebugApi());
        _modules.Add(new DrawingApi());
        _modules.Add(Roblox);

        Lua L = Vm.Main;

        foreach (IApiModule module in _modules)
        {
            int baseTop = L.Top;

            Vm.HostFunctionsAreExecutorApi = module.IsExecutorApi;
            Vm.HostFunctionScope = null;
            module.Install(L, Context);
            Vm.HostFunctionScope = null;


            // A module that leaves values on the stack would slowly corrupt the next
            // installer's index arithmetic; catch it here rather than debugging it later.
            if (L.Top != baseTop)
            {
                throw new InvalidOperationException(
                    $"the '{module.Name}' module left {L.Top - baseTop} value(s) on the Luau stack");
            }
        }

        // Anything registered after the install loop is executor machinery built while a
        // script runs - the methods on a getconnections object, for instance - so leave
        // the origin there rather than at whichever module happened to be installed last.
        Vm.HostFunctionsAreExecutorApi = true;

        // The bridge exists only once the Roblox module has installed, and the log needs
        // it to name an instance rather than print its address.
        Log.UserdataNamer = Roblox.Bridge.DescribeUserdata;
        Log.RecordDefinedGlobalReads = settings.LogDefinedGlobalReads;
        Log.RecordReturns = settings.LogReturns;
        LogEnvironment = settings.LogEnvironment;
    }

    /// <summary>
    /// Runs a script and then drains anything it scheduled.
    /// </summary>
    /// <remarks>
    /// The deferred queue and queued events are drained after the main chunk returns,
    /// which is what makes <c>task.defer</c> and <c>Changed</c> observable at all. The
    /// drain runs under the script's own deadline rather than a second one, so a script
    /// that schedules work in a loop cannot keep the run alive past it.
    /// </remarks>
    public ScriptResult Execute(string source, string chunkName, TimeSpan timeout)
    {
        Context.StopRequested = false;

        try
        {
            // Even on failure, pump what already got scheduled: a script that errors
            // halfway may have connected handlers worth firing.
            return Vm.Execute(source, chunkName, timeout, PumpPendingWork);
        }
        finally
        {
            // A run that was stopped or timed out leaves work queued, which belongs to it
            // and must not run at the start of the next.
            Tasks.Reset();
            Roblox.Bridge.DiscardPendingEvents(Vm.Main);

            if (Vm.Limit != RunLimit.None)
                Roblox.DiscardPointerInput();

            Vm.ResetControl();

            // The clock may have held back the last change the script made.
            if (Roblox.SceneWanted)
                CaptureScene();
        }
    }

    /// <summary>
    /// Runs the handlers for what the mouse has done since the last frame, and whatever they
    /// schedule. For between runs; during one, its own frames do this.
    /// </summary>
    /// <remarks>
    /// Most scripts that build a GUI have finished long before anybody clicks it. What a
    /// handler does is held to the same limit as a run, and Stop ends it the same way.
    /// </remarks>
    public void HandleInput(TimeSpan timeout)
    {
        if (!Roblox.HasPointerInput)
            return;

        Context.StopRequested = false;
        Context.ResetFrameClock?.Invoke();
        Vm.ResetControl(newRun: false);

        if (timeout > TimeSpan.Zero)
            Vm.SetTimeout(timeout);

        try
        {
            PumpPendingWork();
        }
        finally
        {
            RunLimit limit = Vm.Limit;
            Tasks.Reset();
            Roblox.Bridge.DiscardPendingEvents(Vm.Main);

            if (limit != RunLimit.None)
            {
                Roblox.DiscardPointerInput();
                Context.Console.Warning($"input handlers: {LuauVm.DescribeLimit(limit)}");
            }

            Vm.ResetControl(newRun: false);

            if (Roblox.SceneWanted && Roblox.SceneIsStale)
                CaptureScene();
        }
    }

    /// <summary>What is on the emulated screen now. For between runs.</summary>
    public GuiScene CaptureScene()
    {
        GuiScene scene = Roblox.BuildScene(Vm.Main);

        // Laying out can queue Changed, which with no run in progress would be delivered at
        // the start of the next one.
        Roblox.Bridge.DiscardPendingEvents(Vm.Main);
        return scene;
    }

    /// <summary>How long to sleep when all that is left is waiting for the clock.</summary>
    private const int SleepMs = 4;

    /// <summary>
    /// Dispatches queued events and scheduled callbacks until there are none left, or the
    /// run is stopped or times out.
    /// </summary>
    private void PumpPendingWork()
    {
        Lua L = Vm.Main;

        // Event handlers can schedule work and scheduled work can raise events, so
        // alternate until both settle.
        while (Vm.Limit == RunLimit.None)
        {
            int events = Roblox.Bridge.DispatchPendingEvents(L);

            // One pass, so that a callback which keeps deferring itself cannot hold up the
            // frame below.
            int scheduled = Tasks.Drain(Context, deadline: 0);

            // A tween advances with the clock rather than by being queued, so the loop
            // has to keep going while one is running even when nothing else happened -
            // and sleep rather than spin, since real time is what it is waiting for. The
            // same goes for a task.delay that is not due yet.
            bool tweening = Context.StepFrame?.Invoke(L) ?? false;

            if (events == 0 && scheduled == 0)
            {
                if (!tweening && Tasks.PendingCount == 0)
                    break;

                Thread.Sleep(SleepMs);
            }
        }
    }

    /// <summary>Asks the running script to stop, both inside and outside the VM.</summary>
    public void Stop()
    {
        Context.StopRequested = true;
        Vm.Stop();
    }

    /// <summary>Clears per-run state so the next execution starts clean.</summary>
    public void ResetRunState()
    {
        Context.StopRequested = false;
        Tasks.Reset();
        Tasks.BeginRun();
        Context.ResetFrameClock?.Invoke();
        Vm.ResetControl();
    }

    public void Dispose()
    {
        Tasks.Reset();
        Roblox.Bridge.ReleaseAllReferences(Vm.Main);
        Vm.Dispose();
    }
}
