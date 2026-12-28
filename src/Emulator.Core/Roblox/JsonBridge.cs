using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// Implements <c>HttpService:JSONEncode</c> and <c>JSONDecode</c>.
/// </summary>
/// <remarks>
/// Every rule here was measured against a real client rather than reasoned about, because
/// the encoder is a thing scripts fingerprint: an anti-tamper module reached
/// <c>JSONEncode</c> with a table holding nil holes and a NaN, which is not a payload
/// anybody sends to a server. What a real client answers:
///
/// <list type="bullet">
/// <item>A table with <c>#t > 0</c> is an array of exactly <c>1..#t</c>. Holes become
/// <c>null</c> and any other key is dropped - <c>{1, 2, x = "y"}</c> encodes as
/// <c>[1,2]</c>. A table with <c>#t == 0</c> is an object, and an empty one is
/// <c>[]</c>.</item>
/// <item>Non-finite numbers are tagged objects:
/// <c>{"m":null,"t":"numeric","v":"nan"}</c>, and <c>"inf"</c> / <c>"-inf"</c>. That
/// replaced the old behaviour of writing <c>null</c> in March 2026, and it is what this
/// emulator's refusal to encode NaN was measured against.</item>
/// <item>A value with no JSON equivalent - an Instance, a function - is <c>null</c>
/// rather than an error.</item>
/// <item>A buffer is a tagged object too: <c>{"m":null,"t":"buffer","base64":"..."}</c>,
/// or <c>"zbase64"</c> holding a zstd frame when that is shorter. Both decode back to a
/// buffer.</item>
/// <item>Numbers are formatted as ECMAScript does: shortest round trip, positional
/// between 1e-7 and 1e21, then <c>1e21</c> with no plus sign and no padding.</item>
/// <item>Strings pass through as UTF-8, with only the five short escapes and
/// <c>\u00XX</c> (upper case) for the other control characters. Invalid UTF-8 is
/// refused.</item>
/// </list>
///
/// Decoding maps JSON null to nil, so a null inside an array truncates it from Lua's
/// point of view. That is Roblox's behaviour too, and a script relying on positions
/// after a null would be equally surprised there. A tagged object decodes back to its
/// number, and a malformed tag is an error, which means some ordinary-looking JSON from
/// a web API is refused - that is the real client's behaviour, measured.
/// </remarks>
internal static class JsonBridge
{
    /// <summary>
    /// Nested tables a real client encodes. 300 works and 301 reports "Max lua stack
    /// size reached", which is why that is the message below rather than one of ours.
    /// </summary>
    private const int MaxTableDepth = 300;

    private const int MaxDecodeDepth = 300;

    public static int Encode(Lua L, int valueArg, RobloxBridge bridge)
    {
        var json = new ArrayBufferWriter<byte>();

        try
        {
            WriteValue(L, L.AbsIndex(valueArg), json, bridge, 1, []);
        }
        catch (JsonBridgeException ex)
        {
            return L.RaiseError(ex.Message);
        }

        L.PushBytes(json.WrittenSpan);
        return 1;
    }

    private static void WriteValue(
        Lua L, int idx, ArrayBufferWriter<byte> json, RobloxBridge bridge, int depth, List<IntPtr> ancestors)
    {
        switch (L.TypeOf(idx))
        {
            case LuaType.Boolean:
                Ascii(json, L.ToBoolean(idx) ? "true" : "false");
                return;

            case LuaType.Number:
                WriteNumber(json, L.ToNumber(idx));
                return;

            case LuaType.String:
                WriteString(json, L.ToBytes(idx) ?? []);
                return;

            case LuaType.Table:
                WriteTable(L, idx, json, bridge, depth, ancestors);
                return;

            case LuaType.Buffer:
                WriteBuffer(json, L.ToBufferBytes(idx)!);
                return;

            // Nil, and everything a real client cannot represent: an Instance, a
            // function, a thread. It writes null for all of them rather than refusing.
            default:
                Ascii(json, "null");
                return;
        }
    }

