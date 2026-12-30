using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// The queries a WorldRoot answers about where its parts are, and a part's mass.
/// </summary>
/// <remarks>
/// Nothing here simulates: a part is where its CFrame says and stays there. The queries need no
/// more than that, because every primitive shape is known from the part's own properties.
/// </remarks>
public sealed partial class RobloxApi
{
    private const double MaxRayLength = 15_000;
    private const double MaxCastLength = 1024;
    private const double MaxCastSize = 512;
    private const double MaxCastRadius = 256;

    private int _spatialMethodsRef = -1;

    private static bool IsSpatialMethod(RobloxInstance self, string key) =>
        (key is "GetMass" or "getMass" && self.IsA("BasePart"))
        || (key is "Raycast" or "Blockcast" or "Spherecast" or "Shapecast" or "GetPartBoundsInBox"
                or "GetPartBoundsInRadius" or "GetPartsInPart" or "FindPartOnRay" or "findPartOnRay"
                or "FindPartOnRayWithIgnoreList" or "FindPartOnRayWithWhitelist"
            && self.IsA("WorldRoot"));

    private void InstallSpatialMethods(Lua L)
    {
        L.NewTable();

        L.SetHostFunction(-1, "Raycast", lua =>
        {
            RobloxInstance world = CheckWorld(lua);
            (Vec3 origin, Vec3 direction) = (CheckVector(lua, 2), CheckVector(lua, 3));
            SpatialFilter filter = ReadFilter(lua, 4, "RaycastParams");

            return PushHit(lua, Cast(lua, world, Solid.Ball(origin, 0), direction, MaxRayLength, filter));
        });

        L.SetHostFunction(-1, "Spherecast", lua =>
        {
            RobloxInstance world = CheckWorld(lua);
            Vec3 centre = CheckVector(lua, 2);
            double radius = lua.CheckNumber(3);
            Vec3 direction = CheckVector(lua, 4);
            SpatialFilter filter = ReadFilter(lua, 5, "RaycastParams");

            if (!(radius >= 0 && radius + filter.Margin <= MaxCastRadius))
                return lua.RaiseError($"Spherecast: the radius must be from 0 to {MaxCastRadius} studs");

            return ShapeCast(lua, "Spherecast", world, Solid.Ball(centre, radius), direction, filter);
        });

        L.SetHostFunction(-1, "Blockcast", lua =>
        {
            RobloxInstance world = CheckWorld(lua);
            double[] frame = CheckFrame(lua, 2);
            Vec3 size = CheckVector(lua, 3);
            Vec3 direction = CheckVector(lua, 4);
            SpatialFilter filter = ReadFilter(lua, 5, "RaycastParams");

            if (!IsCastSize(size, filter.Margin))
                return lua.RaiseError($"Blockcast: each side must be from 0 to {MaxCastSize} studs");

            return ShapeCast(lua, "Blockcast", world, Solid.Block(frame, size), direction, filter);
        });

        L.SetHostFunction(-1, "Shapecast", lua =>
        {
            RobloxInstance world = CheckWorld(lua);
            RobloxInstance part = CheckPart(lua, 2);
            Vec3 direction = CheckVector(lua, 3);
            SpatialFilter filter = ReadFilter(lua, 4, "RaycastParams");

            if (!IsCastSize(SizeOf(lua, part), filter.Margin))
                return lua.RaiseError($"Shapecast: each side must be from 0 to {MaxCastSize} studs");

            return ShapeCast(lua, "Shapecast", world, SolidOf(lua, part), direction, filter);
        });

        L.SetHostFunction(-1, "GetPartBoundsInBox", lua =>
        {
            RobloxInstance world = CheckWorld(lua);
            Solid box = Solid.Block(CheckFrame(lua, 2), CheckVector(lua, 3));
            return PushOverlapping(lua, world, box, ReadFilter(lua, 4, "OverlapParams"), bounds: true);
        });

        L.SetHostFunction(-1, "GetPartBoundsInRadius", lua =>
        {
            RobloxInstance world = CheckWorld(lua);
            Solid ball = Solid.Ball(CheckVector(lua, 2), lua.CheckNumber(3));
            return PushOverlapping(lua, world, ball, ReadFilter(lua, 4, "OverlapParams"), bounds: true);
        });

        L.SetHostFunction(-1, "GetPartsInPart", lua =>
        {
            RobloxInstance world = CheckWorld(lua);
            RobloxInstance part = CheckPart(lua, 2);

            return WorldOf(part) != world
                ? lua.RaiseError($"GetPartsInPart: {part.GetFullName()} is not in {world.GetFullName()}")
                : PushOverlapping(lua, world, SolidOf(lua, part), ReadFilter(lua, 3, "OverlapParams"), bounds: false, part);
        });

        // The three deprecated forms, which differ only in what the third argument is.
        L.SetHostFunction(-1, "FindPartOnRay", lua => FindPartOnRay(lua, include: false));
        L.SetHostFunction(-1, "findPartOnRay", lua => FindPartOnRay(lua, include: false));
        L.SetHostFunction(-1, "FindPartOnRayWithIgnoreList", lua => FindPartOnRay(lua, include: false));
        L.SetHostFunction(-1, "FindPartOnRayWithWhitelist", lua => FindPartOnRay(lua, include: true));

        L.SetHostFunction(-1, "GetMass", PushMassOf);
        L.SetHostFunction(-1, "getMass", PushMassOf);

        _spatialMethodsRef = L.Ref(-1);
        L.Pop();
    }

