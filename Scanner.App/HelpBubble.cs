using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MemoryScanner.App;

/// <summary>Shows help text in a small bubble right next to the "?" button that was clicked.</summary>
public static class HelpBubble
{
    private static Popup? _open;

    /// <summary>The bubble that is showing now, if any (used by tests).</summary>
    public static Popup? Current => _open;

    public static void Show(FrameworkElement anchor, string title, string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        Close();
        var close = new Button
        {
            Content = "✕", Padding = new Thickness(6, 0, 6, 1), MinHeight = 0, MinWidth = 0, Margin = new Thickness(8, 0, 0, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Top, ToolTip = "Close (Esc)", Foreground = Brushes.DimGray
        };
        AutomationName(close, "Close help");
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock
        {
            Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x5F, 0x9E))
        });
        var text = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 19, Foreground = Brushes.Black };
        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(new ScrollViewer { Content = text, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var border = new Border
        {
            Child = panel, Padding = new Thickness(12, 10, 10, 12), MaxWidth = 420, CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFD, 0xF2)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC9, 0xB9, 0x7A)), BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.3 }
        };
        var popup = new Popup
        {
            Child = border, PlacementTarget = anchor, Placement = PlacementMode.Bottom, StaysOpen = false,
            AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade, HorizontalOffset = -8, VerticalOffset = 4
        };
        close.Click += (_, _) => popup.IsOpen = false;
        border.KeyDown += (_, e) => { if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; } };
        popup.Closed += (_, _) => { if (ReferenceEquals(_open, popup)) _open = null; };
        _open = popup;
        popup.IsOpen = true;
    }

    public static void Close()
    {
        if (_open is { } popup) popup.IsOpen = false;
        _open = null;
    }

    private static void AutomationName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);
}
