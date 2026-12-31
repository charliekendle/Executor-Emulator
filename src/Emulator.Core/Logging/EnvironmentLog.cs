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

    /// <summary>
    /// The emulator started or resumed a thread: a handler, a spawned or scheduled
    /// function. <see cref="EnvEvent.Scope"/> is the number it is known by from here on.
    /// </summary>
    Enter,

    /// <summary>That thread handed control back: finished, yielded or raised.</summary>
    Leave,

    /// <summary>An HTTP request a script made was settled. <see cref="EnvEvent.Http"/> says how.</summary>
    Http,

    /// <summary>A run began. <see cref="EnvEvent.Run"/> names the chunk and its size.</summary>
    Start,

    /// <summary>A run ended. <see cref="EnvEvent.Run"/> says how.</summary>
    End,

    /// <summary>
    /// A string the run built that its source does not hold: <see cref="EnvEvent.Value"/>.
    /// Found by a heap walk at the end of the run (<see cref="DecodedStrings"/>).
    /// </summary>
    Decoded,
}

/// <summary>A run, as its START and END lines describe it.</summary>
/// <param name="Outcome">How it ended, on the END event: Completed, CompileError, RuntimeError, TimedOut or Stopped.</param>
public sealed record EnvRun(string Chunk, int Bytes, int Lines, string? Outcome = null, string? Error = null);

