using System.ComponentModel;

namespace Reostat.Displays;

/// <summary>A monitor as the user sees it. Survives being unplugged and coming back. UI thread only.</summary>
internal sealed class Display : INotifyPropertyChanged
{
    private const int FailuresBeforeNotice = 2;
    private const int FailuresBeforeGivingUpHope = 7;

    private readonly Action<Display, int> _userChanged;
    private int _failures;
    private int? _backlight;
    private string? _rival;

    private readonly Func<int> _lowest;

    public Display(string key, int dim, Func<int> lowest, Action<Display, int> userChanged)
    {
        Dim = dim;
        _lowest = lowest;
        Key = key;
        _userChanged = userChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; }
    public string Name { get; private set; } = "";
    public DisplayPath? Path { get; private set; }
    public DdcSession? Session { get; private set; }
    /// <summary>0-100 is the backlight; below 0 it is at its lowest and the picture is darkened by Dim percent.</summary>
    public int? Level { get; private set; }
    public int Dim { get; private set; }
    public int Lowest => _lowest();

    /// <summary>A level the user chose that no monitor has confirmed yet; handed to the next session after a switch.</summary>
    public int? Pending { get; private set; }
    public long Version { get; private set; }

    public int? Contrast { get; private set; }
    public long ContrastVersion { get; private set; }
    public bool HasContrast => Contrast != null;
    public string ContrastText => Contrast is int contrast ? $"{contrast}" : "不支持";
    public double ContrastValue
    {
        get => Contrast ?? 0;
        set
        {
            int contrast = (int)Math.Round(value);
            if (Contrast == null || contrast == Contrast) return;
            Contrast = contrast;
            Session?.SetContrast(contrast, ++ContrastVersion);
            Changed();
        }
    }

    public void ApplyContrast(int? contrast, long version)
    {
        if (version != ContrastVersion || contrast == Contrast) return;
        Contrast = contrast;
        Changed();
    }

    public bool HasLevel => Level != null;
    public string LevelText => Level is int level ? $"{level}%".Replace('-', '\u2212') : "";
    public string Status =>
        _failures >= FailuresBeforeGivingUpHope ? "没有响应，仍在自动重试"
        : _failures >= FailuresBeforeNotice || Level == null ? "正在连接…"
        : _rival ?? "";

    /// <summary>Bound to the slider: the setter runs only for user input.</summary>
    public double SliderValue
    {
        get => Level ?? 0;
        set
        {
            int level = (int)Math.Round(value);
            if (Level != null && level != Level) _userChanged(this, level);
        }
    }

    public void Attach(DisplayPath path, DdcSession session)
    {
        Path = path;
        Name = path.Name;
        Session = session;
        Changed();
    }

    public void Detach()
    {
        Session?.Stop();
        Session = null;
        Path = null;
        _failures = 0;
    }

    public void SetLevel(int level)
    {
        Level = Math.Clamp(level, Lowest, 100);
        Dim = Math.Max(0, -Level.Value);
        int backlight = Math.Max(0, Level.Value);
        if (backlight != _backlight || Pending != null)
        {
            Pending = _backlight = backlight;
            Version++;
            Session?.SetLevel(backlight, Version);
        }
        Changed();
    }

    public void Restore(int level)
    {
        Level = level;
        Dim = Math.Max(0, -level);
        Pending = _backlight = Math.Max(0, level);
        Version++;
    }

    /// <summary>Returns true when the monitor went from silent to answering, or the other way round.</summary>
    public bool Apply(SessionReport report)
    {
        string before = Status;
        _failures = report.Failures;
        // A reply that started before the user's latest change would make the slider jump back.
        if (report.Ok && report.Version == Version)
        {
            _backlight = report.Level;
            // Someone turned the backlight up elsewhere, so the picture must not stay darkened.
            if (report.Level > DdcSession.RoundingTolerance) Dim = 0;
            Level = Dim > 0 ? -Dim : report.Level;
            Pending = null;
            if (report.Overruled == true) _rival = Rival.Describe(report.Level);
            else if (report.Overruled == false || _rival != null && !Rival.Running) _rival = null;
        }
        Changed();
        return before != Status;
    }

    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
