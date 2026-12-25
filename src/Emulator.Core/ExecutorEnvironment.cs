using Emulator.Core.Api;
using Emulator.Core.Http;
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

        Roblox = new RobloxApi(identity);
        Tasks = new TaskApi();
        Environment = new EnvironmentApi();

        _modules.Add(new BaseApi());
        _modules.Add(Tasks);
        _modules.Add(new HttpApi());
        _modules.Add(new FilesystemApi());
        _modules.Add(new EncodingApi());
        _modules.Add(new LoadStringApi());
        _modules.Add(Environment);
        _modules.Add(new HookApi());
        _modules.Add(new DebugApi());
        _modules.Add(Roblox);

        Lua L = Vm.Main;

        foreach (IApiModule module in _modules)
        {
            int baseTop = L.Top;

            Vm.HostFunctionsAreExecutorApi = module.IsExecutorApi;
            module.Install(L, Context);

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
    }

    /// <summary>
    /// Runs a script and then drains anything it scheduled.
    /// </summary>
    /// <remarks>
    /// The deferred queue and queued events are drained after the main chunk returns,
    /// which is what makes <c>task.defer</c> and <c>Changed</c> observable at all. The
    /// drain shares the script's timeout budget so a script that schedules work in a
    /// loop cannot keep the run alive indefinitely.
    /// </remarks>
    public ScriptResult Execute(string source, string chunkName, TimeSpan timeout)
    {
        Context.StopRequested = false;

        ScriptResult result = Vm.Execute(source, chunkName, timeout);

        // Even on failure, pump what already got scheduled: a script that errors halfway
        // may have connected handlers worth firing, and leaving them queued would leak
        // their registry references.
        PumpPendingWork(timeout);

        return result;
    }

    /// <summary>How long to sleep when only a running tween is left to wait for.</summary>
    private const int SleepMs = 4;

    /// <summary>Dispatches queued events and scheduled callbacks until both are empty.</summary>
    public void PumpPendingWork(TimeSpan budget)
    {
        Lua L = Vm.Main;

        // Event handlers can schedule work and scheduled work can raise events, so
        // alternate until both settle or the budget runs out.
        double deadline = Lua.Clock() + budget.TotalSeconds;

        while (Lua.Clock() < deadline && !Context.StopRequested)
        {
            int events = Roblox.Bridge.DispatchPendingEvents(L);
            int scheduled = Tasks.Drain(Context, TimeSpan.FromSeconds(Math.Max(0, deadline - Lua.Clock())));

            // A tween advances with the clock rather than by being queued, so the loop
            // has to keep going while one is running even when nothing else happened -
            // and sleep rather than spin, since real time is what it is waiting for.
            bool tweening = Context.StepFrame?.Invoke(L) ?? false;

            if (events == 0 && scheduled == 0)
            {
                if (!tweening)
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
