using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using static Reostat.Shell.ShellNative;

namespace Reostat.UI;

internal static class Theme
{
    public static bool TaskbarIsLight => Read("SystemUsesLightTheme");

    private static bool Read(string name)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue(name) is int value && value != 0;
    }

    public static readonly Color Carbon = Color.FromRgb(0x1A, 0x1A, 0x1A);
    /// <summary>Outlines of lamps, screens and bars; the empty part of a reading; text on a lit surface.</summary>
    public static readonly Brush Outline = Frozen(0x6A6A6A), Track = Frozen(0x3A3A3A), OnLight = Frozen(0x161616);

    public static void Apply(ResourceDictionary resources)
    {
        Set("PanelBack", Carbon);
        Set("Text", Tint.Ink);
        Set("SubText", Color.FromRgb(0xAE, 0xAC, 0xA6));
        resources["Outline"] = Outline;
        resources["Now"] = Tint.For(2700);

        void Set(string name, Color color) => resources[name] = new SolidColorBrush(color);
    }

    private static Brush Frozen(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    /// <param name="level">Share of full brightness, 0-1; negative while the picture is darkened below the backlight's lowest.</param>
    public static IntPtr CreateTrayIcon(double level)
    {
        int size = GetSystemMetricsForDpi(49, GetDpiForSystem());
        byte[] png = RenderMark(size, TaskbarIsLight ? Colors.Black : Colors.White, null, level);
        return CreateIconFromResourceEx(png, png.Length, true, 0x00030000, size, size, 0);
    }

    /// <summary>A disc that light rises in, as the devices in the panel do. Below zero only the ring is left.</summary>
    private static byte[] RenderMark(int size, Color color, Color? background, double level)
    {
        const double ring = 1.25, outer = 6.9, inner = outer - ring, least = 0.12;
        var center = new Point(8, 8);
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(size / 16.0, size / 16.0));
            if (background is Color back)
            {
                dc.DrawRoundedRectangle(new SolidColorBrush(back), null, new Rect(0, 0, 16, 16), 3.6, 3.6);
                dc.PushTransform(new ScaleTransform(0.76, 0.76, 8, 8));
            }
            var brush = new SolidColorBrush(color);
            dc.DrawEllipse(null, new Pen(brush, ring), center, outer - ring / 2, outer - ring / 2);
            if (level >= 0)
            {
                double height = 2 * inner * Math.Clamp(level, least, 1);
                dc.PushClip(new RectangleGeometry(new Rect(0, 8 + inner - height, 16, height)));
                // Reaching under the ring leaves no seam between the two.
                dc.DrawEllipse(brush, null, center, inner + ring / 2, inner + ring / 2);
                dc.Pop();
            }
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>Writes the multi-size .ico that the project file embeds in the exe.</summary>
    public static void WriteAppIcon(string path)
    {
        int[] sizes = { 16, 24, 32, 48, 256 };
        List<byte[]> images = sizes.Select(s => RenderMark(s, Tint.Ink, Carbon, 0.42)).ToList();
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write((short)0);
        writer.Write((short)1);
        writer.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            writer.Write((byte)(sizes[i] % 256));
            writer.Write((byte)(sizes[i] % 256));
            writer.Write((short)0);
            writer.Write((short)1);
            writer.Write((short)32);
            writer.Write(images[i].Length);
            writer.Write(offset);
            offset += images[i].Length;
        }
        foreach (byte[] image in images) writer.Write(image);
    }
}
