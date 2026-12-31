using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Emulator.Core.Logging;

/// <summary>What one line of the line view says happened.</summary>
public enum EnvLineKind
{
    /// <summary>A property or a global was read.</summary>
    Get,

    /// <summary>A property or a global was assigned.</summary>
    Set,

    /// <summary>A function or a method was called.</summary>
    Call,

    /// <summary>A function or a metamethod was hooked.</summary>
    Hook,

    /// <summary>A handler was connected to a signal.</summary>
    Connect,

    /// <summary>A connection was disconnected.</summary>
    Disconnect,

    /// <summary>A script made an HTTP request.</summary>
    Http,

    /// <summary>A script compiled a chunk.</summary>
    Load,

    /// <summary><c>print</c>.</summary>
    Print,

    /// <summary><c>warn</c>.</summary>
    Warn,

    /// <summary>A call raised instead of returning.</summary>
    Error,

    /// <summary>The log's own note: a drop, a tracer failure.</summary>
    Note,

    /// <summary>The emulator started a handler or a spawned thread.</summary>
    Enter,

    /// <summary>The emulator resumed a thread that had yielded.</summary>
    Resume,

    /// <summary>A handler or thread handed control back.</summary>
    Leave,

    /// <summary>A run began.</summary>
    Start,

    /// <summary>A run ended, and how.</summary>
    End,

    /// <summary>A string the run built that its source does not hold.</summary>
    String,
}

/// <summary>
/// One line of the line view: a call and what it answered, merged.
/// </summary>
/// <param name="Time">Seconds since the run's START, or since the first event held where its START is not.</param>
/// <param name="Depth">How far the line sits inside other host calls of its own thread.</param>
/// <param name="Scope">The thread it ran on: 0 for the script's chunk, else the handler's number.</param>
/// <param name="Subject">What the line is about, as a script would write it.</param>
/// <param name="Text">The line as shown, without its time.</param>
/// <param name="Call">The event the line was built from.</param>
/// <param name="Result">The matching return, where one was recorded.</param>
public sealed record EnvLine(
    double Time,
    EnvLineKind Kind,
    int Depth,
    int Scope,
    string Subject,
    string Text,
    EnvEvent Call,
    EnvEvent? Result,
    string? Error,
    EnvHttp? Http = null);

/// <summary>
/// The environment log as one line per action - <c>[0.100] SET workspace.Part.Anchored = true</c> -
/// and the same lines as JSON Lines, for diffing two runs.
/// </summary>
/// <remarks>
/// <para>The tracer records a call and its return as two events, because the return can
/// arrive much later (a <c>task.wait</c> inside a handler). A reader wants them as one
/// line, so this pairs them by depth: a return closes the open call at its own depth, and
/// everything between them was deeper. A call still in flight is shown without results.</para>
///
/// <para>Every kind here is worked out from what is already recorded - the function's
/// name, the method, whether it was a read or a write - so there is no new hook behind it.
/// The view is rebuilt from the held events on each drain, which is why it must stay
/// linear in their number.</para>
///
/// <para>This is the emulator's own writing of a log format in the style of LeakD Env
/// Logger. None of LeakD's code is in it: LeakD has no licence (docs/leakd-plan.md).</para>
/// </remarks>
public static class EnvironmentLines
{
    private const int ArgumentText = 120;
    private const int LoadText = 240;
    private const int PrintLimit = 400;
    private const int TableEntries = 6;

    /// <summary>The view as text, one line per action.</summary>
    /// <param name="fold">
    /// Whether repeats are folded (<see cref="Fold"/>). JSON Lines never folds: it is the
    /// record, and this is the reading of it.
    /// </param>
    /// <param name="secret">The user's script key, written as <see cref="ScriptKey.Placeholder"/>.</param>
    public static string Write(IReadOnlyList<EnvEvent> events, bool fold = true, string? secret = null) =>
        ScriptKey.Redact(WriteUnredacted(events, fold), secret);

    private static string WriteUnredacted(IReadOnlyList<EnvEvent> events, bool fold)
    {
        var text = new StringBuilder();
        List<EnvLine> lines = Build(events);
        List<string> bodies = [.. lines.Select(Body)];

        if (!fold)
        {
            for (int i = 0; i < lines.Count; i++)
                AppendLine(text, lines[i], bodies[i], "");

            return text.ToString();
        }

        foreach (Run run in Fold(lines, bodies))
        {
            if (run.Times == 1)
            {
                AppendLine(text, lines[run.First], bodies[run.First], "");
                continue;
            }

            string varies = run.Exact ? "" : " with other numbers";

            if (run.Length == 1)
            {
                AppendLine(text, lines[run.First], bodies[run.First], $"  ×{run.Times:N0}{varies}");
                continue;
            }

            for (int i = run.First; i < run.First + run.Length; i++)
                AppendLine(text, lines[i], bodies[i], "");

            EnvLine first = lines[run.First];
            AppendTime(text, first.Time);
            text.Append(' ', first.Depth * 2)
                .Append($"REPEAT ×{run.Times:N0}: the {run.Length} lines above{varies}\n");
        }

        return text.ToString();
    }

