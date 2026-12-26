namespace Reostat.Displays;

/// <param name="Overruled">Whether the last written level was undone by the time it was read back; null when nothing was checked.</param>
internal readonly record struct SessionReport(bool Ok, int Level, long Version, int Failures, int Error, bool? Overruled = null);

/// <summary>
/// Owns the DDC/CI conversation with one monitor, on its own thread, for as long as one topology lasts.
/// A driver call that never returns therefore strands only this thread; the next topology gets a new session.
/// </summary>
internal sealed class DdcSession
{
    private const int VerifyDelayMs = 700;
    /// <summary>Monitors that round to coarser steps stay within this of what was asked.</summary>
    public const int RoundingTolerance = 5;
    private static readonly int[] BackoffMs = { 250, 500, 1000, 1500, 2500, 4000, 6000, 10000, 15000 };

    private readonly DisplayPath _path;
    private readonly Action<DdcSession, SessionReport> _report;
    private readonly ManualResetEvent _stop = new(false);
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();

    private int? _target;
    private long _version;
    private (int Level, long Version)? _unverified;
    private long _rewrittenVersion = -1;
    private int _pollMs;

    private readonly Action<DdcSession, int?, long> _reportContrast;
    private int? _contrastTarget;
    private long _contrastVersion;
    private int _contrastFailures;

    public DdcSession(DisplayPath path, int? target, long version, long contrastVersion, int pollMs,
        Action<DdcSession, SessionReport> report, Action<DdcSession, int?, long> reportContrast)
    {
        _path = path;
        _target = target;
        _version = version;
        _pollMs = pollMs;
        _report = report;
        _contrastVersion = contrastVersion;
        _reportContrast = reportContrast;
        new Thread(Run) { IsBackground = true, Name = $"DDC {path.Name}" }.Start();
    }

    public void SetLevel(int level, long version)
    {
        lock (_gate) { _target = level; _version = version; }
        _wake.Set();
    }

    public void SetContrast(int contrast, long version)
    {
        lock (_gate) { _contrastTarget = contrast; _contrastVersion = version; }
        _wake.Set();
    }

    public void SetPollInterval(int ms)
    {
        if (Interlocked.Exchange(ref _pollMs, ms) != ms) _wake.Set();
    }

    public void Stop() => _stop.Set();

    private bool Stopped => _stop.WaitOne(0);

    private void Run()
    {
        DdcMonitor? monitor = null;
        int failures = 0;
        while (!Stopped)
        {
            if (Exchange(ref monitor, out int waitMs, out int error))
            {
                failures = 0;
                WaitHandle.WaitAny(new WaitHandle[] { _stop, _wake }, waitMs);
                continue;
            }

            monitor?.Dispose();
            monitor = null;
            int backoff = BackoffMs[Math.Min(failures, BackoffMs.Length - 1)];
            failures++;
            Report(new SessionReport(false, 0, 0, failures, error));

            // The first stretch ignores _wake so dragging a slider cannot hammer a monitor that is still waking up.
            _stop.WaitOne(BackoffMs[0]);
            if (backoff > BackoffMs[0]) WaitHandle.WaitAny(new WaitHandle[] { _stop, _wake }, backoff - BackoffMs[0]);
        }
        monitor?.Dispose();
    }

    private bool Exchange(ref DdcMonitor? monitor, out int waitMs, out int error)
    {
        waitMs = 0;
        if (monitor == null)
        {
            monitor = DdcMonitor.Open(_path.HMonitor, _path.PhysicalIndex, out error);
            // Reading first establishes the monitor's own maximum, which writes are scaled to.
            if (monitor == null) return false;
            if (monitor.Read() == null) { error = monitor.LastError; return false; }
        }

        int? target;
        long version;
        lock (_gate) { target = _target; version = _version; }

        if (target is int wanted)
        {
            if (!monitor.Write(wanted)) { error = monitor.LastError; return false; }
            lock (_gate) { if (_version == version) _target = null; }
            _unverified = (wanted, version);
            Report(new SessionReport(true, wanted, version, 0, 0));
            waitMs = VerifyDelayMs;
            error = 0;
            return true;
        }

        int? contrast;
        long contrastVersion;
        lock (_gate) { contrast = _contrastTarget; contrastVersion = _contrastVersion; _contrastTarget = null; }
        if (contrast is int chosen)
        {
            // A refused write is not repeated: the next reading shows the user what the monitor really does.
            monitor.WriteContrast(chosen);
            waitMs = VerifyDelayMs;
            error = 0;
            return true;
        }

        if (monitor.Read() is not int level) { error = monitor.LastError; return false; }
        error = 0;

        // Right after a mode switch a monitor may acknowledge a write and drop it. Repeat it once,
        // then accept whatever the monitor reports, since some round to coarser steps.
        if (_unverified is { } sent && sent.Version == version && sent.Level != level && _rewrittenVersion != version)
        {
            _rewrittenVersion = version;
            lock (_gate) { if (_version == version) _target ??= sent.Level; }
            return true;
        }
        bool? overruled = _unverified is { } wrote && wrote.Version == version ? Math.Abs(wrote.Level - level) > RoundingTolerance : null;
        _unverified = null;
        Report(new SessionReport(true, level, version, 0, 0, overruled));
        ReadContrast(monitor, contrastVersion);
        waitMs = Volatile.Read(ref _pollMs);
        return true;
    }

    // Failing here says nothing about brightness, so it never counts against the connection.
    private void ReadContrast(DdcMonitor monitor, long version)
    {
        const int giveUpAfter = 3;
        if (_contrastFailures >= giveUpAfter) return;
        int? contrast = monitor.ReadContrast();
        _contrastFailures = contrast == null ? _contrastFailures + 1 : 0;
        if (!Stopped && (contrast != null || _contrastFailures == giveUpAfter)) _reportContrast(this, contrast, version);
    }

    private void Report(SessionReport report)
    {
        if (!Stopped) _report(this, report);
    }
}