    private static void WriteNumber(ArrayBufferWriter<byte> json, double value)
    {
        if (double.IsFinite(value))
        {
            Ascii(json, NumberText(value));
            return;
        }

        Ascii(json, "{\"m\":null,\"t\":\"numeric\",\"v\":\"");
        Ascii(json, double.IsNaN(value) ? "nan" : double.IsPositive(value) ? "inf" : "-inf");
        Ascii(json, "\"}");
    }

    /// <summary>
    /// A buffer as a real client writes it: zstd at level 1 with no checksum, kept only
    /// when its base64 is strictly shorter than the plain one.
    /// </summary>
    /// <remarks>
    /// Measured in Studio, not chosen. Level 1 reproduced every one of 43 samples byte for
    /// byte, from 19 bytes to 140 KB, where 2, 3, 4 and 9 diverged past 300 bytes and -1
    /// from the start. Eighteen zeros compress to the same base64 length as they encode
    /// plain and stay "base64"; nineteen switch. Random bytes never switch.
    /// </remarks>
    private static void WriteBuffer(ArrayBufferWriter<byte> json, byte[] bytes)
    {
        string plain = Convert.ToBase64String(bytes);

        using var zstd = new ZstdSharp.Compressor(1);
        string packed = Convert.ToBase64String(zstd.Wrap(bytes));

        bool compress = packed.Length < plain.Length;

        Ascii(json, compress ? "{\"m\":null,\"t\":\"buffer\",\"zbase64\":\"" : "{\"m\":null,\"t\":\"buffer\",\"base64\":\"");
        Ascii(json, compress ? packed : plain);
        Ascii(json, "\"}");
    }

    private static void WriteTable(
        Lua L, int idx, ArrayBufferWriter<byte> json, RobloxBridge bridge, int depth, List<IntPtr> ancestors)
    {
        if (depth > MaxTableDepth)
            throw new JsonBridgeException("Max lua stack size reached");

        // A table reached twice is fine - {t, t} encodes as [[],[]] - so only the tables
        // on the path from the root count as a cycle.
        IntPtr identity = L.ToPointer(idx);
        if (ancestors.Contains(identity))
            throw new JsonBridgeException("tables cannot be cyclic");

        if (!L.CheckStack(4))
            throw new JsonBridgeException("Max lua stack size reached");

        int before = L.Top;
        ancestors.Add(identity);

        try
        {
            int length = L.ObjLen(idx);

            if (length > 0)
            {
                Ascii(json, "[");

                for (int i = 1; i <= length; i++)
                {
                    if (i > 1)
                        Ascii(json, ",");

                    L.RawGetI(idx, i);
                    WriteValue(L, L.Top, json, bridge, depth + 1, ancestors);
                    L.Pop();
                }

                Ascii(json, "]");
                return;
            }

            // Raw iteration, never `next`: lua_next raises on an invalid key and runs
            // __index, and neither belongs in a frame that a script's metamethod could
            // then unwind through (landmine 1). A real client does not consult a
            // metatable here either - a table with an __index that answers everything
            // still encodes as [].
            int iterator = L.RawIter(idx, 0);

            if (iterator < 0)
            {
                // An empty table is ambiguous, and a real client calls it an array.
                Ascii(json, "[]");
                return;
            }

            Ascii(json, "{");

            for (bool first = true; iterator >= 0; iterator = L.RawIter(idx, iterator), first = false)
            {
                if (!first)
                    Ascii(json, ",");

                WriteKey(L, L.Top - 1, json, bridge);
                Ascii(json, ":");
                WriteValue(L, L.Top, json, bridge, depth + 1, ancestors);
                L.Pop(2);
            }

            Ascii(json, "}");
        }
        finally
        {
            ancestors.RemoveAt(ancestors.Count - 1);

            // A key and a value are on the stack when a nested value refuses. The raise
            // discards the frame, but the tracer checks the balance on that path
            // (landmine 23) and would report this as a leak.
            if (L.Top > before)
                L.Pop(L.Top - before);
        }
    }

