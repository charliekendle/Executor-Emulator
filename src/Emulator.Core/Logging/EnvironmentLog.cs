using System.Collections.Concurrent;
using Emulator.Luau;

namespace Emulator.Core.Logging;

/// <summary>What a logged event was.</summary>
public enum EnvEventKind
{
    /// <summary>A script called into the emulated environment.</summary>
    Call,

    /// <summary>What that call handed back.</summary>
    Return,

    /// <summary>That call raised a Luau error instead of returning.</summary>
    Error,

    /// <summary>A script read a global the shared executor table does not hold.</summary>
    GlobalRead,

    /// <summary>A script assigned a global for the first time.</summary>
    GlobalWrite,

    /// <summary>The log itself has something to say - a drop, or a tracer failure.</summary>
    Note,
}

/// <summary>
/// How a call reached the environment, which decides how the script view writes it back
/// out.
/// </summary>
public enum EnvCallShape
{
    /// <summary>An ordinary call: <c>f(a, b)</c>.</summary>
    Function,

    /// <summary>A method on a receiver: <c>x:M(a)</c>.</summary>
    Method,

    /// <summary>A property read: <c>x.P</c>.</summary>
    Read,

    /// <summary>A property write: <c>x.P = v</c>.</summary>
    Write,
}

/// <summary>One event of the environment log.</summary>
/// <param name="Depth">
/// How many host frames the event sat inside. A call a script makes is at 0; one made
/// from inside a host function - an instance method reached through a hook, say - is
/// deeper, which is what makes the nesting readable.
/// </param>
/// <param name="Name">
/// The host function behind the event, or the global's name. For a method or a property
/// this is <c>__namecall</c> / <c>__index</c> / <c>__newindex</c>, which is why
/// <paramref name="Member"/> exists.
/// </param>
/// <param name="Owner">
/// The Lua closure that made the call, as an identity only. This is what lets the script
/// view put a call inside the function that made it rather than in arrival order; 0 where
/// there was no Lua frame to attribute it to.
/// </param>
/// <param name="IsExecutorApi">
/// True when the function is the executor's own rather than a stand-in for the Roblox
/// engine, the same distinction <c>isexecutorclosure</c> answers from. Null where the
/// question does not apply.
/// </param>
public sealed record EnvEvent(
    long Id,
    DateTime Timestamp,
    EnvEventKind Kind,
    string Name,
    int Depth,
    EnvCallShape Shape = EnvCallShape.Function,
    EnvValue? Receiver = null,
    string? Member = null,
    IReadOnlyList<EnvValue>? Arguments = null,
    EnvValue? Value = null,
    string? Message = null,
    long Owner = 0,
    bool? IsExecutorApi = null,
    string? Where = null)
{
    public IReadOnlyList<EnvValue> Args => Arguments ?? [];

    /// <summary>What the event is about, written as a script would have written it.</summary>
    public string Subject => Shape switch
    {
        EnvCallShape.Method => $"{Receiver?.Line ?? Name}:{Member}",
        EnvCallShape.Read or EnvCallShape.Write => $"{Receiver?.Line ?? Name}.{Member}",
        _ => Name,
    };

    /// <summary>The event as one line.</summary>
    public string Line => Kind switch
    {
        EnvEventKind.Call => Shape switch
        {
            EnvCallShape.Read => Subject,
            EnvCallShape.Write => $"{Subject} = {Value?.Line ?? "nil"}",
            _ => $"{Subject}({string.Join(", ", Args.Select(a => a.Line))})",
        },
        EnvEventKind.Return => Args.Count == 0
            ? $"{Subject} returned nothing"
            : $"{Subject} → {string.Join(", ", Args.Select(a => a.Line))}",
        EnvEventKind.Error => $"{Name} raised: {Message}",
        EnvEventKind.GlobalRead => Value is not null
            ? $"read {Name} = {Value.Line}"
            : $"read {Name} = nil ({Message ?? "not defined here"})",

        EnvEventKind.GlobalWrite => $"set {Name} = {Value?.Line ?? "nil"}",
        _ => Message ?? "",
    };
}

