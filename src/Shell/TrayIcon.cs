using System.Runtime.InteropServices;
using System.Windows.Threading;
using static Reostat.Shell.ShellNative;

namespace Reostat.Shell;

internal sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = WM_APP + 1;
    private const uint IconId = 1;
    private const int HoverSlack = 6;

    private readonly MessageWindow _window;
    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly HookProc _hookProc;
    private readonly DispatcherTimer _tick;

    private IntPtr _icon, _hook;
    private string _tip = "Reostat";
    private bool _added;
    private RECT _iconRect;
    private POINT _lastHover;
    private int _wheelRemainder;

    public TrayIcon(MessageWindow window)
    {
        _window = window;
        _window.AddHook(OnMessage);
        _hookProc = OnMouse;
        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _tick.Tick += (_, _) => Tick();
    }

    public event Action? Clicked;
    public event Action<int, int>? MenuRequested;
    /// <summary>Whole wheel notches; positive is away from the user.</summary>
    public event Action<int>? Wheel;

    public void Show(IntPtr icon)
    {
        IntPtr old = _icon;
        _icon = icon;
        Send(_added ? NIM_MODIFY : NIM_ADD);
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    public void SetTip(string tip)
    {
        if (tip.Length > 127) tip = tip[..127];
        if (tip == _tip) return;
        _tip = tip;
        if (_added) Send(NIM_MODIFY);
    }

    public RECT? Bounds()
    {
        var id = new NOTIFYICONIDENTIFIER { cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(), hWnd = _window.Handle, uID = IconId };
        return Shell_NotifyIconGetRect(ref id, out RECT rect) == 0 ? rect : null;
    }

    private void Send(uint message)
    {
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _window.Handle,
            uID = IconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
            szTip = _tip,
            szInfo = "",
            szInfoTitle = "",
            uVersion = 4,
        };
        bool ok = Shell_NotifyIcon(message, ref data);
        if (message != NIM_ADD) return;
        _added = ok;
        if (ok) Shell_NotifyIcon(NIM_SETVERSION, ref data);
        // At sign-in the taskbar may not be ready to accept icons yet.
        else _tick.Start();
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated)
        {
            _added = false;
            Send(NIM_ADD);
        }
        else if (msg == CallbackMessage)
        {
            handled = true;
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case WM_MOUSEMOVE: StartHover(); break;
                case NIN_SELECT or NIN_KEYSELECT: Clicked?.Invoke(); break;
                case WM_CONTEXTMENU:
                    long position = wParam.ToInt64();
                    MenuRequested?.Invoke((short)(position & 0xFFFF), (short)((position >> 16) & 0xFFFF));
                    break;
            }
        }
        return IntPtr.Zero;
    }

    // Windows never sends wheel messages to notification icons. A mouse hook is the only way to see them,
    // and it is installed just while the pointer rests on the icon so it costs nothing the rest of the time.
    private void StartHover()
    {
        GetCursorPos(out _lastHover);
        if (_hook != IntPtr.Zero) return;
        _iconRect = Bounds() ?? default;
        _wheelRemainder = 0;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _hookProc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) Log.Write($"mouse hook failed: {Marshal.GetLastWin32Error()}");
        _tick.Start();
    }

    private void StopHover()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private bool IsOverIcon(POINT p) => _iconRect.Contains(p)
        || (Math.Abs(p.X - _lastHover.X) <= HoverSlack && Math.Abs(p.Y - _lastHover.Y) <= HoverSlack);

    private IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && (int)wParam == WM_MOUSEWHEEL)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (IsOverIcon(info.pt))
            {
                _wheelRemainder += (short)(info.mouseData >> 16);
                int notches = _wheelRemainder / 120;
                _wheelRemainder -= notches * 120;
                // Hooks must return promptly or Windows silently drops them.
                if (notches != 0) _tick.Dispatcher.BeginInvoke(() => Wheel?.Invoke(notches));
                return 1;
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void Tick()
    {
        if (!_added && _icon != IntPtr.Zero) Send(NIM_ADD);
        if (_hook != IntPtr.Zero && GetCursorPos(out POINT p) && !IsOverIcon(p)) StopHover();
        if (_added && _hook == IntPtr.Zero) _tick.Stop();
    }

    public void Dispose()
    {
        _tick.Stop();
        StopHover();
        if (_added) Send(NIM_DELETE);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
    }
}
