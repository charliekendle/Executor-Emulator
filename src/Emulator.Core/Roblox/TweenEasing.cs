namespace Emulator.Core.Roblox;

/// <summary>
/// Roblox's easing curves, as <c>TweenService:GetValue</c> exposes them.
/// </summary>
/// <remarks>
/// Each style is defined by its <c>In</c> form and the direction composes it, which is
/// how the standard curves these follow are defined:
/// <c>Out(t) = 1 - In(1 - t)</c> and <c>InOut(t)</c> is the two halves scaled.
/// <para>
/// <c>Bounce</c> is the exception and is written as its <c>Out</c> form, because that is
/// the shape the curve is named for - a ball settling - and deriving <c>Out</c> from an
/// <c>In</c> written backwards would be the same function with worse arithmetic.
/// </para>
/// <para>
/// <c>Bezier</c> and <c>Spring</c> are deliberately absent: Roblox raises for both here
/// and in <c>TweenInfo.new</c>, because neither is defined by alpha alone.
/// </para>
/// </remarks>
public static class TweenEasing
{
    /// <summary>The names <c>GetValue</c> and <c>TweenInfo</c> refuse.</summary>
    public static bool IsUnsupportedStyle(string style) => style is "Bezier" or "Spring";

    public static bool IsKnownStyle(string style) => style is
        "Linear" or "Sine" or "Back" or "Quad" or "Quart" or "Quint" or
        "Bounce" or "Elastic" or "Exponential" or "Circular" or "Cubic";

    public static bool IsKnownDirection(string direction) => direction is "In" or "Out" or "InOut";

    /// <summary>Evaluates a curve at <paramref name="alpha"/>, clamped to 0..1.</summary>
    public static double Evaluate(double alpha, string style, string direction)
    {
        double t = Math.Clamp(alpha, 0, 1);

        if (style == "Bounce")
        {
            return direction switch
            {
                "In" => 1 - BounceOut(1 - t),
                "Out" => BounceOut(t),
                _ => t < 0.5
                    ? (1 - BounceOut(1 - (2 * t))) / 2
                    : ((BounceOut((2 * t) - 1)) / 2) + 0.5,
            };
        }

        return direction switch
        {
            "In" => In(t, style),
            "Out" => 1 - In(1 - t, style),
            _ => t < 0.5
                ? In(2 * t, style) / 2
                : 1 - (In(2 - (2 * t), style) / 2),
        };
    }

    private static double In(double t, string style) => style switch
    {
        "Linear" => t,
        "Sine" => 1 - Math.Cos(t * Math.PI / 2),
        "Quad" => t * t,
        "Cubic" => t * t * t,
        "Quart" => t * t * t * t,
        "Quint" => t * t * t * t * t,
        "Exponential" => t == 0 ? 0 : Math.Pow(2, 10 * (t - 1)),
        "Circular" => 1 - Math.Sqrt(Math.Max(0, 1 - (t * t))),
        "Back" => t * t * (((Back + 1) * t) - Back),
        "Elastic" => ElasticIn(t),
        _ => t,
    };

    /// <summary>The overshoot constant every implementation of Back uses.</summary>
    private const double Back = 1.70158;

    private static double ElasticIn(double t)
    {
        if (t is 0 or 1)
            return t;

        const double Period = 0.3;
        double shift = Period / 4;

        return -Math.Pow(2, 10 * (t - 1)) * Math.Sin((t - 1 - shift) * (2 * Math.PI) / Period);
    }

    private static double BounceOut(double t)
    {
        const double Divisor = 2.75;
        const double Scale = 7.5625;

        if (t < 1 / Divisor)
            return Scale * t * t;

        if (t < 2 / Divisor)
        {
            t -= 1.5 / Divisor;
            return (Scale * t * t) + 0.75;
        }

        if (t < 2.5 / Divisor)
        {
            t -= 2.25 / Divisor;
            return (Scale * t * t) + 0.9375;
        }

        t -= 2.625 / Divisor;
        return (Scale * t * t) + 0.984375;
    }
}