    // ----------------------------------------------------------- arguments

    private RobloxInstance CheckWorld(Lua L)
    {
        RobloxInstance world = _bridge.CheckInstance(L, 1);
        return world.IsA("WorldRoot") ? world : throw new LuauArgumentException(1, "WorldRoot", world.ClassName);
    }

    private RobloxInstance CheckPart(Lua L, int argument)
    {
        RobloxInstance part = _bridge.CheckInstance(L, argument);
        return part.IsA("BasePart") && part.ClassName != "Terrain"
            ? part
            : throw new LuauArgumentException(argument, "BasePart", part.ClassName);
    }

    private Vec3 CheckVector(Lua L, int argument)
    {
        if (ValueComponents(L, argument, "Vector3") is not { } value)
            throw new LuauArgumentException(argument, "Vector3", ValueTypeName(L, argument));

        var vector = new Vec3(value[0], value[1], value[2]);
        return vector.IsFinite ? vector : throw new LuauArgumentException(argument, "finite Vector3", "nan or inf");
    }

    private double[] CheckFrame(Lua L, int argument)
    {
        if (ValueComponents(L, argument, "CFrame") is not { } frame)
            throw new LuauArgumentException(argument, "CFrame", ValueTypeName(L, argument));

        return frame.All(double.IsFinite)
            ? frame
            : throw new LuauArgumentException(argument, "finite CFrame", "nan or inf");
    }

    private static bool IsCastSize(Vec3 size, double margin) =>
        Math.Min(size.X, Math.Min(size.Y, size.Z)) >= 0
        && Math.Max(size.X, Math.Max(size.Y, size.Z)) + (2 * margin) <= MaxCastSize;

    // ------------------------------------------------------------- filters

    private sealed class SpatialFilter
    {
        /// <summary>The older pair of properties. Null for no filter at all.</summary>
        public HashSet<RobloxInstance>? Listed { get; set; }

        public bool ListedAreIncluded { get; set; }

        public HashSet<RobloxInstance>? Excluded { get; set; }

        public HashSet<RobloxInstance>? Included { get; set; }

        public bool RespectCanCollide { get; set; }

        public bool EveryPart { get; set; }

        public double Margin { get; set; }

        public double SizeGradient { get; set; }

        public int MaxParts { get; set; }

        public double Tolerance { get; set; }

        public bool Accepts(RobloxInstance part)
        {
            if (!EveryPart)
            {
                bool collides = ReadBoolean(part, "CanCollide", true);

                // CanQuery only takes effect on a part that does not collide, as documented.
                if (!collides && (RespectCanCollide || !ReadBoolean(part, "CanQuery", true)))
                    return false;
            }

            return !Holds(Excluded, part)
                && (Included is null || Holds(Included, part))
                && (Listed is null || Holds(Listed, part) == ListedAreIncluded);
        }

