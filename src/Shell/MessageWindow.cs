using System.Runtime.InteropServices;
using System.Windows.Interop;
using static Reostat.Shell.ShellNative;

namespace Reostat.Shell;

/// <summary>Hidden top-level window: message-only windows would not receive the broadcasts below.</summary>
internal sealed class MessageWindow : IDisposable
{
    public const string ShowMessageName = "Reostat.ShowPanel";

    private readonly HwndSource _source;
    private readonly int _showMessage = RegisterWindowMessage(ShowMessageName);
    private readonly Dictionary<int, (uint, uint)> _hotkeys = new();

    public MessageWindow()
    {
        _source = new HwndSource(new HwndSourceParameters("Reostat") { WindowStyle = unchecked((int)0x80000000), Width = 0, Height = 0 });
        _source.AddHook(OnMessage);
        Guid displayState = GUID_CONSOLE_DISPLAY_STATE;
        RegisterPowerSettingNotification(Handle, ref displayState, 0);
        WTSRegisterSessionNotification(Handle, 0);
    }

    public IntPtr Handle => _source.Handle;
    public void AddHook(HwndSourceHook hook) => _source.AddHook(hook);

    /// <summary>Displays may have changed; true when existing monitor handles should not be reused.</summary>
    public event Action<bool>? DisplaysChanged;
    public event Action<bool>? AsleepChanged;
    public event Action? ThemeChanged;
    public event Action? ShowRequested;
    /// <summary>The id it was registered with.</summary>
    public event Action<int>? HotkeyPressed;

    /// <summary>Replaces the registered keys (id, then modifiers and virtual key). Returns the ids another program already holds.</summary>
    public IReadOnlyCollection<int> SetHotkeys(IReadOnlyDictionary<int, (uint Modifiers, uint Key)> keys)
    {
        foreach (int id in _hotkeys.Keys.Where(id => !keys.TryGetValue(id, out var same) || same != _hotkeys[id]).ToList())
        {
            UnregisterHotKey(Handle, id);
            _hotkeys.Remove(id);
        }
        var taken = new List<int>();
        foreach ((int id, var key) in keys)
        {
            if (_hotkeys.ContainsKey(id)) continue;
            if (RegisterHotKey(Handle, id, key.Modifiers, key.Key)) _hotkeys[id] = key;
            else taken.Add(id);
        }
        return taken;
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_DISPLAYCHANGE:
            case WM_WTSSESSION_CHANGE:
                DisplaysChanged?.Invoke(true);
                break;
            case WM_DEVICECHANGE:
                DisplaysChanged?.Invoke(false);
                break;
            case WM_POWERBROADCAST when (int)wParam == PBT_APMRESUMEAUTOMATIC:
                DisplaysChanged?.Invoke(true);
                break;
            case WM_POWERBROADCAST when (int)wParam == PBT_POWERSETTINGCHANGE:
                if (Marshal.PtrToStructure<Guid>(lParam) == GUID_CONSOLE_DISPLAY_STATE)
                    AsleepChanged?.Invoke(Marshal.ReadInt32(lParam, 20) == 0);
                break;
            case WM_SETTINGCHANGE:
                ThemeChanged?.Invoke();
                break;
            case WM_HOTKEY:
                HotkeyPressed?.Invoke((int)wParam);
                handled = true;
                break;
            default:
                if (msg == _showMessage) ShowRequested?.Invoke();
                break;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        SetHotkeys(new Dictionary<int, (uint, uint)>());
        _source.Dispose();
    }
}
