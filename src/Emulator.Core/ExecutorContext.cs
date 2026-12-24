using Emulator.Core.Http;
using Emulator.Luau;

namespace Emulator.Core;

/// <summary>
/// Everything an emulated API needs: the VM it is installed into, the sandbox it is
/// confined to, where its output goes and what it is permitted to do.
/// </summary>
public sealed class ExecutorContext(
    LuauVm vm,
    EmulatorSettings settings,
    EmulatorWorkspace workspace,
    ConsoleSink console,
    HttpInterceptor http)
{
    public LuauVm Vm { get; } = vm;

    public EmulatorSettings Settings { get; } = settings;

    public EmulatorWorkspace Workspace { get; } = workspace;

    public ConsoleSink Console { get; } = console;

    public HttpInterceptor Http { get; } = http;

    /// <summary>
    /// Names of APIs a script has called that the emulator cannot faithfully provide.
    /// Surfaced in the Environment Explorer so the user knows what was approximated.
    /// </summary>
    public HashSet<string> ApproximatedCalls { get; } = new(StringComparer.Ordinal);

    private volatile bool _stopRequested;

    /// <summary>
    /// Set when the user asks a running script to stop.
    /// </summary>
    /// <remarks>
    /// This is read by code that sleeps or loops outside the VM - task.wait and the
    /// scheduler drain - which the VM's own interrupt cannot reach, because no Luau
    /// bytecode is executing while a host function blocks. The VM-side stop is separate
    /// and lives in <see cref="LuauVm.Stop"/>.
    /// </remarks>
    public bool StopRequested
    {
        get => _stopRequested;
        set => _stopRequested = value;
    }

    /// <summary>Records that a script used an API whose behaviour here is not the real thing.</summary>
    public void NoteApproximated(string api, string explanation)
    {
        if (ApproximatedCalls.Add(api))
            Console.Warning($"{api}: {explanation}");
    }

    private readonly List<string> _teleportQueue = [];

    /// <summary>
    /// Resolves an Instance from a stack slot. Set by the Roblox module, which owns the
    /// bridge; kept as a delegate so APIs outside that module need not depend on it.
    /// </summary>
    public Func<Lua, int, Roblox.RobloxInstance?>? ResolveInstance { get; set; }

    /// <summary>The emulated DataModel, once the Roblox module has built it.</summary>
    public Roblox.RobloxInstance? DataModel { get; set; }

    /// <summary>
    /// Queues a deferred call the way <c>task.defer</c> does: the function at
    /// <c>functionArg</c>, with the arguments from <c>firstExtraArg</c> to the top.
    /// </summary>
    /// <remarks>
    /// Set by the task module, which owns the queue. A delegate for the same reason as
    /// <see cref="ResolveInstance"/>: a connection object's <c>Defer</c> method lives in
    /// the Roblox module, which should not have to know about the scheduler's internals.
    /// </remarks>
    public Action<Lua, int, int>? DeferCall { get; set; }

    /// <summary>Scripts queued by queue_on_teleport, awaiting the next place change.</summary>
    public IReadOnlyList<string> TeleportQueue => _teleportQueue;

    public void QueueOnTeleport(string source) => _teleportQueue.Add(source);

    /// <summary>Takes the queued scripts and clears the queue.</summary>
    public IReadOnlyList<string> TakeTeleportQueue()
    {
        string[] queued = [.. _teleportQueue];
        _teleportQueue.Clear();
        return queued;
    }

    /// <summary>Reports a call the user may want to know about, such as a filesystem write.</summary>
    public void NoteSensitive(string message)
    {
        if (Settings.WarnOnDangerousCalls)
            Console.Security(message);
    }
}

/// <summary>A group of related globals installed into a VM.</summary>
public interface IApiModule
{
    string Name { get; }

    /// <summary>
    /// Whether this module's globals are the executor's own.
    /// </summary>
    /// <remarks>
    /// False for the modules that stand in for the Roblox client rather than for an
    /// executor: <c>print</c>, <c>task.wait</c> and the instance methods exist in a plain
    /// Roblox client, so a script asking <c>isexecutorclosure</c> about one should be
    /// told no, even though it is this emulator that supplies them. Getting this wrong in
    /// either direction is the difference between an honest answer and a flattering one.
    /// </remarks>
    bool IsExecutorApi => true;

    void Install(Lua L, ExecutorContext context);
}
