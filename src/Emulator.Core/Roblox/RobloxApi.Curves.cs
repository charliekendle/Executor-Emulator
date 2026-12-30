using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>FloatCurve, RotationCurve, EulerRotationCurve and Vector3Curve.</summary>
public sealed partial class RobloxApi
{
    /// <param name="Value">One number, or the twelve components of a CFrame.</param>
    private sealed record CurveKey(double Time, double[] Value, string Interpolation, double? Left, double? Right);

    /// <summary>In ascending time order, with no two at the same time.</summary>
    private sealed class CurveKeys : List<CurveKey>, IInstanceState
    {
        public IInstanceState Clone()
        {
            var copy = new CurveKeys();
            copy.AddRange(this);
            return copy;
        }
    }

    private int _curveMethodsRef = -1;

    private static bool IsKeyedCurve(RobloxInstance self) => self.ClassName is "FloatCurve" or "RotationCurve";

    private static bool IsCurveMethod(RobloxInstance self, string key) => self.ClassName switch
    {
        "FloatCurve" or "RotationCurve" => key is "GetKeyAtIndex" or "GetKeyIndicesAtTime" or "GetKeys"
            or "GetValueAtTime" or "InsertKey" or "RemoveKeyAtIndex" or "SetKeys",
        "EulerRotationCurve" => key is "GetAnglesAtTime" or "GetRotationAtTime" or "X" or "Y" or "Z",
        "Vector3Curve" => key is "GetValueAtTime" or "X" or "Y" or "Z",
        _ => false,
    };

    private static bool IsCurveLength(RobloxInstance self, string key) => key == "Length" && IsKeyedCurve(self);

    private static bool PushCurveProperty(Lua L, RobloxInstance self, string key)
    {
        if (!IsCurveLength(self, key))
            return false;

        L.PushInteger(KeysOf(self).Count);
        return true;
    }

    private void InstallCurveMethods(Lua L)
    {
        L.NewTable();

        L.SetHostFunction(-1, "GetKeyAtIndex", lua =>
        {
            RobloxInstance curve = CheckCurve(lua);
            CurveKeys keys = KeysOf(curve);
            int index = lua.CheckInteger(2);

            return index < 1 || index > keys.Count
                ? lua.RaiseError($"{index} is not the index of one of {curve.Name}'s {keys.Count} keys")
                : PushKey(lua, curve, keys[index - 1]) ? 1 : -1;
        });

        L.SetHostFunction(-1, "GetKeys", lua =>
        {
            RobloxInstance curve = CheckCurve(lua);
            CurveKeys keys = KeysOf(curve);
            lua.CreateTable(keys.Count);

            for (int i = 0; i < keys.Count; i++)
            {
                if (!PushKey(lua, curve, keys[i]))
                    return -1;

                lua.RawSetI(-2, i + 1);
            }

            return 1;
        });

        L.SetHostFunction(-1, "GetKeyIndicesAtTime", lua =>
        {
            CurveKeys keys = KeysOf(CheckCurve(lua));
            double time = lua.CheckNumber(2);

            int last = keys.FindLastIndex(key => key.Time <= time);
            int first = keys.FindIndex(key => key.Time >= time);

            lua.CreateTable(2);
            lua.PushInteger(last >= 0 ? last + 1 : Math.Min(1, keys.Count));
            lua.RawSetI(-2, 1);
            lua.PushInteger(first >= 0 ? first + 1 : keys.Count);
            lua.RawSetI(-2, 2);
            return 1;
        });

        L.SetHostFunction(-1, "InsertKey", lua =>
        {
            RobloxInstance curve = CheckCurve(lua);

            if (ReadKey(lua, curve, 2) is not { } key)
                return -1;

            CurveKeys keys = KeysOf(curve);
            (int index, bool added) = Place(keys, key);

            lua.CreateTable(2);
            lua.PushBoolean(added);
            lua.RawSetI(-2, 1);
            lua.PushInteger(index + 1);
            lua.RawSetI(-2, 2);
            return 1;
        });

        L.SetHostFunction(-1, "RemoveKeyAtIndex", lua =>
        {
            CurveKeys keys = KeysOf(CheckCurve(lua));
            int start = lua.CheckInteger(2);
            int count = lua.OptInteger(3, 1);

            int removed = start < 1 ? 0 : Math.Clamp(count, 0, Math.Max(0, keys.Count - start + 1));

            if (removed > 0)
                keys.RemoveRange(start - 1, removed);

            lua.PushInteger(removed);
            return 1;
        });

        L.SetHostFunction(-1, "SetKeys", lua =>
        {
            RobloxInstance curve = CheckCurve(lua);
            lua.CheckTable(2);
            var keys = new List<CurveKey>();

            // Read before any is stored, so that a bad element leaves the curve as it was.
            for (int i = 1; i <= lua.ObjLen(2); i++)
            {
                lua.RawGetI(2, i);

                if (ReadKey(lua, curve, lua.Top) is not { } key)
                    return -1;

                keys.Add(key);
                lua.Pop();
            }

            CurveKeys stored = KeysOf(curve);
            stored.Clear();
            stored.AddRange(keys.OrderBy(key => key.Time).DistinctBy(key => key.Time));

            lua.PushInteger(stored.Count);
            return 1;
        });

        L.SetHostFunction(-1, "GetValueAtTime", lua =>
        {
            RobloxInstance curve = _bridge.CheckInstance(lua, 1);
            double time = lua.CheckNumber(2);

            switch (curve.ClassName)
            {
                case "FloatCurve":
                    PushOptional(lua, SampleFloat(KeysOf(curve), time));
                    return 1;
                case "RotationCurve":
                    return PushRotationAt(lua, KeysOf(curve), time) ? 1 : -1;
                case "Vector3Curve":
                    PushChannels(lua, curve, time);
                    return 1;
                default:
                    return lua.RaiseError($"GetValueAtTime is not a valid member of {curve.ClassName}");
            }
        });

        L.SetHostFunction(-1, "GetAnglesAtTime", lua =>
        {
            PushChannels(lua, CheckEulerCurve(lua), lua.CheckNumber(2));
            return 1;
        });

        L.SetHostFunction(-1, "GetRotationAtTime", lua =>
        {
            RobloxInstance curve = CheckEulerCurve(lua);
            double?[] angles = SampleChannels(curve, lua.CheckNumber(2));

            return PushCFrame(lua, CFrameMath.FromEuler(
                angles[0] ?? 0, angles[1] ?? 0, angles[2] ?? 0, ReadEnum(lua, curve, "RotationOrder"))) ? 1 : -1;
        });

        foreach (string channel in new[] { "X", "Y", "Z" })
        {
            L.SetHostFunction(-1, channel, lua =>
            {
                RobloxInstance curve = _bridge.CheckInstance(lua, 1);
                RobloxInstance? found = ChannelOf(curve, channel);

                if (found is null)
                {
                    found = new RobloxInstance("FloatCurve", channel);

                    // Not on a destroyed curve, whose descendants nothing can add to.
                    if (!curve.IsDestroyed)
                        found.Parent = curve;
                }

                _bridge.PushInstance(lua, found);
                return 1;
            });
        }

        _curveMethodsRef = L.Ref(-1);
        L.Pop();
    }

