using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Reostat.Ambient;

namespace Reostat.UI;

/// <summary>
/// Lines from little light on the left to much light on the right. A point is dragged anywhere between its neighbours;
/// pressing on the line itself adds one there and picks it up; the right button or Delete removes one.
/// Several chosen lines are edited together. A vertical line marks the light right now.
/// </summary>
internal sealed class CurveEditor : FrameworkElement
{
    public sealed record Line(string Key, List<CurvePoint> Points, bool Chosen);

    /// <param name="Marks">Values with a rule across the chart.</param>
    /// <param name="ShadeBelow">Everything under this value lies on a darker ground.</param>
    public sealed record Scale(int Min, int Max, int Step, int[] Marks, string Unit = "", int? ShadeBelow = null, bool Tinted = false);

    private const double Left = 42, Right = 12, Top = 14, Bottom = 24, Inset = 8, Handle = 5, Reach = 13;
    private static readonly Brush Faint = Theme.Outline, Shaded = Frozen(0x12, 0x12, 0x12);

    private IReadOnlyList<Line> _lines = Array.Empty<Line>();
    private IReadOnlyList<string> _labels = Array.Empty<string>();
    private Func<double, string> _describe = _ => "";
    private Scale _scale = new(0, 100, 1, new[] { 0, 50, 100 });
    private double? _now;

    /// <summary>The point under the pointer or being edited, by its light.</summary>
    private double? _at;
    /// <summary>Where a press would add a point.</summary>
    private double? _new;
    private Line? _held;
    private Vector _grip;
    private List<(Line Line, int Index, int Start)>? _group;

    public CurveEditor()
    {
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
    }

    /// <summary>A line changed; the number is the value now wanted at the edited point.</summary>
    public event Action<Line, int>? Edited;
    public event Action? Released;

    /// <param name="labels">One for each of Curve.Marks.</param>
    /// <param name="describe">Puts an amount of light into words.</param>
    public void Show(IReadOnlyList<Line> lines, double? now, IReadOnlyList<string> labels, Func<double, string> describe, Scale scale)
    {
        // Replacing the lines under the pointer would drop what is being dragged.
        if (!IsMouseCaptured) _lines = lines;
        (_now, _labels, _describe, _scale) = (now, labels, describe, scale);
        InvalidateVisual();
    }

    private IEnumerable<Line> Chosen => _lines.Where(l => l.Chosen);
    private double Wide => ActualWidth - Left - Right - 2 * Inset;
    private double Tall => ActualHeight - Top - Bottom;
    private double X(double light) => Left + Inset + light * Wide;
    private double LightAt(double x) => Math.Clamp((x - Left - Inset) / Wide, 0, 1);
    private double Y(double value) => Top + (_scale.Max - Math.Clamp(value, _scale.Min, _scale.Max)) / (_scale.Max - _scale.Min) * Tall;
    private int ValueAt(double y) => Fit(_scale.Max - (y - Top) / Tall * (_scale.Max - _scale.Min));
    private int Fit(double value) => (int)Math.Clamp(Math.Round(value / _scale.Step) * _scale.Step, _scale.Min, _scale.Max);
    private Point Place(CurvePoint p) => new(X(p.At), Y(p.Value));

    private (Line Line, CurvePoint Point)? PointNear(Point pointer)
    {
        var all = Chosen.SelectMany(l => l.Points.Select(p => (Line: l, Point: p, Away: (Place(p) - pointer).Length))).Where(c => c.Away <= Reach).ToList();
        return all.Count == 0 ? null : all.MinBy(c => c.Away) is var best ? (best.Line, best.Point) : null;
    }

