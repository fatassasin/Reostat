using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Reostat.Ambient;

/// <summary>
/// Warms and dims the picture with the Windows magnifier's colour matrix. The matrix belongs to the desktop
/// compositor rather than to one output, so it stays in place when displays come and go. UI thread only.
/// </summary>
internal sealed class ColorFilter : IDisposable
{
    public const int NeutralKelvin = 6500;
    private const int FadeMs = 900, ShadeFadeMs = 120;
    /// <summary>However the settings add up, the picture stays readable.</summary>
    private const double Darkest = 0.1;

    [DllImport("magnification.dll")] private static extern bool MagInitialize();
    [DllImport("magnification.dll")] private static extern bool MagUninitialize();
    [DllImport("magnification.dll")] private static extern bool MagSetFullscreenColorEffect(float[] matrix);
    [DllImport("magnification.dll")] private static extern bool MagGetFullscreenColorEffect([Out] float[] matrix);

    private readonly bool _ready = MagInitialize();
    private readonly DispatcherTimer _fade = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer _guard = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Stopwatch _clock = new();

    private double[] _from = { 1, 1, 1 }, _to = { 1, 1, 1 }, _shown = { 1, 1, 1 };
    private bool _touched;
    private double _kelvin = NeutralKelvin, _brightness = 1, _shade = 1;
    private int _fadeMs = FadeMs;

    public ColorFilter()
    {
        if (!_ready) Log.Write("colour filter unavailable");
        _fade.Tick += (_, _) => Fade();
        _guard.Tick += (_, _) => Guard();
        IrisRunning = FindIris();
        _guard.Start();
    }

    /// <summary>Windows lets one process at a time own the matrix, and Iris holds it for as long as it runs.</summary>
    public bool IrisRunning { get; private set; }
    /// <summary>Some other program, such as the Windows magnifier, owns the matrix. Retried by the guard.</summary>
    public bool Refused { get; private set; }
    public bool Available => _ready && !IrisRunning && !Refused;
    public event Action? OwnerChanged;

    /// <param name="brightness">0-1 on top of the monitor's own brightness.</param>
    public void Set(double kelvin, double brightness)
    {
        (_kelvin, _brightness) = (kelvin, brightness);
        Retarget(FadeMs);
    }

    /// <summary>0-1, multiplied into the picture for levels below the backlight's lowest.</summary>
    public double Shade
    {
        set
        {
            if (_shade == value) return;
            _shade = value;
            Retarget(ShadeFadeMs);
        }
    }

    private void Retarget(int fadeMs)
    {
        double level = Math.Max(Darkest, _brightness * _shade);
        double[] target = WhitePoint(_kelvin).Select(c => Math.Round(c * level, 4)).ToArray();
        if (target.SequenceEqual(_to)) return;
        _fadeMs = fadeMs;
        _from = _shown;
        _to = target;
        if (IrisRunning) return;
        _clock.Restart();
        _fade.Start();
    }

    private void Fade()
    {
        double t = Math.Min(1, _clock.ElapsedMilliseconds / (double)_fadeMs);
        double eased = t * t * (3 - 2 * t);
        Write(_from.Zip(_to, (a, b) => a + (b - a) * eased).ToArray());
        if (t >= 1) _fade.Stop();
    }

    private void Guard()
    {
        bool iris = FindIris();
        if (iris != IrisRunning)
        {
            IrisRunning = iris;
            Log.Write(iris ? "Iris started, filter stands down" : "Iris gone, filter takes over");
            _fade.Stop();
            if (!iris) Write(_to);
            OwnerChanged?.Invoke();
            return;
        }
        if (iris || !_touched || _fade.IsEnabled || !_ready) return;
        if (Refused) { Write(_to); return; }

        var matrix = new float[25];
        if (!MagGetFullscreenColorEffect(matrix)) return;
        bool intact = Math.Abs(matrix[0] - _shown[0]) < 0.004 && Math.Abs(matrix[6] - _shown[1]) < 0.004 && Math.Abs(matrix[12] - _shown[2]) < 0.004;
        if (intact) return;
        Log.Write("filter was reset by the system, applied again");
        Write(_to);
    }

    private void Write(double[] rgb)
    {
        _shown = rgb;
        if (!_ready) return;
        _touched = true;
        var matrix = new float[25];
        matrix[0] = (float)rgb[0];
        matrix[6] = (float)rgb[1];
        matrix[12] = (float)rgb[2];
        matrix[18] = matrix[24] = 1;
        bool refused = !MagSetFullscreenColorEffect(matrix);
        if (refused == Refused) return;
        Refused = refused;
        Log.Write(refused ? "filter refused, another program owns it" : "filter in place");
        OwnerChanged?.Invoke();
    }

    private static bool FindIris()
    {
        Process[] found = Process.GetProcessesByName("Iris");
        foreach (Process p in found) p.Dispose();
        return found.Length > 0;
    }

    // Tanner Helland's approximation of black-body colour, scaled so that 6500 K leaves white untouched.
    internal static double[] WhitePoint(double kelvin)
    {
        double[] at = Raw(Math.Min(kelvin, NeutralKelvin)), neutral = Raw(NeutralKelvin);
        return at.Zip(neutral, (a, n) => Math.Clamp(a / n, 0, 1)).ToArray();

        static double[] Raw(double k)
        {
            double t = k / 100;
            return new[]
            {
                255,
                99.4708025861 * Math.Log(t) - 161.1195681661,
                138.5177312231 * Math.Log(t - 10) - 305.0447927307,
            };
        }
    }

    public void Dispose()
    {
        _fade.Stop();
        _guard.Stop();
        if (_touched && !IrisRunning) Write(new double[] { 1, 1, 1 });
        if (_ready) MagUninitialize();
    }
}
