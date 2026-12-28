using System.Text;

namespace Emulator.Core.Logging;

/// <summary>
/// Writes a recorded run back out as Luau: what the script installed, called, created and
/// requested, in the order it happened and nested inside the functions that did it.
/// </summary>
/// <remarks>
/// <para><strong>What this is for.</strong> A list of calls answers "what did it do" one
/// line at a time. A loader that wraps half the executor API in its own globals, builds a
/// signed request and then waits is not readable that way - the shape of what it installed
/// is the thing worth seeing, and the shape is a script. So the pane shows a script.</para>
///
/// <para><strong>What it is not.</strong> It is a reconstruction of the environment
/// boundary, not a decompilation: it holds everything the script asked of the emulator and
/// nothing it did on its own. A loop that computes a signature appears only as the
/// signature that came out of it, and control flow of any kind is absent. Running the
/// output again would repeat the calls, not re-derive them, and where a value cannot be
/// written as an expression - an instance nobody saw created, a thread - the line says so
/// in a comment rather than inventing something that parses.</para>
///
/// <para><strong>Attribution is by closure identity, not by arrival order.</strong> A call
/// made inside a function the script installed belongs in that function's body, and the
/// log records which Lua closure was running when each call arrived
/// (<see cref="EnvEvent.Owner"/>). Host-frame depth cannot answer this: a wrapper the
/// script wrote is a Lua frame, so its calls arrive at depth 0 like any other.</para>
///
/// <para>Parameters are numbered across the whole script rather than per function, because
/// Luau keeps parameter names only in debug information this emulator does not retain, and
/// numbering them globally makes two wrappers tellable apart at a glance.</para>
/// </remarks>
public static class EnvironmentScript
{
    /// <summary>The whole log as Luau source.</summary>
    public static string Write(IReadOnlyList<EnvEvent> events)
    {
        if (events.Count == 0)
            return "-- Nothing recorded. Turn Record on and run a script.\n";

        var writer = new Writer(events);
        return writer.Run();
    }

    private sealed class Writer(IReadOnlyList<EnvEvent> events)
    {
        private readonly StringBuilder _text = new();

        /// <summary>The local standing for each object, by its userdata identity.</summary>
        private readonly Dictionary<long, string> _locals = [];

        private readonly HashSet<string> _usedNames = [];

        /// <summary>Calls owned by each closure the script installed.</summary>
        private readonly Dictionary<long, List<EnvEvent>> _byOwner = [];

        /// <summary>Closure identities that belong to a function written out as a body.</summary>
        private readonly HashSet<long> _bodies = [];

        private int _nextParameter = 1;

        public string Run()
        {
            foreach (EnvEvent entry in events)
            {
                if (entry.Kind != EnvEventKind.Call || entry.Owner == 0)
                    continue;

                if (!_byOwner.TryGetValue(entry.Owner, out List<EnvEvent>? owned))
                    _byOwner[entry.Owner] = owned = [];

                owned.Add(entry);
            }

            // Every function assigned to a global is written with a body, so the calls it
            // made must not also appear at the top level. Collected first, because a
            // wrapper can be installed after it has already been called.
            foreach (EnvEvent entry in events)
            {
                if (entry is { Kind: EnvEventKind.GlobalWrite, Value: EnvValue.Function { IsC: false } fn })
                    _bodies.Add(fn.Key);
            }

            foreach (EnvEvent entry in events)
                WriteEvent(entry, 0);

            return _text.Length == 0
                ? "-- Nothing the script did crossed the environment boundary.\n"
                : _text.ToString();
        }

        private void WriteEvent(EnvEvent entry, int indent)
        {
            switch (entry.Kind)
            {
                case EnvEventKind.GlobalWrite:
                    WriteGlobalWrite(entry, indent);
                    break;

                case EnvEventKind.Call when !_bodies.Contains(entry.Owner):
                    WriteCall(entry, indent);
                    break;

                case EnvEventKind.Error:
                    Line(indent, $"-- raised: {entry.Message}");
                    break;

                case EnvEventKind.Note:
                    Line(indent, $"-- {entry.Message}");
                    break;
            }
        }

        private void WriteGlobalWrite(EnvEvent entry, int indent)
        {
            string target = $"getgenv().{entry.Name}";

            if (entry.Value is not EnvValue.Function { IsC: false } fn)
            {
                Line(indent, $"{target} = {entry.Value?.Luau ?? "nil"}");
                return;
            }

            string parameters = fn.ParameterList(_nextParameter);
            _nextParameter += fn.Parameters;

            List<EnvEvent> body = _byOwner.GetValueOrDefault(fn.Key) ?? [];

            if (body.Count == 0)
            {
                Line(indent, $"{target} = function({parameters}) end");
                return;
            }

            Line(indent, $"{target} = function({parameters})");

            foreach (EnvEvent call in body)
                WriteCall(call, indent + 1);

            Line(indent, "end");
        }

