using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Reostat.UI;

/// <summary>What all sliders here share: they draw themselves. Presses are taken in the preview, because Slider uses up the first one for focus. Keyboard and accessibility come from Slider.</summary>
internal abstract class LevelSlider : Slider
{
    private static readonly FontFamily Figures = new("Bahnschrift, Segoe UI, Microsoft YaHei UI");

    public static readonly DependencyProperty ToneProperty = Register(nameof(Tone), Tint.For(null));
    public static readonly DependencyProperty LitProperty = Register(nameof(Lit), true);
    private static DependencyProperty Register<T>(string name, T initial) => DependencyProperty.Register(name, typeof(T), typeof(LevelSlider),
        new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    protected LevelSlider()
    {
        Template = null;
        FocusVisualStyle = null;
        // Plain assignments would outrank the ranges that a data template binds.
        SetCurrentValue(MaximumProperty, 100.0);
        SetCurrentValue(SmallChangeProperty, 1.0);
        SetCurrentValue(LargeChangeProperty, 10.0);
        IsEnabledChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Colour of the light being controlled.</summary>
    public Brush Tone { get => (Brush)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }
    /// <summary>False while the device is switched off and the value only waits for it to come back on.</summary>
    public bool Lit { get => (bool)GetValue(LitProperty); set => SetValue(LitProperty, value); }

    protected double Share => Maximum > Minimum ? (Value - Minimum) / (Maximum - Minimum) : 0;

    protected override void OnValueChanged(double old, double now) { base.OnValueChanged(old, now); InvalidateVisual(); }
    protected override void OnMaximumChanged(double old, double now) { base.OnMaximumChanged(old, now); InvalidateVisual(); }
    protected override void OnMinimumChanged(double old, double now) { base.OnMinimumChanged(old, now); InvalidateVisual(); }
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); InvalidateVisual(); }

    protected void Choose(double value)
    {
        double stepped = Minimum + Math.Round((value - Minimum) / TickFrequency) * TickFrequency;
        SetCurrentValue(ValueProperty, Math.Clamp(stepped, Minimum, Maximum));
    }

    protected bool ShowsFocus => IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
    protected Pen Edge => new(IsEnabled && (IsMouseOver || IsMouseCaptured || ShowsFocus) ? Tint.For(null) : Theme.Outline, ShowsFocus ? 2.5 : 1.5);

    protected FormattedText Write(string text, double size, Brush brush, bool figure) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(figure ? Figures : FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, brush,
        VisualTreeHelper.GetDpi(this).PixelsPerDip);
}

/// <summary>A horizontal bar; a press goes straight to that point.</summary>
internal sealed class Bar : LevelSlider
{
    private const double Radius = 4;

    public Bar()
    {
        Cursor = Cursors.Hand;
        Height = 18;
    }

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 200 : available.Width, 0);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var frame = new Rect(0.75, 0.75, ActualWidth - 1.5, ActualHeight - 1.5);
        if (IsEnabled)
        {
            dc.PushClip(new RectangleGeometry(frame, Radius, Radius));
            dc.DrawRectangle(Lit ? Tone : Theme.Track, null, new Rect(0, 0, Math.Max(3, Share * ActualWidth), ActualHeight));
            dc.Pop();
        }
        dc.DrawRoundedRectangle(null, Edge, frame, Radius, Radius);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        MoveTo(e);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) MoveTo(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    private void MoveTo(MouseEventArgs e) => Choose(Minimum + e.GetPosition(this).X / ActualWidth * (Maximum - Minimum));
}

/// <summary>
/// A device as a disc that fills from the bottom. Dragging up or down and the wheel change its value;
/// a press without dragging asks to switch it.
/// </summary>
internal sealed class Bulb : LevelSlider
{
    public const double Size = 58;
    /// <summary>How far to drag for the whole range. More than the disc itself, to allow single percents.</summary>
    private const double Threshold = 3, Travel = 130;

