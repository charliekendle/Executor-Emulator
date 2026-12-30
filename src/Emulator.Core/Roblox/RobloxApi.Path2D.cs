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
        public IInstanceState Clone()
        {
            var copy = new PathPoints();
            copy.AddRange(this);
            return copy;
        }
    }

    /// <summary>The documentation says 100 for GetMaxControlPoints, and 50 beside the methods that add them.</summary>
    private const int MaxControlPoints = 100;

    private const int PathSamples = 64;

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
            List<double[]> segments = SegmentsOf(path);

            lua.PushNumber(segments.Count == 0 ? 0 : LengthsAlong(segments, SizeAround(lua, path))[^1]);
            return 1;
        });

        L.SetHostFunction(-1, "GetBoundingRect", lua =>
        {
            RobloxInstance path = CheckPath(lua);
            GuiVector size = SizeAround(lua, path);
            double margin = ReadNumber(path, "Thickness") / 2;
            double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;

            foreach (double[] segment in SegmentsOf(path))
            {
                for (int i = 0; i <= PathSamples; i++)
                {
                    (double x, double y) = Pixels(Bezier(segment, i / (double)PathSamples), size);
                    (left, right) = (Math.Min(left, x), Math.Max(right, x));
                    (top, bottom) = (Math.Min(top, y), Math.Max(bottom, y));
                }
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

        // A warning and not an error, as documented.
        if (index < 1 || index > points.Count + past)
            _context.Console.Warning($"Path2D:{method}: {NoSuchPoint(path, index)}");
        else if (!change(points, index - 1, point))
            _context.Console.Warning($"Path2D:{method}: a path cannot have more than {MaxControlPoints} control points");
        else
            PointsChanged(path);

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

    /// <summary>One curve between neighbours, and one more back to the start when it is closed.</summary>
    private static int SegmentCount(RobloxInstance path)
    {
        int points = PointsOf(path).Count;

        // Closed only takes effect with at least three points, as documented.
        return ReadBoolean(path, "Closed", false) && points >= 3 ? points : Math.Max(points - 1, 0);
    }

    /// <summary>Each segment's four Bézier points as UDim2s, end to end.</summary>
    private static List<double[]> SegmentsOf(RobloxInstance path)
    {
        PathPoints points = PointsOf(path);
        int count = SegmentCount(path);
        var segments = new List<double[]>(count);

        for (int i = 0; i < count; i++)
        {
            double[] a = points[i], b = points[(i + 1) % points.Count];
            var segment = new double[16];

            for (int k = 0; k < 4; k++)
            {
                segment[k] = a[k];
                segment[4 + k] = a[k] + a[8 + k];
                segment[8 + k] = b[k] + b[4 + k];
                segment[12 + k] = b[k];
            }

            segments.Add(segment);
        }

        return segments;
    }

    private static double[] Bezier(double[] segment, double t)
    {
        double u = 1 - t;
        double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
        return Combine(segment, a, b, c, d);
    }

    private static double[] BezierDerivative(double[] segment, double t)
    {
        double u = 1 - t;
        double a = 3 * u * u, b = 6 * u * t, c = 3 * t * t;
        return Combine(segment, -a, a - b, b - c, c);
    }

    private static double[] Combine(double[] segment, double a, double b, double c, double d)
    {
        var result = new double[4];

        for (int k = 0; k < 4; k++)
            result[k] = (segment[k] * a) + (segment[4 + k] * b) + (segment[8 + k] * c) + (segment[12 + k] * d);

        return result;
    }

    private static (double X, double Y) Pixels(double[] position, GuiVector size) =>
        ((position[0] * size.X) + position[1], (position[2] * size.Y) + position[3]);

    /// <summary>The size a path's scales are shares of.</summary>
    private GuiVector SizeAround(Lua L, RobloxInstance path)
    {
        UpdateLayout(L);
        return path.Parent is { } parent && _guiRects.TryGetValue(parent, out GuiRect? rect) ? rect.Size : default;
    }

    /// <summary>The distance in pixels to each sample, <see cref="PathSamples"/> to a segment.</summary>
    private static double[] LengthsAlong(List<double[]> segments, GuiVector size)
    {
        var lengths = new double[(segments.Count * PathSamples) + 1];

        for (int i = 1; i < lengths.Length; i++)
        {
            double[] segment = segments[(i - 1) / PathSamples];
            int step = (i - 1) % PathSamples;
            (double x0, double y0) = Pixels(Bezier(segment, step / (double)PathSamples), size);
            (double x1, double y1) = Pixels(Bezier(segment, (step + 1) / (double)PathSamples), size);
            lengths[i] = lengths[i - 1] + Math.Sqrt(((x1 - x0) * (x1 - x0)) + ((y1 - y0) * (y1 - y0)));
        }

        return lengths;
    }

    private int SamplePath(Lua L, bool arcLength, bool tangent)
    {
        RobloxInstance path = CheckPath(L);
        double t = L.CheckNumber(2);
        List<double[]> segments = SegmentsOf(path);

        if (segments.Count == 0)
            return L.RaiseError($"{path.Name} needs at least two control points");

        t = double.IsNaN(t) ? 0 : Math.Clamp(t, 0, 1);
        GuiVector size = arcLength || tangent ? SizeAround(L, path) : default;

        if (arcLength)
            t = AtLength(LengthsAlong(segments, size), t);

        double along = t * segments.Count;
        int index = Math.Min((int)along, segments.Count - 1);
        double[] segment = segments[index];

        if (tangent)
        {
            (double x, double y) = Pixels(BezierDerivative(segment, along - index), size);
            CallConstructor(L, "Vector2", "new", [x, y]);
        }
        else
        {
            CallConstructor(L, "UDim2", "new", Bezier(segment, along - index));
        }

        return 1;
    }

    /// <summary>The parameter at a share of the whole length.</summary>
    private static double AtLength(double[] lengths, double share)
    {
        double target = share * lengths[^1];
        int next = Array.FindIndex(lengths, length => length >= target);

        if (next <= 0)
            return next == 0 && lengths[^1] == 0 ? share : 0;

        double step = lengths[next] - lengths[next - 1];
        return (next - 1 + (step > 0 ? (target - lengths[next - 1]) / step : 0)) / (lengths.Length - 1);
    }
}
