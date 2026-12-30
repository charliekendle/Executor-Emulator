namespace Emulator.Core.Roblox;

/// <summary>
/// CFrame arithmetic on the twelve components a CFrame is stored as, in managed code.
/// </summary>
/// <remarks>
/// The prelude's CFrame can do all of this in Luau, and calling it from a host function is
/// exactly the unwinding hazard the trampoline exists to avoid (landmine 1) - a script can
/// replace the global, and then <c>GetPivot</c> runs the script's code from inside a
/// managed frame. So the arithmetic is here and only the result goes back through
/// <c>CFrame.new</c>.
///
/// The component order is the one <c>CFrame.new</c> takes and
/// <see cref="RobloxBridge.ReadValueAt"/> gives back: the position, then the rotation
/// row-major.
///
/// The two Euler conversions are not interchangeable and both were measured against a real
/// client. <c>Orientation</c> is Y-X-Z, which is what <c>CFrame:ToOrientation</c> answers;
/// <c>Rotation</c> is the legacy X-Y-Z, and for one rotation matrix a real client reports
/// (17.19, 40.11, -22.92) for the first and (22.02, 37.98, -36.90) for the second.
/// </remarks>
internal static class CFrameMath
{
    public static readonly double[] Identity = [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1];

    public static bool IsCFrame(double[]? components) => components is { Length: 12 };

    /// <summary>a * b, as Roblox composes two CFrames.</summary>
    public static double[] Multiply(double[] a, double[] b)
    {
        var result = new double[12];

        for (int row = 0; row < 3; row++)
        {
            double position = a[row];

            for (int k = 0; k < 3; k++)
                position += a[3 + (row * 3) + k] * b[k];

            result[row] = position;

            for (int column = 0; column < 3; column++)
            {
                double sum = 0;

                for (int k = 0; k < 3; k++)
                    sum += a[3 + (row * 3) + k] * b[3 + (k * 3) + column];

                result[3 + (row * 3) + column] = sum;
            }
        }

        return result;
    }

    /// <summary>The inverse: the rotation transposed, and the position turned through it.</summary>
    public static double[] Inverse(double[] a)
    {
        var result = new double[12];

        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
                result[3 + (row * 3) + column] = a[3 + (column * 3) + row];

            double position = 0;

            for (int k = 0; k < 3; k++)
                position -= a[3 + (k * 3) + row] * a[k];

            result[row] = position;
        }

        return result;
    }

    public static double[] WithPosition(double[] a, double x, double y, double z) =>
        [x, y, z, a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11]];

    /// <summary>The position alone.</summary>
    public static double[] Position(double[] a) => [a[0], a[1], a[2]];

    /// <summary>
    /// <c>Orientation</c> in degrees: the Y-X-Z angles, as <c>CFrame:ToOrientation</c>
    /// gives them.
    /// </summary>
    public static double[] Orientation(double[] a) =>
    [
        Degrees(Math.Asin(Math.Clamp(-a[8], -1, 1))),
        Degrees(Math.Atan2(a[5], a[11])),
        Degrees(Math.Atan2(a[6], a[7])),
    ];

    /// <summary><c>Rotation</c> in degrees: the legacy X-Y-Z angles.</summary>
    public static double[] Rotation(double[] a) =>
    [
        Degrees(Math.Atan2(-a[8], a[11])),
        Degrees(Math.Asin(Math.Clamp(a[5], -1, 1))),
        Degrees(Math.Atan2(-a[4], a[3])),
    ];

    /// <summary>A rotation built from <c>Orientation</c>'s degrees, at the origin.</summary>
    public static double[] FromOrientation(double x, double y, double z) =>
        Multiply(AboutY(Radians(y)), Multiply(AboutX(Radians(x)), AboutZ(Radians(z))));

    /// <summary>A rotation built from <c>Rotation</c>'s degrees, at the origin.</summary>
    public static double[] FromRotation(double x, double y, double z) =>
        Multiply(AboutX(Radians(x)), Multiply(AboutY(Radians(y)), AboutZ(Radians(z))));

    /// <summary><c>CFrame.fromEulerAngles</c>: radians, in the order an Enum.RotationOrder names.</summary>
    public static double[] FromEuler(double x, double y, double z, string order)
    {
        double[] result = Identity;

        foreach (char axis in order)
            result = Multiply(result, axis == 'X' ? AboutX(x) : axis == 'Y' ? AboutY(y) : AboutZ(z));

        return result;
    }

    private static double[] AboutX(double angle) =>
        [0, 0, 0, 1, 0, 0, 0, Math.Cos(angle), -Math.Sin(angle), 0, Math.Sin(angle), Math.Cos(angle)];

    private static double[] AboutY(double angle) =>
        [0, 0, 0, Math.Cos(angle), 0, Math.Sin(angle), 0, 1, 0, -Math.Sin(angle), 0, Math.Cos(angle)];

    private static double[] AboutZ(double angle) =>
        [0, 0, 0, Math.Cos(angle), -Math.Sin(angle), 0, Math.Sin(angle), Math.Cos(angle), 0, 0, 0, 1];

    /// <summary>
    /// Degrees, with negative zero flattened: <c>asin(-0)</c> is -0, and a real client
    /// reports a part turned about Y alone as (0, 90, 0) rather than (-0, 90, 0).
    /// </summary>
    private static double Degrees(double radians)
    {
        double degrees = radians * (180 / Math.PI);

        return degrees == 0 ? 0 : degrees;
    }

    private static double Radians(double degrees) => degrees * (Math.PI / 180);
}