    private static void WriteKey(Lua L, int idx, ArrayBufferWriter<byte> json, RobloxBridge bridge)
    {
        switch (L.TypeOf(idx))
        {
            case LuaType.String:
                WriteString(json, L.ToBytes(idx) ?? []);
                return;

            case LuaType.Number:
                WriteText(json, KeyNumberText(L.ToNumber(idx)));
                return;

            case LuaType.Boolean:
                throw new JsonBridgeException("Invalid table key type used");

            default:
                WriteText(json, KeyDisplayText(L, idx, bridge));
                return;
        }
    }

    /// <summary>
    /// A numeric key the way a real client writes it: cast to a 64-bit integer, so 1.5
    /// becomes "1" and -0 becomes "0".
    /// </summary>
    /// <remarks>
    /// An infinite key answers "-9223372036854775808", which is what an x86 cast of an
    /// out-of-range double produces. .NET saturates instead, so the range is checked
    /// here rather than left to the conversion. A NaN key is unreachable: Luau refuses
    /// to index a table with one.
    /// </remarks>
    private static string KeyNumberText(double value)
    {
        if (!double.IsFinite(value) || value >= 9223372036854775808.0 || value < -9223372036854775808.0)
            return long.MinValue.ToString(CultureInfo.InvariantCulture);

        return ((long)value).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A key that is neither a string nor a number: a real client writes
    /// <c>&lt;Instance&gt; (Workspace)</c>, <c>&lt;Table&gt; (table: 0x...)</c> and so on.
    /// </summary>
    /// <remarks>
    /// The address comes from <c>lua_topointer</c> and the name from the type, never
    /// from <c>tostring</c>: a script's own <c>__tostring</c> raising here would unwind a
    /// Luau error through this managed frame (landmine 1 and 22).
    /// </remarks>
    private static string KeyDisplayText(Lua L, int idx, RobloxBridge bridge)
    {
        if (L.TypeOf(idx) == LuaType.Userdata && bridge.ToInstance(L, idx) is { } instance)
            return $"<Instance> ({instance.Name})";

        string name = L.TypeName(idx);
        string label = name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

        return $"<{label}> ({name}: 0x{L.ToPointer(idx).ToInt64():x16})";
    }

    /// <summary>
    /// A double the way ECMAScript's Number::toString writes it, which is what a real
    /// client's encoder answers: 1e21 rather than 1E+21, 1e-7 rather than 1E-07, and
    /// everything between written out in full.
    /// </summary>
    private static string NumberText(double value)
    {
        if (value == 0)
            return double.IsNegative(value) ? "-0" : "0";

        string sign = value < 0 ? "-" : "";
        string repr = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);

        string mantissa = repr;
        int exponent = 0;

        int e = repr.IndexOf('E');
        if (e >= 0)
        {
            exponent = int.Parse(repr[(e + 1)..], CultureInfo.InvariantCulture);
            mantissa = repr[..e];
        }

        // `point` is ECMAScript's n: the value is 0.<digits> x 10^n.
        int dot = mantissa.IndexOf('.');
        string digits = dot >= 0 ? string.Concat(mantissa[..dot], mantissa[(dot + 1)..]) : mantissa;
        int point = (dot >= 0 ? dot : mantissa.Length) + exponent;

        int leading = 0;
        while (leading < digits.Length - 1 && digits[leading] == '0')
            leading++;

        digits = digits[leading..].TrimEnd('0');
        point -= leading;

        if (digits.Length == 0)
            digits = "0";

        int count = digits.Length;

        if (count <= point && point <= 21)
            return string.Concat(sign, digits, new string('0', point - count));

        if (0 < point && point <= 21)
            return string.Concat(sign, digits[..point], ".", digits[point..]);

        if (-6 < point && point <= 0)
            return string.Concat(sign, "0.", new string('0', -point), digits);

        string fraction = count > 1 ? string.Concat(".", digits[1..]) : "";
        int power = point - 1;

        return string.Concat(sign, digits[..1], fraction, "e", power.ToString(CultureInfo.InvariantCulture));
    }