    private Line? LineNear(Point pointer)
    {
        Line? line = Chosen.MinBy(l => Away(l));
        return line != null && Away(line) <= Reach && pointer.X >= X(0) && pointer.X <= X(1) ? line : null;

        double Away(Line l) => Math.Abs(Y(Curve.At(l.Points, LightAt(pointer.X))) - pointer.Y);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        e.Handled = true;
        Point pointer = e.GetPosition(this);
        _new = null;
        if (PointNear(pointer) is var (line, point))
        {
            (_held, _at, _grip) = (line, point.At, Place(point) - pointer);
        }
        else if (LineNear(pointer) is Line on)
        {
            double light = LightAt(pointer.X);
            foreach (Line each in Chosen) Curve.Ensure(each.Points, light);
            CurvePoint added = on.Points[Curve.Ensure(on.Points, light)];
            (_held, _at, _grip) = (on, added.At, Place(added) - pointer);
            Report();
        }
        else return;
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point pointer = e.GetPosition(this);
        if (IsMouseCaptured)
        {
            Drag(pointer + _grip);
            return;
        }
        double? at = PointNear(pointer)?.Point.At, fresh = at == null && LineNear(pointer) != null ? LightAt(pointer.X) : null;
        if (at == _at && fresh == _new) return;
        (_at, _new) = (at, fresh);
        InvalidateVisual();
    }

    private void Drag(Point to)
    {
        if (_held == null || _at is not double at) return;
        if (_group == null)
        {
            CurvePoint held = _held.Points[Curve.Ensure(_held.Points, at)];
            if (ValueAt(to.Y) == held.Value && Math.Abs(to.X - X(held.At)) < 2) return;
            // Every chosen line gets a point here, so that they can move together.
            _group = Chosen.Select(l => (l, Curve.Ensure(l.Points, at))).Select(g => (g.l, g.Item2, g.l.Points[g.Item2].Value)).ToList();
        }
        (Line Line, int Index, int Start) first = _group.First(g => g.Line == _held);
        int by = ValueAt(to.Y) - first.Start;
        double light = Math.Round(LightAt(to.X), 3);
        foreach ((Line line, int i, _) in _group)
        {
            // The two ends hold the scale and only move up and down.
            if (i == 0) light = 0;
            else if (i == line.Points.Count - 1) light = 1;
            else light = Math.Clamp(light, line.Points[i - 1].At + Curve.Near, line.Points[i + 1].At - Curve.Near);
        }
        foreach ((Line line, int i, int start) in _group) line.Points[i] = new CurvePoint(light, Fit(start + by));
        _at = light;
        Report();
        InvalidateVisual();
    }

