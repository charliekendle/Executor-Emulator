using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace Emulator.Core.Roblox;

/// <summary>
/// How a property may be reached from a script, as the reflection database records it.
/// </summary>
public enum Scriptability
{
    /// <summary>Not reachable by ordinary indexing. These are what reflection is for.</summary>
    None,
    ReadWrite,
    Read,
    Write,

    /// <summary>Reachable only indirectly, such as <c>Tags</c> through CollectionService.</summary>
    Custom,
}

/// <summary>One property of one class, as Roblox describes it.</summary>
/// <param name="Name">The name this descriptor is filed under, which may be an alias.</param>
/// <param name="Owner">The class that declares it — not necessarily the one asked about.</param>
/// <param name="CanonicalName">
/// The property the value actually lives in. An alias such as <c>size_xml</c> is a second
/// name for <c>Size</c>, and reading or writing either must reach the same value.
/// </param>
public sealed record PropertyDescriptor(
    string Name,
    string Owner,
    string CanonicalName,
    Scriptability Scriptability,
    string DataType,
    bool IsEnum,
    IReadOnlySet<string> Tags)
{
    /// <summary>
    /// Whether ordinary indexing cannot reach this property, so reflection is the only way.
    /// </summary>
    /// <remarks>
    /// This is what <c>gethiddenproperty</c> reports as its second result. The
    /// <c>Hidden</c> tag is deliberately not part of it: Hidden means "not shown in the
    /// Properties window", and plenty of Hidden properties read perfectly well from a
    /// script.
    /// </remarks>
    public bool IsHidden => Scriptability is Scriptability.None or Scriptability.Write;
}

public enum ApiMemberKind
{
    Event,
    Function,
    Property,
    Callback,
}

/// <summary>
/// A member Roblox's API dump declares, with the security level it needs. Only a property has a
/// level of its own for writing; for the rest the two are the same.
/// </summary>
public readonly record struct ApiMember(ApiMemberKind Kind, string Security, string WriteSecurity);

/// <summary>One class, as Roblox describes it.</summary>
public sealed class ClassDescriptor
{
    public required string Name { get; init; }

    public required string? Superclass { get; init; }

    public required IReadOnlySet<string> Tags { get; init; }

    public required IReadOnlyDictionary<string, PropertyDescriptor> Properties { get; init; }

    /// <summary>Defaults, keyed by canonical property name and still in the database's encoding.</summary>
    public required IReadOnlyDictionary<string, JsonElement> Defaults { get; init; }

    public bool IsService => Tags.Contains("Service");
}

/// <summary>
/// Roblox's reflection database: every class, property, default and enum.
/// </summary>
/// <remarks>
/// Loaded once from a compressed embedded resource. See <c>ReflectionDatabase.md</c> for
/// where the data comes from, its licence, and what it does not carry.
///
/// This exists because the alternative was a hand-written table, and a hand-written table
/// would be a guess. Which properties Roblox hides, what they are aliases for, and what
/// they default to are facts with exact answers, and getting them approximately right is
/// worse than useless for a tool whose purpose is to tell you what a script really does.
/// </remarks>
public static class RobloxReflection
{
    private const string ResourceName = "Emulator.Core.Roblox.ReflectionDatabase.json.gz";