        /// <summary>Whether a part is one of the instances or a descendant of one.</summary>
        private static bool Holds(HashSet<RobloxInstance>? instances, RobloxInstance part)
        {
            if (instances is null || instances.Count == 0)
                return false;

            for (RobloxInstance? current = part; current is not null; current = current.Parent)
            {
                if (instances.Contains(current))
                    return true;
            }

            return false;
        }
    }

    private SpatialFilter ReadFilter(Lua L, int argument, string typeName)
    {
        var filter = new SpatialFilter();

        if (L.IsNoneOrNil(argument))
            return filter;

        int before = L.Top;
        L.PushValue(argument);
        L.PushString(typeName);

        if (!CallPrelude(L, "readQuery", 2, 1) || !L.IsTable(-1))
        {
            L.Top = before;
            throw new LuauArgumentException(argument, typeName, ValueTypeName(L, argument));
        }

        int state = L.Top;
        filter.Listed = ReadInstances(L, state, "FilterDescendantsInstances");
        filter.Excluded = ReadInstances(L, state, "ExcludeInstances");
        filter.Included = ReadInstances(L, state, "IncludeInstances");

        L.RawGetField(state, "FilterType");
        filter.ListedAreIncluded = ReadEnumItem(L, -1).ItemName == "Include";

        filter.RespectCanCollide = L.RawGetField(state, "RespectCanCollide") == LuaType.Boolean && L.ToBoolean(-1);
        filter.EveryPart = L.RawGetField(state, "BruteForceAllSlow") == LuaType.Boolean && L.ToBoolean(-1);
        filter.Margin = Number("Margin");
        filter.SizeGradient = Number("SizeGradient");
        filter.MaxParts = (int)Math.Clamp(Number("MaxParts"), 0, int.MaxValue);
        filter.Tolerance = Number("Tolerance");

        if (L.RawGetField(state, "CollisionGroup") == LuaType.String && L.ToStringValue(-1) != "Default")
        {
            _context.NoteApproximated($"{typeName}.CollisionGroup",
                "ignored: collision groups are not emulated, so every part counts as in the Default one");
        }

        L.Top = before;
        return filter;

        double Number(string field) =>
            L.RawGetField(state, field) == LuaType.Number ? L.ToNumber(-1) : 0;
    }

    /// <summary>An array of instances in a field, or null for none. Leaves the array on the stack.</summary>
    private HashSet<RobloxInstance>? ReadInstances(Lua L, int table, string field) =>
        L.RawGetField(table, field) == LuaType.Table ? ReadInstances(L, L.Top) : null;

    private HashSet<RobloxInstance> ReadInstances(Lua L, int array)
    {
        var instances = new HashSet<RobloxInstance>(ReferenceEqualityComparer.Instance);

        for (int i = 1; i <= L.ObjLen(array); i++)
        {
            L.RawGetI(array, i);

            if (_bridge.ToInstance(L, -1) is { } instance)
                instances.Add(instance);

            L.Pop();
        }

        return instances;
    }

    // --------------------------------------------------------------- parts

    private static RobloxInstance? WorldOf(RobloxInstance part)
    {
        RobloxInstance? world = part.Parent;

        while (world is not null && !world.IsA("WorldRoot"))
            world = world.Parent;

        return world;
    }

    /// <summary>
    /// The parts in a world, without those in a WorldModel inside it, which is a world of its
    /// own. Terrain is left out because it is always empty here: nothing can fill it.
    /// </summary>
    private static IEnumerable<RobloxInstance> PartsIn(RobloxInstance world)
    {
        foreach (RobloxInstance child in world.Children)
        {
            if (child.IsA("WorldRoot"))
                continue;

            if (child.IsA("BasePart") && child.ClassName != "Terrain")
                yield return child;

            foreach (RobloxInstance part in PartsIn(child))
                yield return part;
        }
    }

    private double[] FrameOf(Lua L, RobloxInstance part) =>
        ReadComponents(L, part, "CFrame", "CFrame") is { } frame && frame.All(double.IsFinite)
            ? frame
            : CFrameMath.Identity;

    private Vec3 SizeOf(Lua L, RobloxInstance part) =>
        ReadComponents(L, part, "Size", "Vector3") is { } size && size.All(double.IsFinite)
            ? new(Math.Abs(size[0]), Math.Abs(size[1]), Math.Abs(size[2]))
            : new(4, 1, 2);

