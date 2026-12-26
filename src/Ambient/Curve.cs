namespace Reostat.Ambient;

/// <param name="At">Amount of light, 0-1.</param>
/// <param name="Value">Screen level or colour temperature at that light.</param>
internal readonly record struct CurvePoint(double At, int Value);

/// <summary>Points in order of light, joined by straight lines. The first stands at 0 and the last at 1.</summary>
internal static class Curve
{
    /// <summary>Points closer together than this count as the same amount of light.</summary>
    public const double Near = 0.02;
    /// <summary>Amounts of light that are marked and that the first curves have points at.</summary>
    public static readonly double[] Marks = { 0, 0.25, 0.5, 0.75, 1 };
    /// <summary>Height of the sun, in degrees, at each mark in mode Sun.</summary>
    private static readonly double[] SunMarks = { -6, 0, 8, 16, 25 };
    /// <summary>Where lamps at full power stand; the last mark is full daylight.</summary>
    public const double LampsFull = 0.5;
    private const double DaylightLux = 300;

    public static double At(IReadOnlyList<CurvePoint> points, double light)
    {
        if (light <= points[0].At) return points[0].Value;
        for (int i = 1; i < points.Count; i++)
        {
            (CurvePoint a, CurvePoint b) = (points[i - 1], points[i]);
            if (light <= b.At) return b.At <= a.At ? b.Value : a.Value + (b.Value - a.Value) * (light - a.At) / (b.At - a.At);
        }
        return points[^1].Value;
    }

    /// <summary>The place of the point at this light, which is added on the line when there is none.</summary>
    public static int Ensure(List<CurvePoint> points, double light)
    {
        int found = points.FindIndex(p => Math.Abs(p.At - light) < Near);
        if (found >= 0) return found;
        int place = points.FindIndex(p => p.At > light);
        points.Insert(place, new CurvePoint(Math.Round(light, 3), (int)Math.Round(At(points, light))));
        return place;
    }

    public static bool Usable(IReadOnlyList<CurvePoint>? points) =>
        points is { Count: >= 2 } && points[0].At == 0 && points[^1].At == 1 && points.Zip(points.Skip(1)).All(p => p.First.At < p.Second.At);

    // The eye judges light by ratio, so the scale runs along the logarithm of the reading.
    public static double FromLux(double lux) => Math.Min(1, Math.Log(1 + lux) / Math.Log(1 + DaylightLux));
    public static double ToLux(double light) => Math.Exp(light * Math.Log(1 + DaylightLux)) - 1;

    public static double FromSun(double elevation) => Between(elevation, SunMarks, Marks);
    public static double ToSun(double light) => Between(light, Marks, SunMarks);

    private static double Between(double value, double[] from, double[] to)
    {
        if (value <= from[0]) return to[0];
        for (int i = 1; i < from.Length; i++)
            if (value < from[i]) return to[i - 1] + (to[i] - to[i - 1]) * (value - from[i - 1]) / (from[i] - from[i - 1]);
        return to[^1];
    }
}
