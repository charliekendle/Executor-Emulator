using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// <c>PVInstance:GetPivot</c> and <c>PivotTo</c>, and the properties that are views on a
/// part's CFrame: <c>Position</c>, <c>Orientation</c>, <c>Rotation</c> and a model's
/// <c>WorldPivot</c>.
/// </summary>
/// <remarks>
/// These belong together because they are the same fact. Roblox stores one CFrame per part
/// and derives the rest, which is why the reflection database has a default for
/// <c>Part.CFrame</c> and none for <c>Position</c>: rbx-dom records what serialises, and
/// <c>Position</c> does not. Reading it answered nil here, and a comment in
/// <c>PushPropertyValue</c> called that "the honest answer rather than a made-up zero" - it
/// was not, because the answer was knowable from the CFrame all along. A script that sets
/// <c>Position</c> and reads <c>CFrame</c> back, or the other way round, saw two unrelated
/// values.
///
/// All of it is measured against a real client:
/// <list type="bullet">
/// <item><c>GetPivot</c> on a part is <c>CFrame * PivotOffset</c>, and <c>PivotTo(target)</c>
/// therefore sets the CFrame to <c>target * PivotOffset:Inverse()</c> - with a PivotOffset
/// of (0, 10, 0) and a CFrame at (4, 5, 6), <c>PivotTo((20, 0, 0))</c> leaves the part at
/// (20, -10, 0).</item>
/// <item>The move carries every descendant part with it, so a child 5 studs in front stays
/// 5 studs in front.</item>
/// <item>A model's pivot is its <c>WorldPivot</c> if one was set, else its
/// <c>PrimaryPart</c>'s pivot, else the centre of its bounding box, else the origin. After
/// <c>PivotTo</c> its <c>WorldPivot</c> is the target.</item>
/// <item>Writing <c>Position</c> or <c>CFrame</c> fires <c>Changed</c> five times, for
/// CFrame, Position, AssemblyCenterOfMass, Orientation and Rotation in that order.</item>
/// </list>
/// </remarks>
public sealed partial class RobloxApi
{
    private int _pivotMethodsRef = -1;

    /// <summary>
    /// The properties a real client raises <c>Changed</c> for when a part moves, in the
    /// order it raises them.
    /// </summary>
    private static readonly string[] MovedProperties =
        ["CFrame", "Position", "AssemblyCenterOfMass", "Orientation", "Rotation"];

    private static bool IsPivotMethod(RobloxInstance self, string key) =>
        key is "GetPivot" or "PivotTo" && self.IsA("PVInstance");

    /// <summary>
    /// Whether <paramref name="key"/> is a part's view on its own CFrame rather than a
    /// property of its own.
    /// </summary>
    private static bool IsDerivedFromCFrame(RobloxInstance self, string key) => key switch
    {
        "Position" or "Orientation" or "Rotation" => self.IsA("BasePart"),
        "WorldPivot" => self.IsA("Model"),
        _ => false,
    };

    private void InstallPivotMethods(Lua L)
    {
        L.CreateTable(0, 2);

        L.SetHostFunction(-1, "GetPivot", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            return PushCFrame(lua, PivotOf(lua, self)) ? 1 : -1;
        });

        L.SetHostFunction(-1, "PivotTo", PivotTo);

