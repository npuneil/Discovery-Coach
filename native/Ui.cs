using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ZavaDiscoveryCoach;

internal static class Ui
{
    internal static readonly SolidColorBrush Ink = Brush(43, 29, 72), Blue = Brush(88, 52, 164),
        Lime = Brush(112, 235, 220), Muted = Brush(82, 88, 107), Line = Brush(225, 219, 236),
        Page = Brush(243, 246, 251), White = new(Colors.White), Green = Brush(0, 112, 80), Amber = Brush(148, 88, 0);

    private static SolidColorBrush Brush(byte r, byte g, byte b) => new(Windows.UI.Color.FromArgb(255, r, g, b));
    internal static TextBlock Text(string text, double size = 15, bool bold = false, Brush? foreground = null, string? id = null)
    {
        var element = new TextBlock { Text = text, FontSize = size, Foreground = foreground ?? Ink,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        if (id is not null) AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    internal static StackPanel Stack(double spacing = 12) => new() { Spacing = spacing };
    internal static StackPanel Row(double spacing = 12) => new() { Orientation = Orientation.Horizontal, Spacing = spacing };
    internal static Button Button(string label, string id, bool primary = false)
    {
        var element = new Button { Content = label, MinHeight = 42, FontSize = 15, Padding = new Thickness(16, 9, 16, 9) };
        if (primary) element.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }
    internal static Border Card(UIElement content, double padding = 22) => new()
    {
        Background = White, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
        Padding = new Thickness(padding), Child = content,
    };
    internal static ScrollViewer Scroll(UIElement content) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    internal static TextBox Code(string text, string? id = null)
    {
        var element = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono"), FontSize = 12, MaxHeight = 230 };
        if (id is not null) AutomationProperties.SetAutomationId(element, id);
        return element;
    }
    internal static T At<T>(T element, int column, int row = 0) where T : FrameworkElement
    { Grid.SetColumn(element, column); Grid.SetRow(element, row); return element; }
}