        private void WriteCall(EnvEvent entry, int indent)
        {
            // A bare property read is not a statement, and a script reads far more
            // properties than it writes.
            if (entry.Shape == EnvCallShape.Read)
                return;

            // Nor is fetching the table a global is about to be written through: every
            // `getgenv().x = v` logs the getgenv() first, and writing both would put a
            // statement with no effect above every line that has one.
            if (entry.Shape == EnvCallShape.Function && IsEnvironmentFetch(entry.Name))
                return;

            // Nor the method behind a method call. An instance's methods arrive twice: once
            // as the __namecall that the script wrote, and once as the host function that
            // namecall dispatches to, one host frame deeper. Writing both would put
            // `Destroy(IntValue)` under every `IntValue:Destroy()`.
            //
            // Matched on the member rather than suppressed by depth, because a call a
            // script's own callback makes is nested too - a handler the engine invokes runs
            // inside a host frame - and that one is the script's and belongs in the output.
            if (IsMethodDispatch(entry))
                return;


            if (entry.Shape == EnvCallShape.Write)
            {
                // Through Argument, not Value.Luau: an instance assigned to Parent has to
                // come out as the local or the path standing for it, not as a comment.
                string assigned = entry.Value is null ? "nil" : Argument(entry.Value);

                Line(indent, $"{Reference(entry.Receiver)}.{entry.Member} = {assigned}");
                return;
            }

            string arguments = string.Join(", ", entry.Args.Select(Argument));

            string call = entry.Shape == EnvCallShape.Method
                ? $"{Reference(entry.Receiver)}:{entry.Member}({arguments})"
                : $"{entry.Name}({arguments})";

            // The request as one line of JSON, before the call that made it: a signed
            // request's headers are the part worth diffing between runs, and reading them
            // out of a multi-line table constructor is not that.
            if (IsRequest(entry))
                Line(indent, $"-- HTTPREQ {Json.Write(entry.Args.Count > 0 ? entry.Args[0] : EnvValue.Nil.Instance)}");

            if (Result(entry) is { } local)
            {
                Line(indent, $"local {local} = {call}");
                return;
            }

            Line(indent, call);
        }

        /// <summary>
        /// True when this call is the host function a method call dispatched to, rather
        /// than anything the script wrote.
        /// </summary>
        private bool IsMethodDispatch(EnvEvent entry)
        {
            if (entry.Shape != EnvCallShape.Function || entry.Depth == 0)
                return false;

            int index = IndexOf(entry);

            for (int i = index - 1; i >= 0; i--)
            {
                EnvEvent earlier = events[i];

                if (earlier.Kind != EnvEventKind.Call)
                    continue;

                if (earlier.Depth >= entry.Depth)
                    continue;

                return earlier.Shape == EnvCallShape.Method && earlier.Member == entry.Name;
            }

            return false;
        }

        /// <summary>
        /// The calls that hand back an environment table rather than doing anything. Their
        /// effect is in the line that uses the table, which is written on its own.
        /// </summary>

        private static bool IsEnvironmentFetch(string name) =>
            name is "getgenv" or "getrenv" or "getfenv" or "getsenv" or "getreg";

        private static bool IsRequest(EnvEvent entry) =>

            entry.Shape == EnvCallShape.Function
            && entry.Name is "request" or "http_request" or "HttpGet" or "HttpPost";

        /// <summary>
        /// The local a call's result is bound to, where the call produced an object worth
        /// naming and the name is not already taken by an earlier sighting.
        /// </summary>
        private string? Result(EnvEvent entry)
        {
            EnvEvent? returned = ReturnFor(entry);

            if (returned?.Args is not [EnvValue.Object produced, ..])
                return null;

            if (_locals.ContainsKey(produced.Key))
                return null;

            string name = Declare(produced);
            return name;
        }