    public static readonly DependencyProperty SwitchOnlyProperty = DependencyProperty.Register(nameof(SwitchOnly), typeof(bool), typeof(Bulb),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private Point _from;
    private double _start;
    private bool _dragging, _moved;
    private int _wheelRemainder;

    public Bulb()
    {
        Width = Height = Size;
        Cursor = Cursors.SizeNS;
    }

    public bool SwitchOnly { get => (bool)GetValue(SwitchOnlyProperty); set => SetValue(SwitchOnlyProperty, value); }

    /// <summary>Pressed and released without dragging, or Enter or Space.</summary>
    public event Action? Tapped;

    protected override Size MeasureOverride(Size available) => new(Size, Size);

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        _from = e.GetPosition(this);
        _start = Lit ? Value : Minimum;
        _dragging = _moved = false;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        Vector by = e.GetPosition(this) - _from;
        // Sideways nothing is set, but it is no press either.
        _moved |= by.Length >= Threshold;
        if (SwitchOnly) return;
        double up = -by.Y;
        _dragging |= Math.Abs(up) >= Threshold;
        // Dragging a device that is off further down must not switch it on.
        if (_dragging && (Lit || up > 0)) Choose(_start + up / Travel * (Maximum - Minimum));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        bool tapped = IsMouseCaptured && !_moved;
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
        if (tapped) Tapped?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (SwitchOnly) return;
        _wheelRemainder += e.Delta;
        int notches = _wheelRemainder / 120;
        _wheelRemainder -= notches * 120;
        if (notches == 0 || !Lit && notches < 0) return;
        double notch = Math.Max(1, Math.Round((Maximum - Minimum) / 20 / TickFrequency)) * TickFrequency;
        Choose((Lit ? Value : Minimum) + notches * notch);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && !e.IsRepeat)
        {
            Tapped?.Invoke();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double middle = Size / 2, radius = middle - 1, least = 0.06;
        var center = new Point(middle, middle);
        if (!IsEnabled) dc.PushOpacity(0.5);
        dc.DrawEllipse(new SolidColorBrush(Theme.Carbon), null, center, radius, radius);
        if (IsEnabled && Lit)
        {
            double height = 2 * radius * (SwitchOnly ? 1 : Math.Max(least, Share));
            dc.PushClip(new RectangleGeometry(new Rect(0, middle + radius - height, Size, height)));
            dc.DrawEllipse(Tone, null, center, radius, radius);
            dc.Pop();
        }
        dc.DrawEllipse(null, Edge, center, radius, radius);
        if (!IsEnabled) dc.Pop();
    }
}

/// <summary>A monitor filled from the bottom up to its brightness. Dragged up or down from wherever it is grabbed.</summary>
internal sealed class ScreenBlock : LevelSlider
{
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(nameof(Caption), typeof(string), typeof(ScreenBlock),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    private double? _start;
    private double _from;

    public ScreenBlock() => Cursor = Cursors.SizeNS;

    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        (_from, _start) = (Height(e), Value);
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        // The edge of the lit part moves with the pointer.
        if (IsMouseCaptured && _start is double start) Choose(start + (_from - Height(e)) / ActualHeight * Maximum);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _start = null;
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    // Relative to the window's bottom edge, which stays put when the panel grows.
    private new double Height(MouseEventArgs e) => e.GetPosition(Window.GetWindow(this)).Y - Window.GetWindow(this).ActualHeight;

    protected override void OnRender(DrawingContext dc)
    {
        const double radius = 4;
        var frame = new Rect(0.75, 0.75, Math.Max(0, ActualWidth - 1.5), Math.Max(0, ActualHeight - 1.5));
        double top = ActualHeight * (1 - (IsEnabled ? Math.Max(0, Value) / Maximum : 0));
        var filled = new Rect(0, top, ActualWidth, ActualHeight - top);

        // Below zero the backlight is out; the block itself then sinks towards black.
        double sunk = Value < 0 ? Value / Minimum : 0;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.Multiply(Theme.Carbon, (float)(1 - sunk))), null, frame, radius, radius);
        dc.PushClip(new RectangleGeometry(frame, radius, radius));
        dc.DrawRectangle(Tone, null, filled);
        // The text is drawn twice, so that each part of it contrasts with what lies behind that part.
        Label(Tint.For(null), new Rect(0, 0, ActualWidth, top));
        Label(Theme.OnLight, filled);
        dc.Pop();
        dc.DrawRoundedRectangle(null, Edge, frame, radius, radius);

        void Label(Brush brush, Rect part)
        {
            dc.PushClip(new RectangleGeometry(part));
            FormattedText name = Write(Caption, 13, brush, false);
            name.MaxTextWidth = Math.Max(1, ActualWidth - 16);
            name.MaxLineCount = 1;
            name.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(name, new Point(10, 7));
            if (IsEnabled)
            {
                FormattedText level = Write($"{Value:0}".Replace('-', '\u2212'), 32, brush, true);
                dc.DrawText(level, new Point(10, ActualHeight - level.Height - 4));
            }
            dc.Pop();
        }
    }
}
