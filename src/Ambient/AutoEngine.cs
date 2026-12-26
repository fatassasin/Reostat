using System.Windows.Threading;
using Reostat.Displays;
using Reostat.Home;

namespace Reostat.Ambient;

/// <summary>Home follows lamps or a light sensor in Mi Home, Sun follows the sun's position at the given coordinates.</summary>
[Flags]
internal enum AutoMode { Manual = 0, Home = 1, Sun = 2 }

/// <summary>Turns the light in the room or the sun's position into screen brightness, colour temperature and filter strength.</summary>
internal sealed class AutoEngine
{
    private const int WarmestFilter = 2700;

    private readonly Settings _settings;
    private readonly DisplayService _displays;
    private readonly MiHome _home;
    private readonly ColorFilter _filter;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _ramp = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly Dictionary<Display, (DdcSession? Session, int Target)> _applied = new();
    private readonly HashSet<Display> _moving = new();
    private bool _previewing;
    private AutoMode _viewed;
    private string _logged = "";

    public AutoEngine(Settings settings, DisplayService displays, MiHome home, ColorFilter filter)
    {
        _settings = settings;
        _displays = displays;
        _home = home;
        _filter = filter;
        _clock.Tick += (_, _) => Update();
        _ramp.Tick += (_, _) => Ramp();
        _home.Changed += OnHome;
        _displays.Changed += ApplyBrightness;
        _displays.UserChanged += OnUserChanged;
    }

    /// <summary>Where the light stands along the curves, 0-1. Null when brightness is manual or nothing has been read yet.</summary>
    public double? Position { get; private set; }
    /// <summary>What the curve calls for, before the user's correction.</summary>
    public int? TargetOf(Display display) => Position is double at ? (int)Math.Round(Curve.At(_settings.LevelsOf(_settings.Mode, display.Key), at)) : null;
    public int Kelvin { get; private set; } = ColorFilter.NeutralKelvin;
    public int FilterBrightness { get; private set; } = 100;
    public bool HasOffsets => _settings.KelvinOffset != 0 || _displays.Displays.Any(d => Offset(d) != 0);

    /// <summary>How much of their full light the lamps give, 0-1.</summary>
    public double LampLight { get; private set; }

    public event Action? Changed;

    public void Start()
    {
        _clock.Start();
        SettingsChanged();
    }

    /// <summary>Call after any change to the mode, the filter, the location or the source of light.</summary>
    public void SettingsChanged()
    {
        if (HomeNeeded && _home.Devices.Count == 0) _home.Discover();
        _home.Watch(HomeNeeded ? _settings.RoomLamps.Select(l => l.Did) : Array.Empty<string>(), HomeNeeded ? _settings.Sensor?.Did : null);
        Update();
    }

    private bool HomeNeeded => _settings.Mode == AutoMode.Home || _viewed == AutoMode.Home;

    /// <summary>Reads the light for a mode the user is looking at, without putting it in force. Manual when they look at none.</summary>
    public void View(AutoMode mode)
    {
        if (_viewed == mode) return;
        _viewed = mode;
        SettingsChanged();
    }

    /// <summary>Puts one mode in force in place of the other. Corrections belong to the mode they were made in and go with it.</summary>
    public void Follow(AutoMode mode)
    {
        if (_settings.Mode == mode) return;
        _settings.Mode = mode;
        _settings.Offsets.Clear();
        _settings.KelvinOffset = 0;
        _settings.Save();
        SettingsChanged();
    }

    public void FollowLamps(string place)
    {
        _settings.Sensor = null;
        _settings.RoomLamps = _home.Devices.Where(d => d.IsLamp && d.Place == place).ToList();
        _settings.IgnoredLamps.Clear();
        SettingsChanged();
    }

    public void FollowSensor(Device sensor)
    {
        _settings.Sensor = sensor;
        SettingsChanged();
    }

    /// <summary>The user makes the picture cooler or warmer. In the automatic modes this stays as a correction on top.</summary>
    public void AdjustKelvin(int delta)
    {
        if (_settings.FilterOn) SetKelvin(Math.Clamp(Kelvin + delta, WarmestFilter, ColorFilter.NeutralKelvin));
        else
        {
            _settings.FilterOn = true;
            Update();
        }
        _settings.Save();
    }

    public void SetKelvin(int target)
    {
        if (!_settings.FilterOn)
        {
            _settings.FilterOn = true;
            Update();
        }
        if (_settings.Mode == AutoMode.Manual) _settings.FilterKelvin = target;
        else _settings.KelvinOffset += target - Kelvin;
        Update();
    }

    public void ResetOffsets()
    {
        _settings.Offsets.Clear();
        _settings.KelvinOffset = 0;
        _settings.Save();
        Update();
    }

