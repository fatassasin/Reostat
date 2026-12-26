using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Reostat.Ambient;
using Reostat.Displays;
using Reostat.Home;
using Reostat.Shell;
using static Reostat.Shell.ShellNative;

namespace Reostat.UI;

internal partial class Panel : Window
{
    private const int GapDip = 12;
    private const uint SWP_NOSIZE = 1, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10;
    private static readonly TimeSpan PeekTime = TimeSpan.FromSeconds(1.6);

    private readonly DisplayService _service;
    private readonly Settings _settings;
    private readonly AutoEngine _engine;
    private readonly MiHome _home;
    private readonly HomePage _page;
    private readonly ColorFilter _filter;
    private readonly Shortcuts _shortcuts;
    private readonly Dictionary<ShortcutAction, Button> _keyButtons = new();
    private ShortcutAction? _recording;
    private readonly DispatcherTimer _save;
    private readonly Func<RECT?> _iconBounds;
    private readonly DispatcherTimer _peek;
    private readonly IntPtr _hwnd;
    private int _wheelRemainder;
    private long _closedAt;
    private RECT _anchor;
    private bool _loading, _settingsTab;
    private Page _shown = Page.Desk;
    /// <summary>The page being looked at. The mode in force is the one in the settings.</summary>
    private AutoMode _tab;
    /// <summary>The monitor whose curve is being edited, or null for all of them.</summary>
    private string? _line;

    private enum Page { Desk, Devices, Pick }

    public Panel(DisplayService service, Settings settings, AutoEngine engine, MiHome home, ColorFilter filter, Shortcuts shortcuts, Func<RECT?> iconBounds)
    {
        _service = service;
        _settings = settings;
        _engine = engine;
        _home = home;
        _page = new HomePage(home);
        _filter = filter;
        _shortcuts = shortcuts;
        _iconBounds = iconBounds;
        _loading = true;
        Theme.Apply(Resources);
        InitializeComponent();
        Screens.Bind(service.Displays);
        Lamps.Bind(_page.Top);
        Lamps.MouseRightButtonUp += (_, _) => Turn(Page.Pick);
        Contrasts.ItemsSource = service.Displays;
        Cards.ItemsSource = _page.Cards;
        _page.Top.CollectionChanged += (_, _) => UpdateLampNote();
        Levels.Edited += (line, level) =>
        {
            settings.SetLevels(_tab, line.Key, line.Points.ToList());
            if (InForce && service.Displays.FirstOrDefault(d => d.Key == line.Key) is Display display) engine.Preview(display, level);
        };
        Kelvins.Edited += (line, kelvin) =>
        {
            settings.SetKelvins(_tab, line.Points.ToList());
            if (!InForce) return;
            settings.FilterOn = true;
            engine.PreviewKelvin(kelvin);
        };
        Levels.Released += Settle;
        Kelvins.Released += Settle;

        AddKeys("屏幕调亮", ShortcutAction.Brighter);
        AddKeys("屏幕调暗", ShortcutAction.Darker);
        AddKeys("色温变冷", ShortcutAction.Cooler);
        AddKeys("色温变暖", ShortcutAction.Warmer);
        shortcuts.Changed += UpdateKeys;
        PreviewKeyDown += OnRecordKey;

        _peek = new DispatcherTimer { Interval = PeekTime };
        _peek.Tick += (_, _) =>
        {
            if (IsMouseOver) return;
            _peek.Stop();
            Close(false);
        };

        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        int round = 2;
        DwmSetWindowAttribute(_hwnd, 33, ref round, sizeof(int));
        const int exStyle = -20, toolWindow = 0x80;
        int border = 0x2D2D2D;
        DwmSetWindowAttribute(_hwnd, 34, ref border, sizeof(int));
        SetWindowLongPtr(_hwnd, exStyle, GetWindowLongPtr(_hwnd, exStyle) | toolWindow);
        HwndSource.FromHwnd(_hwnd)!.AddHook(OnMessage);

        _save = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _save.Tick += (_, _) => { _save.Stop(); _settings.Save(); };

        service.Changed += UpdateNotes;
        engine.Changed += UpdateAuto;
        home.Changed += OnHomeChanged;
        filter.OwnerChanged += UpdateAuto;
        Deactivated += (_, _) => Close(true);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
        UpdateNotes();
        // Known devices make the first opening of the panel immediate.
        home.Discover();
    }

