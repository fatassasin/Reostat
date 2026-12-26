using System.Collections.ObjectModel;
using System.Windows.Threading;

namespace Reostat.Displays;

/// <summary>
/// Keeps the list of adjustable displays true to what Windows currently has attached.
/// Notifications make it fast; the periodic topology comparison makes it reliable when one is missed.
/// All members run on the UI thread, and every call that can block is pushed off it.
/// </summary>
internal sealed class DisplayService
{
    private const int WatchPollMs = 2000;
    private const int IdlePollMs = 60000;
    private const int CaptureTimeoutMs = 5000;
    /// <summary>A screen that comes up black would look broken, so remembered levels are never taken lower than this.</summary>
    private const int LowestRemembered = -60;

    private readonly Settings _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<string, Display> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _watch;
    private readonly DispatcherTimer _settle;
    private readonly DispatcherTimer _save;

    private string? _signature;
    private bool _scanning, _scanAgain, _reopen;
    private bool _live, _asleep;

    public DisplayService(Settings settings)
    {
        _settings = settings;
        _watch = Timer(TimeSpan.FromSeconds(2), () => _ = Scan());
        _settle = Timer(TimeSpan.FromMilliseconds(400), () => { _settle!.Stop(); _ = Scan(); });
        _save = Timer(TimeSpan.FromSeconds(3), () => { _save!.Stop(); _settings.Save(); });
    }

    public ObservableCollection<Display> Displays { get; } = new();
    public string VirtualNames { get; private set; } = "";

    public event Action? Changed;
    /// <summary>The level of one display moved, by whatever cause.</summary>
    public event Action? LevelChanged;
    /// <summary>The user, not the program, chose a new level for this display.</summary>
    public event Action<Display>? UserChanged;

    public void Start()
    {
        _watch.Start();
        _ = Scan();
    }