        _pivotMethodsRef = L.Ref(-1);
        L.Pop();
    }

    private int PivotTo(Lua L)
    {
        RobloxInstance self = _bridge.CheckInstance(L, 1);

        if (L.IsNoneOrNil(2))
            return L.RaiseError("Argument 1 missing or nil");

        if (ValueComponents(L, 2, "CFrame") is not { } target)
            return L.RaiseError($"Unable to cast {ValueTypeName(L, 2)} to CoordinateFrame");

        double[] delta = CFrameMath.Multiply(target, CFrameMath.Inverse(PivotOf(L, self)));

        foreach (RobloxInstance part in PartsOf(self))
        {
            if (ReadComponents(L, part, "CFrame", "CFrame") is not { } current)
                continue;

            if (!SetCFrame(L, part, CFrameMath.Multiply(delta, current)))
                return -1;
        }

        // A model remembers where it was pivoted to; a part's pivot is its CFrame again.
        if (self.IsA("Model") && !StoreValueComponents(L, self, "WorldPivot", "CFrame", target))
            return -1;

        return 0;
    }

    /// <summary>Where <paramref name="self"/> is pivoted, in world space.</summary>
    private double[] PivotOf(Lua L, RobloxInstance self)
    {
        if (self.IsA("BasePart"))
        {
            double[] frame = ReadComponents(L, self, "CFrame", "CFrame") ?? CFrameMath.Identity;
            double[] offset = ReadComponents(L, self, "PivotOffset", "CFrame") ?? CFrameMath.Identity;

            return CFrameMath.Multiply(frame, offset);
        }

        if (!self.IsA("Model"))
            return CFrameMath.Identity;

        // The stored value only: reading WorldPivot through the property path comes back
        // here, because a model with none derives it from this.
        if (StoredComponents(L, self, "WorldPivot", "CFrame") is { } pivot)
            return pivot;

        if (self.Properties.GetValueOrDefault("PrimaryPart") is RobloxInstance primary && !primary.IsDestroyed)
            return PivotOf(L, primary);

        return BoundingBoxCentre(L, self);
    }

    /// <summary>
    /// The centre of a model's bounding box, which is what a real client pivots an
    /// unprimed model about.
    /// </summary>
    /// <remarks>
    /// Measured for parts whose rotation is the identity: two 2-stud parts at 0 and 4
    /// pivot about (2, 0, 0), and making the second 4 studs wide moves that to
    /// (2.5, 0, 0) - the box's centre, not the average of the positions.
    ///
    /// A rotated part is **not** matched and says so. A real client answers
    /// (3.555, 0, 1.591) for a 10-stud part turned 45 degrees beside a 1-stud part at
    /// (10, 0, 0), and an axis-aligned box of the rotated extents gives (3.306, 0, 0): the
    /// box a real client uses there is itself oriented, and working out by what was not
    /// attempted. Guessing would be worse than reporting it.
    /// </remarks>
    private double[] BoundingBoxCentre(Lua L, RobloxInstance model)
    {
        double[] min = [double.MaxValue, double.MaxValue, double.MaxValue];
        double[] max = [double.MinValue, double.MinValue, double.MinValue];
        bool any = false;
        bool rotated = false;

        foreach (RobloxInstance part in model.GetDescendants())
        {
            if (!part.IsA("BasePart"))
                continue;

            double[] frame = ReadComponents(L, part, "CFrame", "CFrame") ?? CFrameMath.Identity;
            double[] size = ReadComponents(L, part, "Size", "Vector3") ?? [4, 1, 2];

            rotated |= !IsUnrotated(frame);
            any = true;

            for (int axis = 0; axis < 3; axis++)
            {
                double extent = 0;

                for (int j = 0; j < 3; j++)
                    extent += Math.Abs(frame[3 + (axis * 3) + j]) * (size[j] / 2);

                min[axis] = Math.Min(min[axis], frame[axis] - extent);
                max[axis] = Math.Max(max[axis], frame[axis] + extent);
            }
        }

        if (!any)
            return CFrameMath.Identity;

        if (rotated)
        {
            _context.NoteApproximated(
                "Model:GetPivot",
                "a model with no PrimaryPart and a rotated part in it pivots about the centre of an " +
                "axis-aligned box here; a real client's box is oriented, and the two differ");
        }

        return [(min[0] + max[0]) / 2, (min[1] + max[1]) / 2, (min[2] + max[2]) / 2,
            1, 0, 0, 0, 1, 0, 0, 0, 1];
    }

    private static bool IsUnrotated(double[] frame)
    {
        for (int i = 0; i < 9; i++)
        {
            double expected = i % 4 == 0 ? 1 : 0;

            if (Math.Abs(frame[3 + i] - expected) > 1e-6)
                return false;
        }

        return true;
    }

    /// <summary>The instance itself where it is a part, and every descendant part.</summary>
    private static IEnumerable<RobloxInstance> PartsOf(RobloxInstance self)
    {
        if (self.IsA("BasePart"))
            yield return self;

        foreach (RobloxInstance descendant in self.GetDescendants())
        {
            if (descendant.IsA("BasePart"))
                yield return descendant;
        }
    }

    // ------------------------------------------------- the derived properties

    /// <summary>
    /// Pushes a property that is a view on the CFrame rather than a stored value.
    /// </summary>
    private bool PushDerivedFromCFrame(Lua L, RobloxInstance self, string key)
    {
        if (key == "WorldPivot")
            return PushCFrame(L, PivotOf(L, self));

        double[] frame = ReadComponents(L, self, "CFrame", "CFrame") ?? CFrameMath.Identity;

        double[] components = key switch
        {
            "Position" => CFrameMath.Position(frame),
            "Orientation" => CFrameMath.Orientation(frame),
            _ => CFrameMath.Rotation(frame),
        };

        return PushComponents(L, "Vector3", components);
    }

    /// <summary>
    /// Writes a view on the CFrame by writing the CFrame, which is where a real client
    /// keeps it.
    /// </summary>
    private int WriteDerivedFromCFrame(Lua L, RobloxInstance self, string key, int idx)
    {
        if (key == "WorldPivot")
        {
            if (ValueComponents(L, idx, "CFrame") is not { } pivot)
                return L.RaiseError($"Unable to cast {ValueTypeName(L, idx)} to CoordinateFrame");

            return StoreValueComponents(L, self, "WorldPivot", "CFrame", pivot) ? 0 : -1;
        }

        if (ValueComponents(L, idx, "Vector3") is not { } value)
            return L.RaiseError($"Unable to cast {ValueTypeName(L, idx)} to Vector3");

        double[] frame = ReadComponents(L, self, "CFrame", "CFrame") ?? CFrameMath.Identity;

        double[] updated = key switch
        {
            "Position" => CFrameMath.WithPosition(frame, value[0], value[1], value[2]),
            "Orientation" => CFrameMath.WithPosition(
                CFrameMath.FromOrientation(value[0], value[1], value[2]), frame[0], frame[1], frame[2]),
            _ => CFrameMath.WithPosition(
                CFrameMath.FromRotation(value[0], value[1], value[2]), frame[0], frame[1], frame[2]),
        };

        return SetCFrame(L, self, updated) ? 0 : -1;
    }

    /// <summary>
    /// Stores a part's CFrame and raises the <c>Changed</c> a real client raises for a
    /// part that moved.
    /// </summary>
    private bool SetCFrame(Lua L, RobloxInstance part, double[] frame)
    {
        return StoreValueComponents(L, part, "CFrame", "CFrame", frame);
    }

    // ------------------------------------------------------------- plumbing

    /// <summary>
    /// Builds a value type from its components and stores it as a property, as an
    /// ordinary write would.
    /// </summary>
    private bool StoreValueComponents(
        Lua L, RobloxInstance instance, string key, string typeName, double[] components)
    {
        int before = L.Top;

        try
        {
            if (!PushComponents(L, typeName, components))
                return false;

            if (WriteProperty(L, instance, key, L.Top) && key == "CFrame")
                RaiseMoved(instance);

            return true;
        }
        finally
        {
            if (L.Top > before)
                L.Pop(L.Top - before);
        }
    }

    /// <summary>
    /// Raises <c>Changed</c> for the views on a part's CFrame, which a real client raises
    /// whenever the part moves - whether the script wrote the CFrame, the Position or
    /// neither and called <c>PivotTo</c>. <c>WriteProperty</c> has already raised the
    /// CFrame's own.
    /// </summary>
    private static void RaiseMoved(RobloxInstance part)
    {
        foreach (string property in MovedProperties)
        {
            if (property != "CFrame")
                part.RaiseChanged(property);
        }
    }

    private bool PushCFrame(Lua L, double[] components) => PushComponents(L, "CFrame", components);

    /// <summary>
    /// A property's components, stored value or database default alike, or null when it is
    /// not the type asked for.
    /// </summary>
    private double[]? ReadComponents(Lua L, RobloxInstance instance, string key, string typeName)
    {
        if (RobloxReflection.FindProperty(instance.ClassName, key) is not { } property)
            return null;

        int before = L.Top;

        try
        {
            if (PushPropertyValue(L, instance, property) is not null)
                return null;

            return ValueComponents(L, L.Top, typeName);
        }
        finally
        {
            L.Top = before;
        }
    }

    /// <summary>
    /// A property's components as they were stored, ignoring the database default and the
    /// derivation - which is what a derivation itself has to read, or it recurses.
    /// </summary>
    private double[]? StoredComponents(Lua L, RobloxInstance instance, string key, string typeName)
    {
        if (!instance.Properties.TryGetValue(key, out object? stored) || stored is not LuaValueRef reference)
            return null;

        return _bridge.ReadValue(L, reference) is { } value && value.TypeName == typeName
            ? [.. value.Components]
            : null;
    }

    private double[]? ValueComponents(Lua L, int idx, string typeName) =>
        _bridge.ReadValueAt(L, idx) is { } value && value.TypeName == typeName ? [.. value.Components] : null;

    /// <summary>
    /// What to call the value at <paramref name="idx"/> in a cast error: the Roblox value
    /// type where it is one, and the Luau type otherwise.
    /// </summary>
    private string ValueTypeName(Lua L, int idx)
    {
        if (_bridge.ReadValueAt(L, idx) is { } known)
            return known.TypeName;

        int top = L.Top;

        try
        {
            // The rest of the value types name themselves in their metatable, read raw so that
            // nothing of a script's runs.
            return L.GetMetatable(idx) && L.RawGetField(-1, "__type") == LuaType.String
                ? L.ToStringValue(-1)!
                : L.TypeName(idx);
        }
        finally
        {
            L.Pop(L.Top - top);
        }
    }
}
