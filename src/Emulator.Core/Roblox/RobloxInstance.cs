namespace Emulator.Core.Roblox;

/// <summary>
/// An emulated Roblox Instance.
/// </summary>
/// <remarks>
/// The managed graph is the source of truth; the Luau side is a thin userdata handle
/// onto these objects (see <see cref="InstanceBridge"/>). Keeping the model in C# means
/// the Environment Explorer can render the tree without running any Luau, and it keeps
/// parent/child bookkeeping in one place.
///
/// Property storage is a loose dictionary rather than real typed properties. Roblox has
/// thousands of properties across hundreds of classes, and reproducing that surface is
/// not the point of this tool - a script that sets <c>Part.BrickColor</c> gets its value
/// back, which is enough for the script to proceed and be analysed.
/// </remarks>
public sealed class RobloxInstance
{
    private readonly List<RobloxInstance> _children = [];
    private RobloxInstance? _parent;

    public RobloxInstance(string className, string? name = null)
    {
        ClassName = className;
        Name = name ?? className;
    }

    public string ClassName { get; }

    public string Name { get; set; }

    /// <summary>Set for services, which cannot be reparented or destroyed.</summary>
    public bool IsService { get; init; }

    public bool IsDestroyed { get; private set; }

    public IReadOnlyList<RobloxInstance> Children => _children;

    public Dictionary<string, object?> Properties { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, object?> Attributes { get; } = new(StringComparer.Ordinal);

    /// <summary>Signals created for this instance, keyed by member name.</summary>
    public Dictionary<string, RobloxSignal> Signals { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// CollectionService tags on this instance.
    /// </summary>
    /// <remarks>
    /// Held on the instance rather than in a table inside CollectionService because that
    /// is where Roblox keeps them: the <c>Tags</c> property is on Instance, and
    /// <c>Clone</c> copies them. A set, because adding a tag twice adds one tag.
    /// </remarks>
    public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);

    public RobloxInstance? Parent
    {
        get => _parent;
        set
        {
            if (ReferenceEquals(_parent, value))
                return;

            if (IsService)
                throw new InvalidOperationException($"the {ClassName} service cannot be reparented");

            // Reparenting into your own subtree would build a cycle that every tree walk
            // here would then loop on forever.
            for (RobloxInstance? ancestor = value; ancestor is not null; ancestor = ancestor._parent)
            {
                if (ReferenceEquals(ancestor, this))
                    throw new InvalidOperationException($"setting Parent of {Name} would create a circular reference");
            }

            RobloxInstance? previous = _parent;
            previous?._children.Remove(this);

            _parent = value;
            value?._children.Add(this);

            previous?.Signals.GetValueOrDefault("ChildRemoved")?.Queue(this);
            value?.Signals.GetValueOrDefault("ChildAdded")?.Queue(this);
            Signals.GetValueOrDefault("AncestryChanged")?.Queue(this, value);
        }
    }

    public RobloxSignal GetOrCreateSignal(string name)
    {
        if (!Signals.TryGetValue(name, out RobloxSignal? signal))
        {
            signal = new RobloxSignal($"{Name}.{name}");
            Signals[name] = signal;
        }

        return signal;
    }

    public RobloxInstance? FindFirstChild(string name, bool recursive = false)
    {
        foreach (RobloxInstance child in _children)
        {
            if (string.Equals(child.Name, name, StringComparison.Ordinal))
                return child;
        }

        if (!recursive)
            return null;

        foreach (RobloxInstance child in _children)
        {
            RobloxInstance? found = child.FindFirstChild(name, recursive: true);
            if (found is not null)
                return found;
        }

        return null;
    }

    public RobloxInstance? FindFirstChildOfClass(string className, bool recursive = false)
    {
        foreach (RobloxInstance child in _children)
        {
            if (string.Equals(child.ClassName, className, StringComparison.Ordinal))
                return child;
        }

        if (!recursive)
            return null;

        foreach (RobloxInstance child in _children)
        {
            RobloxInstance? found = child.FindFirstChildOfClass(className, recursive: true);
            if (found is not null)
                return found;
        }

        return null;
    }

    public RobloxInstance? FindFirstAncestor(string name)
    {
        for (RobloxInstance? ancestor = _parent; ancestor is not null; ancestor = ancestor._parent)
        {
            if (string.Equals(ancestor.Name, name, StringComparison.Ordinal))
                return ancestor;
        }

        return null;
    }

    public IEnumerable<RobloxInstance> GetDescendants()
    {
        foreach (RobloxInstance child in _children)
        {
            yield return child;

            foreach (RobloxInstance descendant in child.GetDescendants())
                yield return descendant;
        }
    }

    /// <summary>
    /// Tests class membership against the emulated class hierarchy.
    /// </summary>
    /// <remarks>
    /// Backed by <see cref="RobloxClassHierarchy"/>, which covers the classes this
    /// emulator creates rather than the whole Roblox API. An unknown class falls back to
    /// an exact name match, so <c>IsA</c> never claims a relationship it cannot support.
    /// </remarks>
    public bool IsA(string className) => RobloxClassHierarchy.IsA(ClassName, className);

    public string GetFullName()
    {
        if (_parent is null)
            return Name;

        var parts = new List<string>();
        for (RobloxInstance? current = this; current is not null; current = current._parent)
            parts.Add(current.Name);

        parts.Reverse();

        // Roblox omits the DataModel itself from GetFullName. Test the class, not the
        // name: the DataModel is named after the place, so a name check would only work
        // when the place happened to be called "game".
        RobloxInstance root = this;
        while (root.Parent is not null)
            root = root.Parent;

        if (parts.Count > 1 && string.Equals(root.ClassName, "DataModel", StringComparison.Ordinal))
            parts.RemoveAt(0);

        return string.Join('.', parts);
    }

    public void Destroy()
    {
        if (IsService)
            throw new InvalidOperationException($"the {ClassName} service cannot be destroyed");

        // Snapshot first: Destroy mutates the child list through the Parent setter.
        foreach (RobloxInstance child in _children.ToArray())
            child.Destroy();

        Parent = null;
        IsDestroyed = true;

        foreach (RobloxSignal signal in Signals.Values)
            signal.DisconnectAll();
    }

    /// <summary>
    /// Copies this instance and its descendants.
    /// </summary>
    /// <param name="copyValue">
    /// Applied to every property and attribute value. A value held as a Luau registry
    /// reference needs a reference of its own in the copy, or the next write to the
    /// original would release the one the copy reads through; the bridge supplies that and
    /// passes everything else along unchanged. Omitted - in a context with no VM to
    /// reference into - the values are shared.
    /// </param>
    public RobloxInstance Clone(Func<object?, object?>? copyValue = null)
    {
        var copy = new RobloxInstance(ClassName, Name);

        foreach (KeyValuePair<string, object?> property in Properties)
            copy.Properties[property.Key] = copyValue is null ? property.Value : copyValue(property.Value);

        foreach (KeyValuePair<string, object?> attribute in Attributes)
            copy.Attributes[attribute.Key] = copyValue is null ? attribute.Value : copyValue(attribute.Value);

        // Roblox's Clone carries the tags over, and code that tags a template and clones
        // it expects the copies to be tagged.
        copy.Tags.UnionWith(Tags);

        foreach (RobloxInstance child in _children)
        {
            RobloxInstance childCopy = child.Clone(copyValue);
            childCopy.Parent = copy;
        }

        return copy;
    }

    public override string ToString() => Name;
}