    private RobloxInstance CheckCurve(Lua L)
    {
        RobloxInstance curve = _bridge.CheckInstance(L, 1);
        return IsKeyedCurve(curve)
            ? curve
            : throw new LuauArgumentException(1, "FloatCurve or RotationCurve", curve.ClassName);
    }

    private RobloxInstance CheckEulerCurve(Lua L)
    {
        RobloxInstance curve = _bridge.CheckInstance(L, 1);
        return curve.ClassName == "EulerRotationCurve"
            ? curve
            : throw new LuauArgumentException(1, "EulerRotationCurve", curve.ClassName);
    }

    private static CurveKeys KeysOf(RobloxInstance curve) => (CurveKeys)(curve.State ??= new CurveKeys());

    /// <summary>Stores a key in its place, over the one at the same time if there is one.</summary>
    private static (int Index, bool Added) Place(CurveKeys keys, CurveKey key)
    {
        int index = keys.FindIndex(other => other.Time >= key.Time);

        if (index < 0)
        {
            keys.Add(key);
            return (keys.Count - 1, true);
        }

        if (keys[index].Time == key.Time)
        {
            keys[index] = key;
            return (index, false);
        }

        keys.Insert(index, key);
        return (index, true);
    }

    /// <summary>The key at a stack slot, or null with the error pushed for the caller to return -1.</summary>
    private CurveKey? ReadKey(Lua L, RobloxInstance curve, int idx)
    {
        int argument = L.AbsIndex(idx);
        string typeName = curve.ClassName + "Key";
        int before = L.Top;

        L.PushValue(argument);
        L.PushString(typeName);

        if (!CallPrelude(L, "readKey", 2, 5))
            return null;

        if (L.IsNil(before + 1))
        {
            L.Top = before;
            L.RaiseError($"expected a {typeName}, got {ValueTypeName(L, argument)}");
            return null;
        }

        double[]? value = curve.ClassName == "FloatCurve"
            ? [L.ToNumber(before + 2)]
            : ValueComponents(L, before + 2, "CFrame");

        var key = new CurveKey(
            L.ToNumber(before + 1), value ?? CFrameMath.Identity, L.ToStringValue(before + 3) ?? "Cubic",
            L.IsNil(before + 4) ? null : L.ToNumber(before + 4),
            L.IsNil(before + 5) ? null : L.ToNumber(before + 5));

        L.Top = before;
        return key;
    }