    private static void WriteText(ArrayBufferWriter<byte> json, string text) =>
        WriteString(json, Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Writes a Luau string's bytes as a JSON string, escaping what a real client
    /// escapes and nothing else: the five short escapes, the quote and the backslash,
    /// and <c>\u00XX</c> in upper case for the remaining control characters. Everything
    /// else, non-ASCII included, goes through as its own bytes.
    /// </summary>
    private static void WriteString(ArrayBufferWriter<byte> json, ReadOnlySpan<byte> utf8)
    {
        // A real client refuses a string it cannot represent - an overlong sequence, a
        // lone surrogate, a truncated one - rather than substituting anything.
        if (!Utf8.IsValid(utf8))
            throw new JsonBridgeException("Can't convert to JSON");

        Ascii(json, "\"");

        int plain = 0;

        for (int i = 0; i < utf8.Length; i++)
        {
            byte b = utf8[i];

            string? escape = b switch
            {
                (byte)'"' => "\\\"",
                (byte)'\\' => "\\\\",
                0x08 => "\\b",
                0x09 => "\\t",
                0x0A => "\\n",
                0x0C => "\\f",
                0x0D => "\\r",
                < 0x20 => $"\\u{b:X4}",
                _ => null,
            };

            if (escape is null)
            {
                plain++;
                continue;
            }

            if (plain > 0)
            {
                Raw(json, utf8.Slice(i - plain, plain));
                plain = 0;
            }

            Ascii(json, escape);
        }

        if (plain > 0)
            Raw(json, utf8[^plain..]);

        Ascii(json, "\"");
    }

    private static void Ascii(ArrayBufferWriter<byte> json, string text)
    {
        Span<byte> span = json.GetSpan(text.Length);

        for (int i = 0; i < text.Length; i++)
            span[i] = (byte)text[i];

        json.Advance(text.Length);
    }

    private static void Raw(ArrayBufferWriter<byte> json, ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(json.GetSpan(bytes.Length));
        json.Advance(bytes.Length);
    }

    public static int Decode(Lua L, int jsonArg)
    {
        string json = L.CheckString(jsonArg);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = MaxDecodeDepth,
            });
        }
        catch (JsonException)
        {
            return L.RaiseError("Can't parse JSON");
        }

        int before = L.Top;

        using (document)
        {
            if (!L.CheckStack(MaxDecodeDepth * 2 + 8))
                return L.RaiseError("JSONDecode: ran out of Luau stack space");

            try
            {
                PushElement(L, document.RootElement);
            }
            catch (JsonBridgeException ex)
            {
                if (L.Top > before)
                    L.Pop(L.Top - before);

                return L.RaiseError(ex.Message);
            }
        }

        return 1;
    }

    private static void PushElement(Lua L, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                if (TryPushTagged(L, element))
                    return;

                L.CreateTable(0, 8);

                foreach (JsonProperty property in element.EnumerateObject())
                {
                    PushElement(L, property.Value);
                    L.SetField(-2, property.Name);
                }

                return;
            }

            case JsonValueKind.Array:
            {
                L.CreateTable(element.GetArrayLength(), 0);

                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    PushElement(L, item);
                    L.RawSetI(-2, ++index);
                }

                return;
            }

            case JsonValueKind.String:
                L.PushString(element.GetString());
                return;

            case JsonValueKind.Number:
                L.PushNumber(element.GetDouble());
                return;

            case JsonValueKind.True:
                L.PushBoolean(true);
                return;

            case JsonValueKind.False:
                L.PushBoolean(false);
                return;

            default:
                L.PushNil();
                return;
        }
    }

    /// <summary>
    /// Turns the tagged object the encoder writes for a non-finite number back into that
    /// number. Returns false for an ordinary object.
    /// </summary>
    /// <remarks>
    /// A null <c>m</c> is the whole tell, and a real client commits to the tag once it
    /// sees one: <c>{"m":null}</c> is "Unknown engine type" rather than a table with one
    /// field, and <c>{"m":null,"t":"numeric","v":"NaN"}</c> is "Unknown numeric value"
    /// because the casing is wrong. An <c>m</c> that is present and not null is an
    /// ordinary object again. All of that is measured, including the lower-case
    /// <c>"nan"</c>, which the announcement of the change wrote as <c>"NaN"</c>.
    ///
    /// A buffer node is <c>{"m":null,"t":"buffer","base64":"aGVsbG8="}</c>, or the same
    /// with <c>"zbase64"</c> holding a zstd frame behind the base64 - which is what an
    /// anti-tamper payload handed this, so both are read.
    /// </remarks>
    private static bool TryPushTagged(Lua L, JsonElement element)
    {
        if (!element.TryGetProperty("m", out JsonElement marker) || marker.ValueKind != JsonValueKind.Null)
            return false;

        string? tag = element.TryGetProperty("t", out JsonElement type) && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : throw new JsonBridgeException("Unknown engine type");

        if (tag == "buffer")
        {
            L.PushBuffer(BufferNodeBytes(element));
            return true;
        }

        if (tag != "numeric")
            throw new JsonBridgeException("Unknown engine type");

        string? value = element.TryGetProperty("v", out JsonElement number) && number.ValueKind == JsonValueKind.String
            ? number.GetString()
            : null;

        L.PushNumber(value switch
        {
            "inf" => double.PositiveInfinity,
            "-inf" => double.NegativeInfinity,
            "nan" => double.NaN,
            _ => throw new JsonBridgeException("Unknown numeric value"),
        });

        return true;
    }

    /// <summary>Roblox's own ceiling for <c>buffer.create</c>, and so for a decoded node.</summary>
    private const int MaxBufferLength = 1 << 30;

    /// <remarks>
    /// Every malformed node - neither field, bad base64, a zstd frame that does not
    /// decode, a result past the buffer ceiling - is the one "invalid buffer node",
    /// which is the message a real client gives for the node it cannot read. Whether it
    /// words the separate cases differently is unmeasured. The decompression is streamed
    /// against the ceiling rather than trusting the frame's declared size, so a small
    /// node cannot ask for more memory than <c>buffer.create</c> would allow.
    /// </remarks>
    private static byte[] BufferNodeBytes(JsonElement element)
    {
        bool compressed = false;

        if (!element.TryGetProperty("base64", out JsonElement text))
        {
            if (!element.TryGetProperty("zbase64", out text))
                throw new JsonBridgeException("invalid buffer node");

            compressed = true;
        }

        if (text.ValueKind != JsonValueKind.String)
            throw new JsonBridgeException("invalid buffer node");

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text.GetString()!);
        }
        catch (FormatException)
        {
            throw new JsonBridgeException("invalid buffer node");
        }

        if (!compressed)
            return bytes;

        try
        {
            using var input = new MemoryStream(bytes);
            using var zstd = new ZstdSharp.DecompressionStream(input);
            using var output = new MemoryStream();

            byte[] chunk = new byte[81920];
            int read;
            while ((read = zstd.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (output.Length + read > MaxBufferLength)
                    throw new JsonBridgeException("invalid buffer node");

                output.Write(chunk, 0, read);
            }

            return output.ToArray();
        }
        catch (ZstdSharp.ZstdException)
        {
            throw new JsonBridgeException("invalid buffer node");
        }
    }

    private sealed class JsonBridgeException(string message) : Exception(message);
}
