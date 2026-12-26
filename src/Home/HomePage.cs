using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Threading;
using Reostat.UI;

namespace Reostat.Home;

/// <summary>The devices of one room as the panel shows them.</summary>
internal sealed class HomePage
{
    private readonly MiHome _home;
    private readonly Dictionary<string, Device> _devices = new();
    private readonly Dictionary<bool, string> _built = new();
    private bool _top;

    public HomePage(MiHome home)
    {
        _home = home;
        home.ControlsChanged += Build;
        home.ValueRead += (target, siid, piid, value) => { foreach (DeviceControl c in Find(target, siid, piid)) c.Read(value); };
        home.ValueSet += (target, siid, piid, problem) => { foreach (DeviceControl c in Find(target, siid, piid)) c.Settled(problem); };
    }

    public ObservableCollection<Card> Cards { get; } = new();
    /// <summary>The devices above the desk, in the user's order.</summary>
    public ObservableCollection<Card> Top { get; } = new();

    /// <param name="top">Fill the row above the desk, in the given order, rather than the page of one room.</param>
    public void Show(IEnumerable<Device> devices, bool top)
    {
        _top = top;
        _devices.Clear();
        if (!top) devices = devices.OrderBy(d => d.IsLamp ? 0 : 1).ThenBy(d => d.Kind).ThenBy(d => d.Name);
        foreach (Device d in devices) _devices[d.Did] = d;
        // Nothing will be reported for an empty row.
        if (top && _devices.Count == 0) { Top.Clear(); _built.Remove(true); }
        _home.Open(_devices.Keys);
    }

    public void Hide() => _home.Open(Array.Empty<string>());

    private void Build(IReadOnlyList<DeviceControls> all)
    {
        // A late answer to the page shown before.
        if (all.Any(d => !_devices.ContainsKey(d.Did))) return;
        // Reopening the same room keeps the cards, so the last known state shows at once instead of a blank.
        string next = string.Join("|", all.Select(d => $"{d.Did} {d.Online}"));
        if (_built.GetValueOrDefault(_top) == next) return;
        _built[_top] = next;
        ObservableCollection<Card> cards = _top ? Top : Cards;
        cards.Clear();
        foreach (DeviceControls device in all)
        {
            if (!_devices.TryGetValue(device.Did, out Device? info) || device.Controls.Length == 0) continue;
            cards.Add(new Card(info, device, _home));
        }
    }

    private IEnumerable<DeviceControl> Find(string target, int siid, int piid) =>
        Cards.Concat(Top).SelectMany(c => c.All).Where(c => c.Spec.Target == target && c.Spec.Siid == siid && c.Spec.Piid == piid);
}

internal sealed class Card : INotifyPropertyChanged
{
    private readonly bool _online;

    public Card(Device info, DeviceControls device, MiHome home)
    {
        Name = info.Name;
        _online = device.Online;
        // Cutting an outlet may cut the PC or the screen this very panel is on.
        All = device.Controls.Select(c => new DeviceControl(c, home, info.Kind == "outlet")).ToList();
        Power = All.FirstOrDefault(c => c.Spec.Role == "on");
        Ranges = All.Where(c => c.Spec.Type == "range").ToList();
        Choices = All.Where(c => c.Spec.Type == "choice").ToList();
        Dimmer = info.IsLamp ? Ranges.FirstOrDefault(c => c.Spec.Role == "brightness") : null;
        Main = Dimmer ?? Ranges.FirstOrDefault(c => c.Spec.Role == "temperature") ?? Ranges.FirstOrDefault(c => c.Spec.Role != "kelvin");
        foreach (DeviceControl control in Ranges.Where(c => c.Spec.Role == "brightness")) control.WakeUp = Power;
        if (Main != null) Main.WakeUp = Power;
        foreach (DeviceControl control in All) control.PropertyChanged += (_, _) => Refresh();
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; }
    public List<DeviceControl> All { get; }
    public DeviceControl? Power { get; }
    public List<DeviceControl> Ranges { get; }
    public List<DeviceControl> Choices { get; }
    /// <summary>Brightness, for lamps only.</summary>
    public DeviceControl? Dimmer { get; }
    /// <summary>What dragging the device's circle changes. Null when it can only be switched.</summary>
    public DeviceControl? Main { get; }
    public string ShortName => Regex.Replace(Name, "^米家(智能)?", "") is { Length: > 0 } rest ? rest : Name;

    public bool Online => _online;
    public bool HasPower => Power != null && _online;
    /// <summary>Whether the circle responds: online and read at least once.</summary>
    public bool Ready => _online && (Main ?? Power) is { Known: true };
    public bool Lit => _online && Power?.On != false;
    public string State => !_online ? "离线" : Problem ?? (!Ready ? "…" : Power is { Armed: true } ? "再点断电" : !Lit ? "关" : Main?.Text ?? "开");
    public string Note => !_online ? "离线" : Problem
        ?? (Power is { Armed: true } ? "再点一次才会断电" : "");

    private string? Problem => All.Select(c => c.Problem).FirstOrDefault(p => p != null);

