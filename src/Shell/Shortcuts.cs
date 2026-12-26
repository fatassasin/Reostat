using System.Text.Json.Serialization;
using System.Windows.Input;
using System.Windows.Threading;

namespace Reostat.Shell;

internal enum ShortcutAction { Brighter, Darker, Cooler, Warmer }

/// <param name="Modifiers">As RegisterHotKey takes them, which is also how WPF numbers its ModifierKeys.</param>
internal sealed record Shortcut(ModifierKeys Modifiers, Key Key)
{
    /// <summary>Without one of these a shortcut would swallow ordinary typing in every program.</summary>
    [JsonIgnore] public bool Safe => (Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0 || Key is >= Key.F1 and <= Key.F24;

    [JsonIgnore]
    public string Text
    {
        get
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            parts.Add(Key switch
            {
                Key.Up => "↑", Key.Down => "↓", Key.Left => "←", Key.Right => "→",
                Key.PageUp => "Page Up", Key.PageDown => "Page Down", Key.OemPlus => "=", Key.OemMinus => "-",
                Key.OemComma => ",", Key.OemPeriod => ".", Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
                >= Key.D0 and <= Key.D9 => $"{Key - Key.D0}", >= Key.NumPad0 and <= Key.NumPad9 => $"小键盘 {Key - Key.NumPad0}",
                _ => Key.ToString(),
            });
            return string.Join(" + ", parts);
        }
    }
}

/// <summary>Keeps the chosen keys registered with Windows, trying again while another program holds one of them.</summary>
internal sealed class Shortcuts
{
    private readonly Settings _settings;
    private readonly MessageWindow _window;
    private readonly DispatcherTimer _retry = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _paused;

    public Shortcuts(Settings settings, MessageWindow window)
    {
        _settings = settings;
        _window = window;
        _retry.Tick += (_, _) => Apply();
        Apply();
    }

    public IReadOnlySet<ShortcutAction> Taken { get; private set; } = new HashSet<ShortcutAction>();
    public event Action? Changed;

    public Shortcut? this[ShortcutAction action] => _settings.Shortcuts.GetValueOrDefault(action);

    public void Set(ShortcutAction action, Shortcut? keys)
    {
        foreach (ShortcutAction other in _settings.Shortcuts.Where(s => keys != null && s.Value == keys).Select(s => s.Key).ToList())
            _settings.Shortcuts[other] = null;
        _settings.Shortcuts[action] = keys;
        _settings.Save();
        Apply();
    }

    /// <summary>While the user records new keys, the old ones must reach the panel like any others.</summary>
    public void Pause(bool on)
    {
        if (_paused == on) return;
        _paused = on;
        Apply();
    }

    public void Apply()
    {
        var wanted = _settings.Hotkeys && !_paused
            ? _settings.Shortcuts.Where(s => s.Value != null).ToDictionary(s => (int)s.Key, s => ((uint)s.Value!.Modifiers, (uint)KeyInterop.VirtualKeyFromKey(s.Value.Key)))
            : new Dictionary<int, (uint, uint)>();
        var taken = _window.SetHotkeys(wanted).Select(id => (ShortcutAction)id).ToHashSet();
        if (taken.Count > 0) _retry.Start(); else _retry.Stop();
        if (taken.SetEquals(Taken)) return;
        Taken = taken;
        Changed?.Invoke();
    }
}