/// <summary>
/// Records everything a script asks of the emulated environment, for the Environment Log
/// pane.
/// </summary>
/// <remarks>
/// <para>Built like <see cref="ConsoleSink"/> and for the same reason: the VM thread
/// enqueues and the UI drains on a timer, because a script can call into the environment
/// far faster than WPF can show it, and because the UI must never wait on the VM thread
/// (landmine 17). The queue is bounded; past the limit the oldest events go and the drop
/// is reported, rather than the process growing until it dies.</para>
///
/// <para>Recording is off until something attaches this as <see cref="LuauVm.Tracer"/>,
/// and the cost when it is not attached is one check in the dispatcher. That is why there
/// is no enabled flag here: attaching is the switch.</para>
///
/// <para><strong>Events carry structure, not text.</strong> Each value is captured as an
/// <see cref="EnvValue"/> so that <see cref="EnvironmentScript"/> can write the run back
/// out as Luau - a table as a constructor, an instance as the local that stands for it.
/// Neither survives being flattened to a string at capture time, and neither can be
/// recovered afterwards, because by then the value is gone.</para>
/// </remarks>
public sealed class EnvironmentLog : IEnvironmentTracer
{
    private readonly ConcurrentQueue<EnvEvent> _pending = new();
    private readonly int _maxPending;
    private long _nextId;
    private int _dropped;

    public EnvironmentLog(int maxPending = 100_000)
    {
        _maxPending = maxPending;
    }

    /// <summary>
    /// Names a userdata, so an instance reads as itself rather than as an address.
    /// Supplied by whoever owns the Roblox bridge.
    /// </summary>
    public LuaValueText.UserdataNamer? UserdataNamer { get; set; }

    /// <summary>
    /// Whether a read of a global that the emulator <em>does</em> define is recorded.
    /// </summary>
    /// <remarks>
    /// Off by default, and the default matters: a loop that touches <c>table</c> or
    /// <c>pairs</c> produces a read per iteration, which buries the calls that say what
    /// the script is doing. The misses - the globals this emulator does not define - are
    /// always recorded, because those are what a reader is usually looking for.
    /// </remarks>
    public bool RecordDefinedGlobalReads { get; set; }

    /// <summary>Whether a call's results are recorded as an event of their own.</summary>
    public bool RecordReturns { get; set; } = true;

    public int PendingCount => _pending.Count;

    /// <summary>How many events have been recorded since the log was last cleared.</summary>
    public long Recorded => Interlocked.Read(ref _nextId);

    // ------------------------------------------------------------ the tracer

    public void HostCall(Lua L, string name, bool isExecutorApi, int depth)
    {
        // Both of these are reported through GlobalRead and GlobalWrite with the name of
        // the global attached, which is the useful form; the raw call is the same event.
        if (IsGlobalEnvMetamethod(name))
            return;

        EnvCallShape shape = ShapeOf(L, name);
        EnvValue? receiver = shape == EnvCallShape.Function ? null : Capture(L, 1);
        string? member = MemberOf(L, name, shape);

        EnvValue? value = shape == EnvCallShape.Write ? Capture(L, 3) : null;

        IReadOnlyList<EnvValue> arguments = shape switch
        {
            EnvCallShape.Read or EnvCallShape.Write => [],
            EnvCallShape.Method => LuaValueText.CaptureRange(L, 2, L.Top, UserdataNamer),
            _ => LuaValueText.CaptureRange(L, 1, L.Top, UserdataNamer),
        };

        var entry = new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.Call,
            name,
            depth,
            shape,
            receiver,
            member,
            arguments,
            value,
            // Level 1, because level 0 inside a host function is the native trampoline.
            Owner: L.EnclosingLuaClosure(1).ToInt64(),
            IsExecutorApi: isExecutorApi);

