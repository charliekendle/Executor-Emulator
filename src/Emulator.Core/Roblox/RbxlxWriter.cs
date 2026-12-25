using System.Globalization;
using System.Text;
using System.Xml;

namespace Emulator.Core.Roblox;

/// <summary>
/// Serialises the emulated instance tree to Roblox's XML place format (.rbxlx/.rbxmx).
/// </summary>
/// <remarks>
/// This is what backs <c>saveinstance</c>. It needs no live Roblox client: the emulator
/// already holds the whole tree as managed objects, and the XML format is documented and
/// plain. The output opens in Roblox Studio.
///
/// Property types are inferred from the stored CLR value, because the emulator's
/// properties are a loose dictionary rather than a typed schema. A value whose type
/// cannot be mapped is written as a string, which Studio tolerates and which keeps the
/// file readable, rather than being dropped silently.
/// </remarks>
public static class RbxlxWriter
{
    /// <param name="resolveValue">
    /// Reads a captured Roblox value type back out of Luau, given the property's name.
    /// Supplied by the caller rather than taken as a bridge, so this stays a function of
    /// the managed tree with no dependency on a live VM. A caller that returns null for a
    /// value gets the property omitted, and is the one place that knows enough to say so.
    /// </param>
    public static string Save(
        RobloxInstance root,
        bool includeRoot = true,
        Func<string, LuaValueRef, RobloxValue?>? resolveValue = null)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "\t",
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false,
        };

        var buffer = new StringWriter(CultureInfo.InvariantCulture);

        using (XmlWriter writer = XmlWriter.Create(buffer, settings))
        {
            writer.WriteStartElement("roblox");
            writer.WriteAttributeString("xmlns", "xmime", null, "http://www.w3.org/2005/05/xmlmime");
            writer.WriteAttributeString("version", "4");

            writer.WriteStartElement("Meta");
            writer.WriteAttributeString("name", "ExplicitAutoJoints");
            writer.WriteString("true");
            writer.WriteEndElement();

            if (includeRoot)
            {
                WriteInstance(writer, root, new RefCounter(), resolveValue);
            }
            else
            {
                var counter = new RefCounter();
                foreach (RobloxInstance child in root.Children)
                    WriteInstance(writer, child, counter, resolveValue);
            }

            writer.WriteEndElement();
        }

        return buffer.ToString();
    }

    private sealed class RefCounter
    {
        private int _next;

        public string Next() => $"RBX{_next++:X8}";
    }

    private static void WriteInstance(
        XmlWriter writer,
        RobloxInstance instance,
        RefCounter counter,
        Func<string, LuaValueRef, RobloxValue?>? resolveValue)
    {
        writer.WriteStartElement("Item");
        writer.WriteAttributeString("class", instance.ClassName);
        writer.WriteAttributeString("referent", counter.Next());

        writer.WriteStartElement("Properties");

        WriteProperty(writer, "string", "Name", instance.Name);

        foreach (KeyValuePair<string, object?> property in instance.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (string.Equals(property.Key, "Name", StringComparison.Ordinal))
                continue;

            WriteTypedProperty(writer, property.Key, property.Value, resolveValue);
        }

        writer.WriteEndElement(); // Properties

        foreach (RobloxInstance child in instance.Children)
            WriteInstance(writer, child, counter, resolveValue);

        writer.WriteEndElement(); // Item
    }

    private static void WriteTypedProperty(
        XmlWriter writer,
        string name,
        object? value,
        Func<string, LuaValueRef, RobloxValue?>? resolveValue)
    {
        switch (value)
        {
            case null:
                // Roblox has no null literal for an arbitrary property; omit it rather
                // than writing something Studio would reject.
                return;

            case bool b:
                WriteProperty(writer, "bool", name, b ? "true" : "false");
                return;

            case string s:
                WriteProperty(writer, "string", name, s);
                return;

            case double d:
                WriteProperty(writer, "float", name, Float(d));
                return;

            case float f:
                WriteProperty(writer, "float", name, Float(f));
                return;

            case int i:
                WriteProperty(writer, "int", name, i.ToString(CultureInfo.InvariantCulture));
                return;

            case long l:
                WriteProperty(writer, "int64", name, l.ToString(CultureInfo.InvariantCulture));
                return;

            case RobloxInstance reference:
                // A genuine object reference would need the target's referent, which only
                // exists if it is inside the saved subtree. Record the path instead, which
                // is at least diagnosable.
                WriteProperty(writer, "string", name + "_Ref", reference.GetFullName());
                return;

            case LuaValueRef captured:
            {
                // A property holding a Roblox value type holds a registry reference, which
                // has no useful string form: before this, a Part whose Size a script had
                // assigned serialised as <string name="Size">LuaValueRef { Reference = 42
                // }</string>.
                RobloxValue? resolved = resolveValue?.Invoke(name, captured);

                if (resolved is not null)
                    WriteValueType(writer, name, resolved);

                // An unresolved one is omitted rather than written as a string. The file
                // has to stay loadable in Studio, and a value type in a string field is
                // not a property Studio can read back - it is the stub this project
                // forbids, in a file rather than in an API. The caller reports what it
                // could not encode.
                return;
            }

            default:
                WriteProperty(writer, "string", name, value.ToString() ?? "");
                return;
        }
    }

    /// <summary>
    /// Writes a Roblox value type in the element shape version 4 of the XML format
    /// defines for it.
    /// </summary>
    /// <remarks>
    /// Element and child names are the format's, not Roblox's API's: a CFrame is a
    /// <c>CoordinateFrame</c> element, a UDim's fields are <c>S</c> and <c>O</c>, and the
    /// sequence types are flat space-separated numbers rather than elements. Studio
    /// rejects a file that renames them.
    /// </remarks>
    private static void WriteValueType(XmlWriter writer, string name, RobloxValue value)
    {
        switch (value.TypeName)
        {
            case "Vector3":
                WriteComponents(writer, "Vector3", name, value, "X", "Y", "Z");
                return;

            case "Vector2":
                WriteComponents(writer, "Vector2", name, value, "X", "Y");
                return;

            case "Color3":
                WriteComponents(writer, "Color3", name, value, "R", "G", "B");
                return;

            case "UDim":
                WriteComponents(writer, "UDim", name, value, "S", "O");
                return;

            case "UDim2":
                WriteComponents(writer, "UDim2", name, value, "XS", "XO", "YS", "YO");
                return;

            case "CFrame":
                WriteComponents(writer, "CoordinateFrame", name, value,
                    "X", "Y", "Z", "R00", "R01", "R02", "R10", "R11", "R12", "R20", "R21", "R22");
                return;

            case "NumberRange" or "NumberSequence" or "ColorSequence":
                // Flat text. The trailing space is what Roblox itself writes.
                WriteProperty(writer, value.TypeName, name,
                    string.Concat(value.Components.Select(c => Float(c) + " ")));
                return;
        }
    }

    private static void WriteComponents(
        XmlWriter writer,
        string element,
        string name,
        RobloxValue value,
        params string[] children)
    {
        if (value.Components.Count != children.Length)
            return;

        writer.WriteStartElement(element);
        writer.WriteAttributeString("name", name);

        for (int i = 0; i < children.Length; i++)
        {
            writer.WriteStartElement(children[i]);

            // An offset is an int in the format, a scale a float, and writing "12.5"
            // into an int field is a parse error rather than a rounding.
            writer.WriteString(children[i] is "O" or "XO" or "YO"
                ? ((long)Math.Round(value.Components[i])).ToString(CultureInfo.InvariantCulture)
                : Float(value.Components[i]));

            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    /// <summary>Formats a float the way the XML format spells one.</summary>
    /// <remarks>
    /// Infinity and nan are spelled out: .NET writes "Infinity" and "NaN", which Roblox
    /// does not read. They reach here because the reflection database holds genuinely
    /// infinite defaults - <c>MaxActivationDistance</c> among them.
    /// </remarks>
    private static string Float(double value) =>
        double.IsNaN(value) ? "NAN"
        : double.IsPositiveInfinity(value) ? "INF"
        : double.IsNegativeInfinity(value) ? "-INF"
        : value.ToString("R", CultureInfo.InvariantCulture);

    private static void WriteProperty(XmlWriter writer, string type, string name, string value)
    {
        writer.WriteStartElement(type);
        writer.WriteAttributeString("name", name);
        writer.WriteString(value);
        writer.WriteEndElement();
    }
}
