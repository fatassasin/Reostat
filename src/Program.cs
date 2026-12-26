using System.Windows;
using Reostat.Ambient;
using Reostat.Displays;
using Reostat.Home;
using Reostat.Shell;
using Reostat.UI;
using static Reostat.Shell.ShellNative;

namespace Reostat;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--probe"))
        {
            Diagnostics.Run(args.Contains("--write"));
            return;
        }
        int icon = Array.IndexOf(args, "--write-icon");
        if (icon >= 0)
        {
            Theme.WriteAppIcon(args[icon + 1]);
            return;
        }

        using var single = new Mutex(true, @"Local\Reostat", out bool first);
        if (!first)
        {
            const nint broadcast = 0xFFFF;
            PostMessage(broadcast, RegisterWindowMessage(MessageWindow.ShowMessageName), 0, 0);
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"fatal: {e.ExceptionObject}");
        NativeMenu.UseDark();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log.Write($"error: {e.Exception}"); e.Handled = true; };
        app.Startup += (_, _) => new Controller(app);
        app.Run();
        GC.KeepAlive(single);
    }
}

/// <summary>Connects tray icon, panel, system notifications and displays.</summary>
internal sealed class Controller
{
    private readonly Application _app;
    private readonly Settings _settings = Settings.Load();
    private readonly DisplayService _displays;
    private readonly MessageWindow _window = new();
    private readonly TrayIcon _tray;
    private readonly MiHome _home = new();
    private readonly ColorFilter _filter = new();
    private readonly AutoEngine _engine;
    private readonly Panel _panel;
    private readonly Shade _shade;
    private readonly Shortcuts _shortcuts;
    private int _iconStep;

    public Controller(Application app)
    {
        _app = app;
        Log.Write($"started, pid {Environment.ProcessId}");
        _displays = new DisplayService(_settings);
        _tray = new TrayIcon(_window);
        _engine = new AutoEngine(_settings, _displays, _home, _filter);
        _shade = new Shade(_displays, _filter);
        _shortcuts = new Shortcuts(_settings, _window);
        _panel = new Panel(_displays, _settings, _engine, _home, _filter, _shortcuts, _tray.Bounds);
        _shade.KeepAbove = _panel.Handle;

        _window.DisplaysChanged += _displays.Refresh;
        _window.AsleepChanged += _displays.SetAsleep;
        _window.ShowRequested += _panel.Open;
        _window.HotkeyPressed += id => OnShortcut((ShortcutAction)id);
        _window.ThemeChanged += () => ShowIcon(true);
        _displays.LevelChanged += () => ShowIcon(false);
        _tray.Clicked += _panel.Toggle;
        _tray.Wheel += Step;
        _tray.MenuRequested += ShowMenu;
        _displays.Changed += UpdateTip;
        _app.SessionEnding += (_, _) => _settings.Save();

        ShowIcon(true);
        Settings.ListAtStartup();
        _displays.Start();
        _engine.Start();
    }

    // Finer steps than these cannot be told apart at this size.
    private void ShowIcon(bool redraw)
    {
        const int steps = 12;
        int[] levels = _displays.Displays.Select(d => d.Level).OfType<int>().ToArray();
        int step = levels.Length == 0 ? steps / 2 : levels.Max() < 0 ? -1 : (int)Math.Round(Math.Max(0, levels.Average()) * steps / 100);
        if (step == _iconStep && !redraw) return;
        _iconStep = step;
        _tray.Show(Theme.CreateTrayIcon(step / (double)steps));
    }

    private void Step(int notches)
    {
        _displays.Adjust(notches * _settings.Step);
        UpdateTip();
        _panel.Peek();
    }

    private void OnShortcut(ShortcutAction action)
    {
        const int kelvinStep = 100;
        switch (action)
        {
            case ShortcutAction.Brighter: Step(1); break;
            case ShortcutAction.Darker: Step(-1); break;
            case ShortcutAction.Cooler or ShortcutAction.Warmer:
                _engine.AdjustKelvin(action == ShortcutAction.Cooler ? kelvinStep : -kelvinStep);
                _panel.Peek($"色温 {_engine.Kelvin}K");
                break;
        }
    }

    private void UpdateTip() => _tray.SetTip(_displays.Displays.Count == 0
        ? "Reostat：没有接入实体显示器"
        : string.Join("\n", _displays.Displays.Select(d => $"{d.Name}  {(d.Status.Length > 0 ? d.Status : d.LevelText)}")));

    private void ShowMenu(int x, int y)
    {
        var menu = new NativeMenu();
        menu.Add("重新检测显示器", false, () =>
        {
            Log.Write("rescan requested");
            _displays.Refresh(true);
        });
        menu.AddSeparator();
        menu.Add("显示器接回时恢复上次亮度", _settings.RestoreOnReconnect, () =>
        {
            _settings.RestoreOnReconnect = !_settings.RestoreOnReconnect;
            _settings.Save();
        });
        menu.Add("启用快捷键", _settings.Hotkeys, () =>
        {
            _settings.Hotkeys = !_settings.Hotkeys;
            _settings.Save();
            _shortcuts.Apply();
        });
        menu.Add("开机自动启动", Settings.StartWithWindows, () => Settings.StartWithWindows = !Settings.StartWithWindows);
        menu.AddSeparator();
        menu.Add("退出", false, Exit);
        menu.Show(_window.Handle, x, y);
    }

    private void Exit()
    {
        _engine.Stop();
        _displays.Stop();
        _home.Dispose();
        _shade.Dispose();
        _filter.Dispose();
        _tray.Dispose();
        _window.Dispose();
        Log.Write("exited");
        _app.Shutdown();
    }
}
