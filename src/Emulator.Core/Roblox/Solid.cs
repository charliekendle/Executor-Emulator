namespace Emulator.Core.Roblox;

internal readonly record struct Vec3(double X, double Y, double Z)
{
    public double LengthSquared => Dot(this);

    public double Length => Math.Sqrt(LengthSquared);

    public Vec3 Unit => this * (1 / Length);

    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

    public double Dot(Vec3 other) => (X * other.X) + (Y * other.Y) + (Z * other.Z);

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);

    public static Vec3 operator *(Vec3 a, double scale) => new(a.X * scale, a.Y * scale, a.Z * scale);
}

/// <param name="Distance">How far along the direction, in studs.</param>
internal readonly record struct SolidHit(double Distance, Vec3 Position, Vec3 Normal);

/// <summary>A convex shape somewhere in the world: what a primitive part takes up.</summary>
/// <remarks>
/// Everything is asked of <see cref="Support"/>, the furthest point one way, so a shape only has
/// to say that. A ball is a point with a <see cref="Radius"/> around it, which keeps it exact.
/// </remarks>
internal sealed class Solid
{
    /// <summary>Close enough to be touching, in studs.</summary>
    private const double Touching = 1e-6;

    private readonly double[] _frame;
    private readonly Vec3[] _corners;
    private readonly bool _cylinder;
    private readonly Vec3 _half;

    private Solid(double[] frame, Vec3 half, Vec3[] corners, double radius = 0, bool cylinder = false)
    {
        _frame = frame;
        _half = half;
        _corners = corners;
        _cylinder = cylinder;
        Radius = radius;
        Reach = radius + (cylinder ? half.Length : corners.Max(corner => corner.Length));
    }

    /// <summary>A rounding all over, on top of what <see cref="Support"/> answers.</summary>
    public double Radius { get; private init; }

    /// <summary>The furthest any of it is from <see cref="Centre"/>.</summary>
    public double Reach { get; }

    public Vec3 Centre => new(_frame[0], _frame[1], _frame[2]);

    public double Volume { get; private init; }

    public static Solid Ball(Vec3 centre, double radius) =>
        new([centre.X, centre.Y, centre.Z, .. CFrameMath.Identity[3..]], default, [default], radius)
        {
            Volume = 4.0 / 3 * Math.PI * radius * radius * radius,
        };

    public static Solid Block(double[] frame, Vec3 size) => Of("Block", frame, size);

    /// <param name="shape">An Enum.PartType.</param>
    public static Solid Of(string shape, double[] frame, Vec3 size)
    {
        Vec3 h = size * 0.5;
        double box = size.X * size.Y * size.Z;

        switch (shape)
        {
            case "Ball":
                return Ball(new(frame[0], frame[1], frame[2]), Math.Min(h.X, Math.Min(h.Y, h.Z)));

            // Lying along X.
            case "Cylinder":
                double radius = Math.Min(h.Y, h.Z);
                return new(frame, new(h.X, radius, radius), [], cylinder: true)
                {
                    Volume = Math.PI * radius * radius * size.X,
                };

            // Full height at the back, which is +Z, and nothing at the front.
            case "Wedge":
                return new(frame, h,
                [
                    new(-h.X, -h.Y, -h.Z), new(h.X, -h.Y, -h.Z), new(-h.X, -h.Y, h.Z), new(h.X, -h.Y, h.Z),
                    new(-h.X, h.Y, h.Z), new(h.X, h.Y, h.Z),
                ])
                {
                    Volume = box / 2,
                };

            // One corner of the top, over +X and -Z.
            case "CornerWedge":
                return new(frame, h,
                [
                    new(-h.X, -h.Y, -h.Z), new(h.X, -h.Y, -h.Z), new(-h.X, -h.Y, h.Z), new(h.X, -h.Y, h.Z),
                    new(h.X, h.Y, -h.Z),
                ])
                {
                    Volume = box / 3,
                };

            default:
                return new(frame, h,
                [
                    new(-h.X, -h.Y, -h.Z), new(h.X, -h.Y, -h.Z), new(-h.X, -h.Y, h.Z), new(h.X, -h.Y, h.Z),
                    new(-h.X, h.Y, -h.Z), new(h.X, h.Y, -h.Z), new(-h.X, h.Y, h.Z), new(h.X, h.Y, h.Z),
                ])
                {
                    Volume = box,
                };
        }
    }