        RememberSubject(depth, entry);
        Record(entry);
    }

    public void HostReturn(Lua L, string name, int resultCount, int depth)
    {
        if (!RecordReturns || IsGlobalEnvMetamethod(name))
            return;

        EnvEvent? call = RecalledSubject(depth);

        Record(new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.Return,
            name,
            depth,
            call?.Shape ?? EnvCallShape.Function,
            call?.Receiver,
            call?.Member,
            LuaValueText.CaptureRange(L, L.Top - resultCount + 1, L.Top, UserdataNamer),
            Owner: call?.Owner ?? 0));
    }

    public void HostError(string name, string message, int depth) =>
        Record(new EnvEvent(
            NextId(), DateTime.Now, EnvEventKind.Error, name, depth, Message: message));

    public void GlobalRead(Lua L, string name, bool defined, string? where)
    {
        if (defined && !RecordDefinedGlobalReads)
            return;

        Record(new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.GlobalRead,
            name,
            0,
            Value: defined ? Capture(L, -1) : null,
            Message: defined ? null : "not defined here",
            Owner: L.EnclosingLuaClosure(1).ToInt64(),
            Where: where));
    }

    public void GlobalWrite(Lua L, string name, string? where) =>
        Record(new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.GlobalWrite,
            name,
            0,
            Value: Capture(L, 3),
            Owner: L.EnclosingLuaClosure(1).ToInt64(),
            Where: where));

    public void Failed(string name, string problem) =>
        Record(new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.Note,
            name,
            0,
            Message: $"[the environment log failed while recording '{name}': {problem}]"));

    // ----------------------------------------------------------------- shape

    private EnvValue Capture(Lua L, int index) => LuaValueText.Capture(L, index, UserdataNamer);

    private static bool IsGlobalEnvMetamethod(string name) =>
        name is LuauVm.GlobalEnvIndex or LuauVm.GlobalEnvNewIndex;

    /// <summary>
    /// How the call was written in the script.
    /// </summary>
    /// <remarks>
    /// An instance's methods all arrive as one host function called <c>__namecall</c>,
    /// and its properties as <c>__index</c> and <c>__newindex</c>, so the function's name
    /// alone would file every <c>:FindFirstChild</c> and every <c>.Parent</c> in a whole
    /// run under three headings. The receiver and the member are on the stack, so use
    /// them: reading them is raw and runs none of the script's code.
    /// </remarks>
    private static EnvCallShape ShapeOf(Lua L, string name)
    {
        if (L.Top < 1)
            return EnvCallShape.Function;

        return name switch
        {
            "__namecall" => EnvCallShape.Method,
            "__index" when L.TypeOf(2) == LuaType.String => EnvCallShape.Read,
            "__newindex" when L.TypeOf(2) == LuaType.String => EnvCallShape.Write,
            _ => EnvCallShape.Function,
        };
    }

    private static string? MemberOf(Lua L, string name, EnvCallShape shape) => shape switch
    {
        EnvCallShape.Method => L.NamecallMethod() ?? "?",
        EnvCallShape.Read or EnvCallShape.Write => L.ToStringValue(2),
        _ => null,
    };

    /// <summary>
    /// What each call in flight was, by depth.
    /// </summary>
    /// <remarks>
    /// Remembered rather than read again on the way out, because by then the arguments
    /// may be gone: a host function that returns nothing can leave the stack empty, and
    /// the receiver is in it. Without this a method's return line reads
    /// "__namecall returned nothing", which names neither the instance nor the method.
    /// <para>
    /// Written and read only by the thread that owns the VM, which is the only thread
    /// that can be inside a host function.
    /// </para>
    /// </remarks>
    private readonly List<EnvEvent?> _subjects = [];

    private void RememberSubject(int depth, EnvEvent entry)
    {
        while (_subjects.Count <= depth)
            _subjects.Add(null);

        _subjects[depth] = entry;
    }

    private EnvEvent? RecalledSubject(int depth) =>
        depth < _subjects.Count ? _subjects[depth] : null;

    // ------------------------------------------------------------- the queue

    private long NextId() => Interlocked.Increment(ref _nextId);

    private void Record(EnvEvent entry)
    {
        if (_pending.Count >= _maxPending)
        {
            // Drop the oldest, as the console does: the tail of a runaway loop says more
            // about why it ran away than its head does.
            if (_pending.TryDequeue(out _))
                Interlocked.Increment(ref _dropped);
        }

        _pending.Enqueue(entry);
    }

    /// <summary>
    /// Removes up to <paramref name="max"/> events for display, oldest first.
    /// </summary>
    public List<EnvEvent> Drain(int max = 4000)
    {
        var batch = new List<EnvEvent>();

        int dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
        {
            batch.Add(new EnvEvent(
                NextId(),
                DateTime.Now,
                EnvEventKind.Note,
                "log",
                0,
                Message: $"[{dropped:N0} event(s) dropped: the script is calling in faster " +
                         "than the log can be shown]"));
        }

        while (batch.Count < max && _pending.TryDequeue(out EnvEvent? entry))
            batch.Add(entry);

        return batch;
    }

    public void Clear()
    {
        while (_pending.TryDequeue(out _))
        {
        }

        Interlocked.Exchange(ref _dropped, 0);
        Interlocked.Exchange(ref _nextId, 0);
    }
}
