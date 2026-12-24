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
    public static string Save(RobloxInstance root, bool includeRoot = true)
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
                WriteInstance(writer, root, new RefCounter());
            }
            else
            {
                var counter = new RefCounter();
                foreach (RobloxInstance child in root.Children)
                    WriteInstance(writer, child, counter);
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

    private static void WriteInstance(XmlWriter writer, RobloxInstance instance, RefCounter counter)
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

            WriteTypedProperty(writer, property.Key, property.Value);
        }

        writer.WriteEndElement(); // Properties

        foreach (RobloxInstance child in instance.Children)
            WriteInstance(writer, child, counter);

        writer.WriteEndElement(); // Item
    }

    private static void WriteTypedProperty(XmlWriter writer, string name, object? value)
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
                WriteProperty(writer, "float", name, d.ToString("R", CultureInfo.InvariantCulture));
                return;

            case float f:
                WriteProperty(writer, "float", name, f.ToString("R", CultureInfo.InvariantCulture));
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

            default:
                WriteProperty(writer, "string", name, value.ToString() ?? "");
                return;
        }
    }

    private static void WriteProperty(XmlWriter writer, string type, string name, string value)
    {
        writer.WriteStartElement(type);
        writer.WriteAttributeString("name", name);
        writer.WriteString(value);
        writer.WriteEndElement();
    }
}