    public Solid WithMargin(double margin) =>
        margin == 0 ? this : new(_frame, _half, _corners, Radius + margin, _cylinder);

    /// <summary>The point of the shape furthest along <paramref name="direction"/>, before the rounding.</summary>
    private Vec3 Support(Vec3 direction)
    {
        var local = new Vec3(
            (_frame[3] * direction.X) + (_frame[6] * direction.Y) + (_frame[9] * direction.Z),
            (_frame[4] * direction.X) + (_frame[7] * direction.Y) + (_frame[10] * direction.Z),
            (_frame[5] * direction.X) + (_frame[8] * direction.Y) + (_frame[11] * direction.Z));

        Vec3 best = default;

        if (_cylinder)
        {
            double across = Math.Sqrt((local.Y * local.Y) + (local.Z * local.Z));
            double scale = across > 0 ? _half.Y / across : 0;
            best = new(local.X < 0 ? -_half.X : _half.X, local.Y * scale, local.Z * scale);
        }
        else
        {
            double furthest = double.NegativeInfinity;

            foreach (Vec3 corner in _corners)
            {
                double along = corner.Dot(local);

                if (along > furthest)
                    (furthest, best) = (along, corner);
            }
        }

        return new(
            _frame[0] + (_frame[3] * best.X) + (_frame[4] * best.Y) + (_frame[5] * best.Z),
            _frame[1] + (_frame[6] * best.X) + (_frame[7] * best.Y) + (_frame[8] * best.Z),
            _frame[2] + (_frame[9] * best.X) + (_frame[10] * best.Y) + (_frame[11] * best.Z));
    }

    public bool Overlaps(Solid other, double tolerance = 0) =>
        Distance(this, other, default).Gap <= Math.Max(Touching, tolerance);

    /// <summary>
    /// Where this first meets <paramref name="target"/> when moved along a direction of one
    /// stud, or null if it does not within <paramref name="length"/> or overlaps it already.
    /// </summary>
    /// <remarks>
    /// Conservative advancement: move by the gap over the speed at which it closes, which can
    /// never go past, until there is no gap. Flat faces meet in one step.
    /// </remarks>
    public SolidHit? Cast(Vec3 direction, double length, Solid target)
    {
        double travelled = 0;
        Vec3? normal = null;

        for (int step = 0; step < 100; step++)
        {
            Vec3 moved = direction * travelled;
            (double gap, Vec3 onTarget, Vec3 towards) = Distance(this, target, moved);

            if (gap <= Touching)
                return normal is { } touched ? new(travelled, onTarget, touched) : null;

            double closing = -towards.Dot(direction);

            if (closing <= 1e-12)
                return null;

            normal = towards;
            travelled += gap / closing;

            if (travelled > length)
                return null;
        }

        return null;
    }

    /// <summary>
    /// The gap between two shapes with the first moved by <paramref name="moved"/>, the nearest
    /// point of the second, and the way from there to the first. GJK.
    /// </summary>
    private static (double Gap, Vec3 OnB, Vec3 Towards) Distance(Solid a, Solid b, Vec3 moved)
    {
        Span<Vec3> points = stackalloc Vec3[4];
        Span<Vec3> onB = stackalloc Vec3[4];
        Span<double> weights = stackalloc double[4];

        Vec3 nearest = a.Centre + moved - b.Centre;

        if (nearest.LengthSquared < 1e-18)
            nearest = new(1, 0, 0);

        int count = 0;
        double rounding = a.Radius + b.Radius;

        for (int step = 0; step < 64; step++)
        {
            Vec3 there = b.Support(nearest);
            Vec3 candidate = a.Support(-nearest) + moved - there;
            double squared = nearest.LengthSquared;

            // No nearer than what there is, so what there is is the nearest.
            if (count > 0 && squared - nearest.Dot(candidate) <= 1e-12 * squared)
                break;

            bool repeated = false;

            for (int i = 0; i < count; i++)
                repeated |= points[i] == candidate;

            if (repeated)
                break;

            points[count] = candidate;
            onB[count] = there;
            count = Reduce(points, onB, weights, count + 1, out nearest);

            // All four corners around the origin, or the origin on the face itself.
            if (count == 4 || nearest.LengthSquared < 1e-18)
                return (-rounding, Witness(onB, weights, count), new(0, 1, 0));
        }

        Vec3 witness = Witness(onB, weights, count);

        double distance = nearest.Length;
        Vec3 towards = nearest * (1 / distance);
        return (distance - rounding, witness + (towards * b.Radius), towards);
    }