    /// <summary>Something about the displays may have changed. Bursts of calls collapse into one scan.</summary>
    /// <param name="reopen">Replace every monitor handle even if the topology looks the same.</param>
    public void Refresh(bool reopen)
    {
        _reopen |= reopen;
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>While the panel is open, levels are re-read often so the monitor's own buttons show up too.</summary>
    public void SetLive(bool live)
    {
        _live = live;
        UpdatePolling();
    }

    public void SetAsleep(bool asleep)
    {
        if (_asleep == asleep) return;
        _asleep = asleep;
        UpdatePolling();
        if (!asleep) Refresh(true);
    }

    public void SetLevel(Display display, int level)
    {
        if (_settings.Linked)
        {
            foreach (Display each in Displays) if (each.HasLevel) SetByUser(each, level);
        }
        else SetByUser(display, level);
        Remember();
    }

    public void Adjust(int delta)
    {
        foreach (Display each in Displays) if (each.Level is int level) SetByUser(each, level + delta);
        Remember();
    }

    public void Adjust(Display display, int delta)
    {
        if (display.Level is int level) SetLevel(display, level + delta);
    }

    /// <summary>Call after the permitted range below 0 changed.</summary>
    public void LowestChanged()
    {
        foreach (Display display in Displays) if (display.Level is int level) display.SetLevel(level);
        Changed?.Invoke();
    }

    private void SetByUser(Display display, int level)
    {
        display.SetLevel(level);
        UserChanged?.Invoke(display);
    }

    public void Stop()
    {
        _watch.Stop();
        _settle.Stop();
        _save.Stop();
        _settings.Save();
        foreach (Display display in Displays) display.Detach();
    }

    private int LowestRestored => Math.Max(_settings.LowestLevel, LowestRemembered);
    private int PollMs => _live ? WatchPollMs : _asleep ? Timeout.Infinite : IdlePollMs;

    private void UpdatePolling()
    {
        foreach (Display display in Displays) display.Session?.SetPollInterval(PollMs);
    }

    private async Task Scan()
    {
        if (_scanning) { _scanAgain = true; return; }
        _scanning = true;
        try
        {
            do
            {
                _scanAgain = false;
                Task<Topology?> capture = Task.Run(Topology.Capture);
                if (await Task.WhenAny(capture, Task.Delay(CaptureTimeoutMs)) != capture)
                {
                    Log.Write("display query timed out");
                    continue;
                }
                Topology? topology = await capture;
                if (topology == null) continue;

                if (_reopen || topology.Signature != _signature) Apply(topology);
            }
            while (_scanAgain);
        }
        catch (Exception e)
        {
            Log.Write($"scan failed: {e}");
        }
        finally
        {
            _scanning = false;
        }
    }

    private void Apply(Topology topology)
    {
        bool same = topology.Signature == _signature;
        _reopen = false;
        _signature = topology.Signature;
        if (!same)
        {
            Log.Write("displays: " + (topology.Displays.Count == 0 ? "none"
                : string.Join(", ", topology.Displays.Select(d => $"{d.Name}{(d.IsVirtual ? " (virtual)" : "")} {d.GdiName} {d.HMonitor:x}"))));
        }

        List<DisplayPath> real = topology.Displays.Where(d => !d.IsVirtual)
            .OrderBy(d => d.Bounds.Left).ThenBy(d => d.Bounds.Top).ToList();
        VirtualNames = string.Join("、", topology.Displays.Where(d => d.IsVirtual).Select(d => d.Name).Distinct());

        var present = Displays.ToHashSet();
        var next = new List<Display>();
        foreach (DisplayPath path in real)
        {
            if (!_known.TryGetValue(path.Key, out Display? display))
            {
                int dim = Math.Max(0, -Math.Max(LowestRestored, _settings.LastLevels.GetValueOrDefault(path.Key)));
                _known[path.Key] = display = new Display(path.Key, dim, () => _settings.LowestLevel, SetLevel);
                display.PropertyChanged += (_, _) => LevelChanged?.Invoke();
            }

            bool returning = !present.Contains(display);
            if (returning && _settings.RestoreOnReconnect && display.Pending == null
                && _settings.LastLevels.TryGetValue(path.Key, out int remembered))
                display.Restore(Math.Max(remembered, LowestRestored));

            display.Session?.Stop();
            display.Attach(path, new DdcSession(path, display.Pending, display.Version, display.ContrastVersion, PollMs, OnReport, OnContrast));
            next.Add(display);
        }

        foreach (Display gone in present.Except(next)) gone.Detach();
        if (!Displays.SequenceEqual(next))
        {
            Displays.Clear();
            foreach (Display display in next) Displays.Add(display);
        }
        Changed?.Invoke();
    }

    private void OnReport(DdcSession session, SessionReport report) => _dispatcher.BeginInvoke(() =>
    {
        Display? display = Displays.FirstOrDefault(d => d.Session == session);
        if (display == null) return;
        if (display.Apply(report))
            Log.Write(report.Ok ? $"{display.Name}: answering, {display.Level}%"
                : $"{display.Name}: no answer after {report.Failures} tries (0x{report.Error:x8})");
        if (report.Ok) Remember();
        Changed?.Invoke();
    });

    private void OnContrast(DdcSession session, int? contrast, long version) =>
        _dispatcher.BeginInvoke(() => Displays.FirstOrDefault(d => d.Session == session)?.ApplyContrast(contrast, version));

    private void Remember()
    {
        bool changed = false;
        foreach (Display display in Displays)
        {
            if (display.Level is not int level) continue;
            if (_settings.LastLevels.TryGetValue(display.Key, out int old) && old == level) continue;
            _settings.LastLevels[display.Key] = level;
            changed = true;
        }
        if (!changed) return;
        _save.Stop();
        _save.Start();
    }

    private static DispatcherTimer Timer(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += (_, _) => tick();
        return timer;
    }
}
