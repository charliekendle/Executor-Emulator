using System.Globalization;
using System.Text;

namespace Emulator.Core.Logging;

/// <summary>
/// A value a script passed into or got back from the emulated environment, captured as
/// structure rather than as text.
/// </summary>
/// <remarks>
/// <para>The log used to flatten every value to a string at capture time, which is all the
/// event list needs. The script view needs more than that: a table has to come out as a
/// Luau table constructor, and an instance has to be recognised as <em>the same</em>
/// instance later in the run so that both references can share one local. Neither
/// survives being turned into "table: 0x…" at the moment it is seen, and neither can be
/// recovered afterwards, because by then the value is gone.</para>
///
/// <para>So capture keeps the shape and rendering happens later, twice: <see cref="Line"/>
/// for the one-line form, <see cref="Luau"/> for the script. Everything here is a plain
/// immutable record - the capture side is bound by what it may touch on the Luau stack
/// (see <see cref="LuaValueText"/>), not by what this file can hold.</para>
/// </remarks>
public abstract record EnvValue
{
    /// <summary>The value as a log line writes it.</summary>
    public abstract string Line { get; }

    /// <summary>
    /// The value as Luau source. Where no expression can reproduce it, a comment saying
    /// what it was, because a script that does not parse is worth less than one with a
    /// hole that is labelled.
    /// </summary>
    public virtual string Luau => Line;

    public sealed record Nil : EnvValue
    {
        public static readonly Nil Instance = new();

        public override string Line => "nil";
    }

    public sealed record None : EnvValue
    {
        public static readonly None Instance = new();

        public override string Line => "none";

        public override string Luau => "nil";
    }

    public sealed record Bool(bool Value) : EnvValue
    {
        public override string Line => Value ? "true" : "false";
    }

    public sealed record Number(double Value) : EnvValue
    {
        public override string Line => Format(Value);

        /// <summary>
        /// Printed the way Lua prints one: no decimal point when there is no fractional
        /// part, and enough digits to read the rest back exactly.
        /// </summary>
        public static string Format(double value)
        {
            if (double.IsNaN(value))
                return "0/0";

            if (double.IsPositiveInfinity(value))
                return "math.huge";

            if (double.IsNegativeInfinity(value))
                return "-math.huge";

            if (double.IsInteger(value) && Math.Abs(value) < 1e15)
                return ((long)value).ToString(CultureInfo.InvariantCulture);

            return value.ToString("R", CultureInfo.InvariantCulture);
        }
    }

    /// <param name="Truncated">
    /// How many characters were left out. A script hands whole chunk bodies to
    /// <c>loadstring</c>, and neither a log line nor a readable script wants one inline.
    /// </param>
    public sealed record Str(string Value, int Truncated = 0) : EnvValue
    {
        public override string Line => Truncated > 0
            ? $"{Quote(Value)} (+{Truncated:N0} more characters)"
            : Quote(Value);

        public override string Luau => Truncated > 0
            ? $"{Quote(Value)} --[[ +{Truncated:N0} more characters ]]"
            : Quote(Value);