    /// <summary>Puts a point with what the user now has at this light into the curves, in place of the correction everywhere.</summary>
    public void KeepOffsets()
    {
        if (Position is not double at) return;
        foreach (Display display in _displays.Displays)
        {
            if (!_settings.Offsets.Remove(display.Key, out int by)) continue;
            _settings.SetLevels(_settings.Mode, display.Key, WithPoint(_settings.LevelsOf(_settings.Mode, display.Key), at, by, display.Lowest, 100));
        }
        if (_settings.KelvinOffset != 0)
            _settings.SetKelvins(_settings.Mode, WithPoint(_settings.KelvinsOf(_settings.Mode), at, _settings.KelvinOffset, WarmestFilter, ColorFilter.NeutralKelvin));
        _settings.KelvinOffset = 0;
        _settings.Save();
        Update();
    }

    private static List<CurvePoint> WithPoint(List<CurvePoint> curve, double at, int by, int lowest, int highest)
    {
        var next = curve.ToList();
        int i = Curve.Ensure(next, at);
        next[i] = next[i] with { Value = Math.Clamp(next[i].Value + by, lowest, highest) };
        return next;
    }

    public void PreviewKelvin(int kelvin) => _filter.Set(kelvin, FilterBrightness / 100.0);

    /// <summary>Shows a level on the monitor itself while the user drags a point of its curve.</summary>
    public void Preview(Display display, int level)
    {
        _previewing = true;
        _moving.Clear();
        display.SetLevel(level);
    }

    public void EndPreview()
    {
        if (!_previewing) return;
        _previewing = false;
        _applied.Clear();
        ApplyBrightness();
    }

    public void Stop()
    {
        _clock.Stop();
        _ramp.Stop();
    }

    private void OnHome()
    {
        if (HomeNeeded && _settings.Sensor == null && _settings.RoomLamps.Count == 0
            && _home.Devices.FirstOrDefault(d => d.IsLamp && d.Online && d.Room.Contains("书房")) is Device lamp)
        {
            FollowLamps(lamp.Place);
            return;
        }
        Update();
    }

    private void Update()
    {
        double? position = PositionOf(_settings.Mode);
        Position = position;
        // Without a first reading the light is unknown, not off: leave the screen as it is.
        if (_settings.Mode == AutoMode.Home && position == null) { Changed?.Invoke(); return; }

        // By day the filter's dimming fades, judged by the light the mode in force goes by.
        double daylight = _settings.Mode switch
        {
            AutoMode.Sun => Sun.Daylight(Elevation),
            AutoMode.Home => Math.Max(0, (position!.Value - Curve.LampsFull) / (1 - Curve.LampsFull)),
            _ => 0,
        };
        double kelvin = _settings.FilterKelvin, dim = 100 - (100 - _settings.FilterBrightness) * (1 - daylight);
        string levels = string.Join("/", _displays.Displays.Select(TargetOf));
        if (position != null && levels != _logged)
            Log.Write($"automatic brightness {levels}%, " + (_settings.Mode == AutoMode.Sun ? $"sun at {Elevation:0} degrees" : $"room light {position * 100:0}%"));
        _logged = levels;
        if (position is double light) kelvin = Math.Clamp(Curve.At(_settings.KelvinsOf(_settings.Mode), light) + _settings.KelvinOffset, WarmestFilter, ColorFilter.NeutralKelvin);
        Kelvin = _settings.FilterOn ? (int)(Math.Round(kelvin / 50) * 50) : ColorFilter.NeutralKelvin;
        FilterBrightness = _settings.FilterOn ? (int)Math.Round(dim) : 100;
        _filter.Set(Kelvin, FilterBrightness / 100.0);
        ApplyBrightness();
        Changed?.Invoke();
    }

    private double Elevation => Sun.Elevation(DateTime.UtcNow, _settings.Latitude, _settings.Longitude);

    /// <summary>Where the light a mode goes by stands now, whether or not that mode is in force.</summary>
    public double? PositionOf(AutoMode mode) => mode switch
    {
        AutoMode.Sun => Curve.FromSun(Elevation),
        AutoMode.Home when _settings.Sensor != null => _home.Lux is LuxReading lux ? Curve.FromLux(lux.Lux) : null,
        AutoMode.Home when _home.Lamps.Count > 0 => FromLamps(_settings.CountDaylight ? Sun.Daylight(Elevation) : 0),
        _ => null,
    };