    private void Refresh()
    {
        int? kelvin = (int?)All.FirstOrDefault(c => c.Spec.Role == "kelvin")?.Value;
        foreach (DeviceControl range in Ranges) range.Paint(Lit, Tint.For(kelvin));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}

internal sealed class DeviceControl : INotifyPropertyChanged
{
    // Reads that left before a change arrived would make the slider jump back.
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(4);

    private readonly MiHome _home;
    private readonly bool _confirmOff;
    private readonly DispatcherTimer _send = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _disarm = new() { Interval = TimeSpan.FromSeconds(4) };
    private DateTime _trustReadsAfter;
    private bool _unsent;

    public DeviceControl(ControlSpec spec, MiHome home, bool confirmOff)
    {
        Spec = spec;
        _home = home;
        _confirmOff = confirmOff;
        Options = (spec.Options ?? Array.Empty<ChoiceSpec>()).Select(o => new Choice(this, o)).ToList();
        _send.Tick += (_, _) =>
        {
            _send.Stop();
            if (_unsent) Send();
        };
        _disarm.Tick += (_, _) => { _disarm.Stop(); Armed = false; Notify(); };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ControlSpec Spec { get; }
    public double? Value { get; private set; }
    public List<Choice> Options { get; }
    /// <summary>Switched on first when the user drags this while the device is off.</summary>
    public DeviceControl? WakeUp { get; set; }
    public string? Problem { get; private set; }
    public bool Armed { get; private set; }

    public bool? On => Value is double v ? v != 0 : null;
    public bool Known => Value != null;
    public bool Lit { get; private set; } = true;
    public Brush Tone { get; private set; } = Tint.For(null);

    public string Label => Spec.Role switch
    {
        "brightness" => "亮度", "kelvin" => "色温", "temperature" => "温度", "humidity" => "湿度", "position" => "位置",
        "mode" => "模式", "level" => "档位", _ => "",
    };

    public string Text => Value is not double v ? "" : Spec.Role switch
    {
        "kelvin" => $"{v:0}K", "temperature" => $"{v:0.#}°", _ => $"{v:0}",
    };

    /// <summary>Bound to the slider: the setter runs only for user input.</summary>
    public double SliderValue
    {
        get => Value ?? Spec.Min;
        set
        {
            if (Value == null || value == Value) return;
            if (WakeUp?.On == false) WakeUp.Choose(1);
            Choose(value);
        }
    }

    public void Toggle()
    {
        if (On is not bool on) return;
        if (on && _confirmOff && !Armed)
        {
            Armed = true;
            _disarm.Start();
            Notify();
            return;
        }
        Armed = false;
        _disarm.Stop();
        Choose(on ? 0 : 1);
    }

    /// <summary>Sends at once, then at most every 350 ms while a slider is being dragged; the last value always goes out.</summary>
    public void Choose(double value)
    {
        Value = value;
        Problem = null;
        _trustReadsAfter = DateTime.UtcNow + Settling;
        _unsent = true;
        if (!_send.IsEnabled) Send();
        Notify();
    }

    private void Send()
    {
        _unsent = false;
        double value = Value!.Value;
        object wire = Spec.Type == "switch" ? value != 0 : value == Math.Truncate(value) ? (long)value : value;
        _home.Set(Spec.Target, Spec.Siid, Spec.Piid, wire);
        _send.Start();
    }

    public void Read(JsonElement value)
    {
        if (_unsent || DateTime.UtcNow < _trustReadsAfter) return;
        double? next = value.ValueKind switch
        {
            JsonValueKind.True => 1, JsonValueKind.False => 0, JsonValueKind.Number => value.GetDouble(), _ => null,
        };
        if (next == Value) return;
        Value = next;
        Notify();
    }

    public void Settled(string? problem)
    {
        if (problem != null) _trustReadsAfter = default;
        if (problem == Problem) return;
        Problem = problem;
        Notify();
    }

    public void Paint(bool lit, Brush tone)
    {
        if (Lit == lit && Tone == tone) return;
        (Lit, Tone) = (lit, tone);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Lit)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tone)));
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (Choice option in Options) option.Refresh();
    }
}

internal sealed class Choice : INotifyPropertyChanged
{
    private readonly DeviceControl _owner;
    private readonly ChoiceSpec _spec;

    public Choice(DeviceControl owner, ChoiceSpec spec)
    {
        _owner = owner;
        _spec = spec;
        Text = Translate(spec);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Text { get; }
    public bool Chosen => _owner.Value == _spec.Value;
    public void Choose() => _owner.Choose(_spec.Value);
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chosen)));

    private static string Translate(ChoiceSpec o)
    {
        if (o.Name.StartsWith("Level") && int.TryParse(o.Name[5..], out int level)) return $"{level}";
        return o.Name switch
        {
            "Auto" => "自动", "Cool" => "制冷", "Dry" => "除湿", "Heat" => "制热", "Fan" => "送风",
            "Low" => "低", "Medium" => "中", "High" => "高", "Sleep" => "睡眠", "Favorite" => "最爱",
            "Off" => "关", "Open" => "打开", "Close" => "关闭", "Stop" or "Pause" => "停", "Up" => "升", "Down" => "降",
            _ => o.Comment.Length > 0 ? o.Comment : o.Name,
        };
    }
}