    private void Report()
    {
        if (_at is not double at) return;
        foreach (Line line in Chosen) Edited?.Invoke(line, (int)Math.Round(Curve.At(line.Points, at)));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _held = null;
        _group = null;
        Released?.Invoke();
        InvalidateVisual();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!IsMouseCaptured && PointNear(e.GetPosition(this)) is var (_, point)) Remove(point.At);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (IsMouseCaptured) return;
        _at = _new = null;
        InvalidateVisual();
    }

    private void Remove(double at)
    {
        if (at is 0 or 1) return;
        foreach (Line line in Chosen)
        {
            if (line.Points.RemoveAll(p => p.At is not (0 or 1) && Math.Abs(p.At - at) < Curve.Near) > 0)
                Edited?.Invoke(line, (int)Math.Round(Curve.At(line.Points, _now ?? at)));
        }
        _at = null;
        Released?.Invoke();
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        List<double> all = Chosen.SelectMany(l => l.Points).Select(p => p.At).Distinct().Order().ToList();
        if (all.Count == 0) return;
        int place = _at is double at ? all.FindIndex(a => Math.Abs(a - at) < Curve.Near) : -1;
        int up = e.Key == Key.Up ? 1 : e.Key == Key.Down ? -1 : 0;
        if (e.Key is Key.Left or Key.Right) _at = all[Math.Clamp(place + (e.Key == Key.Right ? 1 : -1), 0, all.Count - 1)];
        else if (place < 0) return;
        else if (e.Key == Key.Delete) Remove(all[place]);
        else if (up != 0)
        {
            foreach (Line line in Chosen)
            {
                int i = Curve.Ensure(line.Points, all[place]);
                line.Points[i] = line.Points[i] with { Value = Fit(line.Points[i].Value + up * _scale.Step) };
            }
            Report();
            Released?.Invoke();
        }
        else return;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        double end = ActualWidth - Right;
        if (_scale.ShadeBelow is int ground && ground > _scale.Min) dc.DrawRectangle(Shaded, null, new Rect(Left, Y(ground), end - Left, Y(_scale.Min) - Y(ground)));
        foreach (int mark in _scale.Marks)
        {
            dc.DrawRectangle(Theme.Track, null, new Rect(Left, Math.Round(Y(mark)), end - Left, 1));
            FormattedText text = Write(Minus($"{mark}"), 12, Faint);
            dc.DrawText(text, new Point(Left - 6 - text.Width, Y(mark) - text.Height / 2));
        }
        for (int i = 0; i < _labels.Count; i++)
        {
            FormattedText label = Write(_labels[i], 12, Faint);
            dc.DrawText(label, new Point(Math.Clamp(X(Curve.Marks[i]) - label.Width / 2, 0, Math.Max(0, ActualWidth - label.Width)), ActualHeight - label.Height));
        }

        if (_now is double now) dc.DrawRectangle(Tint.For(2700), null, new Rect(X(now) - 1, Top, 2, Tall));
        foreach (Line line in _lines.OrderBy(l => l.Chosen))
        {
            var pen = new Pen(line.Chosen ? Tint.For(null) : Faint, line.Chosen ? 2 : 1.5);
            for (int i = 1; i < line.Points.Count; i++) dc.DrawLine(pen, Place(line.Points[i - 1]), Place(line.Points[i]));
            if (_now is double here) dc.DrawEllipse(Tint.For(2700), null, new Point(X(here), Y(Curve.At(line.Points, here))), 4, 4);
            if (!line.Chosen) continue;
            foreach (CurvePoint point in line.Points)
            {
                double radius = _at is double at && Math.Abs(point.At - at) < Curve.Near ? Handle + 2 : Handle;
                dc.DrawEllipse(_scale.Tinted ? Tint.For(point.Value) : new SolidColorBrush(Theme.Carbon), pen, Place(point), radius, radius);
            }
            if (_new is double fresh)
            {
                var spot = new Point(X(fresh), Y(Curve.At(line.Points, fresh)));
                var plus = new Pen(new SolidColorBrush(Theme.Carbon), 1.5);
                dc.DrawEllipse(Tint.For(null), null, spot, Handle + 2, Handle + 2);
                dc.DrawLine(plus, spot - new Vector(4, 0), spot + new Vector(4, 0));
                dc.DrawLine(plus, spot - new Vector(0, 4), spot + new Vector(0, 4));
            }
        }
        if ((_at ?? _new) is double shown) DrawFigure(dc, shown, end);
    }

    private void DrawFigure(DrawingContext dc, double light, double end)
    {
        List<int> values = Chosen.Select(l => (int)Math.Clamp(Math.Round(Curve.At(l.Points, light)), _scale.Min, _scale.Max)).ToList();
        if (values.Count == 0) return;
        string where = _describe(light);
        FormattedText figure = Write(Minus(string.Join(" / ", values.Distinct())) + _scale.Unit + (where.Length > 0 ? $"   {where}" : ""), 13, Tint.For(null));
        double above = Y(values.Max()) - Handle - 7 - figure.Height, below = Y(values.Min()) + Handle + 7;
        // In a dip the neighbouring points stand above, where the figure would cover them.
        const double aside = 0.1;
        bool dip = Chosen.All(l => Curve.At(l.Points, light - aside) + Curve.At(l.Points, light + aside) > 2 * Curve.At(l.Points, light) + (_scale.Max - _scale.Min) * 0.05);
        double top = above < 0 || dip && below + figure.Height <= ActualHeight - Bottom + 4 ? below : above;
        double left = Math.Clamp(X(light) - figure.Width / 2, Left + 3, Math.Max(Left + 3, end - figure.Width - 3));
        dc.DrawRectangle(new SolidColorBrush(Theme.Carbon), null, new Rect(left - 4, top - 1, figure.Width + 8, figure.Height + 2));
        dc.DrawText(figure, new Point(left, top));
    }

    private static string Minus(string text) => text.Replace('-', '\u2212');

    private FormattedText Write(string text, double size, Brush brush) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface("Bahnschrift, Segoe UI, Microsoft YaHei UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