    private bool InForce => _settings.Mode == _tab;

    private void Settle()
    {
        _engine.EndPreview();
        Commit();
    }

    public IntPtr Handle => _hwnd;

    public void Toggle()
    {
        // Clicking the icon first deactivates the panel, so by now it has just closed itself.
        if (IsVisible && !_peek.IsEnabled || Environment.TickCount64 - _closedAt < 300) { Close(false); return; }
        Open();
    }

    public void Open()
    {
        _peek.Stop();
        PeekNote.Text = "";
        ShowSections(true);
        Reveal();
        Activate();
        SetForegroundWindow(_hwnd);
    }

    /// <summary>Shows the sliders moving without taking focus, then goes away by itself.</summary>
    public void Peek(string note = "")
    {
        PeekNote.Text = note;
        if (IsVisible && !_peek.IsEnabled) return;
        ShowSections(false);
        Reveal();
        _peek.Stop();
        _peek.Start();
    }

    private void ShowSections(bool all)
    {
        if (!all) _shown = Page.Desk;
        Below.Visibility = Shown(all);
        Lamps.Visibility = Shown(all);
        Screens.Margin = new Thickness(20, all ? 6 : 20, 20, 0);
        DeskEdge.Margin = new Thickness(0, 12, 0, all ? 12 : 16);
        ShowPage(all);
    }

    private void ShowPage(bool withDevices)
    {
        DeskPage.Visibility = Shown(_shown == Page.Desk);
        DevicesPage.Visibility = Shown(_shown == Page.Devices);
        PickPage.Visibility = Shown(_shown == Page.Pick);
        if (_shown == Page.Pick) FillPick();
        if (withDevices) OpenRoom(); else _page.Hide();
        UpdateLampNote();
    }