    private static void AppendTime(StringBuilder text, double time) =>
        text.Append('[').Append(time.ToString("0.000", CultureInfo.InvariantCulture)).Append("] ");

    private static void AppendLine(StringBuilder text, EnvLine line, string body, string suffix)
    {
        AppendTime(text, line.Time);
        text.Append(' ', line.Depth * 2).Append(body).Append(suffix).Append('\n');
    }

    /// <summary>A line as written, without its time: the thread mark and the text.</summary>
    private static string Body(EnvLine line) =>
        // LeakD's mark for a line run by a handler; the ENTER and LEAVE lines carry the
        // number in their text instead.
        line.Scope != 0 && line.Kind is not (EnvLineKind.Enter or EnvLineKind.Resume or EnvLineKind.Leave)
            ? $"#{line.Scope} {line.Text}"
            : line.Text;

    // ----------------------------------------------------------------- folding

    /// <summary>
    /// A stretch of the lines: <see cref="Length"/> lines from <see cref="First"/>, the
    /// same <see cref="Times"/> times running. <see cref="Exact"/> is false when the copies
    /// differ in their numbers.
    /// </summary>
    private readonly record struct Run(int First, int Length, int Times, bool Exact);

    /// <summary>The longest block a loop body may be and still be folded.</summary>
    private const int LongestBlock = 8;

    /// <summary>
    /// Folds the stretches a loop makes: one line said again and again, or a block of up to
    /// eight lines said again and again.
    /// </summary>
    /// <remarks>
    /// <para>At each point it tries every block length up to <see cref="LongestBlock"/> and
    /// takes the one that covers most lines, the shortest of those on a tie, so a line said
    /// six times is "×6" and not three copies of a two-line block. Copies match when they are
    /// the same once every run of digits is one mark - three copies at least for that, two
    /// when they are identical - so a loop over <c>Part1</c> to
    /// <c>Part500</c> folds, and the fold then says the numbers varied; the first copy is the
    /// one shown, and JSON Lines has the rest.</para>
    ///
    /// <para>A START is never inside a fold: two runs that did the same thing stay two runs.
    /// Depth is part of the match, so a loop's lines do not fold with the same call made
    /// one host frame deeper.</para>
    /// </remarks>
    private static IEnumerable<Run> Fold(List<EnvLine> lines, List<string> bodies)
    {
        var shapes = new string[lines.Count];
        for (int i = 0; i < lines.Count; i++)
            shapes[i] = $"{lines[i].Depth}|{DigitShape(bodies[i])}";

        int at = 0;

        while (at < lines.Count)
        {
            int bestLength = 1;
            int bestTimes = 1;

            for (int length = 1; length <= LongestBlock && at + 2 * length <= lines.Count; length++)
            {
                int times = 1;

                while (at + (times + 1) * length <= lines.Count && BlockMatches(lines, shapes, at, at + times * length, length))
                    times++;

                if (times > 1 && times * length > bestTimes * bestLength)
                {
                    bestLength = length;
                    bestTimes = times;
                }
            }

            if (bestTimes == 1)
            {
                yield return new Run(at, 1, 1, true);
                at++;
                continue;
            }

            bool exact = true;
            for (int i = 0; i < bestLength * bestTimes && exact; i++)
                exact = bodies[at + i] == bodies[at + i % bestLength];

            // Two lines that differ in a number are more likely two different things than a
            // loop - SET x = 1, then SET x = 2 - and folding them would hide the second.
            if (!exact && bestTimes < 3)
            {
                yield return new Run(at, 1, 1, true);
                at++;
                continue;
            }

            yield return new Run(at, bestLength, bestTimes, exact);
            at += bestLength * bestTimes;
        }
    }

    private static bool BlockMatches(List<EnvLine> lines, string[] shapes, int first, int copy, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (lines[first + i].Kind == EnvLineKind.Start || lines[copy + i].Kind == EnvLineKind.Start)
                return false;

            if (shapes[first + i] != shapes[copy + i])
                return false;
        }

