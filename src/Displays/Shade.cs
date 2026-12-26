using System.Runtime.InteropServices;
using System.Windows.Threading;
using Reostat.Ambient;

namespace Reostat.Displays;

/// <summary>
/// Darkens the picture once a monitor's backlight is at its lowest. What all monitors have in common goes into the
/// colour filter, which also covers the pointer and menus; the rest of a darker monitor is a black sheet above it.
/// </summary>
internal sealed class Shade : IDisposable
{
    private const uint WS_POPUP = 0x80000000, WS_DISABLED = 0x08000000, SS_BLACKRECT = 4;
    private const uint WS_EX_TOPMOST = 8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, LWA_ALPHA = 2, WDA_EXCLUDEFROMCAPTURE = 0x11;
    private static readonly IntPtr HWND_TOPMOST = -1;
    /// <summary>The filter also darkens the pointer and Reostat's own panel, so it stops here and the sheets do the rest.</summary>
    private const double FilterFloor = 0.3;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    private readonly DisplayService _displays;
    private readonly ColorFilter _filter;
    private readonly Dictionary<Display, IntPtr> _sheets = new();
    private readonly DispatcherTimer _onTop = new() { Interval = TimeSpan.FromSeconds(2) };

    public Shade(DisplayService displays, ColorFilter filter)
    {
        _displays = displays;
        _filter = filter;
        displays.Changed += Update;
        displays.LevelChanged += Update;
        filter.OwnerChanged += Update;
        // Other topmost windows may have been opened above the sheets since.
        _onTop.Tick += (_, _) => Update();
    }

    /// <summary>A window to keep above the sheets while it is visible, so that brightness can be turned up again from black.</summary>
    public IntPtr KeepAbove { get; set; }

    private void Update()
    {
        List<Display> shown = _displays.Displays.Where(d => d.Path != null).ToList();
        double common = _filter.Available && shown.Count > 0 ? Math.Max(FilterFloor, shown.Max(d => 1 - d.Dim / 100.0)) : 1;
        _filter.Shade = common;

        IntPtr below = KeepAbove != IntPtr.Zero && IsWindowVisible(KeepAbove) ? KeepAbove : HWND_TOPMOST;
        bool menuOpen = IsWindowVisible(FindWindow("#32768", null));

        foreach (Display gone in _sheets.Keys.Except(shown).ToList()) Remove(gone);
        foreach (Display display in shown)
        {
            double cover = 1 - (1 - display.Dim / 100.0) / common;
            if (cover < 0.005) { Remove(display); continue; }
            bool created = !_sheets.TryGetValue(display, out IntPtr sheet);
            if (created)
            {
                sheet = CreateWindowEx(WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE,
                    "Static", "", WS_POPUP | WS_DISABLED | SS_BLACKRECT, 0, 0, 0, 0, 0, 0, 0, 0);
                if (sheet == IntPtr.Zero) { Log.Write($"shade not created: {Marshal.GetLastWin32Error()}"); continue; }
                // Screenshots and streams should show the picture, not how dark the room is.
                SetWindowDisplayAffinity(sheet, WDA_EXCLUDEFROMCAPTURE);
                _sheets[display] = sheet;
            }
            var b = display.Path!.Bounds;
            SetLayeredWindowAttributes(sheet, 0, (byte)Math.Round(cover * 255), LWA_ALPHA);
            SetWindowPos(sheet, below, b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top,
                SWP_NOACTIVATE | SWP_SHOWWINDOW | (menuOpen && !created ? SWP_NOZORDER : 0));
        }
        if (_sheets.Count > 0) _onTop.Start(); else _onTop.Stop();
    }

    private void Remove(Display display)
    {
        if (_sheets.Remove(display, out IntPtr sheet)) DestroyWindow(sheet);
    }

    public void Dispose()
    {
        _onTop.Stop();
        foreach (Display display in _sheets.Keys.ToList()) Remove(display);
    }
}
