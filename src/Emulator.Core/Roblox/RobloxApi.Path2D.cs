using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>Path2D's control points, and the spline through them.</summary>
/// <remarks>
/// Between two points it is a cubic Bézier curve through the first, the first plus its right
/// tangent, the second plus its left tangent, and the second. Lengths and directions are in
/// pixels, so they depend on the size of what the path is in.
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>
    /// Each point as twelve numbers: three UDim2s, the position and the left and right tangents.
    /// </summary>
    private sealed class PathPoints : List<double[]>, IInstanceState
    {
        /// <summary>
        /// The parent's size at the last query that had a valid parent: a client keeps the curve it
        /// computed then, and answers from it once the parent is gone. Any change to the path throws
        /// it away (<see cref="ForgetSize"/>), and with no valid parent it then raises. Measured in
        /// Studio; a clone starts without one, so <see cref="Clone"/> does not copy it.
        /// </summary>
        public GuiVector? LastSize { get; set; }

        public IInstanceState Clone()
        {
            var copy = new PathPoints();
            copy.AddRange(this);
            return copy;
        }
    }

    private const string InvalidPathParent = "Attempting to use Path2D with invalid parent";

    /// <summary>
    /// Raises <see cref="InvalidPathParent"/> with no position in front, which is the exception to
    /// landmine 43: a client's Path2D raises this one bare (measured in Studio), so
    /// <see cref="Lua.RaiseError"/>, which adds the position, would make it differ.
    /// </summary>
    private static int RaiseInvalidParent(Lua L)
    {
        L.PushString(InvalidPathParent);
        return -1;
    }

    /// <summary>A change to the path, which a client's kept curve does not survive.</summary>
    private static void ForgetSize(RobloxInstance path)
    {
        if (path.State is PathPoints points)
            points.LastSize = null;
    }

    private static bool HasValidParent(RobloxInstance path) => path.Parent is { } parent && parent.IsA("GuiBase2d");

    /// <summary>The documentation says 100 for GetMaxControlPoints, and 50 beside the methods that add them.</summary>
    private const int MaxControlPoints = 100;

    /// <summary>
    /// Chords to a segment in the length table. A client's <c>GetLength</c> is this many chords summed in
    /// float32, which the 14.7 module's value pins: 399 and 401 both miss it. See docs/fidelity.md.
    /// </summary>
    private const int PathSamples = 400;

    private int _pathMethodsRef = -1;

    private static bool IsPathMethod(RobloxInstance self, string key) =>
        self.ClassName == "Path2D" && key is "GetBoundingRect" or "GetControlPoint" or "GetControlPoints"
            or "GetLength" or "GetMaxControlPoints" or "GetPositionOnCurve" or "GetPositionOnCurveArcLength"
            or "GetSegmentCount" or "GetTangentOnCurve" or "GetTangentOnCurveArcLength" or "InsertControlPoint"
            or "RemoveControlPoint" or "SetControlPoints" or "UpdateControlPoint";

    private void InstallPathMethods(Lua L)
    {
        L.NewTable();

        L.SetHostFunction(-1, "GetMaxControlPoints", static lua =>
        {
            lua.PushInteger(MaxControlPoints);
            return 1;
        });

        L.SetHostFunction(-1, "GetControlPoints", lua =>
        {
            PathPoints points = PointsOf(CheckPath(lua));
            lua.CreateTable(points.Count);

            for (int i = 0; i < points.Count; i++)
            {
                if (!PushPoint(lua, points[i]))
                    return -1;

                lua.RawSetI(-2, i + 1);
            }

            return 1;
        });

        L.SetHostFunction(-1, "GetControlPoint", lua =>
        {
            RobloxInstance path = CheckPath(lua);
            PathPoints points = PointsOf(path);
            int index = lua.CheckInteger(2);

            return index < 1 || index > points.Count
                ? lua.RaiseError(NoSuchPoint(path, index))
                : PushPoint(lua, points[index - 1]) ? 1 : -1;
        });

        L.SetHostFunction(-1, "SetControlPoints", lua =>
        {
            RobloxInstance path = CheckPath(lua);
            lua.CheckTable(2);
            int count = lua.ObjLen(2);
            var points = new PathPoints();

            for (int i = 1; i <= count; i++)
            {
                lua.RawGetI(2, i);

                if (ReadPoint(lua, lua.Top) is not { } point)
                    return -1;

                points.Add(point);
                lua.Pop();
            }

            if (count > MaxControlPoints)
            {
                _context.Console.Warning($"Path2D:SetControlPoints: {count} points is over the limit of {MaxControlPoints}");
                return 0;
            }

            path.State = points;
            PointsChanged(path);
            return 0;
        });

        L.SetHostFunction(-1, "InsertControlPoint", lua => ChangePoint(lua, "InsertControlPoint", true, 1, static (points, index, point) =>
        {
            if (points.Count >= MaxControlPoints)
                return false;

            points.Insert(index, point!);
            return true;
        }));

        L.SetHostFunction(-1, "UpdateControlPoint", lua => ChangePoint(lua, "UpdateControlPoint", true, 0, static (points, index, point) =>
        {
            points[index] = point!;
            return true;
        }));

        L.SetHostFunction(-1, "RemoveControlPoint", lua => ChangePoint(lua, "RemoveControlPoint", false, 0, static (points, index, _) =>
        {
            points.RemoveAt(index);
            return true;
        }));

        L.SetHostFunction(-1, "GetPositionOnCurve", lua => SamplePath(lua, arcLength: false, tangent: false));
        L.SetHostFunction(-1, "GetPositionOnCurveArcLength", lua => SamplePath(lua, arcLength: true, tangent: false));
        L.SetHostFunction(-1, "GetTangentOnCurve", lua => SamplePath(lua, arcLength: false, tangent: true));
        L.SetHostFunction(-1, "GetTangentOnCurveArcLength", lua => SamplePath(lua, arcLength: true, tangent: true));

        // RobloxScriptSecurity in Roblox, and undocumented: the dump gives only "() -> int". Counting
        // curves is a reading of the name, not a measurement. See docs/fidelity.md.
        L.SetHostFunction(-1, "GetSegmentCount", lua =>
        {
            RobloxInstance path = CheckPath(lua);

            if (CallRefusal(lua, path.ClassName, "GetSegmentCount") is { } refusal)
                return lua.RaiseError(refusal);

            lua.PushInteger(SegmentCount(path));
            return 1;
        });

        L.SetHostFunction(-1, "GetLength", lua =>
        {
            RobloxInstance path = CheckPath(lua);

            if (SizeAround(lua, path) is not { } size)
                return RaiseInvalidParent(lua);

            List<float[]> segments = SegmentsOf(path, size);

            lua.PushNumber(segments.Count == 0 ? 0 : LengthsAlong(segments)[^1]);
            return 1;
        });

        L.SetHostFunction(-1, "GetBoundingRect", lua =>
        {
            RobloxInstance path = CheckPath(lua);

            if (SizeAround(lua, path) is not { } size)
                return RaiseInvalidParent(lua);

            // Measured in Studio: 0 at no thickness, then half a pixel more than half the thickness.
            double thickness = ReadNumber(path, "Thickness");
            float margin = thickness > 0 ? (float)(0.5 + (thickness / 2)) : 0;
            float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;

            foreach (float[] segment in SegmentsOf(path, size))
            {
                // The true extremes: a client's match the curve's turning points rounded to float32,
                // which no number of samples reproduces.
                (float minX, float maxX) = Extent(segment[0], segment[2], segment[4], segment[6]);
                (float minY, float maxY) = Extent(segment[1], segment[3], segment[5], segment[7]);
                (left, right) = (Math.Min(left, minX), Math.Max(right, maxX));
                (top, bottom) = (Math.Min(top, minY), Math.Max(bottom, maxY));
            }

            CallConstructor(lua, "Rect", "new", left > right
                ? [0, 0, 0, 0]
                : [left - margin, top - margin, right + margin, bottom + margin]);
            return 1;
        });

        _pathMethodsRef = L.Ref(-1);
        L.Pop();
    }

    private RobloxInstance CheckPath(Lua L)
    {
        RobloxInstance path = _bridge.CheckInstance(L, 1);
        return path.ClassName == "Path2D" ? path : throw new LuauArgumentException(1, "Path2D", path.ClassName);
    }

    private static PathPoints PointsOf(RobloxInstance path) => (PathPoints)(path.State ??= new PathPoints());

    private static void PointsChanged(RobloxInstance path) =>
        path.Signals.GetValueOrDefault("ControlPointChanged")?.Queue();

    private static string NoSuchPoint(RobloxInstance path, int index) =>
        $"{index} is not the index of one of {path.Name}'s {PointsOf(path).Count} control points";

    /// <param name="past">How many places after the last point the index may name.</param>
    /// <param name="change">False when there is no room for another point.</param>
    private int ChangePoint(Lua L, string method, bool takesPoint, int past, Func<PathPoints, int, double[]?, bool> change)
    {
        RobloxInstance path = CheckPath(L);
        PathPoints points = PointsOf(path);
        int index = L.CheckInteger(2);
        double[]? point = takesPoint ? ReadPoint(L, 3) : null;

        if (takesPoint && point is null)
            return -1;

        // Measured in Studio: inserting or replacing a point needs a parent, removing one does not.
        if (takesPoint && !HasValidParent(path))
            return RaiseInvalidParent(L);

        // A warning and not an error, as documented.
        if (index < 1 || index > points.Count + past)
            _context.Console.Warning($"Path2D:{method}: {NoSuchPoint(path, index)}");
        else if (!change(points, index - 1, point))
            _context.Console.Warning($"Path2D:{method}: a path cannot have more than {MaxControlPoints} control points");
        else
        {
            ForgetSize(path);
            PointsChanged(path);
        }

        return 0;
    }

    /// <summary>The control point at a stack slot, or null with the error pushed.</summary>
    private double[]? ReadPoint(Lua L, int idx)
    {
        int argument = L.AbsIndex(idx);
        int before = L.Top;

        // Raising here leaves the error on the stack for the caller's -1.
        if (L.IsNoneOrNil(argument))
        {
            L.RaiseError("expected a Path2DControlPoint, got nil");
            return null;
        }

        L.PushValue(argument);

        if (!CallPrelude(L, "readPoint", 1, 12))
            return null;

        if (L.IsNil(before + 1))
        {
            L.Top = before;
            L.RaiseError($"expected a Path2DControlPoint, got {ValueTypeName(L, argument)}");
            return null;
        }

        var point = new double[12];

        for (int i = 0; i < point.Length; i++)
            point[i] = L.ToNumber(before + 1 + i);

        L.Top = before;
        return point;
    }

    private bool PushPoint(Lua L, double[] point)
    {
        foreach (double number in point)
            L.PushNumber(number);

        return CallPrelude(L, "newPoint", point.Length, 1);
    }

    // -------------------------------------------------------------- spline
    //
    // All of this is float32 in a client, and a script can see that: the 14.7 module compares twelve
    // answers with a tolerance of 1e-6, which is below a float32 step at the size of a tangent or a
    // length. So every operation below is a float operation, in the order that reproduced those
    // answers bit for bit (docs/fidelity.md, "Path2D in float32"). Reordering one of them, or doing
    // it in double, changes the low bits and fails the check. Do not "tidy" the arithmetic.

    /// <summary>One curve between neighbours, and one more back to the start when it is closed.</summary>
    private static int SegmentCount(RobloxInstance path)
    {
        int points = PointsOf(path).Count;

        // Closed only takes effect with at least three points, as documented.
        return ReadBoolean(path, "Closed", false) && points >= 3 ? points : Math.Max(points - 1, 0);
    }

    /// <summary>Each segment's four Bézier points in pixels, as x0 y0 x1 y1 x2 y2 x3 y3.</summary>
    /// <remarks>
    /// A segment with one zero tangent is a quadratic on the other tangent's control point, raised to a
    /// cubic: a client's tangents and positions there match that and nothing else tried. With two zero
    /// tangents it is a straight line at an even speed, the inner points at the thirds: a client's
    /// tangent there is the chord itself (measured in Studio).
    /// </remarks>
    private static List<float[]> SegmentsOf(RobloxInstance path, GuiVector size)
    {
        PathPoints points = PointsOf(path);
        int count = SegmentCount(path);
        var segments = new List<float[]>(count);
        float width = (float)size.X, height = (float)size.Y;
        float twoThirds = 2f / 3f;

        for (int i = 0; i < count; i++)
        {
            double[] a = points[i], b = points[(i + 1) % points.Count];
            (float x0, float y0) = (Pixel(a[0], a[1], width), Pixel(a[2], a[3], height));
            (float x3, float y3) = (Pixel(b[0], b[1], width), Pixel(b[2], b[3], height));
            (float rx, float ry) = (Pixel(a[8], a[9], width), Pixel(a[10], a[11], height));
            (float lx, float ly) = (Pixel(b[4], b[5], width), Pixel(b[6], b[7], height));
            bool rightZero = IsZero(a, 8), leftZero = IsZero(b, 4);
            float x1, y1, x2, y2;

            if (rightZero && leftZero)
            {
                (float dx, float dy) = (x3 - x0, y3 - y0);
                (x1, y1) = (x0 + (dx / 3f), y0 + (dy / 3f));
                (x2, y2) = (x0 + (dx * twoThirds), y0 + (dy * twoThirds));
            }
            else if (!rightZero && !leftZero)
            {
                (x1, y1) = (x0 + rx, y0 + ry);
                (x2, y2) = (x3 + lx, y3 + ly);
            }
            else
            {
                (float qx, float qy) = rightZero ? (x3 + lx, y3 + ly) : (x0 + rx, y0 + ry);
                (x1, y1) = (x0 + ((qx - x0) * twoThirds), y0 + ((qy - y0) * twoThirds));
                (x2, y2) = (x3 + ((qx - x3) * twoThirds), y3 + ((qy - y3) * twoThirds));
            }

            segments.Add([x0, y0, x1, y1, x2, y2, x3, y3]);
        }

        return segments;
    }

    private static float Pixel(double scale, double offset, float length) => ((float)scale * length) + (float)offset;

    /// <summary>Whether the UDim2 at <paramref name="at"/> in a point is all zero.</summary>
    private static bool IsZero(double[] point, int at) =>
        point[at] == 0 && point[at + 1] == 0 && point[at + 2] == 0 && point[at + 3] == 0;

    private static (float X, float Y) Bezier(float[] s, float t)
    {
        float m = 1f - t;
        float mm = m * m, tt = t * t;
        float a = mm * m, b = 3f * mm * t, c = 3f * m * tt, d = tt * t;
        return ((s[0] * a) + (s[2] * b) + (s[4] * c) + (s[6] * d), (s[1] * a) + (s[3] * b) + (s[5] * c) + (s[7] * d));
    }

    /// <summary>The derivative, from the power-basis coefficients, as <c>(A(3t) + 2B)t + C</c>.</summary>
    private static (float X, float Y) BezierDerivative(float[] s, float t) =>
        (DerivativeOn(s[0], s[2], s[4], s[6], t), DerivativeOn(s[1], s[3], s[5], s[7], t));

    private static float DerivativeOn(float p0, float p1, float p2, float p3, float t)
    {
        float a = -p0 + (3f * p1) - (3f * p2) + p3;
        float b = (3f * p0) - (6f * p1) + (3f * p2);
        float c = 3f * (p1 - p0);
        return (((a * (3f * t)) + (2f * b)) * t) + c;
    }

    /// <summary>The size a path's scales are shares of, or null for no valid parent and no size kept.</summary>
    private GuiVector? SizeAround(Lua L, RobloxInstance path) => SizeAround(L, path, out _);

    /// <param name="kept">True when the parent is not valid and the size is the one kept from before.</param>
    private GuiVector? SizeAround(Lua L, RobloxInstance path, out bool kept)
    {
        PathPoints points = PointsOf(path);
        kept = false;

        if (HasValidParent(path) && path.Parent is { } parent)
        {
            UpdateLayout(L);
            GuiVector size = _guiRects.TryGetValue(parent, out GuiRect? rect) ? rect.Size : default;
            points.LastSize = size;
            return size;
        }

        kept = points.LastSize is not null;
        return points.LastSize;
    }

    /// <summary>The least and greatest value of one coordinate along a segment, ends and turning points.</summary>
    private static (float Min, float Max) Extent(float p0, float p1, float p2, float p3)
    {
        double a = -p0 + (3.0 * p1) - (3.0 * p2) + p3, b = (3.0 * p0) - (6.0 * p1) + (3.0 * p2), c = 3.0 * (p1 - p0);
        double min = Math.Min(p0, p3), max = Math.Max(p0, p3);

        // The roots of 3a t^2 + 2b t + c, in double: only the result is rounded to float, as a client's is.
        void Consider(double t)
        {
            if (t is > 0 and < 1)
            {
                double m = 1 - t;
                double value = (m * m * m * p0) + (3 * m * m * t * p1) + (3 * m * t * t * p2) + (t * t * t * p3);
                (min, max) = (Math.Min(min, value), Math.Max(max, value));
            }
        }

        double qa = 3 * a, qb = 2 * b;

        if (Math.Abs(qa) < 1e-12)
        {
            if (Math.Abs(qb) > 1e-12)
                Consider(-c / qb);
        }
        else
        {
            double discriminant = (qb * qb) - (4 * qa * c);

            if (discriminant >= 0)
            {
                double root = Math.Sqrt(discriminant);
                Consider((-qb + root) / (2 * qa));
                Consider((-qb - root) / (2 * qa));
            }
        }

        return ((float)min, (float)max);
    }

    /// <summary>
    /// The distance in pixels to each sample, <see cref="PathSamples"/> chords to a segment, summed in
    /// float32 along the whole path rather than segment by segment.
    /// </summary>
    private static float[] LengthsAlong(List<float[]> segments)
    {
        var lengths = new float[(segments.Count * PathSamples) + 1];
        float total = 0;

        for (int i = 0; i < segments.Count; i++)
        {
            (float px, float py) = Bezier(segments[i], 0f);

            for (int k = 1; k <= PathSamples; k++)
            {
                (float x, float y) = Bezier(segments[i], k / (float)PathSamples);
                float dx = x - px, dy = y - py;
                total += MathF.Sqrt((dx * dx) + (dy * dy));
                lengths[(i * PathSamples) + k] = total;
                (px, py) = (x, y);
            }
        }

        return lengths;
    }

    private int SamplePath(Lua L, bool arcLength, bool tangent)
    {
        RobloxInstance path = CheckPath(L);
        double share = L.CheckNumber(2);

        if (SizeAround(L, path, out bool kept) is not { } size)
            return RaiseInvalidParent(L);

        List<float[]> segments = SegmentsOf(path, size);

        if (segments.Count == 0)
            return L.RaiseError($"{path.Name} needs at least two control points");

        float t = double.IsNaN(share) ? 0 : (float)Math.Clamp(share, 0, 1);
        int index;
        float along;

        if (arcLength)
        {
            (index, along) = AtLength(LengthsAlong(segments), t, segments.Count);
        }
        else
        {
            float scaled = t * segments.Count;
            index = Math.Min((int)scaled, segments.Count - 1);
            along = scaled - index;
        }

        float[] segment = segments[index];

        if (tangent)
        {
            (float x, float y) = BezierDerivative(segment, along);
            CallConstructor(L, "Vector2", "new", [x, y]);
        }
        else
        {
            // A client answers in scale alone, as a share of the parent's size. Once the parent is gone
            // it answers in offset instead, which a UDim2 truncates to whole pixels (measured in Studio).
            (float x, float y) = Bezier(segment, along);
            float width = (float)size.X, height = (float)size.Y;
            CallConstructor(L, "UDim2", "new", kept ? [0, x, 0, y] : [x / width, 0, y / height, 0]);
        }

        return 1;
    }

    /// <summary>The segment and the parameter in it at a share of the whole length.</summary>
    /// <remarks>
    /// The chord table, then a straight line between its two samples. That reproduces a client's
    /// positions, but its tangents at a length are a little further along (docs/fidelity.md): a client
    /// inverts the length some other way, which is not worked out.
    /// </remarks>
    private static (int Index, float Along) AtLength(float[] lengths, float share, int segments)
    {
        float target = share * lengths[^1];
        int sample = Array.FindLastIndex(lengths, length => length <= target);
        sample = Math.Clamp(sample, 0, lengths.Length - 2);
        float step = lengths[sample + 1] - lengths[sample];
        float fraction = step > 0 ? (target - lengths[sample]) / step : 0;
        int index = Math.Min(sample / PathSamples, segments - 1);
        return (index, (sample - (index * PathSamples) + fraction) / PathSamples);
    }
}