    private bool PushKey(Lua L, RobloxInstance curve, CurveKey key)
    {
        L.PushString(curve.ClassName + "Key");
        L.PushNumber(key.Time);

        if (key.Value.Length == 1)
            L.PushNumber(key.Value[0]);
        else if (!PushCFrame(L, key.Value))
            return false;

        PushEnumItem(L, "KeyInterpolationMode", key.Interpolation);
        PushOptional(L, key.Left);
        PushOptional(L, key.Right);
        return CallPrelude(L, "newKey", 6, 1);
    }

    private static void PushOptional(Lua L, double? value)
    {
        if (value is { } number)
            L.PushNumber(number);
        else
            L.PushNil();
    }

    /// <summary>The keys around a time and how far between them it is, or one key twice at either end.</summary>
    private static (CurveKey From, CurveKey To, double Alpha)? Segment(CurveKeys keys, double time)
    {
        if (keys.Count == 0)
            return null;

        int next = keys.FindIndex(key => key.Time > time);

        if (next <= 0)
        {
            CurveKey end = next < 0 ? keys[^1] : keys[0];
            return (end, end, 0);
        }

        CurveKey from = keys[next - 1], to = keys[next];
        return (from, to, (time - from.Time) / (to.Time - from.Time));
    }

    private static double? SampleFloat(CurveKeys keys, double time)
    {
        if (Segment(keys, time) is not var (from, to, alpha))
            return null;

        double a = from.Value[0], b = to.Value[0];

        return ReferenceEquals(from, to) ? a : from.Interpolation switch
        {
            "Constant" => a,
            "Linear" => a + ((b - a) * alpha),
            _ => Hermite(a, b, from.Right ?? 0, to.Left ?? 0, to.Time - from.Time, alpha),
        };
    }

    private static double Hermite(double a, double b, double leaving, double arriving, double span, double t)
    {
        double t2 = t * t, t3 = t2 * t;
        return (((2 * t3) - (3 * t2) + 1) * a) + ((t3 - (2 * t2) + t) * span * leaving)
            + (((-2 * t3) + (3 * t2)) * b) + ((t3 - t2) * span * arriving);
    }

    private bool PushRotationAt(Lua L, CurveKeys keys, double time)
    {
        if (Segment(keys, time) is not var (from, to, alpha))
            return PushCFrame(L, CFrameMath.Identity);

        if (ReferenceEquals(from, to) || from.Interpolation == "Constant")
            return PushCFrame(L, from.Value);

        if (from.Interpolation == "Cubic")
        {
            // Roblox documents a cubic Hermite spline with one number for each tangent, and not
            // what that number is a slope of. Here it is of the way from one key to the next.
            alpha = Hermite(0, 1, from.Right ?? 0, to.Left ?? 0, to.Time - from.Time, alpha);

            if (from.Right is not null || to.Left is not null)
            {
                _context.NoteApproximated("RotationCurve:GetValueAtTime",
                    "a cubic segment's tangents are taken as slopes of the progress between its two keys, " +
                    "which Roblox does not document");
            }
        }

        if (!PushCFrame(L, from.Value) || !PushCFrame(L, to.Value))
            return false;

        L.PushNumber(alpha);
        return CallPrelude(L, "lerpCFrame", 3, 1);
    }

    // ------------------------------------------------------------ channels

    private static RobloxInstance? ChannelOf(RobloxInstance curve, string channel) =>
        curve.Children.FirstOrDefault(child => child.ClassName == "FloatCurve" && child.Name == channel);

    private static double?[] SampleChannels(RobloxInstance curve, double time) =>
        [.. new[] { "X", "Y", "Z" }.Select(channel =>
            ChannelOf(curve, channel) is { } found ? SampleFloat(KeysOf(found), time) : null)];

    private static void PushChannels(Lua L, RobloxInstance curve, double time)
    {
        double?[] values = SampleChannels(curve, time);
        L.CreateTable(3);

        for (int i = 0; i < 3; i++)
        {
            PushOptional(L, values[i]);
            L.RawSetI(-2, i + 1);
        }
    }
}
