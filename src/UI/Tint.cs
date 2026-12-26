using System.Windows.Media;

namespace Reostat.UI;

/// <summary>The only colours in the interface: the tint of the light being controlled.</summary>
internal static class Tint
{
    private static readonly Dictionary<int, Brush> Cache = new();
    public static readonly Color Ink = Color.FromRgb(0xF2, 0xF1, 0xEE);

    public static Brush For(int? kelvin)
    {
        int key = kelvin is int k && k > 0 ? Math.Clamp(k, 1700, Ambient.ColorFilter.NeutralKelvin) / 50 : 0;
        if (Cache.TryGetValue(key, out Brush? brush)) return brush;
        brush = new SolidColorBrush(key == 0 ? Ink : ColorOf(key * 50));
        brush.Freeze();
        return Cache[key] = brush;
    }

    public static Color ColorOf(double kelvin)
    {
        double[] white = Ambient.ColorFilter.WhitePoint(kelvin);
        // Pure black-body colour is harsher on carbon than a lamp looks in a room.
        const double strength = 0.78;
        return Color.FromRgb(Mix(white[0], Ink.R), Mix(white[1], Ink.G), Mix(white[2], Ink.B));

        static byte Mix(double channel, byte ink) => (byte)(255 * channel * strength + ink * (1 - strength));
    }
}
