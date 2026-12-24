using System.Buffers;
using System.Text.Json;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// Implements <c>HttpService:JSONEncode</c> and <c>JSONDecode</c>.
/// </summary>
/// <remarks>
/// Lua tables are both arrays and maps, and JSON is not, so encoding has to pick one per
/// table. The rule here is Roblox's: a table whose keys are exactly 1..n encodes as an
/// array, anything else as an object. An empty table is ambiguous and encodes as an
/// array, which is what Roblox does.
///
/// Decoding maps JSON null to nil, so a null inside an array truncates it from Lua's
/// point of view. That is Roblox's behaviour too, and a script relying on positions
/// after a null would be equally surprised there.
/// </remarks>
internal static class JsonBridge
{
    private const int MaxDepth = 64;

    public static int Encode(Lua L, int valueArg, RobloxBridge bridge)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = false }))
        {
            try
            {
                WriteValue(L, L.AbsIndex(valueArg), writer, 0);
            }
            catch (JsonBridgeException ex)
            {
                return L.RaiseError($"JSONEncode: {ex.Message}");
            }

            writer.Flush();
        }

        L.PushBytes(buffer.WrittenSpan);
        return 1;
    }

    private static void WriteValue(Lua L, int idx, Utf8JsonWriter writer, int depth)
    {
        if (depth > MaxDepth)
            throw new JsonBridgeException("the value is nested too deeply, or contains a cycle");

        switch (L.TypeOf(idx))
        {
            case LuaType.Nil:
                writer.WriteNullValue();
                return;

            case LuaType.Boolean:
                writer.WriteBooleanValue(L.ToBoolean(idx));
                return;

            case LuaType.Number:
            {
                double value = L.ToNumber(idx);

                // JSON has no representation for these; Roblox fails the encode too.
                if (double.IsNaN(value) || double.IsInfinity(value))
                    throw new JsonBridgeException($"cannot encode the number {value}");

                writer.WriteNumberValue(value);
                return;
            }

            case LuaType.String:
                writer.WriteStringValue(L.ToStringValue(idx) ?? "");
                return;

            case LuaType.Table:
                WriteTable(L, idx, writer, depth);
                return;

            default:
                throw new JsonBridgeException($"cannot encode a value of type {L.TypeName(idx)}");
        }
    }

    private static void WriteTable(Lua L, int idx, Utf8JsonWriter writer, int depth)
    {
        if (!L.CheckStack(4))
            throw new JsonBridgeException("ran out of Luau stack space");

        if (IsArray(L, idx, out int length))
        {
            writer.WriteStartArray();

            for (int i = 1; i <= length; i++)
            {
                L.RawGetI(idx, i);
                WriteValue(L, L.Top, writer, depth + 1);
                L.Pop();
            }

            writer.WriteEndArray();
            return;
        }

        writer.WriteStartObject();

        L.PushNil();
        while (L.Next(idx))
        {
            // Only string and number keys have a JSON equivalent. Do not coerce the key
            // in place: that would corrupt lua_next's iteration state.
            LuaType keyType = L.TypeOf(-2);

            if (keyType == LuaType.String)
            {
                L.PushValue(-2);
                writer.WritePropertyName(L.ToStringValue(-1) ?? "");
                L.Pop();
            }
            else if (keyType == LuaType.Number)
            {
                writer.WritePropertyName(L.ToNumber(-2).ToString("R"));
            }
            else
            {
                L.Pop(2);
                throw new JsonBridgeException($"cannot encode a table with a {L.TypeNameOfType(keyType)} key");
            }

            WriteValue(L, L.Top, writer, depth + 1);
            L.Pop();
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// Decides whether a table encodes as an array: its keys must be exactly the
    /// integers 1..n with nothing else present.
    /// </summary>
    private static bool IsArray(Lua L, int idx, out int length)
    {
        length = L.ObjLen(idx);

        int counted = 0;

        L.PushNil();
        while (L.Next(idx))
        {
            counted++;

            if (L.TypeOf(-2) != LuaType.Number)
            {
                L.Pop(2);
                return false;
            }

            double key = L.ToNumber(-2);
            if (key != Math.Floor(key) || key < 1 || key > length)
            {
                L.Pop(2);
                return false;
            }

            L.Pop();
        }

        return counted == length;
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
                MaxDepth = MaxDepth,
            });
        }
        catch (JsonException ex)
        {
            return L.RaiseError($"JSONDecode: {ex.Message}");
        }

        using (document)
        {
            if (!L.CheckStack(MaxDepth + 8))
                return L.RaiseError("JSONDecode: ran out of Luau stack space");

            PushElement(L, document.RootElement);
        }

        return 1;
    }

    private static void PushElement(Lua L, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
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

    private sealed class JsonBridgeException(string message) : Exception(message);
}