    /// <summary>The part's shape as an Enum.PartType, or null for one only its asset knows.</summary>
    private string? ShapeOf(Lua L, RobloxInstance part) => part.ClassName switch
    {
        "WedgePart" => "Wedge",
        "CornerWedgePart" => "CornerWedge",
        "MeshPart" when ReadEnum(L, part, "CollisionFidelity") == "Box" => "Block",
        "MeshPart" or "TrussPart" => null,
        _ when part.IsA("PartOperation") => null,
        _ when part.IsA("Part") => ReadEnum(L, part, "Shape"),
        _ => "Block",
    };

    private Solid SolidOf(Lua L, RobloxInstance part)
    {
        string? shape = ShapeOf(L, part);

        if (shape is null)
        {
            _context.NoteApproximated($"{part.ClassName} geometry",
                "its real shape is not known here, so spatial queries take it as its bounding box");
        }

        return Solid.Of(shape ?? "Block", FrameOf(L, part), SizeOf(L, part));
    }

    // --------------------------------------------------------------- casts

    private readonly record struct PartHit(RobloxInstance Part, SolidHit Hit);

    private int ShapeCast(Lua L, string method, RobloxInstance world, Solid shape, Vec3 direction, SpatialFilter filter)
    {
        // Compared with a little room, because a Vector3 is single precision.
        if (direction.Length > MaxCastLength * 1.000001)
            return L.RaiseError($"{method}: the direction must be at most {MaxCastLength} studs long");

        return PushHit(L, Cast(L, world, shape, direction, MaxCastLength, filter));
    }

    private PartHit? Cast(
        Lua L, RobloxInstance world, Solid shape, Vec3 direction, double limit, SpatialFilter filter)
    {
        double length = Math.Min(direction.Length, limit);

        if (!(length > 0))
            return null;

        shape = shape.WithMargin(filter.Margin);

        // A ray has no size to change.
        if (filter.SizeGradient != 0 && shape.Reach > 0)
        {
            throw new NotSupportedException(
                "RaycastParams.SizeGradient is not implemented: a shape that changes size on the way is not cast here");
        }

        Vec3 unit = direction.Unit;
        PartHit? nearest = null;

        foreach (RobloxInstance part in PartsIn(world))
        {
            if (!filter.Accepts(part))
                continue;

            double[] frame = FrameOf(L, part);
            Vec3 size = SizeOf(L, part);
            double within = nearest?.Hit.Distance ?? length;

            // The balls around both first, since most parts are nowhere near.
            Vec3 between = new Vec3(frame[0], frame[1], frame[2]) - shape.Centre;
            double reach = (size.Length / 2) + shape.Reach + 1e-3;
            double along = Math.Clamp(between.Dot(unit), 0, within);

            if ((between - (unit * along)).LengthSquared > reach * reach)
                continue;

            if (shape.Cast(unit, within, SolidOf(L, part)) is { } hit)
                nearest = new(part, hit);
        }

        return nearest;
    }

    private int PushHit(Lua L, PartHit? found)
    {
        if (found is not { } nearest)
        {
            L.PushNil();
            return 1;
        }

        _bridge.PushInstance(L, nearest.Part);
        PushVector(L, nearest.Hit.Position);
        PushVector(L, nearest.Hit.Normal);
        PushEnumItem(L, "Material", ReadEnum(L, nearest.Part, "Material"));
        L.PushNumber((float)nearest.Hit.Distance);
        return CallPrelude(L, "newRaycastResult", 5, 1) ? 1 : -1;
    }

    /// <summary>With the negative zeros a rotation leaves made positive.</summary>
    private static void PushVector(Lua L, Vec3 vector) =>
        L.PushVector((float)vector.X + 0f, (float)vector.Y + 0f, (float)vector.Z + 0f);