    private void Reveal()
    {
        if (IsVisible) return;
        _service.SetLive(true);
        _tab = _settings.Mode;
        ViewTab();
        LoadSettings();
        _anchor = FindAnchor();
        LimitHeight();
        UpdateNotes();
        UpdateAuto();
        UpdateLayout();
        // A window that comes back shows its previous picture until the new one is drawn, so draw it out of sight first.
        Cloak(true);
        Show();
        Place();
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            DwmFlush();
            Cloak(false);
        });
    }

    private void Cloak(bool on)
    {
        int value = on ? 1 : 0;
        DwmSetWindowAttribute(_hwnd, 13, ref value, sizeof(int));
    }

    private void Close(bool deactivated)
    {
        if (!IsVisible) return;
        _peek.Stop();
        StopRecording();
        Menu.IsOpen = false;
        if (deactivated) _closedAt = Environment.TickCount64;
        Hide();
        _service.SetLive(false);
        _engine.View(AutoMode.Manual);
        _page.Hide();
    }

    private RECT FindAnchor()
    {
        if (_iconBounds() is RECT icon) return icon;
        GetCursorPos(out POINT p);
        return new RECT { Left = p.X, Top = p.Y, Right = p.X, Bottom = p.Y };
    }

    private bool GetScreen(out MONITORINFO info, out double scale)
    {
        info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        scale = 1;
        IntPtr monitor = MonitorFromPoint(new POINT { X = _anchor.Left, Y = _anchor.Top }, 2);
        if (!GetMonitorInfo(monitor, ref info)) return false;
        GetDpiForMonitor(monitor, 0, out uint dpi, out _);
        scale = dpi / 96.0;
        return true;
    }

    private void LimitHeight()
    {
        const int taskbarAndGaps = 80;
        if (GetScreen(out MONITORINFO info, out double scale))
            Scroller.MaxHeight = Math.Max(200, (info.rcMonitor.Bottom - info.rcMonitor.Top) / scale - taskbarAndGaps);
    }

    private (int X, int Y)? Corner(int width, int height)
    {
        if (!GetScreen(out MONITORINFO info, out double scale)) return null;
        int gap = (int)(GapDip * scale);
        // With an auto-hiding taskbar the work area covers the whole screen, so stay above the icon as well.
        int bottom = info.rcWork.Bottom;
        if (_anchor.Top > info.rcMonitor.Bottom - 100 * scale) bottom = Math.Min(bottom, _anchor.Top);
        return (Math.Max(info.rcWork.Left, info.rcWork.Right - width - gap), Math.Max(info.rcWork.Top, bottom - height - gap));
    }

    private void Place()
    {
        if (GetWindowRect(_hwnd, out RECT now) && Corner(now.Right - now.Left, now.Bottom - now.Top) is var (x, y))
            SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS { public IntPtr Window, After; public int X, Y, Width, Height; public uint Flags; }

    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_WINDOWPOSCHANGING = 0x46, WM_MOUSEHWHEEL = 0x20E;
        // WPF has no event for the sideways wheel.
        if (message == WM_MOUSEHWHEEL && Lamps.IsMouseOver) handled = Lamps.Scroll((short)(wParam.ToInt64() >> 16));
        // Growing first and moving afterwards would show as a jump, so both go into the same window update.
        const uint SWP_NOMOVE = 2;
        if (message != WM_WINDOWPOSCHANGING || !IsVisible) return IntPtr.Zero;
        var next = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        if ((next.Flags & SWP_NOSIZE) != 0 || Corner(next.Width, next.Height) is not var (x, y)) return IntPtr.Zero;
        (next.X, next.Y) = (x, y);
        next.Flags &= ~SWP_NOMOVE;
        Marshal.StructureToPtr(next, lParam, false);
        return IntPtr.Zero;
    }

    private void UpdateNotes()
    {
        Empty.Visibility = Shown(_service.Displays.Count == 0);
        LinkRow.Visibility = Shown(_service.Displays.Count > 1);
        Virtual.Text = _service.VirtualNames.Length > 0 ? $"虚拟显示器没有背光，不参与调节：{_service.VirtualNames}" : "";
        string[] troubles = _service.Displays.Select(d => d.Status).Where(t => t.Length > 0).Distinct().ToArray();
        StatusNote.Text = troubles.Length == 1 ? troubles[0]
            : string.Join("\n", _service.Displays.Where(d => d.Status.Length > 0).Select(d => $"{d.Name}：{d.Status}"));
        Screens.InvalidateMeasure();
        UpdateAuto();
    }

    // Only what the discs leave over arrives here: the wheel over names and gaps moves the row.
    private void OnLampsWheel(object sender, MouseWheelEventArgs e) => e.Handled = Lamps.Scroll(-e.Delta);

    private void OnScreenWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Source is not ScreenBlock { DataContext: Display display }) return;
        e.Handled = true;
        _wheelRemainder += e.Delta;
        int notches = _wheelRemainder / 120;
        _wheelRemainder -= notches * 120;
        if (notches != 0) _service.Adjust(display, notches * _settings.Step);
    }

    private static Visibility Shown(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private void LoadSettings()
    {
        _loading = true;
        Link.IsChecked = _settings.Linked;
        DimBar.Value = _settings.FilterBrightness;
        UpdateKeys();
        PlaceBox.Text = _settings.Latitude is double lat && _settings.Longitude is double lon
            ? string.Create(CultureInfo.InvariantCulture, $"{lat}, {lon}") : "";
        _loading = false;
    }

    // ---- desk ----

    private void UpdateAuto()
    {
        bool automatic = _tab != AutoMode.Manual;
        Screens.Tone = Tint.For(_settings.FilterOn ? _engine.Kelvin : null);

        foreach ((RadioButton tab, AutoMode mode) in new[] { (ModeManual, AutoMode.Manual), (ModeHome, AutoMode.Home), (ModeSun, AutoMode.Sun) })
        {
            tab.IsChecked = !_settingsTab && _tab == mode;
            tab.Tag = _settings.Mode == mode ? "InForce" : null;
        }
        SettingsTab.IsChecked = _settingsTab;
        SettingsBody.Visibility = Shown(_settingsTab);
        AutoBody.Visibility = Shown(!_settingsTab && automatic);
        KelvinRow.Visibility = DimRow.Visibility = Contrasts.Visibility = Shown(!_settingsTab && !automatic);

        ForceRow.Visibility = Shown(!_settingsTab && (automatic || !InForce));
        ForceSwitch.IsChecked = InForce;
        ForceText.Text = InForce ? $"{NameOf(_tab)}正在调光" : $"未启用，现在由{NameOf(_settings.Mode)}调光";
        System.Windows.Automation.AutomationProperties.SetName(ForceSwitch, $"用{NameOf(_tab)}调光");

        int kelvin = _settings.Mode == AutoMode.Manual ? _settings.FilterKelvin : _engine.Kelvin;
        KelvinText.Text = _settings.FilterOn ? $"{kelvin}K" : "关";
        KelvinBar.Lit = _settings.FilterOn;
        KelvinBar.Tone = Tint.For(kelvin);
        if (!KelvinBar.IsMouseCaptured) SetQuietly(KelvinBar, kelvin);

        FilterSwitch.IsChecked = _settings.FilterOn;
        FilterState.Text = _settings.FilterOn ? $"{_engine.Kelvin}K" : "";
        DimText.Text = _settings.FilterOn ? $"{_settings.FilterBrightness}" : "关";
        DimBar.Lit = _settings.FilterOn;
        FilterNote.Text = !_settings.FilterOn ? "" : _filter.IrisRunning ? "Iris 正在运行，滤镜暂由它控制。退出后自动接管。"
            : _filter.Refused ? "另一个程序正占用屏幕滤镜，正在重试。" : "";
        DeepSwitch.IsChecked = _settings.BelowZero;

        if (AutoBody.Visibility == Visibility.Visible) ShowCurves();
    }

    private static string NameOf(AutoMode mode) => mode switch { AutoMode.Home => "米家光照", AutoMode.Sun => "太阳位置", _ => "手动" };

    private void OnForceClick(object sender, RoutedEventArgs e)
    {
        _engine.Follow(InForce ? AutoMode.Manual : _tab);
        UpdateAuto();
    }

    private void SetQuietly(Bar bar, double value)
    {
        bool loading = _loading;
        _loading = true;
        bar.Value = value;
        _loading = loading;
    }

    // ---- curves ----

    private void ShowCurves()
    {
        bool sun = _tab == AutoMode.Sun, sensor = !sun && _settings.Sensor != null;
        double? now = _engine.PositionOf(_tab);
        if (_line != null && _service.Displays.All(d => d.Key != _line)) _line = null;
        ShowLineWords();
        string[] marks = sun ? new[] { "夜里", "日出日落", "8°", "16°", "25° 以上" }
            : sensor ? Curve.Marks.Select(m => $"{Curve.ToLux(m):0}" + (m == 0 ? " lux" : "")).ToArray()
            : new[] { "全暗", "灯半亮", "灯全亮", "", "大白天" };
        Func<double, string> describe = sun ? at => $"太阳 {Curve.ToSun(at):0}°".Replace('-', '\u2212')
            : sensor ? at => $"{Curve.ToLux(at):0} lux"
            : at => at <= Curve.LampsFull ? $"灯光 {at / Curve.LampsFull * 100:0}%" : "日光";
        int lowest = _settings.LowestLevel;
        Levels.Show(_service.Displays.Select(d => new CurveEditor.Line(d.Key, _settings.LevelsOf(_tab, d.Key).ToList(), _line == null || _line == d.Key)).ToList(),
            now, marks, describe, new CurveEditor.Scale(lowest, 100, 1, lowest < 0 ? new[] { 100, 0, lowest } : new[] { 100, 50, 0 }, "", 0));
        Kelvins.Show(new[] { new CurveEditor.Line("", _settings.KelvinsOf(_tab).ToList(), true) },
            now, marks, describe, new CurveEditor.Scale(2700, 6500, 50, new[] { 6500, 4600, 2700 }, "K", null, true));
        KelvinNow.Text = !InForce ? "" : _settings.FilterOn ? $"现在 {_engine.Kelvin}K" : "滤镜已关，拖动圆点会打开";

        AutoNote.Text = "拖圆点来调。在线上空白处按下就加一个圆点，右键圆点删除。橙线是现在。" + (sensor ? "电池传感器只在察觉到动静时上报，可能滞后几分钟。" : "");
        OffsetRow.Visibility = Shown(InForce && _engine.HasOffsets);
        KeepButton.IsEnabled = _engine.Position != null;
        string offsets = string.Join(" / ", _service.Displays.Select(d => $"{_settings.Offsets.GetValueOrDefault(d.Key):+0;\u22120;0}"));
        OffsetText.Text = _settings.Offsets.Values.Any(v => v != 0) ? $"手动调过 {offsets}" : $"色温调过 {_settings.KelvinOffset:+0;\u22120}K";

        DayBody.Visibility = Shown(sun);
        LampBody.Visibility = Shown(!sun && !sensor);
        if (sun) ShowSun();
        else
        {
            PlaceBody.Visibility = Visibility.Collapsed;
            ShowRoomLight();
        }
    }

    private void ShowLineWords()
    {
        LineWords.Visibility = Shown(_service.Displays.Count > 1);
        string signature = string.Join("|", _service.Displays.Select(d => d.Key + d.Name));
        if ((string?)LineWords.Tag != signature)
        {
            LineWords.Tag = signature;
            LineWords.Children.Clear();
            Add("两块屏幕", null);
            foreach (Display display in _service.Displays) Add(display.Name, display.Key);
            if (_service.Displays.Count > 2) ((RadioButton)LineWords.Children[0]).Content = "所有屏幕";
        }
        foreach (RadioButton word in LineWords.Children) word.IsChecked = (string?)word.Tag == (_line ?? "");

        void Add(string text, string? key)
        {
            var word = new RadioButton { Style = (Style)Resources["Word"], FontSize = 13, Content = text, Tag = key ?? "", GroupName = "Line" };
            word.Click += (_, _) => { _line = key; UpdateAuto(); };
            LineWords.Children.Add(word);
        }
    }

    private void ShowSun()
    {
        double? lat = _settings.Latitude, lon = _settings.Longitude;
        SourceButton.Content = lat is double a && lon is double o
            ? $"{(a < 0 ? "南纬" : "北纬")} {Math.Abs(a):0.##}，{(o < 0 ? "西经" : "东经")} {Math.Abs(o):0.##}" : "填写经纬度";
        SourceButton.ToolTip = "修改经纬度";
        AutoRight.Text = $"太阳高度 {Math.Round(Sun.Elevation(DateTime.UtcNow, lat, lon)):0}°".Replace('-', '\u2212');
        (DateTime? rise, DateTime? set) = Sun.Today(lat, lon);
        GraphLeft.Text = rise is DateTime r ? $"日出 {r:H:mm}" : "";
        GraphRight.Text = set is DateTime s ? $"日落 {s:H:mm}" : "";

        DateTime midnight = DateTime.Today.ToUniversalTime();
        if ((_service.Displays.FirstOrDefault(d => d.Key == _line) ?? _service.Displays.FirstOrDefault()) is not Display shown) return;
        List<CurvePoint> curve = _settings.LevelsOf(AutoMode.Sun, shown.Key);
        double low = Math.Min(0, curve.Min(p => p.Value));
        Graph.ShowDay(x => (Math.Max(_settings.LowestLevel, Curve.At(curve, Curve.FromSun(Sun.Elevation(midnight.AddDays(x), lat, lon)))) - low) / (100 - low),
            DateTime.Now.TimeOfDay.TotalDays);
    }

    private void ShowRoomLight()
    {
        Device? sensor = _settings.Sensor;
        List<Device> lamps = _settings.RoomLamps;
        SourceButton.Content = (sensor != null ? sensor.Name : lamps.Count > 0 ? $"{lamps[0].Room}的灯" : "选择光照来源") + " ▾";
        SourceButton.ToolTip = "换成别的灯或光照传感器";
        AutoRight.Text = _home.Problem ?? (_engine.PositionOf(AutoMode.Home) == null ? "正在读取…"
            : sensor == null ? $"灯光 {_engine.LampLight * 100:0}%"
            : _home.Lux is { At: > 0 } lux ? $"{lux.Lux:0.#} lux，{lux.Time:H:mm} 上报" : $"{_home.Lux?.Lux:0.#} lux");
        Daylight.IsChecked = _settings.CountDaylight;

        if (!LampRows.Children.OfType<DockPanel>().Select(c => (string)c.Tag).SequenceEqual(lamps.Select(l => l.Did)))
        {
            LampRows.Children.Clear();
            foreach (Device lamp in lamps)
            {
                LampRows.Children.Add(SwitchRow(lamp, $"计入{lamp.Name}", () =>
                {
                    if (!_settings.IgnoredLamps.Remove(lamp.Did)) _settings.IgnoredLamps.Add(lamp.Did);
                    Commit();
                }));
            }
        }
        foreach (DockPanel row in LampRows.Children)
        {
            var did = (string)row.Tag;
            ((Dot)row.Children[0]).IsChecked = !_settings.IgnoredLamps.Contains(did);
            ((TextBlock)row.Children[1]).Text = !_home.Lamps.TryGetValue(did, out LampState s) ? "…"
                : !s.Reachable ? "离线" : !s.On ? "关" : s.Kelvin > 0 ? $"{s.Brightness}%  {s.Kelvin}K" : $"{s.Brightness}%";
        }
    }

    /// <summary>A device's name with a state and a switch at its right.</summary>
    private DockPanel SwitchRow(Device device, string hint, Action toggled)
    {
        var use = new Dot();
        System.Windows.Automation.AutomationProperties.SetName(use, hint);
        use.Click += (_, _) => toggled();
        var state = new TextBlock { Style = (Style)Resources["Note"], VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(use, Dock.Right);
        DockPanel.SetDock(state, Dock.Right);
        var name = new TextBlock { Text = device.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        return new DockPanel { Tag = device.Did, Margin = new Thickness(0, 4, 0, 0), Children = { use, state, name } };
    }

    private void OnDaylightClick(object sender, RoutedEventArgs e)
    {
        _settings.CountDaylight = !_settings.CountDaylight;
        Commit();
    }

    private void Commit()
    {
        _save.Stop();
        _save.Start();
        _engine.SettingsChanged();
        UpdateAuto();
    }

    private void OnLinkClick(object sender, RoutedEventArgs e)
    {
        Link.IsChecked = _settings.Linked = !_settings.Linked;
        _settings.Save();
    }

    private void OnFilterClick(object sender, RoutedEventArgs e)
    {
        _settings.FilterOn = !_settings.FilterOn;
        Commit();
    }

    private void OnKelvinBar(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _engine.SetKelvin((int)KelvinBar.Value);
        Commit();
    }

    private void OnDimBar(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _settings.FilterBrightness = (int)DimBar.Value;
        _settings.FilterOn = true;
        Commit();
    }

    private void OnDeepClick(object sender, RoutedEventArgs e)
    {
        _settings.BelowZero = !_settings.BelowZero;
        _service.LowestChanged();
        Commit();
    }

    // ---- shortcuts ----

    private void AddKeys(string label, ShortcutAction action)
    {
        var button = new Button { Style = (Style)Resources["Quiet"] };
        DockPanel.SetDock(button, Dock.Right);
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            _recording = _recording == action ? null : action;
            _shortcuts.Pause(_recording != null);
            KeysNote.Text = "";
            UpdateKeys();
        };
        _keyButtons[action] = button;
        KeyRows.Children.Add(new DockPanel
        {
            Margin = new Thickness(0, 4, 0, 0),
            Children = { button, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } },
        });
    }

    private void UpdateKeys()
    {
        foreach ((ShortcutAction action, Button button) in _keyButtons)
        {
            string text = _shortcuts[action]?.Text ?? "未设置";
            button.Content = _recording == action ? "请按新的组合键…" : _shortcuts.Taken.Contains(action) ? $"{text}（被其他程序占用）" : text;
        }
        if (_recording != null) KeysNote.Text = "Esc 取消，Delete 清除这个快捷键。";
    }

    private void StopRecording()
    {
        if (_recording == null) return;
        _recording = null;
        KeysNote.Text = "";
        _shortcuts.Pause(false);
        UpdateKeys();
    }

    private void OnRecordKey(object sender, KeyEventArgs e)
    {
        if (_recording is not ShortcutAction action) return;
        e.Handled = true;
        Key key = e.Key switch { Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, _ => e.Key };
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) modifiers |= ModifierKeys.Windows;

        var keys = new Shortcut(modifiers, key);
        if (modifiers == ModifierKeys.None && key == Key.Escape) { StopRecording(); return; }
        bool clear = modifiers == ModifierKeys.None && key is Key.Delete or Key.Back;
        if (!clear && !keys.Safe)
        {
            KeysNote.Text = "要和 Ctrl、Alt 或 Win 一起按，否则会影响打字。";
            return;
        }
        _shortcuts.Set(action, clear ? null : keys);
        StopRecording();
    }

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        StopRecording();
        _settingsTab = sender == SettingsTab;
        if (!_settingsTab) _tab = sender == ModeHome ? AutoMode.Home : sender == ModeSun ? AutoMode.Sun : AutoMode.Manual;
        PlaceBody.Visibility = Visibility.Collapsed;
        ViewTab();
        UpdateAuto();
    }

    private void ViewTab() => _engine.View(_settingsTab ? AutoMode.Manual : _tab);

    private void OnKeepClick(object sender, RoutedEventArgs e) => _engine.KeepOffsets();
    private void OnResetClick(object sender, RoutedEventArgs e) => _engine.ResetOffsets();

    private void OnSourceClick(object sender, RoutedEventArgs e)
    {
        if (_tab == AutoMode.Sun)
        {
            PlaceBody.Visibility = Shown(PlaceBody.Visibility != Visibility.Visible);
            PlaceBox.Focus();
            PlaceBox.SelectAll();
            return;
        }
        if (!StartMenu()) return;
        string? current = _settings.Sensor == null ? _settings.RoomLamps.FirstOrDefault()?.Place : null;
        Menu.AddHeader("按灯的亮度");
        foreach (string place in _home.Devices.Where(d => d.IsLamp && d.Online).Select(d => d.Place).Distinct().Order())
            Menu.Add(place, place == current, () => { _engine.FollowLamps(place); Commit(); });
        List<Device> sensors = _home.Devices.Where(d => d.Lux && d.Online).OrderBy(d => d.Place).ToList();
        if (sensors.Count > 0) Menu.AddHeader("按光照传感器");
        foreach (Device sensor in sensors)
            Menu.Add($"{sensor.Room} / {sensor.Name}", sensor.Did == _settings.Sensor?.Did, () => { _engine.FollowSensor(sensor); Commit(); });
        Menu.OpenUnder(SourceButton);
    }

    /// <summary>Empties the list. False, after asking for the devices, when there is nothing to put into it yet.</summary>
    private bool StartMenu()
    {
        Menu.Clear();
        if (_home.Devices.Count > 0) return true;
        _home.Discover();
        return false;
    }

    private void OnPlaceKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnPlaceEntered(sender, e);
    }

    private void OnPlaceEntered(object sender, RoutedEventArgs e)
    {
        double[] numbers = Regex.Matches(PlaceBox.Text, @"-?\d+(\.\d+)?").Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
        // Beyond 90 degrees it can only be a longitude, so the two were typed the other way round.
        if (numbers.Length == 2 && Math.Abs(numbers[0]) > 90) Array.Reverse(numbers);
        bool valid = numbers.Length == 2 && Math.Abs(numbers[0]) <= 90 && Math.Abs(numbers[1]) <= 180;
        PlaceNote.Text = valid ? "" : "请填两个数字，例如 39.9, 116.4。南纬和西经用负数。";
        if (!valid || (numbers[0] == _settings.Latitude && numbers[1] == _settings.Longitude)) return;
        (_settings.Latitude, _settings.Longitude) = (numbers[0], numbers[1]);
        Commit();
    }

    // ---- Mi Home page ----

    private void OnDevicesClick(object sender, RoutedEventArgs e) => Turn(Page.Devices);
    private void OnPickClick(object sender, RoutedEventArgs e) => Turn(Page.Pick);
    private void OnDeskClick(object sender, RoutedEventArgs e) => Turn(Page.Desk);

    private void Turn(Page page)
    {
        _shown = page;
        Scroller.ScrollToTop();
        ShowPage(true);
    }

    private void OnHomeChanged()
    {
        UpdateAuto();
        if (IsVisible && (Below.IsVisible || _shown != Page.Desk)) OpenRoom();
        UpdateLampNote();
    }

    private void UpdateLampNote() => LampNote.Text = Lamps.Visibility != Visibility.Visible ? ""
        : _home.Problem ?? (_page.Top.Count > 0 ? "" : _home.Devices.Count == 0 ? "正在读取米家设备…" : "");

    /// <summary>The room the desk stands in: the one whose lamps automatic brightness follows, else a study.</summary>
    private string? DeskPlace => _settings.RoomLamps.FirstOrDefault()?.Place
        ?? (_home.Devices.FirstOrDefault(d => d.IsLamp && d.Online && d.Room.Contains("书房")) ?? _home.Devices.FirstOrDefault(d => d.IsLamp && d.Online))?.Place;

    private const string Everything = "全部";

    private IEnumerable<Device> InPlace(string place) => _home.Devices.Where(d => d.Controllable && (d.Place == place || $"{d.Home} / {Everything}" == place));

    private void OpenRoom()
    {
        if (_home.Devices.Count == 0) { _home.Discover(); return; }
        string? desk = DeskPlace;
        if (_settings.HomePlace == null || !InPlace(_settings.HomePlace).Any())
            _settings.HomePlace = desk ?? _home.Devices.FirstOrDefault(d => d.Controllable && d.Online)?.Place;
        RoomButton.Content = $"{_settings.HomePlace ?? "选择房间"} ▾";
        HomeNote.Text = _home.Problem ?? "";
        if (_shown == Page.Pick && PickRows.Children.Count == 0) FillPick();
        if (_shown == Page.Devices) { if (_settings.HomePlace is string place) _page.Show(InPlace(place), false); }
        else _page.Show(TopDevices(), true);
    }

    private List<Device> TopDevices() => _settings.TopDevices is List<string> chosen
        ? chosen.Select(did => _home.Devices.FirstOrDefault(d => d.Did == did)).OfType<Device>().ToList()
        : DeskPlace is string desk ? InPlace(desk).Where(d => d.IsLamp).OrderBy(d => d.Name).Concat(InPlace(desk).Where(d => d.Kind.StartsWith("air-condition") && d.Online)).ToList()
        : new List<Device>();

    private void FillPick()
    {
        PickRows.Children.Clear();
        string? desk = DeskPlace;
        foreach (var room in _home.Devices.Where(d => d.Controllable).GroupBy(d => d.Place).OrderBy(g => g.Key == desk ? 0 : 1).ThenBy(g => g.Key))
        {
            PickRows.Children.Add(new TextBlock { Text = room.Key, Style = (Style)Resources["Note"], Margin = new Thickness(0, 14, 0, 0) });
            foreach (Device device in room.OrderBy(d => d.IsLamp ? 0 : 1).ThenBy(d => d.Name))
            {
                DockPanel row = SwitchRow(device, $"米家栏显示{device.Name}", () =>
                {
                    _settings.TopDevices ??= TopDevices().Select(d => d.Did).ToList();
                    if (!_settings.TopDevices.Remove(device.Did)) _settings.TopDevices.Add(device.Did);
                    _settings.Save();
                    Mark();
                    OpenRoom();
                });
                ((TextBlock)row.Children[1]).Text = device.Online ? "" : "离线";
                PickRows.Children.Add(row);
            }
        }
        Mark();

        void Mark()
        {
            HashSet<string> chosen = TopDevices().Select(d => d.Did).ToHashSet();
            foreach (DockPanel row in PickRows.Children.OfType<DockPanel>()) ((Dot)row.Children[0]).IsChecked = chosen.Contains((string)row.Tag);
        }
    }

    private void OnRoomClick(object sender, RoutedEventArgs e)
    {
        if (!StartMenu()) return;
        foreach (var home in _home.Devices.Where(d => d.Controllable).GroupBy(d => d.Home))
        {
            Menu.AddHeader(home.Key);
            foreach ((string place, string text) in home.Select(d => (d.Place, d.Room)).Distinct().Order().Append(($"{home.Key} / {Everything}", Everything)))
                Menu.Add(text.Length > 0 ? text : "未分配房间", place == _settings.HomePlace, () =>
                {
                    _settings.HomePlace = place;
                    _settings.Save();
                    Scroller.ScrollToTop();
                    OpenRoom();
                });
        }
        Menu.OpenUnder(RoomButton);
    }

    private void OnPowerClick(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as Card)?.Power?.Toggle();

    private void OnChoiceClick(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as Choice)?.Choose();

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !Application.Current.Dispatcher.HasShutdownStarted;
        if (e.Cancel) Close(false);
    }
}