        return true;
    }

    private static string DigitShape(string text)
    {
        var shape = new StringBuilder(text.Length);

        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
                shape.Append(text[i]);
            else if (i == 0 || !char.IsAsciiDigit(text[i - 1]))
                shape.Append('#');
        }

        return shape.ToString();
    }

    /// <summary>The lines, each with the call and the return it was made from.</summary>
    public static List<EnvLine> Build(IReadOnlyList<EnvEvent> events)
    {
        var items = new List<Item>(events.Count);

        // Open calls by depth, one list per thread: a handler that runs while the main chunk
        // is inside task.wait has calls of its own at the same depths.
        var openByScope = new Dictionary<int, List<int>>();

        // The depth each thread started at, so its lines are indented from there.
        var baseDepth = new Dictionary<int, int>();

        DateTime start = events.Count > 0 ? events[0].Timestamp : default;

        foreach (EnvEvent e in events)
        {
            // Each run is its own: its time starts again, and no call still open from the last
            // one (a wait the timeout cut short) can take this run's results.
            if (e.Kind == EnvEventKind.Start)
            {
                openByScope.Clear();
                baseDepth.Clear();
            }

            if (!openByScope.TryGetValue(e.Scope, out List<int>? open))
                openByScope[e.Scope] = open = [];

            if (e.Kind == EnvEventKind.Enter)
                baseDepth[e.Scope] = e.Depth;

            switch (e.Kind)
            {
                case EnvEventKind.Call:
                    while (open.Count <= e.Depth)
                        open.Add(Closed);

                    if (IsMethodBehindNamecall(e, items, open))
                    {
                        open[e.Depth] = Absorbed;
                        break;
                    }

                    open[e.Depth] = items.Count;
                    items.Add(new Item(e));
                    break;

                case EnvEventKind.Return:
                    if (TakeOpen(open, e.Depth) is int call)
                        items[call].Result = e;
                    break;

                case EnvEventKind.Error:
                    // The method behind a namecall raises, and then the namecall raises the
                    // same error again on its way out; the outer one is the line to keep.
                    if (e.Depth < open.Count && open[e.Depth] == Absorbed)
                    {
                        open[e.Depth] = Closed;
                        break;
                    }

                    // The failing call's own line stays, so its arguments are visible; the
                    // error follows it as a line of its own.
                    var error = new Item(e);
                    if (TakeOpen(open, e.Depth) is int failed)
                    {
                        items[failed].Error = e.Message;
                        error.FailedCall = items[failed].Event;
                    }

                    items.Add(error);
                    break;

                case EnvEventKind.Http:
                    // The request belongs to the HttpGet or request call still open in its
                    // thread, which is waiting on it. A request no call is waiting for - a
                    // preload's, or a second one from the same call - is a line of its own.
                    if (OpenHttpCall(open, items) is { } waiting)
                        waiting.Exchange = e.Http;
                    else
                        items.Add(new Item(e));
                    break;

                default:
                    items.Add(new Item(e));
                    break;
            }
        }

        var lines = new List<EnvLine>(items.Count);

        foreach (Item item in items)
        {
            (EnvLineKind kind, string subject, string text) = Render(item);
            EnvEvent e = item.Event;

            if (e.Kind == EnvEventKind.Start)
                start = e.Timestamp;

            lines.Add(new EnvLine(
                (e.Timestamp - start).TotalSeconds,
                kind,
                Math.Max(0, e.Depth - baseDepth.GetValueOrDefault(e.Scope)),
                e.Scope,
                subject,
                text,
                item.Event,
                item.Result,
                item.Error,
                item.Exchange ?? e.Http));
        }

        return lines;
    }

    private const int Closed = -1;
    private const int Absorbed = -2;

    /// <summary>
    /// Whether a call is the method that a <c>__namecall</c> one level up dispatched to.
    /// </summary>
    /// <remarks>
    /// <c>game:GetService("Players")</c> reaches the tracer twice: as the namecall, and as
    /// the <c>GetService</c> host function it calls with <c>game</c> first. Both are true, but
    /// the script wrote one call, and the line view says what the script did.
    /// </remarks>
    private static bool IsMethodBehindNamecall(EnvEvent e, List<Item> items, List<int> open)
    {
        if (e.Depth == 0 || open[e.Depth - 1] < 0)
            return false;

        EnvEvent outer = items[open[e.Depth - 1]].Event;

        return outer.Shape == EnvCallShape.Method
            && outer.Member == e.Name
            && outer.Receiver is EnvValue.Object receiver
            && e.Args is [EnvValue.Object self, ..]
            && self.Key == receiver.Key;
    }

    private static Item? OpenHttpCall(List<int> open, List<Item> items)
    {
        for (int depth = open.Count - 1; depth >= 0; depth--)
        {
            if (open[depth] >= 0 && items[open[depth]] is { Exchange: null } item && KindOf(item.Event) == EnvLineKind.Http)
                return item;
        }

        return null;
    }

    private static int? TakeOpen(List<int> open, int depth)
    {
        if (depth >= open.Count || open[depth] < 0)
        {
            if (depth < open.Count)
                open[depth] = Closed;

            return null;
        }

        int index = open[depth];
        open[depth] = Closed;
        return index;
    }

    private sealed class Item(EnvEvent e)
    {
        public EnvEvent Event { get; } = e;
        public EnvEvent? Result { get; set; }
        public string? Error { get; set; }
        public EnvEvent? FailedCall { get; set; }
        public EnvHttp? Exchange { get; set; }
    }

    // ----------------------------------------------------------------- kinds

    private static readonly HashSet<string> HookFunctions =
        ["hookfunction", "hookmetamethod", "replaceclosure", "hookfunc", "detour_function", "restorefunction"];

    private static readonly HashSet<string> ConnectMethods = ["Connect", "Once", "ConnectParallel"];

    private static readonly HashSet<string> HttpMethods = ["HttpGet", "HttpGetAsync", "HttpPost", "HttpPostAsync"];

    /// <summary>
    /// Whether a plain call is really a method: <c>signal:Connect(f)</c> reaches the tracer
    /// as <c>Connect(signal, f)</c>, because a signal's methods are host functions it hands
    /// out rather than a namecall.
    /// </summary>
    /// <remarks>
    /// Told apart by the name, which is the one thing that differs: Roblox's methods are
    /// PascalCase and bare, while every global function - Luau's, Roblox's and the
    /// executor's - is lower case or qualified (<c>Instance.new</c>).
    /// </remarks>
    private static bool IsMethodCall(EnvEvent e) =>
        e.Kind == EnvEventKind.Call
        && e.Shape == EnvCallShape.Function
        && e.Name.Length > 0
        && char.IsAsciiLetterUpper(e.Name[0])
        && !e.Name.Contains('.')
        && e.Args is [EnvValue.Object, ..];

    /// <summary>The event as the method call it was, where it was one (<see cref="IsMethodCall"/>).</summary>
    private static EnvEvent AsWritten(EnvEvent e) =>
        IsMethodCall(e)
            ? e with { Shape = EnvCallShape.Method, Receiver = e.Args[0], Member = e.Name, Arguments = e.Args.Skip(1).ToList() }
            : e;

    /// <summary>Which kind of line an event makes.</summary>
    public static EnvLineKind KindOf(EnvEvent e) => KindOfWritten(AsWritten(e));

    private static EnvLineKind KindOfWritten(EnvEvent e) => e.Kind switch
    {
        EnvEventKind.GlobalRead => EnvLineKind.Get,
        EnvEventKind.GlobalWrite => EnvLineKind.Set,
        EnvEventKind.Error => EnvLineKind.Error,
        EnvEventKind.Note => EnvLineKind.Note,
        EnvEventKind.Enter => e.Message == "resumed" ? EnvLineKind.Resume : EnvLineKind.Enter,
        EnvEventKind.Http => EnvLineKind.Http,
        EnvEventKind.Start => EnvLineKind.Start,
        EnvEventKind.End => EnvLineKind.End,
        EnvEventKind.Decoded => EnvLineKind.String,
        EnvEventKind.Leave => EnvLineKind.Leave,
        _ => e.Shape switch
        {
            EnvCallShape.Read => EnvLineKind.Get,
            EnvCallShape.Write => EnvLineKind.Set,
            EnvCallShape.Method when ConnectMethods.Contains(e.Member ?? "") => EnvLineKind.Connect,
            EnvCallShape.Method when e.Member == "Disconnect" => EnvLineKind.Disconnect,
            EnvCallShape.Method when HttpMethods.Contains(e.Member ?? "") => EnvLineKind.Http,
            EnvCallShape.Method => EnvLineKind.Call,
            _ => FunctionKind(e.Name),
        },
    };

    private static EnvLineKind FunctionKind(string name)
    {
        string bare = name[(name.LastIndexOf('.') + 1)..];

        if (HookFunctions.Contains(bare))
            return EnvLineKind.Hook;

        if (bare is "request" or "http_request")
            return EnvLineKind.Http;

        return name switch
        {
            "loadstring" => EnvLineKind.Load,
            "print" => EnvLineKind.Print,
            "warn" => EnvLineKind.Warn,
            _ => EnvLineKind.Call,
        };
    }

    private static string KindWord(EnvLineKind kind) => kind.ToString().ToUpperInvariant();

    // ------------------------------------------------------------- rendering

    private static (EnvLineKind Kind, string Subject, string Text) Render(Item item)
    {
        EnvEvent e = AsWritten(item.Event);
        EnvLineKind kind = KindOfWritten(e);
        string word = KindWord(kind);

        switch (e.Kind)
        {
            case EnvEventKind.GlobalRead:
            {
                string value = e.Value is null ? "nil (not defined here)" : Value(e.Value, ArgumentText);
                return (kind, e.Name, $"{word} {e.Name} -> {value}");
            }

            case EnvEventKind.GlobalWrite:
                return (kind, e.Name, $"{word} {e.Name} = {Value(e.Value, ArgumentText)}");

            case EnvEventKind.Error:
            {
                string subject = item.FailedCall is { } failed ? Subject(failed) : e.Name;
                return (kind, subject, $"{word} {e.Message ?? "(no message)"} in {subject}");
            }

            case EnvEventKind.Note:
                return (kind, e.Name, $"{word} {e.Message}");

            case EnvEventKind.Enter when kind == EnvLineKind.Resume:
                return (kind, e.Name, $"{word} #{e.Scope} {e.Name}");

            case EnvEventKind.Enter:
                return (kind, e.Name, $"{word} #{e.Scope} {e.Name}({Arguments(e.Args, ArgumentText)})");

            case EnvEventKind.Http when e.Http is { } alone:
                return (kind, alone.Url, $"{word} {alone.Method} {EnvValue.Str.Quote(alone.Url)} via {alone.Source}{Outcome(alone)}");

            case EnvEventKind.Start when e.Run is { } run:
                return (kind, run.Chunk, $"{word} {run.Chunk} {run.Bytes:N0} bytes, {run.Lines:N0} line{(run.Lines == 1 ? "" : "s")}");

            case EnvEventKind.End when e.Run is { } ended:
                return (kind, ended.Chunk, $"{word} {EndText(ended)}");

            case EnvEventKind.Decoded:
                return (kind, "decoded", e.Message is null
                    ? $"{word} {Value(e.Value, PrintLimit)}"
                    : $"{word} {Value(e.Value, PrintLimit)} -- {e.Message}");

            case EnvEventKind.Leave:
                return (kind, $"#{e.Scope}", e.Message is null ? $"{word} #{e.Scope}" : $"{word} #{e.Scope} {e.Message}");

            case EnvEventKind.Return:
                // Only a return with no call before it in the held events gets here: the
                // call scrolled out of the window's cap.
                return (EnvLineKind.Call, Subject(e), $"RETURN {Subject(e)}{Results(e)}");
        }

        string subjectText = Subject(e);

        string text = kind switch
        {
            EnvLineKind.Get => $"{word} {subjectText}{GetResult(subjectText, item.Result)}",
            EnvLineKind.Set => $"{word} {subjectText} = {Value(e.Value, ArgumentText)}",
            EnvLineKind.Disconnect => $"{word} {Receiver(e)}",
            EnvLineKind.Print or EnvLineKind.Warn => $"{word} {PrintText(e.Args)}",
            EnvLineKind.Http => $"{word} {Http(e, item.Result, item.Exchange)}",
            EnvLineKind.Load => $"{word} {subjectText}({Arguments(e.Args, LoadText)}){Results(item.Result)}",
            EnvLineKind.Call when e.Name is "task.wait" or "wait" => $"{word} {subjectText}({Arguments(e.Args, ArgumentText)}){WaitResults(item.Result)}",
            _ => $"{word} {subjectText}({Arguments(e.Args, ArgumentText)}){Results(item.Result)}",
        };

        return (kind, subjectText, text);
    }

    /// <summary>How a run ended, in the words the console uses for it.</summary>
    private static string EndText(EnvRun run) => run.Outcome switch
    {
        "Completed" => "completed",
        "TimedOut" => "timed out" + (run.Error is null ? "" : $": {run.Error}"),
        "Stopped" => "stopped",
        "CompileError" => $"compile error: {run.Error}",
        _ => $"error: {run.Error}",
    };

    /// <summary>The call as a script wrote it, without its arguments.</summary>
    private static string Subject(EnvEvent e) => e.Shape switch
    {
        EnvCallShape.Method => $"{Receiver(e)}:{e.Member}",
        EnvCallShape.Read or EnvCallShape.Write => Member(Receiver(e), e.Member ?? "?"),
        _ => e.Name,
    };

    private static string Receiver(EnvEvent e) => e.Receiver is null ? e.Name : Value(e.Receiver, ArgumentText);

    private static string Member(string receiver, string member)
    {
        bool identifier = member.Length > 0 && !char.IsAsciiDigit(member[0])
            && member.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        return identifier ? $"{receiver}.{member}" : $"{receiver}[{EnvValue.Str.Quote(member)}]";
    }

    /// <summary>
    /// A read's answer, left off when it only repeats the path: <c>GET game.Workspace</c>
    /// says as much as <c>GET game.Workspace -> workspace</c> does, and a script walking
    /// down a tree would otherwise say everything twice.
    /// </summary>
    private static string GetResult(string subject, EnvEvent? result)
    {
        if (result is { Args: [EnvValue.Object { Path: { } path }] } && path == subject)
            return "";

        return Results(result);
    }

    private static string Results(EnvEvent? result) =>
        result is null || result.Args.Count == 0 ? "" : $" -> {Arguments(result.Args, ArgumentText)}";

    /// <summary>
    /// How long a wait took, to the millisecond. The exact figure is the clock's and says
    /// nothing, and it would make two runs differ on every wait.
    /// </summary>
    private static string WaitResults(EnvEvent? result) =>
        result is null || result.Args.Count == 0
            ? ""
            : " -> " + string.Join(", ", result.Args.Select(v => v is EnvValue.Number n && double.IsFinite(n.Value)
                ? n.Value.ToString("0.###", CultureInfo.InvariantCulture)
                : Value(v)));

    private static string Arguments(IReadOnlyList<EnvValue> values, int limit) =>
        string.Join(", ", values.Select(v => Value(v, limit)));

    /// <summary>What print writes: strings as they are, everything else as it reads.</summary>
    private static string PrintText(IReadOnlyList<EnvValue> values) =>
        string.Join(" ", values.Select(v => v is EnvValue.Str s ? Cut(s.Value, PrintLimit, s.Truncated) : Value(v, ArgumentText)));

    /// <summary>
    /// How a request ended, as the Inspector saw it: <c> -> 200 OK, 1,234 bytes</c>,
    /// <c> -> blocked: …</c>, <c> -> failed: …</c>, and where a redirect took it.
    /// </summary>
    private static string Outcome(EnvHttp http)
    {
        string redirect = http.FinalUrl is null ? "" : $" (redirected to {EnvValue.Str.Quote(http.FinalUrl)})";

        return http.State switch
        {
            "Completed" => $" -> {http.Status} {http.StatusText}, {http.Bytes:N0} bytes{redirect}",
            "Denied" => $" -> blocked: {http.Error}",
            _ => $" -> failed: {http.Error}{redirect}",
        };
    }

    private static string Http(EnvEvent e, EnvEvent? result, EnvHttp? exchange)
    {
        string method;
        EnvValue? url;
        EnvValue? body = null;

        if (e.Shape == EnvCallShape.Method)
        {
            method = e.Member!.StartsWith("HttpPost", StringComparison.Ordinal) ? "POST" : "GET";
            url = e.Args.Count > 0 ? e.Args[0] : null;
            if (method == "POST" && e.Args.Count > 1)
                body = e.Args[1];
        }
        else
        {
            EnvValue.Table? options = e.Args.Count > 0 ? e.Args[0] as EnvValue.Table : null;
            method = Field(options, "Method") is EnvValue.Str m ? m.Value.ToUpperInvariant() : "GET";
            url = Field(options, "Url");
            body = Field(options, "Body");
        }

        var text = new StringBuilder(method).Append(' ').Append(Value(url, LoadText));

        if (body is not null)
            text.Append(" body ").Append(Value(body, ArgumentText));

        text.Append(" via ").Append(Subject(e));

        if (exchange is not null)
            return text.Append(Outcome(exchange)).ToString();

        if (result is { Args.Count: > 0 })
        {
            EnvValue answer = result.Args[0];
            text.Append(" -> ").Append(answer switch
            {
                EnvValue.Str s => $"{s.Value.Length + s.Truncated:N0} bytes",
                EnvValue.Table t when Field(t, "StatusCode") is EnvValue.Number code => Value(code, ArgumentText),
                _ => Value(answer, ArgumentText),
            });
        }

        return text.ToString();
    }

    private static EnvValue? Field(EnvValue.Table? table, string name)
    {
        if (table is null)
            return null;

        foreach (KeyValuePair<EnvValue, EnvValue> entry in table.Entries)
        {
            if (entry.Key is EnvValue.Str key && key.Value == name)
                return entry.Value;
        }

        return null;
    }

    /// <summary>A value as the line view writes it, short.</summary>
    public static string Value(EnvValue? value, int limit = ArgumentText) => value switch
    {
        null or EnvValue.Nil => "nil",
        EnvValue.None => "nil",
        EnvValue.Str s => EnvValue.Str.Quote(Cut(s.Value, limit, 0)) + More(s.Value.Length, limit, s.Truncated),
        EnvValue.Object o => o.Path ?? o.Display,
        EnvValue.Function => "fn",
        // An address differs on every run, which would make two runs' logs differ on every
        // line that hands a thread back - task.spawn's, task.delay's.
        EnvValue.Other { TypeName: "thread" } => "thread",
        EnvValue.Table t => Table(t, limit, 0),
        _ => value.Line,
    };

    private static string Cut(string text, int limit, int truncated) =>
        text.Length <= limit ? text + (truncated > 0 ? $"...(+{truncated:N0})" : "") : text[..limit] + $"...(+{text.Length - limit + truncated:N0})";

    private static string More(int length, int limit, int truncated)
    {
        int more = Math.Max(0, length - limit) + truncated;
        return more > 0 ? $" (+{more:N0} more)" : "";
    }

    private static string Table(EnvValue.Table t, int limit, int depth)
    {
        if (t.NotFollowed)
            return "{...}";

        if (t.Entries.Count == 0)
            return "{}";

        if (depth >= 2)
            return $"{{...{t.Entries.Count + t.Dropped} entries}}";

        var parts = new List<string>();
        int next = 1;

        foreach (KeyValuePair<EnvValue, EnvValue> entry in t.Entries.Take(TableEntries))
        {
            string value = entry.Value is EnvValue.Table nested ? Table(nested, limit, depth + 1) : Value(entry.Value, limit);

            if (entry.Key is EnvValue.Number n && n.Value == next)
            {
                parts.Add(value);
                next++;
                continue;
            }

            string key = entry.Key is EnvValue.Str k && IsName(k.Value) ? k.Value : $"[{Value(entry.Key, limit)}]";
            parts.Add($"{key} = {value}");
        }

        int rest = t.Entries.Count - parts.Count + t.Dropped;
        if (rest > 0)
            parts.Add($"...+{rest}");

        return "{" + string.Join(", ", parts) + "}";
    }

    private static bool IsName(string text) =>
        text.Length > 0 && !char.IsAsciiDigit(text[0]) && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    // ----------------------------------------------------------- JSON Lines

    private static readonly JsonWriterOptions JsonOptions = new()
    {
        // Script text is full of quotes and angle brackets; escaping them as \u0022 makes
        // a diff of two logs unreadable for no gain in a file nobody serves to a browser.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The same lines as JSON, one object per line, so two runs can be compared with a
    /// plain diff and a harness can read them without parsing the text.
    /// </summary>
    /// <remarks>
    /// Every value keeps its structure here - a table's entries, an instance's class and
    /// path - which the text line shortens. A number that is not finite is written as the
    /// string <c>"nan"</c>, <c>"inf"</c> or <c>"-inf"</c>, because JSON has no literal for it.
    /// </remarks>
    /// <param name="secret">The user's script key, written as <see cref="ScriptKey.Placeholder"/>.</param>
    public static string WriteJsonLines(IReadOnlyList<EnvEvent> events, string? secret = null) =>
        ScriptKey.Redact(WriteJsonLinesUnredacted(events), secret);

    private static string WriteJsonLinesUnredacted(IReadOnlyList<EnvEvent> events)
    {
        var text = new StringBuilder();
        var buffer = new MemoryStream();

        foreach (EnvLine line in Build(events))
        {
            buffer.SetLength(0);

            using (var json = new Utf8JsonWriter(buffer, JsonOptions))
            {
                WriteLine(json, line);
            }

            text.Append(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)).Append('\n');
        }

        return text.ToString();
    }

    private static void WriteLine(Utf8JsonWriter json, EnvLine line)
    {
        EnvEvent e = line.Call;

        json.WriteStartObject();
        json.WriteNumber("time", Math.Round(line.Time, 3));
        json.WriteString("kind", KindWord(line.Kind));
        json.WriteNumber("depth", line.Depth);
        json.WriteNumber("scope", line.Scope);
        json.WriteString("subject", line.Subject);

        if (e.IsExecutorApi is bool executor)
            json.WriteString("api", executor ? "executor" : "engine");

        if (e.Receiver is not null)
        {
            json.WritePropertyName("receiver");
            WriteValue(json, e.Receiver, 0);
        }

        if (e.Member is not null)
            json.WriteString("member", e.Member);

        if (e.Args.Count > 0)
        {
            json.WriteStartArray("args");
            foreach (EnvValue value in e.Args)
                WriteValue(json, value, 0);
            json.WriteEndArray();
        }

        if (e.Value is not null)
        {
            json.WritePropertyName("value");
            WriteValue(json, e.Value, 0);
        }

        if (line.Result is { } result)
        {
            json.WriteStartArray("results");
            foreach (EnvValue value in result.Args)
                WriteValue(json, value, 0);
            json.WriteEndArray();
        }

        string? message = line.Error ?? e.Message;
        if (message is not null)
            json.WriteString(line.Kind is EnvLineKind.Error or EnvLineKind.End || line.Error is not null ? "error" : "message", message);

        if (e.Run is { } run)
        {
            json.WriteStartObject("run");
            json.WriteString("chunk", run.Chunk);
            json.WriteNumber("bytes", run.Bytes);
            json.WriteNumber("lines", run.Lines);
            if (run.Outcome is not null)
                json.WriteString("outcome", run.Outcome);
            json.WriteEndObject();
        }

        if (line.Http is { } http)
        {
            json.WriteStartObject("http");
            json.WriteNumber("id", http.Id);
            json.WriteString("source", http.Source);
            json.WriteString("method", http.Method);
            json.WriteString("url", http.Url);
            if (http.FinalUrl is not null)
                json.WriteString("finalUrl", http.FinalUrl);
            json.WriteString("state", http.State);
            if (http.State == "Completed")
            {
                json.WriteNumber("status", http.Status);
                json.WriteString("statusText", http.StatusText);
                json.WriteNumber("bytes", http.Bytes);
            }
            if (http.Error is not null)
                json.WriteString("error", http.Error);
            json.WriteEndObject();
        }

        if (e.Where is not null)
            json.WriteString("where", e.Where);

        json.WriteString("line", line.Text);
        json.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter json, EnvValue value, int depth)
    {
        json.WriteStartObject();

        switch (value)
        {
            case EnvValue.Nil or EnvValue.None:
                json.WriteString("type", "nil");
                break;

            case EnvValue.Bool b:
                json.WriteString("type", "boolean");
                json.WriteBoolean("value", b.Value);
                break;

            case EnvValue.Number n:
                json.WriteString("type", "number");
                if (double.IsFinite(n.Value))
                    json.WriteNumber("value", n.Value);
                else
                    json.WriteString("value", double.IsNaN(n.Value) ? "nan" : n.Value > 0 ? "inf" : "-inf");
                break;

            case EnvValue.Str s:
                json.WriteString("type", "string");
                json.WriteString("value", s.Value);
                if (s.Truncated > 0)
                    json.WriteNumber("truncated", s.Truncated);
                break;

            case EnvValue.Vector v:
                json.WriteString("type", "vector");
                json.WriteNumber("x", v.X);
                json.WriteNumber("y", v.Y);
                json.WriteNumber("z", v.Z);
                break;

            case EnvValue.Table t:
                json.WriteString("type", "table");
                if (t.NotFollowed)
                {
                    json.WriteBoolean("followed", false);
                    break;
                }

                json.WriteStartArray("entries");
                foreach (KeyValuePair<EnvValue, EnvValue> entry in t.Entries)
                {
                    json.WriteStartArray();
                    WriteValue(json, entry.Key, depth + 1);
                    WriteValue(json, entry.Value, depth + 1);
                    json.WriteEndArray();
                }
                json.WriteEndArray();

                if (t.Dropped > 0)
                    json.WriteNumber("dropped", t.Dropped);
                break;

            case EnvValue.Object o:
                json.WriteString("type", o.ClassName is null or "RBXScriptSignal" or "RBXScriptConnection" or "Drawing"
                    ? "userdata"
                    : "Instance");
                if (o.ClassName is not null)
                    json.WriteString("class", o.ClassName);
                if (o.Path is not null)
                    json.WriteString("path", o.Path);
                json.WriteString("display", o.Display);
                break;

            case EnvValue.Function f:
                json.WriteString("type", "function");
                json.WriteBoolean("c", f.IsC);
                json.WriteNumber("parameters", f.Parameters);
                json.WriteBoolean("vararg", f.IsVararg);
                break;

            case EnvValue.Other o:
                json.WriteString("type", o.TypeName);
                break;
        }

        json.WriteEndObject();
    }
}