/// <summary>How a request ended, as the HTTP Inspector recorded it.</summary>
/// <param name="Id">The Inspector's number for the exchange.</param>
/// <param name="State">Completed, Failed or Denied.</param>
/// <param name="FinalUrl">Where a redirect ended, where it differs from the address asked for.</param>
/// <param name="Error">Why it failed or was blocked.</param>
public sealed record EnvHttp(
    int Id,
    string Source,
    string Method,
    string Url,
    string State,
    int Status,
    string StatusText,
    long Bytes,
    double Milliseconds,
    string? FinalUrl,
    string? Error);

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
/// <param name="Scope">
/// The thread the event happened on: 0 for a script's own chunk, and from 1 up for each
/// handler, spawned or scheduled function the emulator ran, numbered as it first starts. A
/// coroutine the script resumes itself counts as the thread that resumed it.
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
    string? Where = null,
    int Scope = 0,
    EnvHttp? Http = null,
    EnvRun? Run = null)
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

    /// <summary>
    /// Whether the end of a run lists the strings it built (<see cref="EnvEventKind.Decoded"/>).
    /// Costs two walks of the heap per run, which is why it can be turned off.
    /// </summary>
    public bool RecordDecodedStrings { get; set; } = true;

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
            IsExecutorApi: isExecutorApi,
            Scope: ScopeOf(L));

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
            Owner: call?.Owner ?? 0,
            Scope: ScopeOf(L)));
    }

    // HostError is given no thread, so it takes the scope of the call that is failing.
    public void HostError(string name, string message, int depth) =>
        Record(new EnvEvent(
            NextId(), DateTime.Now, EnvEventKind.Error, name, depth, Message: message,
            Scope: RecalledSubject(depth)?.Scope ?? RunningScope));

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
            Where: where,
            Scope: ScopeOf(L)));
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
            Where: where,
            Scope: ScopeOf(L)));

    public void Failed(string name, string problem) =>
        Record(new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.Note,
            name,
            0,
            Message: $"[the environment log failed while recording '{name}': {problem}]",
            Scope: RunningScope));

    private EnvRun? _run;

    /// <summary>The heap's strings as the main chunk began, or null when not looking for decoded ones.</summary>
    private HashSet<string>? _baseline;

    /// <summary>A run is about to begin. Called on the VM thread, before the chunk compiles.</summary>
    public void RunStarted(string chunkName, string source)
    {
        int lines = source.Length == 0 ? 0 : source.Count(c => c == '\n') + (source.EndsWith('\n') ? 0 : 1);
        _run = new EnvRun(chunkName, System.Text.Encoding.UTF8.GetByteCount(source), lines);

        lock (_shownGate)
        {
            _shown.Clear();
        }

        Record(new EnvEvent(NextId(), DateTime.Now, EnvEventKind.Start, chunkName, 0, Run: _run));
    }

    /// <summary>The run begun by <see cref="RunStarted"/> is over, its pump included.</summary>
    /// <param name="L">Any thread of the VM, for the heap walk. Called on the VM thread, between runs.</param>
    public void RunEnded(Lua L, ScriptResult result)
    {
        if (_baseline is { } baseline)
        {
            _baseline = null;
            RecordDecoded(L, baseline);
        }

        EnvRun run = (_run ?? new EnvRun("?", 0, 0)) with { Outcome = result.Outcome.ToString(), Error = result.Error };
        _run = null;

        Record(new EnvEvent(NextId(), DateTime.Now, EnvEventKind.End, run.Chunk, 0, Message: result.Error, Run: run));
    }

    /// <summary>
    /// The names and messages this run's lines already show, which the decoded strings
    /// leave out: an error message the emulator built, a method name it interned in lower
    /// case on first use, a class name or a string a call handed back, and the text of a
    /// number or a boolean a call was given.
    /// </summary>
    /// <remarks>
    /// Case-insensitive, because the engine's lazily made aliases (<c>disconnect</c> for
    /// <c>Disconnect</c>) differ only in case. The script's own string values are deliberately
    /// not in it: a decoded address the script then stored in a global is in a SET line too,
    /// and is exactly the string the list is for. A result is only a string the emulator
    /// handed back whole; a truncated one cannot be matched and is left in. Written from the VM thread and from the HTTP pool thread,
    /// hence the lock.
    /// </remarks>
    private readonly HashSet<string> _shown = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _shownGate = new();

    private void NoteShown(EnvEvent entry)
    {
        lock (_shownGate)
        {
            _shown.Add(entry.Name);
            _shown.Add(entry.Name[(entry.Name.LastIndexOf('.') + 1)..]);

            if (entry.Member is { } member)
                _shown.Add(member);

            if (entry.Message is { } message)
                _shown.Add(message.StartsWith("error: ", StringComparison.Ordinal) ? message[7..] : message);

            if (entry.Receiver is EnvValue.Object { ClassName: { } receiverClass })
                _shown.Add(receiverClass);

            foreach (EnvValue value in entry.Args)
            {
                switch (value)
                {
                    case EnvValue.Object { ClassName: { } className }:
                        _shown.Add(className);
                        break;

                    // What a call handed back is the emulator's string, not one the script
                    // decoded: identifyexecutor's name, a downloaded body (whole in the
                    // Inspector). An argument the script passed in is not in here.
                    case EnvValue.Str { Truncated: 0 } result when entry.Kind == EnvEventKind.Return:
                        _shown.Add(result.Value);
                        break;

                    // print and tostring turn these into strings the heap then holds.
                    case EnvValue.Bool or EnvValue.Number:
                        _shown.Add(value.Line);
                        break;
                }
            }
        }
    }

    private void RecordDecoded(Lua L, HashSet<string> baseline)
    {
        HashSet<string> shown;
        lock (_shownGate)
        {
            shown = new HashSet<string>(_shown, StringComparer.OrdinalIgnoreCase);
            _shown.Clear();
        }

        DecodedStrings.Picked picked = DecodedStrings.Pick(
            L.LiveStrings(DecodedStrings.MinLength, DecodedStrings.MaxLength)
                .Where(s => !baseline.Contains(s) && !shown.Contains(s)));

        var left = new List<string>();
        if (picked.NotListed > 0)
            left.Add($"{picked.NotListed:N0} more not listed");
        if (picked.Pieces > 0)
            left.Add($"{picked.Pieces:N0} left out as pieces of longer ones");
        if (picked.Alike > 0)
            left.Add($"{picked.Alike:N0} like these with other numbers");

        for (int i = 0; i < picked.Kept.Count; i++)
        {
            bool last = i == picked.Kept.Count - 1;
            Record(new EnvEvent(
                NextId(), DateTime.Now, EnvEventKind.Decoded, "decoded", 0,
                Value: new EnvValue.Str(picked.Kept[i]),
                Message: last && left.Count > 0 ? string.Join(", ", left) : null));
        }
    }

    /// <summary>
    /// Records how a script's request ended. Called by the environment from the thread
    /// that finished the request, which is not the VM thread.
    /// </summary>
    /// <remarks>
    /// The VM thread is waiting on that request, so the scope it reads is the one making
    /// the call. The queue is the only shared state it writes, and that is concurrent.
    /// </remarks>
    public void HttpFinished(Http.HttpExchange exchange)
    {
        string? finalUrl = exchange.FinalUrl is { } final && final != exchange.Url ? final : null;

        // The body reaches the script as a string, and a body is rarely short enough for the
        // log to keep a result whole, so NoteShown cannot match it from the return. It is the
        // emulator's string and whole in the Inspector, so it is not a decoded one. Decoded
        // the way the heap walk decodes, so the two compare equal.
        if (_baseline is not null && exchange.ResponseBody.Length <= DecodedStrings.MaxLength * 4)
        {
            string body = System.Text.Encoding.UTF8.GetString(exchange.ResponseBody);
            lock (_shownGate)
            {
                _shown.Add(body);
            }
        }

        Record(new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.Http,
            exchange.Source.ToString(),
            0,
            Scope: RunningScopeFromAnotherThread(),
            Http: new EnvHttp(
                exchange.Id,
                exchange.Source.ToString(),
                exchange.Method,
                exchange.Url,
                exchange.State.ToString(),
                exchange.StatusCode,
                exchange.StatusText,
                exchange.ResponseBytes,
                Math.Round(exchange.Elapsed.TotalMilliseconds),
                finalUrl,
                exchange.Error)));
    }

    // --------------------------------------------------------------- threads

    /// <summary>The scope of each thread the emulator has started and not yet seen finish.</summary>
    /// <remarks>
    /// Keyed by the thread's state pointer, and an entry goes as soon as its thread finishes
    /// or raises, so a later thread given the same address does not inherit the number. A
    /// thread that yields and is never resumed keeps its entry; if its address is reused,
    /// <see cref="ThreadResuming"/> still tells the two apart, because only a yielded
    /// thread counts as a resume. Touched only on the VM thread.
    /// </remarks>
    private readonly Dictionary<IntPtr, int> _scopeOf = [];

    /// <summary>The scopes being run right now, innermost last.</summary>
    private readonly List<int> _running = [];

    private int _nextScope;

    private int RunningScope => _running.Count > 0 ? _running[^1] : 0;

    /// <summary>
    /// <see cref="RunningScope"/> read off the VM thread. A script's own request has the VM
    /// thread waiting, so the list is still; a background fetch (a preload) does not, and
    /// a read that races a change is worth 0, not an exception on a pool thread.
    /// </summary>
    private int RunningScopeFromAnotherThread()
    {
        try
        {
            int count = _running.Count;
            return count > 0 ? _running[count - 1] : 0;
        }
        catch (ArgumentOutOfRangeException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The scope a call belongs to. A thread the emulator did not start - a coroutine the
    /// script resumed itself - runs inside whichever scope is running.
    /// </summary>
    private int ScopeOf(Lua L) => _scopeOf.TryGetValue(L.State, out int scope) ? scope : RunningScope;

    public void ThreadResuming(Lua thread, string reason, int argumentCount, int depth)
    {
        if (reason == LuauVm.MainChunkReason)
        {
            _scopeOf[thread.State] = 0;
            _running.Add(0);

            // Taken here rather than at RunStarted because the chunk has compiled by now: its
            // own literals are already in the heap, so only what the run builds is new.
            _baseline = RecordDecodedStrings
                ? new HashSet<string>(thread.LiveStrings(DecodedStrings.MinLength, DecodedStrings.MaxLength), StringComparer.Ordinal)
                : null;
            return;
        }

        bool resumed = thread.Status() == LuaStatus.Yield && _scopeOf.ContainsKey(thread.State);
        int scope = resumed ? _scopeOf[thread.State] : ++_nextScope;

        _scopeOf[thread.State] = scope;
        _running.Add(scope);

        Record(new EnvEvent(
            NextId(),
            DateTime.Now,
            EnvEventKind.Enter,
            reason,
            depth,
            Arguments: LuaValueText.CaptureRange(thread, thread.Top - argumentCount + 1, thread.Top, UserdataNamer),
            Message: resumed ? "resumed" : null,
            Scope: scope));
    }

    public void ThreadSuspended(Lua thread, LuaStatus status, int depth)
    {
        if (_running.Count > 0)
            _running.RemoveAt(_running.Count - 1);

        if (!_scopeOf.TryGetValue(thread.State, out int scope))
            return;

        if (status != LuaStatus.Yield)
            _scopeOf.Remove(thread.State);

        // The script's own chunk ending is the run ending, which is not this event's to say.
        if (scope == 0)
            return;

        string? message = status switch
        {
            LuaStatus.Ok => null,
            LuaStatus.Yield => "yielded",
            // Captured, never converted: the error object can be any value (landmine 22).
            _ => "error: " + (Capture(thread, -1) is EnvValue.Str s ? s.Value : Capture(thread, -1).Line),
        };

        Record(new EnvEvent(
            NextId(), DateTime.Now, EnvEventKind.Leave, "", depth, Message: message, Scope: scope));
    }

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
        if (_baseline is not null)
            NoteShown(entry);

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
