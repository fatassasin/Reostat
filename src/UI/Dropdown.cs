using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Reostat.UI;

/// <summary>A list to choose from, in the panel's own style. Fill it, then open it under the button that asked.</summary>
internal sealed class Dropdown : Popup
{
    private readonly StackPanel _items = new() { Margin = new Thickness(0, 6, 0, 6) };

    public Dropdown()
    {
        StaysOpen = false;
        AllowsTransparency = true;
        Placement = PlacementMode.Bottom;
        var frame = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), MinWidth = 200, MaxWidth = 320,
            Child = new ScrollViewer { MaxHeight = 340, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _items },
        };
        frame.SetResourceReference(Border.BackgroundProperty, "PanelBack");
        frame.SetResourceReference(Border.BorderBrushProperty, "Outline");
        Child = frame;
    }

    public void Clear() => _items.Children.Clear();

    public void AddHeader(string text)
    {
        var header = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(14, _items.Children.Count > 0 ? 10 : 2, 14, 4) };
        header.SetResourceReference(TextBlock.ForegroundProperty, "SubText");
        _items.Children.Add(header);
    }

    public void Add(string text, bool chosen, Action? action)
    {
        var mark = new Ellipse { Width = 8, Height = 8, Fill = Tint.For(null), Margin = new Thickness(12, 0, 0, 0), Visibility = chosen ? Visibility.Visible : Visibility.Hidden };
        DockPanel.SetDock(mark, Dock.Right);
        var item = new Button { Content = new DockPanel { Children = { mark, new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis } } } };
        System.Windows.Automation.AutomationProperties.SetName(item, text);
        item.SetResourceReference(StyleProperty, "MenuItem");
        item.Click += (_, _) =>
        {
            IsOpen = false;
            action?.Invoke();
        };
        _items.Children.Add(item);
    }

    public void OpenUnder(UIElement button)
    {
        PlacementTarget = button;
        IsOpen = true;
    }
}