    private int FindPartOnRay(Lua L, bool include)
    {
        RobloxInstance world = CheckWorld(L);
        L.CheckTable(2);

        L.RawGetField(2, "Origin");
        L.RawGetField(2, "Direction");

        if (ValueComponents(L, L.Top - 1, "Vector3") is not { } from || ValueComponents(L, L.Top, "Vector3") is not { } way)
            throw new LuauArgumentException(2, "Ray", ValueTypeName(L, 2));

        L.Pop(2);

        var filter = new SpatialFilter { ListedAreIncluded = include };

        if (L.IsTable(3))
            filter.Listed = ReadInstances(L, 3);
        else if (!L.IsNoneOrNil(3))
            filter.Listed = new(ReferenceEqualityComparer.Instance) { _bridge.CheckInstance(L, 3) };

        var origin = new Vec3(from[0], from[1], from[2]);
        var direction = new Vec3(way[0], way[1], way[2]);

        PartHit? found = origin.IsFinite && direction.IsFinite
            ? Cast(L, world, Solid.Ball(origin, 0), direction, MaxRayLength, filter)
            : null;

        _bridge.PushInstance(L, found?.Part);
        PushVector(L, found?.Hit.Position ?? (origin + direction));
        PushVector(L, found?.Hit.Normal ?? default);
        PushEnumItem(L, "Material", found is { } hit ? ReadEnum(L, hit.Part, "Material") : "Air");
        return 4;
    }

    // ------------------------------------------------------------ overlaps

    /// <param name="bounds">Whether a part counts as its bounding box rather than its shape.</param>
    private int PushOverlapping(
        Lua L, RobloxInstance world, Solid shape, SpatialFilter filter, bool bounds, RobloxInstance? except = null)
    {
        L.NewTable();
        int count = 0;

        foreach (RobloxInstance part in PartsIn(world))
        {
            if (ReferenceEquals(part, except) || !filter.Accepts(part))
                continue;

            Solid other = bounds ? Solid.Block(FrameOf(L, part), SizeOf(L, part)) : SolidOf(L, part);
            double reach = shape.Reach + other.Reach + 0.1;

            if ((other.Centre - shape.Centre).LengthSquared > reach * reach || !shape.Overlaps(other, filter.Tolerance))
                continue;

            _bridge.PushInstance(L, part);
            L.RawSetI(-2, ++count);

            if (count == filter.MaxParts)
                break;
        }

        return 1;
    }

    // ---------------------------------------------------------------- mass

    private static bool IsMassProperty(RobloxInstance self, string key) =>
        key is "Mass" or "CurrentPhysicalProperties" && self.IsA("BasePart");

    private bool PushMassProperty(Lua L, RobloxInstance self, string key)
    {
        if (!IsMassProperty(self, key))
            return false;

        if (key == "Mass")
        {
            L.PushNumber(MassOf(L, self));
            return true;
        }

        if (self.Properties.GetValueOrDefault("CustomPhysicalProperties") is LuaValueRef custom)
        {
            _bridge.PushValue(L, custom);
            return true;
        }

        MaterialPhysics material = MaterialOf(L, self);
        CallConstructor(L, "PhysicalProperties", "new",
            [material.Density, material.Friction, material.Elasticity, material.FrictionWeight, material.ElasticityWeight]);
        return true;
    }

    private int PushMassOf(Lua L)
    {
        L.PushNumber(MassOf(L, CheckPart(L, 1)));
        return 1;
    }

    private double MassOf(Lua L, RobloxInstance part)
    {
        if (ShapeOf(L, part) is not { } shape)
        {
            throw new NotSupportedException(
                $"{part.ClassName}.Mass is not implemented: it depends on the volume of the real shape, which is not known here");
        }

        return (float)(Solid.Of(shape, CFrameMath.Identity, SizeOf(L, part)).Volume * DensityOf(L, part));
    }

    private double DensityOf(Lua L, RobloxInstance part)
    {
        if (part.Properties.GetValueOrDefault("CustomPhysicalProperties") is LuaValueRef custom)
        {
            int before = L.Top;
            _bridge.PushValue(L, custom);
            double? density = L.IsTable(-1) && L.RawGetField(-1, "Density") == LuaType.Number ? L.ToNumber(-1) : null;
            L.Top = before;

            if (density is { } own)
                return own;
        }

        return MaterialOf(L, part).Density;
    }

    private MaterialPhysics MaterialOf(Lua L, RobloxInstance part)
    {
        string material = ReadEnum(L, part, "Material");

        return MaterialPhysics.For(material) ?? throw new NotSupportedException(
            $"the physics of Enum.Material.{material} is not implemented: Roblox's table of them does not list it");
    }
}
