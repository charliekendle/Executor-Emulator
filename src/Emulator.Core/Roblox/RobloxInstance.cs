namespace Emulator.Core.Roblox;

/// <summary>Held on an instance, and copied with it by <c>Clone</c>.</summary>
internal interface IInstanceState
{
    IInstanceState Clone();
}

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
    private static long _shapeVersion;

    /// <summary>
    /// Moves whenever any instance is renamed or reparented, which is what tells the GUI
    /// layout that a tree it has measured may have changed.
    /// </summary>
    /// <remarks>
    /// One counter for the process rather than one per tree: an instance does not know which
    /// tree it is in, and a second environment only costs the first an unneeded relayout.
    /// </remarks>
    internal static long ShapeVersion => Interlocked.Read(ref _shapeVersion);

    private readonly List<RobloxInstance> _children = [];
    private RobloxInstance? _parent;
    private string _name;

    public RobloxInstance(string className, string? name = null)
    {
        ClassName = className;
        _name = name ?? DefaultInstanceNames.For(className);
    }

    public string ClassName { get; }

    public string Name
    {
        get => _name;
        set
        {
            if (string.Equals(_name, value, StringComparison.Ordinal))
                return;

            _name = value;
            Interlocked.Increment(ref _shapeVersion);
            RaiseChanged("Name");
        }
    }

    /// <summary>
    /// Whether <see cref="Clone"/> copies this instance. True until something sets it.
    /// </summary>
    public bool Archivable => Properties.GetValueOrDefault("Archivable") is not false;

    /// <summary>Set for services, which cannot be reparented or destroyed.</summary>
    public bool IsService { get; init; }

    public bool IsDestroyed { get; private set; }

    public IReadOnlyList<RobloxInstance> Children => _children;

    public Dictionary<string, object?> Properties { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, object?> Attributes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// What an instance holds that is not a property: a curve's keys, a path's points.
    /// </summary>
    internal IInstanceState? State { get; set; }

    /// <summary>
    /// What a script assigned to this instance's callback members, <c>OnInvoke</c> and the like.
    /// </summary>
    /// <remarks>
    /// Apart from <see cref="Properties"/> because a callback is not one: in a real client it
    /// cannot be read, does not raise <c>Changed</c> and is left behind by <see cref="Clone"/>.
    /// </remarks>
    internal Dictionary<string, object?> Callbacks { get; } = new(StringComparer.Ordinal);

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

    /// <summary>
    /// Called on the root of a tree when a subtree enters it (true) or leaves it (false),
    /// so CollectionService can fire its tag signals for what moved.
    /// </summary>
    /// <remarks>
    /// Set on the DataModel and nowhere else, which is the whole point: a move between two
    /// detached trees notifies nobody, and the roots are compared before either is called,
    /// so a move within the DataModel is silent as it is in Roblox.
    /// </remarks>
    internal Action<RobloxInstance, bool>? SubtreeChanged { get; set; }

    /// <summary>The top of this instance's tree, which is itself when it has no parent.</summary>
    internal RobloxInstance Root
    {
        get
        {
            RobloxInstance root = this;

            while (root._parent is not null)
                root = root._parent;

            return root;
        }
    }

    public RobloxInstance? Parent
    {
        get => _parent;
        set
        {
            if (ReferenceEquals(_parent, value))
                return;

            if (IsService)
                throw new InvalidOperationException($"the {ClassName} service cannot be reparented");

            // Destroying an instance locks its Parent, which is what stops a script that
            // kept a reference from quietly putting it back.
            if (IsDestroyed)
            {
                throw new InvalidOperationException(
                    $"The Parent property of {Name} is locked, current parent: NULL, new parent {value!.Name}");
            }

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
            Interlocked.Increment(ref _shapeVersion);

            QueueDescendantEvent("DescendantRemoving", previous, value);
            previous?.Signals.GetValueOrDefault("ChildRemoved")?.Queue(this);
            value?.Signals.GetValueOrDefault("ChildAdded")?.Queue(this);
            QueueDescendantEvent("DescendantAdded", value, previous);

            Signals.GetValueOrDefault("AncestryChanged")?.Queue(this, value);

            foreach (RobloxInstance descendant in GetDescendants())
                descendant.Signals.GetValueOrDefault("AncestryChanged")?.Queue(this, value);

            // CollectionService's tag signals fire when a tagged instance enters or leaves
            // the DataModel, not only when its tag changes. Only the roots that differ are
            // told, so the common case - a move from one parent to another inside the
            // DataModel - reaches neither.
            RobloxInstance? leftRoot = previous?.Root;
            RobloxInstance? joinedRoot = value?.Root;

            if (!ReferenceEquals(leftRoot, joinedRoot))
            {
                leftRoot?.SubtreeChanged?.Invoke(this, false);
                joinedRoot?.SubtreeChanged?.Invoke(this, true);
            }

            RaiseChanged("Parent");
        }
    }

    /// <summary>
    /// Queues a descendant event for this instance and everything under it, on each
    /// instance from <paramref name="from"/> upwards that is not also above
    /// <paramref name="other"/>.
    /// </summary>
    /// <remarks>
    /// Stopping there is what makes a move within a tree silent at the top of it: an
    /// ancestor of both parents has neither gained nor lost a descendant.
    /// </remarks>
    private void QueueDescendantEvent(string signalName, RobloxInstance? from, RobloxInstance? other)
    {
        for (RobloxInstance? ancestor = from;
             ancestor is not null && !ancestor.IsSelfOrAncestorOf(other);
             ancestor = ancestor._parent)
        {
            if (!ancestor.Signals.TryGetValue(signalName, out RobloxSignal? signal) || signal.ConnectionCount == 0)
                continue;

            signal.Queue(this);

            foreach (RobloxInstance descendant in GetDescendants())
                signal.Queue(descendant);
        }
    }

    private bool IsSelfOrAncestorOf(RobloxInstance? other)
    {
        for (RobloxInstance? current = other; current is not null; current = current._parent)
        {
            if (ReferenceEquals(current, this))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Raises <c>Changed</c> and <c>GetPropertyChangedSignal</c> for a property that has
    /// just taken a new value.
    /// </summary>
    public void RaiseChanged(string property)
    {
        Signals.GetValueOrDefault("Changed")?.Queue(property);
        Signals.GetValueOrDefault($"Changed:{property}")?.Queue();
    }

    /// <summary>Raises <c>AttributeChanged</c> and <c>GetAttributeChangedSignal</c>.</summary>
    public void RaiseAttributeChanged(string attribute)
    {
        Signals.GetValueOrDefault("AttributeChanged")?.Queue(attribute);
        Signals.GetValueOrDefault($"AttributeChanged:{attribute}")?.Queue();
    }

    public RobloxSignal GetOrCreateSignal(string name)
    {
        if (!Signals.TryGetValue(name, out RobloxSignal? signal))
        {
            signal = new RobloxSignal($"{Name}.{name}")
            {
                EventName = name,
                Owner = this,
                Security = RobloxReflection.EventSecurity(ClassName, name) ?? "None",
            };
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

        Signals.GetValueOrDefault("Destroying")?.Queue();

        // In the order Roblox documents: unparent, lock, disconnect, then the children.
        // Taking the children first would fire ChildRemoved here for each of them, and
        // leave nothing under this instance for DescendantRemoving to report.
        Parent = null;
        IsDestroyed = true;

        foreach (RobloxSignal signal in Signals.Values)
            signal.DisconnectAll();

        // Snapshot first: Destroy mutates the child list through the Parent setter.
        foreach (RobloxInstance child in _children.ToArray())
            child.Destroy();
    }

    /// <summary>
    /// Copies this instance and its descendants, leaving out any descendant that is not
    /// <see cref="Archivable"/>. Whether this one is, is for the caller to check.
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
        copy.State = State?.Clone();

        foreach (RobloxInstance child in _children)
        {
            if (!child.Archivable)
                continue;

            RobloxInstance childCopy = child.Clone(copyValue);
            childCopy.Parent = copy;
        }

        return copy;
    }

    public override string ToString() => Name;
}