    private static readonly Lazy<IReadOnlyDictionary<string, ClassDescriptor>> LazyClasses =
        new(LoadClasses, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> LazyEnums =
        new(LoadEnums, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyDictionary<string, ClassDescriptor> Classes => LazyClasses.Value;

    /// <summary>Every Roblox enum: type name -> item name -> Roblox's own numeric value.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Enums => LazyEnums.Value;

    /// <summary>
    /// The name of the item of <paramref name="enumType"/> whose value is
    /// <paramref name="value"/>, or null.
    /// </summary>
    /// <remarks>
    /// A default is recorded as Roblox's numeric value, and the emulator's enums are a
    /// projection of this same database, so the two agree: this lookup is a translation
    /// between two consistent sets rather than a bridge across a disagreement, which is
    /// what it was while <c>RobloxEnums</c> numbered its items positionally. Going by
    /// name is still the right habit - it is what keeps a refreshed database from
    /// silently renumbering anything underneath the emulator.
    /// </remarks>
    public static string? EnumItemName(string enumType, long value)
    {
        if (!Enums.TryGetValue(enumType, out IReadOnlyDictionary<string, int>? items))
            return null;

        foreach ((string name, int itemValue) in items)
        {
            if (itemValue == value)
                return name;
        }

        return null;
    }

    public static ClassDescriptor? Class(string className) =>
        Classes.TryGetValue(className, out ClassDescriptor? descriptor) ? descriptor : null;

    /// <summary>The class and its ancestors, nearest first.</summary>
    public static IEnumerable<ClassDescriptor> Ancestry(string className)
    {
        ClassDescriptor? current = Class(className);

        while (current is not null)
        {
            yield return current;
            current = current.Superclass is null ? null : Class(current.Superclass);
        }
    }

    /// <summary>
    /// Finds <paramref name="propertyName"/> on <paramref name="className"/> or any
    /// ancestor, or null if no such property exists.
    /// </summary>
    public static PropertyDescriptor? FindProperty(string className, string propertyName)
    {
        foreach (ClassDescriptor descriptor in Ancestry(className))
        {
            if (descriptor.Properties.TryGetValue(propertyName, out PropertyDescriptor? property))
                return property;
        }

        return null;
    }

    /// <summary>
    /// The default of <paramref name="canonicalName"/> for <paramref name="className"/>,
    /// still in the database's encoding, or null if the database records none.
    /// </summary>
    /// <remarks>
    /// Walks the ancestry because a default is recorded on the concrete class that has
    /// one: <c>BasePart</c> is abstract and carries almost none, while <c>Part</c> carries
    /// the lot. Always look the default up by the canonical name — an alias has no default
    /// of its own.
    /// </remarks>
    public static JsonElement? DefaultValue(string className, string canonicalName)
    {
        foreach (ClassDescriptor descriptor in Ancestry(className))
        {
            if (descriptor.Defaults.TryGetValue(canonicalName, out JsonElement value))
                return value;
        }

        return null;
    }

    public static bool IsA(string className, string ancestorName) =>
        Ancestry(className).Any(c => c.Name == ancestorName);

    private const string ApiDumpResourceName = "Emulator.Core.Roblox.RobloxApiDump.json.gz";

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyDictionary<string, ApiMember>>> LazyMembers =
        new(LoadMembers, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// The member <paramref name="memberName"/> of <paramref name="className"/> as Roblox's API
    /// dump declares it, inherited ones included, or null if Roblox defines no such member there.
    /// </summary>
    /// <remarks>
    /// rbx-dom carries only properties that serialise, so the members come from Roblox's own
    /// API dump of the same build (see <c>RobloxApiDump.md</c>). A class the dump lacks but
    /// rbx-dom has answers with its nearest ancestor that the dump knows, so it never has fewer
    /// members than its superclass. <see cref="ThreadIdentity"/> says which threads have the
    /// security level.
    /// </remarks>
    public static ApiMember? Member(string className, string memberName)
    {
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, ApiMember>> members = LazyMembers.Value;

        if (members.TryGetValue(className, out IReadOnlyDictionary<string, ApiMember>? own))
            return own.TryGetValue(memberName, out ApiMember found) ? found : null;

        foreach (ClassDescriptor descriptor in Ancestry(className))
        {
            if (members.TryGetValue(descriptor.Name, out IReadOnlyDictionary<string, ApiMember>? inherited))
                return inherited.TryGetValue(memberName, out ApiMember found) ? found : null;
        }

        return null;
    }

    public static string? EventSecurity(string className, string eventName) =>
        Member(className, eventName) is { Kind: ApiMemberKind.Event } member ? member.Security : null;

    public static bool HasEvent(string className, string eventName) =>
        EventSecurity(className, eventName) is not null;

    /// <summary>Each class with every member it has, its ancestors' included.</summary>
    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, ApiMember>> LoadMembers()
    {
        Assembly assembly = typeof(RobloxReflection).Assembly;

        using Stream compressed = assembly.GetManifestResourceStream(ApiDumpResourceName)
            ?? throw new InvalidOperationException(
                $"the embedded resource '{ApiDumpResourceName}' is missing; check the EmbeddedResource item in Emulator.Core.csproj");

        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using JsonDocument document = JsonDocument.Parse(gzip);

        (string Field, ApiMemberKind Kind)[] kinds =
        [
            ("Events", ApiMemberKind.Event),
            ("Functions", ApiMemberKind.Function),
            ("Properties", ApiMemberKind.Property),
            ("Callbacks", ApiMemberKind.Callback),
        ];

        var superclasses = new Dictionary<string, string?>(StringComparer.Ordinal);
        var own = new Dictionary<string, Dictionary<string, ApiMember>>(StringComparer.Ordinal);

        foreach (JsonProperty entry in document.RootElement.GetProperty("Classes").EnumerateObject())
        {
            superclasses[entry.Name] = entry.Value.GetProperty("Superclass").GetString();

            var members = new Dictionary<string, ApiMember>(StringComparer.Ordinal);
            foreach ((string field, ApiMemberKind kind) in kinds)
            {
                foreach (JsonProperty item in entry.Value.GetProperty(field).EnumerateObject())
                {
                    // "Read", or "Read/Write" where a property's two levels differ.
                    string[] levels = item.Value.GetString()!.Split('/');
                    members[item.Name] = new ApiMember(kind, levels[0], levels[^1]);
                }
            }

            own[entry.Name] = members;
        }

        var result = new Dictionary<string, IReadOnlyDictionary<string, ApiMember>>(StringComparer.Ordinal);

        foreach (string name in own.Keys)
        {
            var all = new Dictionary<string, ApiMember>(StringComparer.Ordinal);

            // Nearest first, so a member a subclass redeclares keeps the subclass's level.
            for (string? current = name; current is not null && own.ContainsKey(current); current = superclasses[current])
            {
                foreach ((string memberName, ApiMember member) in own[current])
                    all.TryAdd(memberName, member);
            }

            result[name] = all;
        }

        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> LoadEnums()
    {
        using JsonDocument document = OpenDatabase();

        JsonElement enums = document.RootElement.GetProperty("Enums");
        var result = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);

        foreach (JsonProperty entry in enums.EnumerateObject())
        {
            var items = new Dictionary<string, int>(StringComparer.Ordinal);

            // Enum descriptors use lower-case keys, unlike everything else in the file.
            foreach (JsonProperty item in entry.Value.GetProperty("items").EnumerateObject())
                items[item.Name] = item.Value.GetInt32();

            result[entry.Name] = items;
        }

        return result;
    }

    private static JsonDocument OpenDatabase()
    {
        Assembly assembly = typeof(RobloxReflection).Assembly;

        using Stream? compressed = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"the embedded resource '{ResourceName}' is missing; check the EmbeddedResource item in Emulator.Core.csproj");

        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        return JsonDocument.Parse(gzip);
    }

    private static IReadOnlyDictionary<string, ClassDescriptor> LoadClasses()
    {
        using JsonDocument document = OpenDatabase();

        JsonElement classes = document.RootElement.GetProperty("Classes");
        var result = new Dictionary<string, ClassDescriptor>(StringComparer.Ordinal);

        foreach (JsonProperty entry in classes.EnumerateObject())
            result[entry.Name] = ReadClass(entry.Name, entry.Value);

        return result;
    }

    private static ClassDescriptor ReadClass(string name, JsonElement value)
    {
        var properties = new Dictionary<string, PropertyDescriptor>(StringComparer.Ordinal);

        foreach (JsonProperty entry in value.GetProperty("Properties").EnumerateObject())
            properties[entry.Name] = ReadProperty(entry.Name, name, entry.Value);

        var defaults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (JsonProperty entry in value.GetProperty("DefaultProperties").EnumerateObject())
            defaults[entry.Name] = entry.Value.Clone(); // the JsonDocument is disposed below

        // "<<<ROOT>>>" marks the top of the tree; treat it as no superclass.
        string? superclass = value.GetProperty("Superclass").GetString();
        if (superclass is "<<<ROOT>>>" or "")
            superclass = null;

        return new ClassDescriptor
        {
            Name = name,
            Superclass = superclass,
            Tags = ReadTags(value),
            Properties = properties,
            Defaults = defaults,
        };
    }

    private static PropertyDescriptor ReadProperty(string name, string owner, JsonElement value)
    {
        // DataType is {"Value": "Float32"} or {"Enum": "PartType"}.
        JsonElement dataType = value.GetProperty("DataType");
        bool isEnum = dataType.TryGetProperty("Enum", out JsonElement enumName);
        string typeName = (isEnum ? enumName : dataType.GetProperty("Value")).GetString() ?? "";

        // Kind is {"Canonical": {...}} or {"Alias": {"AliasFor": "Size"}}. An alias is a
        // second name for another property, and the value lives under that other name.
        string canonical = name;

        if (value.GetProperty("Kind").TryGetProperty("Alias", out JsonElement alias))
            canonical = alias.GetProperty("AliasFor").GetString() ?? name;

        return new PropertyDescriptor(
            name,
            owner,
            canonical,
            ParseScriptability(value.GetProperty("Scriptability").GetString()),
            typeName,
            isEnum,
            ReadTags(value));
    }

    private static IReadOnlySet<string> ReadTags(JsonElement value)
    {
        if (!value.TryGetProperty("Tags", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array)
            return new HashSet<string>(StringComparer.Ordinal);

        var result = new HashSet<string>(StringComparer.Ordinal);

        foreach (JsonElement tag in tags.EnumerateArray())
        {
            if (tag.ValueKind == JsonValueKind.String && tag.GetString() is { } text)
                result.Add(text);
        }

        return result;
    }

    private static Scriptability ParseScriptability(string? value) => value switch
    {
        "ReadWrite" => Scriptability.ReadWrite,
        "Read" => Scriptability.Read,
        "Write" => Scriptability.Write,
        "Custom" => Scriptability.Custom,
        _ => Scriptability.None,
    };
}
