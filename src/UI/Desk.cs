using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Reostat.Displays;
using Reostat.Home;

namespace Reostat.UI;

/// <summary>The monitors in the size and position they have towards each other in Windows.</summary>
internal sealed class ScreenLayout : System.Windows.Controls.Panel
{
    private const double MaxHeightDip = 150, Gap = 8;

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(Brush), typeof(ScreenLayout),
        new FrameworkPropertyMetadata(Tint.For(null)));

    /// <summary>Tint of the eye-care filter now in force.</summary>
    public Brush Tone { get => (Brush)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    public void Bind(ObservableCollection<Display> displays)
    {
        displays.CollectionChanged += (_, _) => Fill(displays);
        Fill(displays);
    }

    private void Fill(IEnumerable<Display> displays)
    {
        Children.Clear();
        foreach (Display display in displays)
        {
            var block = new ScreenBlock { DataContext = display };
            block.SetBinding(ScreenBlock.CaptionProperty, nameof(Display.Name));
            block.SetBinding(AutomationProperties.NameProperty, nameof(Display.Name));
            block.SetBinding(IsEnabledProperty, nameof(Display.HasLevel));
            block.SetBinding(RangeBase.MinimumProperty, nameof(Display.Lowest));
            block.SetBinding(RangeBase.ValueProperty, new Binding(nameof(Display.SliderValue)) { Mode = BindingMode.TwoWay });
            block.SetBinding(LevelSlider.ToneProperty, new Binding(nameof(Tone)) { Source = this });
            Children.Add(block);
        }
    }

    protected override Size MeasureOverride(Size available)
    {
        (double scale, Rect all) = Fit(available.Width);
        foreach (UIElement child in Children) child.Measure(Place(child, scale, all, 0).Size);
        return new Size(available.Width, all.Height * scale);
    }

    protected override Size ArrangeOverride(Size final)
    {
        (double scale, Rect all) = Fit(final.Width);
        double left = (final.Width - all.Width * scale) / 2;
        foreach (UIElement child in Children) child.Arrange(Place(child, scale, all, left));
        return final;
    }

    private (double Scale, Rect All) Fit(double width)
    {
        Rect all = Rect.Empty;
        foreach (UIElement child in Children) all.Union(BoundsOf(child));
        if (all.IsEmpty || all.Width <= 0 || all.Height <= 0) return (1, new Rect());
        return (Math.Min(width / all.Width, MaxHeightDip / all.Height), all);
    }

    // Neighbours touch in Windows, so the gap is taken out of their shared edges only.
    private static Rect Place(UIElement child, double scale, Rect all, double left)
    {
        Rect b = BoundsOf(child);
        double x0 = (b.Left - all.Left) * scale + (b.Left > all.Left ? Gap / 2 : 0), x1 = (b.Right - all.Left) * scale - (b.Right < all.Right ? Gap / 2 : 0);
        double y0 = (b.Top - all.Top) * scale + (b.Top > all.Top ? Gap / 2 : 0), y1 = (b.Bottom - all.Top) * scale - (b.Bottom < all.Bottom ? Gap / 2 : 0);
        return new Rect(left + x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    private static Rect BoundsOf(UIElement child)
    {
        if (((FrameworkElement)child).DataContext is not Display { Path: { } path }) return new Rect(0, 0, 1, 1);
        var b = path.Bounds;
        return new Rect(b.Left, b.Top, Math.Max(1, b.Right - b.Left), Math.Max(1, b.Bottom - b.Top));
    }
}

/// <summary>The chosen Mi Home devices above the desk, lamps throwing their light on the wall behind. Scrolls sideways when there are many.</summary>
internal sealed class LampRow : System.Windows.Controls.Panel
{
    private const int Fits = 4;
    // With more devices than fit, a part of the next one shows that there is more.
    private const double ShownWhenMore = 4.4;
    private const double Side = 14, Top = 20, RowHeight = 124, GlowWidth = 150, GlowHeight = 95;

    private static readonly DependencyProperty OffsetProperty = DependencyProperty.Register("Offset", typeof(double), typeof(LampRow),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsRender));
    private double _goal;

    public LampRow() => ClipToBounds = true;

    public void Bind(ObservableCollection<Card> cards)
    {
        cards.CollectionChanged += (_, _) => Fill(cards);
        Fill(cards);
    }

    /// <summary>Takes wheel units, 120 a notch; a notch moves by one device. False when everything is in view anyway.</summary>
    public bool Scroll(int delta)
    {
        if (Furthest <= 0) return false;
        _goal = Math.Clamp(_goal + delta / 120.0 * ColumnWidth(ActualWidth), 0, Furthest);
        BeginAnimation(OffsetProperty, new DoubleAnimation(_goal, TimeSpan.FromMilliseconds(160)) { EasingFunction = new QuadraticEase() });
        return true;
    }

    private void Fill(IEnumerable<Card> cards)
    {
        Children.Clear();
        foreach (Card card in cards)
        {
            var bulb = new Bulb { DataContext = card.Main, SwitchOnly = card.Main == null, ToolTip = card.Name };
            if (card.Main != null)
            {
                bulb.SetBinding(RangeBase.MinimumProperty, "Spec.Min");
                bulb.SetBinding(RangeBase.MaximumProperty, "Spec.Max");
                bulb.SetBinding(Slider.TickFrequencyProperty, "Spec.Step");
                bulb.SetBinding(RangeBase.ValueProperty, new Binding(nameof(DeviceControl.SliderValue)) { Mode = BindingMode.TwoWay });
            }
            if (card.Dimmer != null) bulb.SetBinding(LevelSlider.ToneProperty, nameof(DeviceControl.Tone));
            bulb.SetBinding(LevelSlider.LitProperty, new Binding(nameof(Card.Lit)) { Source = card });
            bulb.SetBinding(IsEnabledProperty, new Binding(nameof(Card.Ready)) { Source = card });
            bulb.Tapped += () => card.Power?.Toggle();
            AutomationProperties.SetName(bulb, card.Name);

            var state = new TextBlock { FontSize = 14, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            state.SetResourceReference(TextBlock.FontFamilyProperty, "FigureFont");
            state.SetBinding(TextBlock.TextProperty, new Binding(nameof(Card.State)) { Source = card });
            var name = new TextBlock
            {
                Text = card.ShortName, FontSize = 12, LineHeight = 16, MaxHeight = 32, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "SubText");
            Children.Add(new StackPanel { Tag = card, Children = { bulb, state, name }, Margin = new Thickness(3, 0, 3, 0) });
            card.PropertyChanged += (_, _) => InvalidateVisual();
        }
    }

    private double Furthest => Math.Max(0, Children.Count * ColumnWidth(ActualWidth) + 2 * Side - ActualWidth);
    private double ColumnWidth(double width) => Children.Count > Fits ? (width - Side) / ShownWhenMore : (width - 2 * Side) / Math.Max(1, Children.Count);

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement child in Children) child.Measure(new Size(ColumnWidth(available.Width), RowHeight));
        return new Size(available.Width, Children.Count == 0 ? 0 : Top + RowHeight);
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (int i = 0; i < Children.Count; i++) Children[i].Arrange(Cell(i, final.Width));
        return final;
    }

    private Rect Cell(int index, double width)
    {
        double offset = Math.Min((double)GetValue(OffsetProperty), Math.Max(0, Children.Count * ColumnWidth(width) + 2 * Side - width));
        return new Rect(Side + index * ColumnWidth(width) - offset, Top, ColumnWidth(width), RowHeight);
    }

    protected override void OnRender(DrawingContext dc)
    {
        // Without a surface the gaps between the circles would let the wheel through to whatever lies behind.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        for (int i = 0; i < Children.Count; i++)
        {
            if (((FrameworkElement)Children[i]).Tag is not Card { Dimmer: { Lit: true, Value: double level } dimmer } || level <= 0) continue;
            Color color = ((SolidColorBrush)dimmer.Tone).Color;
            byte strength = (byte)(255 * Math.Min(1, level / dimmer.Spec.Max) * 0.59);
            Rect cell = Cell(i, ActualWidth);
            dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(strength, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B)),
                null, new Point(cell.Left + cell.Width / 2, cell.Top + Bulb.Size / 2), GlowWidth, GlowHeight);
        }
    }
}