        public static string Quote(string value)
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
                        text.Append(char.IsControl(c) ? $"\\{(int)c}" : c);
                        break;
                }
            }

            text.Append('"');
            return text.ToString();
        }
    }

    public sealed record Vector(float X, float Y, float Z) : EnvValue
    {
        public override string Line =>
            $"Vector3.new({Number.Format(X)}, {Number.Format(Y)}, {Number.Format(Z)})";
    }

    /// <param name="Entries">Key/value pairs in the order the raw traversal found them.</param>
    /// <param name="Dropped">Entries left out by the capture limits, if any.</param>
    /// <param name="NotFollowed">
    /// True where the table was not read at all - past the depth limit, or with no stack
    /// to spare - which is a different thing from one that is genuinely empty.
    /// </param>
    public sealed record Table(
        IReadOnlyList<KeyValuePair<EnvValue, EnvValue>> Entries,
        long Key,
        int Dropped = 0,
        bool NotFollowed = false) : EnvValue
    {
        public override string Line => NotFollowed
            ? "{ not followed }"
            : Entries.Count == 0
                ? "{}"
                : $"{{ {Entries.Count} entr{(Entries.Count == 1 ? "y" : "ies")} }}";

        public override string Luau => Write(0);

        /// <summary>
        /// The table as a constructor, one entry a line once there is more than one, so a
        /// request's header table reads the way it would have been written.
        /// </summary>
        public string Write(int indent)
        {
            if (NotFollowed)
                return "{} --[[ contents not captured: nested deeper than the log follows ]]";

            if (Entries.Count == 0)
                return "{}";


            string pad = new(' ', (indent + 1) * 4);
            string closePad = new(' ', indent * 4);

            var text = new StringBuilder("{\n");

            for (int i = 0; i < Entries.Count; i++)
            {
                KeyValuePair<EnvValue, EnvValue> entry = Entries[i];

                text.Append(pad).Append(KeyText(entry.Key)).Append(" = ");

                text.Append(entry.Value is Table nested ? nested.Write(indent + 1) : entry.Value.Luau);

                if (i < Entries.Count - 1 || Dropped > 0)
                    text.Append(',');

                text.Append('\n');
            }

            if (Dropped > 0)
                text.Append(pad).Append($"--[[ +{Dropped:N0} more ]]\n");

            text.Append(closePad).Append('}');
            return text.ToString();
        }

        /// <summary>
        /// A key as a constructor writes it: bare where it is a plain identifier, bracketed
        /// otherwise - which is most of them, since a header name holds a hyphen.
        /// </summary>
        private static string KeyText(EnvValue key)
        {
            if (key is Str { Truncated: 0 } s && IsIdentifier(s.Value))
                return s.Value;

            return $"[{key.Luau}]";
        }

        private static bool IsIdentifier(string value)
        {
            if (value.Length == 0 || char.IsAsciiDigit(value[0]))
                return false;

            foreach (char c in value)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                    return false;
            }

            return !Keywords.Contains(value);
        }

        private static readonly HashSet<string> Keywords =
        [
            "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "if",
            "in", "local", "nil", "not", "or", "repeat", "return", "then", "true", "until",
            "while", "continue", "export", "type",
        ];
    }

    /// <summary>
    /// A userdata the Roblox bridge recognises - an instance, a signal, a connection.
    /// </summary>
    /// <param name="Key">
    /// The userdata's address, which the bridge keeps one of per instance for the life of
    /// the VM (landmine 10), so it is a usable identity for "the same instance again".
    /// </param>
    /// <param name="ClassName">The class, where the describer knew it.</param>
    /// <param name="Path">How a script would reach it, where it can (<see cref="LuaValueText.UserdataInfo.Path"/>).</param>
    public sealed record Object(long Key, string Display, string? ClassName = null, string? Path = null) : EnvValue
    {
        public override string Line => Display;

        /// <summary>
        /// Replaced by the local the script view declares for it; on its own it can only
        /// say what it was.
        /// </summary>
        public override string Luau => $"nil --[[ {Display} ]]";
    }

    /// <param name="Parameters">The prototype's declared parameter count.</param>
    /// <param name="IsC">
    /// True for a C closure, which here means one of the emulator's own functions rather
    /// than anything the script wrote.
    /// </param>
    public sealed record Function(long Key, int Parameters, bool IsVararg, bool IsC) : EnvValue
    {
        /// <remarks>
        /// The address identifies it, and the marker says only that it is a C closure.
        /// Not "emulated": Luau's own builtins are C closures too, and this layer cannot
        /// tell one of those from one of the emulator's - <c>isexecutorclosure</c> is the
        /// question that can, and the call event carries its answer.
        /// </remarks>
        public override string Line => IsC ? $"function: 0x{Key:x} (C)" : $"function: 0x{Key:x}";


        public override string Luau => $"function({ParameterList()}) end";

        /// <summary>
        /// Names the parameters positionally. A reconstructed function has no parameter
        /// names - Luau keeps them only in debug info this emulator does not retain - so
        /// they are numbered, and numbered across the whole script rather than per
        /// function, which is what makes two wrappers distinguishable at a glance.
        /// </summary>
        public string ParameterList(int firstNumber = 1)
        {
            var names = new List<string>(Parameters + 1);

            for (int i = 0; i < Parameters; i++)
                names.Add($"arg{firstNumber + i}");

            if (IsVararg)
                names.Add("...");

            return string.Join(", ", names);
        }
    }

    /// <summary>Anything else: a thread, a buffer, an unrecognised userdata.</summary>
    public sealed record Other(string TypeName, long Key) : EnvValue
    {
        public override string Line => Key == 0 ? TypeName : $"{TypeName}: 0x{Key:x}";

        public override string Luau => $"nil --[[ {Line} ]]";
    }
}
