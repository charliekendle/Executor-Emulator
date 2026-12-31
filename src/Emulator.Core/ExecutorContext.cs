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

    /// <summary>
    /// Reads a Roblox value type held in a property back out of Luau as its components.
    /// Set by the Roblox module, for the same reason as <see cref="ResolveInstance"/>.
    /// </summary>
    public Func<Lua, Roblox.LuaValueRef, Roblox.RobloxValue?>? ReadRobloxValue { get; set; }

    /// <summary>
    /// The emulator's equivalent of a frame boundary: advances time-based emulation to
    /// the current clock and delivers the events it queued. Returns true while timed work
    /// remains. Set by the Roblox module, which owns both the tweens and the signals.
    /// </summary>
    /// <remarks>
    /// There is no frame loop here. This is called from the two places the emulator lets
    /// time pass - the pump after the main chunk, and <c>task.wait</c>'s slices - so a
    /// tween advances, and its handlers run, for a script that waits on it. Waiting is
    /// what a script watching a tween does, and in Roblox its handlers would have run by
    /// the time the wait returned.
    /// </remarks>
    public Func<Lua, bool>? StepFrame { get; set; }

    /// <summary>
    /// Keeps a copy of a file's bytes for <c>getcustomasset</c> and returns the content id that
    /// names it, or null when no more may be kept. Set by the Roblox model.
    /// </summary>
    public Func<string, byte[], string?>? AddCustomAsset { get; set; }

    /// <summary>
    /// Re-anchors the frame clock at the start of a run. Set by the Roblox module.
    /// </summary>
    /// <remarks>
    /// Without it the first frame of a run would report the gap since the previous run as
    /// its deltaTime - minutes, if the app has been sitting open - and hand that to a
    /// handler as though it were a frame duration.
    /// </remarks>
    public Action? ResetFrameClock { get; set; }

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

    /// <summary>
    /// Blocks the running script, letting frames and scheduled work run, until the
    /// function returns true. Returns null, or the message to raise if the run was stopped
    /// or timed out first. Set by the task module, for the same reason as
    /// <see cref="DeferCall"/>.
    /// </summary>
    public Func<Lua, Func<bool>, string?>? BlockUntil { get; set; }

    /// <summary>
    /// Whether a wait on this thread should yield rather than block: the rule <c>task.wait</c>
    /// follows (landmine 42), for the Roblox module's <c>Signal:Wait</c>. Set by the task module.
    /// </summary>
    public Func<Lua, bool>? CanYield { get; set; }

    /// <summary>
    /// Queues a thread parked by a yield to be resumed at the next drain, with the values held in
    /// the given registry references, which the scheduler then owns and releases. The reference to
    /// the thread is the scheduler's too. Set by the task module.
    /// </summary>
    public Action<int, IntPtr, int[], string>? ResumeParked { get; set; }

    /// <summary>
    /// Whether anything queued by <c>task.defer</c> or <c>task.delay</c> could still run
    /// while the caller blocks. Set by the task module.
    /// </summary>
    public Func<bool>? HasRunnableTasks { get; set; }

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