        /// <summary>The Return event that belongs to a call, if one was recorded.</summary>
        /// <remarks>
        /// The next Return at the same depth from the same owner. Returns are recorded
        /// immediately after the call they belong to unless <c>RecordReturns</c> is off, in
        /// which case there is nothing to pair and results go unnamed.
        /// </remarks>
        private EnvEvent? ReturnFor(EnvEvent call)
        {
            int index = IndexOf(call);

            for (int i = index + 1; i < events.Count && i <= index + 4; i++)
            {
                EnvEvent candidate = events[i];

                if (candidate.Kind == EnvEventKind.Return
                    && candidate.Depth == call.Depth
                    && candidate.Name == call.Name)
                {
                    return candidate;
                }

                if (candidate.Kind == EnvEventKind.Call && candidate.Depth <= call.Depth)
                    break;
            }

            return null;
        }

        private readonly Dictionary<long, int> _positions = [];

        private int IndexOf(EnvEvent entry)
        {
            if (_positions.Count == 0)
            {
                for (int i = 0; i < events.Count; i++)
                    _positions[events[i].Id] = i;
            }

            return _positions.GetValueOrDefault(entry.Id, -1);
        }

        private string Argument(EnvValue value) =>
            value is EnvValue.Object obj ? Reference(obj) : value.Luau;

        /// <summary>
        /// How to refer to an object: the local declared for it, else an expression derived
        /// from where it sits in the tree, else a comment saying what it was.
        /// </summary>
        private string Reference(EnvValue? value)
        {
            if (value is not EnvValue.Object obj)
                return value?.Luau ?? "nil";

            if (_locals.TryGetValue(obj.Key, out string? local))
                return local;

            if (obj.ClassName == "DataModel")
                return "game";

            // NameInstance writes "Workspace.Part (Part)" - the path Roblox's GetFullName
            // gives, which leaves the DataModel out, and the class where the name does not
            // already say it.
            string path = obj.Display.Split(' ')[0];

            return path.Length > 0 && !path.Contains(':')
                ? $"game.{path}"
                : $"nil --[[ {obj.Display} ]]";
        }

        /// <summary>Declares a local for an object and remembers it.</summary>
        private string Declare(EnvValue.Object obj)
        {
            string stem = Identifier(obj.ClassName ?? obj.Display);
            string name = stem;

            for (int n = 2; !_usedNames.Add(name); n++)
                name = stem + n;

            _locals[obj.Key] = name;
            return name;
        }

        private static string Identifier(string value)
        {
            var text = new StringBuilder();

            foreach (char c in value)
            {
                if (char.IsAsciiLetterOrDigit(c) || c == '_')
                    text.Append(c);
                else if (text.Length > 0)
                    break;
            }

            if (text.Length == 0 || char.IsAsciiDigit(text[0]))
                text.Insert(0, '_');

            return text.ToString();
        }

        private void Line(int indent, string text) =>
            _text.Append(new string(' ', indent * 4)).Append(text).Append('\n');
    }

    /// <summary>
    /// The compact JSON the HTTPREQ comment carries.
    /// </summary>
    /// <remarks>
    /// Written here rather than with a serialiser because an <see cref="EnvValue"/> is not
    /// a .NET object graph and the mapping is three lines: keys are sorted, so the same
    /// request reads the same way between runs and diffs cleanly.
    /// </remarks>
    private static class Json
    {
        public static string Write(EnvValue value)
        {
            var text = new StringBuilder();
            Append(text, value);
            return text.ToString();
        }

        private static void Append(StringBuilder text, EnvValue value)
        {
            switch (value)
            {
                case EnvValue.Table table:
                    text.Append('{');

                    bool first = true;

                    foreach (KeyValuePair<EnvValue, EnvValue> entry in table.Entries
                        .OrderBy(e => e.Key.Line, StringComparer.Ordinal))
                    {
                        if (!first)
                            text.Append(',');

                        first = false;

                        text.Append(Quote(Unquoted(entry.Key))).Append(':');
                        Append(text, entry.Value);
                    }

                    text.Append('}');
                    break;

                case EnvValue.Str s:
                    text.Append(Quote(s.Value));
                    break;

                case EnvValue.Number n:
                    text.Append(EnvValue.Number.Format(n.Value));
                    break;

                case EnvValue.Bool b:
                    text.Append(b.Value ? "true" : "false");
                    break;

                case EnvValue.Nil or EnvValue.None:
                    text.Append("null");
                    break;

                default:
                    text.Append(Quote(value.Line));
                    break;
            }
        }

        private static string Unquoted(EnvValue key) =>
            key is EnvValue.Str s ? s.Value : key.Line;

        private static string Quote(string value)
        {
            var text = new StringBuilder(value.Length + 2);
            text.Append('"');

            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    default:
                        text.Append(char.IsControl(c) ? $"\\u{(int)c:x4}" : c);
                        break;
                }
            }

            text.Append('"');
            return text.ToString();
        }
    }
}