    private double FromLamps(double daylight)
    {
        LampLight = Math.Min(1, _settings.RoomLamps.Where(l => !_settings.IgnoredLamps.Contains(l.Did))
            .Where(l => _home.Lamps.TryGetValue(l.Did, out LampState s) && s.Lit)
            .Sum(l => l.Weight * _home.Lamps[l.Did].Brightness / 100.0));
        // Lamps being off at noon does not mean the room is dark.
        return Math.Max(LampLight * Curve.LampsFull, daylight);
    }

    private int Offset(Display display) => _settings.Offsets.GetValueOrDefault(display.Key);

    private void ApplyBrightness()
    {
        if (_previewing) return;
        if (Position == null) { _applied.Clear(); _moving.Clear(); _ramp.Stop(); return; }
        foreach (Display display in _displays.Displays)
        {
            if (!display.HasLevel || TargetOf(display) is not int brightness) continue;
            var want = (display.Session, Math.Clamp(brightness + Offset(display), display.Lowest, 100));
            // Comparing the session too makes a monitor that has just come back get its level again.
            if (_applied.TryGetValue(display, out var done) && done == want) continue;
            _applied[display] = want;
            _moving.Add(display);
        }
        if (_moving.Count > 0) _ramp.Start();
    }

    private void Ramp()
    {
        // A display leaves _moving once it arrives, so its own buttons win from then on until the light changes.
        foreach (Display display in _moving.ToArray())
        {
            if (display.Level is not int level || !_applied.TryGetValue(display, out var goal) || level == goal.Target)
            {
                _moving.Remove(display);
                continue;
            }
            int gap = goal.Target - level;
            int step = Math.Max(1, (int)Math.Ceiling(Math.Abs(gap) / 4.0));
            display.SetLevel(level + Math.Sign(gap) * step);
        }
        if (_moving.Count == 0) _ramp.Stop();
    }

    // Changing the brightness by hand while the lights are in charge is a correction to keep, not a fight to win.
    private void OnUserChanged(Display display)
    {
        if (TargetOf(display) is not int brightness || display.Level is not int level) return;
        if (level == brightness) _settings.Offsets.Remove(display.Key);
        else _settings.Offsets[display.Key] = level - brightness;
        _applied[display] = (display.Session, level);
        _moving.Remove(display);
        Changed?.Invoke();
    }
}

internal static class Sun
{
    private const double DarkElevation = -4, FullDaylightElevation = 25, HorizonElevation = -0.833;

    /// <summary>0 from dusk to dawn, rising to 1 once the sun is well up.</summary>
    public static double Daylight(double elevation)
    {
        double t = Math.Clamp((elevation - DarkElevation) / (FullDaylightElevation - DarkElevation), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Local times of sunrise and sunset today, null where the sun does not cross the horizon.</summary>
    public static (DateTime? Rise, DateTime? Set) Today(double? latitude, double? longitude)
    {
        DateTime midnight = DateTime.Today.ToUniversalTime();
        DateTime? rise = null, set = null;
        bool wasUp = Elevation(midnight, latitude, longitude) > HorizonElevation;
        for (int minute = 1; minute <= 24 * 60; minute++)
        {
            DateTime at = midnight.AddMinutes(minute);
            bool up = Elevation(at, latitude, longitude) > HorizonElevation;
            if (up && !wasUp) rise = at.ToLocalTime();
            if (!up && wasUp) set = at.ToLocalTime();
            wasUp = up;
        }
        return (rise, set);
    }

    /// <summary>Degrees above the horizon. Without a location, an equinox day by the local clock.</summary>
    public static double Elevation(DateTime utc, double? latitude, double? longitude) =>
        latitude is double lat && longitude is double lon ? Elevation(utc, lat, lon)
            : 60 * Math.Sin((utc.ToLocalTime().TimeOfDay.TotalHours - 6) / 12 * Math.PI);

    private static double Elevation(DateTime utc, double latitude, double longitude)
    {
        const double rad = Math.PI / 180;
        double days = (utc - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays;
        double anomaly = (357.529 + 0.98560028 * days) * rad;
        double ecliptic = (280.459 + 0.98564736 * days + 1.915 * Math.Sin(anomaly) + 0.02 * Math.Sin(2 * anomaly)) * rad;
        double tilt = 23.439 * rad;
        double declination = Math.Asin(Math.Sin(tilt) * Math.Sin(ecliptic));
        double ascension = Math.Atan2(Math.Cos(tilt) * Math.Sin(ecliptic), Math.Cos(ecliptic));
        double sidereal = (280.46062 + 360.98564737 * days + longitude) * rad;
        return Math.Asin(Math.Sin(latitude * rad) * Math.Sin(declination)
            + Math.Cos(latitude * rad) * Math.Cos(declination) * Math.Cos(sidereal - ascension)) / rad;
    }
}