/// <summary>A switch in the shape of the lamps: a filled ring is on. A click asks; the caller decides whether the state changes.</summary>
internal sealed class Dot : ToggleButton
{
    static Dot() => IsCheckedProperty.OverrideMetadata(typeof(Dot), new FrameworkPropertyMetadata((d, _) => ((Dot)d).InvalidateVisual()));

    public Dot()
    {
        Template = null;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
        Width = 34;
        Height = 28;
        MouseEnter += (_, _) => InvalidateVisual();
        MouseLeave += (_, _) => InvalidateVisual();
        GotKeyboardFocus += (_, _) => InvalidateVisual();
        LostKeyboardFocus += (_, _) => InvalidateVisual();
    }

    protected override void OnToggle() { }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var center = new Point(ActualWidth - 10, ActualHeight / 2);
        bool focus = IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        dc.DrawEllipse(null, new Pen(IsMouseOver || focus ? Tint.For(null) : Theme.Outline, focus ? 2.5 : 1.5), center, 9, 9);
        if (IsChecked == true) dc.DrawEllipse(Tint.For(null), null, center, 6, 6);
    }
}

/// <summary>Brightness over the day.</summary>
internal sealed class LightGraph : FrameworkElement
{
    private Action<DrawingContext>? _draw;

    /// <param name="height">0-1 at a position 0-1 through the day.</param>
    public void ShowDay(Func<double, double> height, double now) => Draw(dc =>
    {
        const int samples = 96;
        Point At(int i) => new(ActualWidth * i / samples, 2 + (ActualHeight - 4) * (1 - height(i / (double)samples)));
        var line = new StreamGeometry();
        using (StreamGeometryContext c = line.Open())
        {
            c.BeginFigure(At(0), false, false);
            for (int i = 1; i <= samples; i++) c.LineTo(At(i), true, true);
        }
        var area = new StreamGeometry();
        using (StreamGeometryContext c = area.Open())
        {
            c.BeginFigure(new Point(0, ActualHeight), true, true);
            for (int i = 0; i <= samples; i++) c.LineTo(At(i), false, false);
            c.LineTo(new Point(ActualWidth, ActualHeight), false, false);
        }
        dc.DrawGeometry(Theme.Track, null, area);
        dc.DrawGeometry(null, new Pen(Tint.For(null), 1.5), line);
        dc.DrawRectangle(Tint.For(2700), null, new Rect(now * ActualWidth - 1, 0, 2, ActualHeight));
    });

    private void Draw(Action<DrawingContext> draw)
    {
        _draw = draw;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc) => _draw?.Invoke(dc);
}
