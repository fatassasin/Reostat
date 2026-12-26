using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;
using Microsoft.Win32;
using Reostat.Ambient;
using Reostat.Home;
using Reostat.Shell;

namespace Reostat;

internal sealed class Settings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string RunName = "Reostat";
    private static string RunCommand => $"\"{Environment.ProcessPath}\"";
    private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Percent per wheel notch or hotkey press.</summary>
    public int Step { get; set; } = 2;
    public bool Linked { get; set; }
    public bool Hotkeys { get; set; } = true;
    public bool RestoreOnReconnect { get; set; }
    /// <summary>Below 0 the backlight stays at its lowest and the picture itself is darkened.</summary>
    public Dictionary<string, int> LastLevels { get; set; } = new();

    public Dictionary<ShortcutAction, Shortcut?> Shortcuts { get; set; } = new();
    private static readonly Dictionary<ShortcutAction, Shortcut> DefaultShortcuts = new()
    {
        [ShortcutAction.Brighter] = new(ModifierKeys.Control, Key.Up),
        [ShortcutAction.Darker] = new(ModifierKeys.Control, Key.Down),
        [ShortcutAction.Cooler] = new(ModifierKeys.Control | ModifierKeys.Windows, Key.Up),
        [ShortcutAction.Warmer] = new(ModifierKeys.Control | ModifierKeys.Windows, Key.Down),
    };

    public bool BelowZero { get; set; } = true;
    /// <summary>Each step below 0 takes one percent of the picture away, so -100 is black.</summary>
    [JsonIgnore] public int LowestLevel => BelowZero ? -100 : 0;

    public bool FilterOn { get; set; }
    public int FilterKelvin { get; set; } = 5000;
    /// <summary>What a colour temperature curve starts from in the dark.</summary>
    public int NightKelvin { get; set; }
    public int FilterBrightness { get; set; } = 100;

    public AutoMode Mode { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    /// <summary>Mode Home follows this sensor when set, otherwise the lamps below.</summary>
    public Device? Sensor { get; set; }
    public List<Device> RoomLamps { get; set; } = new();
    public List<string> IgnoredLamps { get; set; } = new();
    /// <summary>Whether daylight, estimated from the sun, counts as light in the room beside the lamps.</summary>
    public bool CountDaylight { get; set; } = true;
    /// <summary>The user's own curves: brightness per monitor, colour temperature for all. Null or missing until edited.</summary>
    public Dictionary<string, List<CurvePoint>> LightLevels { get; set; } = new();
    public Dictionary<string, List<CurvePoint>> SunLevels { get; set; } = new();
    public List<CurvePoint>? LightKelvins { get; set; }
    public List<CurvePoint>? SunKelvins { get; set; }
    /// <summary>What a curve starts from in mode Home: room dark, lamps fully on, full daylight.</summary>
    public int DarkBrightness { get; set; } = 5;
    public int LitBrightness { get; set; } = 40;
    public int DayBrightness { get; set; } = 100;
    /// <summary>What a curve starts from in mode Sun once the sun is down.</summary>
    public int NightBrightness { get; set; } = 15;
    /// <summary>Devices above the desk, in order. Null until the user picks any: the lamps and air conditioner of the study.</summary>
    public List<string>? TopDevices { get; set; }
    /// <summary>The place last shown on the Mi Home page.</summary>
    public string? HomePlace { get; set; }
    /// <summary>What the user added to the automatic brightness, per monitor.</summary>
    public Dictionary<string, int> Offsets { get; set; } = new();
    /// <summary>What the user added to the automatic colour temperature.</summary>
    public int KelvinOffset { get; set; }

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) is { } loaded)
            {
                loaded.Step = Math.Clamp(loaded.Step, 1, 25);
                loaded.LastLevels ??= new();
                loaded.Offsets ??= new();
                loaded.RoomLamps ??= new();
                loaded.IgnoredLamps ??= new();
                loaded.FilterKelvin = Math.Clamp(loaded.FilterKelvin, 2700, 6500);
                loaded.LightLevels ??= new();
                loaded.SunLevels ??= new();
                loaded.FilterBrightness = Math.Clamp(loaded.FilterBrightness, 30, 100);
                return loaded.WithDefaults();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write($"settings unreadable, using defaults: {e.Message}");
        }
        return new Settings().WithDefaults();
    }

    // A cleared shortcut is stored as null and stays cleared; only actions never seen before get their default.
    private Settings WithDefaults()
    {
        Shortcuts ??= new();
        NightKelvin = NightKelvin == 0 ? FilterKelvin : Math.Clamp(NightKelvin, 2700, 6500);
        foreach ((ShortcutAction action, Shortcut keys) in DefaultShortcuts) Shortcuts.TryAdd(action, keys);
        return this;
    }

    public List<CurvePoint> LevelsOf(AutoMode mode, string display)
    {
        if ((mode == AutoMode.Sun ? SunLevels : LightLevels).TryGetValue(display, out List<CurvePoint>? own) && Curve.Usable(own)) return own;
        return mode == AutoMode.Sun
            ? Start(light => Mix(NightBrightness, DayBrightness, Sun.Daylight(Curve.ToSun(light))))
            : Start(light => light <= Curve.LampsFull ? Mix(DarkBrightness, LitBrightness, light / Curve.LampsFull)
                : Mix(LitBrightness, DayBrightness, (light - Curve.LampsFull) / (1 - Curve.LampsFull)));
    }

    public List<CurvePoint> KelvinsOf(AutoMode mode)
    {
        if ((mode == AutoMode.Sun ? SunKelvins : LightKelvins) is { } own && Curve.Usable(own)) return own;
        return Start(light => Mix(NightKelvin, ColorFilter.NeutralKelvin, mode == AutoMode.Sun ? Sun.Daylight(Curve.ToSun(light))
            : Math.Max(0, (light - Curve.LampsFull) / (1 - Curve.LampsFull))) / 50 * 50);
    }

    private static List<CurvePoint> Start(Func<double, int> value) => Curve.Marks.Select(light => new CurvePoint(light, value(light))).ToList();
    private static int Mix(int a, int b, double share) => (int)Math.Round(a + (b - a) * share);

    public void SetLevels(AutoMode mode, string display, List<CurvePoint> points) => (mode == AutoMode.Sun ? SunLevels : LightLevels)[display] = points;
    public void SetKelvins(AutoMode mode, List<CurvePoint> points)
    {
        if (mode == AutoMode.Sun) SunKelvins = points;
        else LightKelvins = points;
    }

    public void Save()
    {
        try
        {
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, FilePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"settings not saved: {e.Message}");
        }
    }

    /// <summary>
    /// The same switch as the one beside "Reostat" on Windows' own Startup page. The entry is always listed there;
    /// whether it runs is the first byte of Windows' approval value, which is odd when switched off.
    /// </summary>
    public static bool StartWithWindows
    {
        get
        {
            using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKey), approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return string.Equals(run?.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase)
                && (approved?.GetValue(RunName) is not byte[] { Length: > 0 } state || state[0] % 2 == 0);
        }
        set
        {
            var state = new byte[12];
            state[0] = (byte)(value ? 2 : 3);
            if (!value) BitConverter.TryWriteBytes(state.AsSpan(4), DateTime.UtcNow.ToFileTimeUtc());
            using RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey), approved = Registry.CurrentUser.CreateSubKey(ApprovedKey);
            approved.SetValue(RunName, state, RegistryValueKind.Binary);
            run.SetValue(RunName, RunCommand);
        }
    }

    /// <summary>Lists the program on the Startup page, switched off until the user decides, and follows it when it is moved.</summary>
    public static void ListAtStartup()
    {
        using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKey), approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        if (run?.GetValue(RunName) is not string command) StartWithWindows = false;
        else if (!string.Equals(command, RunCommand, StringComparison.OrdinalIgnoreCase))
            StartWithWindows = approved?.GetValue(RunName) is not byte[] { Length: > 0 } state || state[0] % 2 == 0;
    }
}