    private static Vec3 Witness(Span<Vec3> points, Span<double> weights, int count)
    {
        Vec3 witness = default;

        for (int i = 0; i < count; i++)
            witness += points[i] * weights[i];

        return witness;
    }

    /// <summary>
    /// Keeps only the corners of a simplex its nearest point to the origin lies between, and
    /// answers that point. Every subset is tried: there are at most fifteen.
    /// </summary>
    private static int Reduce(Span<Vec3> points, Span<Vec3> onB, Span<double> weights, int count, out Vec3 nearest)
    {
        Span<double> tried = stackalloc double[4];
        double best = double.PositiveInfinity;
        int chosen = 0;
        nearest = default;

        for (int subset = 1; subset < 1 << count; subset++)
        {
            if (!Barycentric(points, subset, count, tried))
                continue;

            Vec3 point = default;

            for (int i = 0; i < count; i++)
                point += points[i] * tried[i];

            // The larger subset only for a real gain: in a flat simplex they tie.
            if (point.LengthSquared < best - (1e-14 * best) || double.IsInfinity(best))
            {
                best = point.LengthSquared;
                chosen = subset;
                nearest = point;
                tried.CopyTo(weights);
            }
        }

        int kept = 0;

        for (int i = 0; i < count; i++)
        {
            if ((chosen & (1 << i)) == 0)
                continue;

            points[kept] = points[i];
            onB[kept] = onB[i];
            weights[kept] = weights[i];
            kept++;
        }

        return kept;
    }

    /// <summary>
    /// The weights of the point nearest the origin on the plane, line or point through a subset
    /// of the corners. False when it is not between them.
    /// </summary>
    private static bool Barycentric(Span<Vec3> points, int subset, int count, Span<double> weights)
    {
        Span<int> members = stackalloc int[4];
        int size = 0;
        weights.Clear();

        for (int i = 0; i < count; i++)
        {
            if ((subset & (1 << i)) != 0)
                members[size++] = i;
        }

        if (size == 1)
        {
            weights[members[0]] = 1;
            return true;
        }

        // The edges from the first corner, and the point where the way to the origin is at right
        // angles to all of them: a system of up to three equations.
        Vec3 origin = points[members[0]];
        int n = size - 1;
        Span<double> system = stackalloc double[12];

        for (int row = 0; row < n; row++)
        {
            Vec3 edge = points[members[row + 1]] - origin;

            for (int column = 0; column < n; column++)
                system[(row * 4) + column] = edge.Dot(points[members[column + 1]] - origin);

            system[(row * 4) + 3] = -edge.Dot(origin);
        }

        for (int pivot = 0; pivot < n; pivot++)
        {
            int largest = pivot;

            for (int row = pivot + 1; row < n; row++)
            {
                if (Math.Abs(system[(row * 4) + pivot]) > Math.Abs(system[(largest * 4) + pivot]))
                    largest = row;
            }

            for (int column = 0; column < 4; column++)
            {
                (system[(pivot * 4) + column], system[(largest * 4) + column]) =
                    (system[(largest * 4) + column], system[(pivot * 4) + column]);
            }

            double divisor = system[(pivot * 4) + pivot];

            if (Math.Abs(divisor) < 1e-14)
                return false;

            for (int row = 0; row < n; row++)
            {
                if (row == pivot)
                    continue;

                double factor = system[(row * 4) + pivot] / divisor;

                for (int column = pivot; column < 4; column++)
                    system[(row * 4) + column] -= factor * system[(pivot * 4) + column];
            }
        }

        double rest = 1;

        for (int i = 0; i < n; i++)
        {
            double weight = system[(i * 4) + 3] / system[(i * 4) + i];

            if (!(weight > 0))
                return false;

            weights[members[i + 1]] = weight;
            rest -= weight;
        }

        weights[members[0]] = rest;
        return rest > 0;
    }
}
