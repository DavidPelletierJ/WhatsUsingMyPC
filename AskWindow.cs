using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace BloatwareScan;

// The check before anything is moved or deleted. Cancel is always the safe default, so pressing Enter or Escape changes nothing.
public sealed class AskWindow : Window
{
    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0xF0, 0xF2, 0xF5)), Soft = new SolidColorBrush(Color.FromRgb(0xA3, 0xAD, 0xBA)), Amber = new SolidColorBrush(Color.FromRgb(0xF5, 0xB9, 0x5A)), Up = new SolidColorBrush(Color.FromRgb(0x1A, 0x22, 0x2D));

    private AskWindow(Window owner, string title, string text, IReadOnlyList<(string Name, string Size)> items, string? warning, string button, string? mustTick, string cancelText)
    {
        (Owner, Title, Width, SizeToContent, ResizeMode, WindowStartupLocation, ShowInTaskbar) = (owner, title, 520, SizeToContent.Height, ResizeMode.NoResize, WindowStartupLocation.CenterOwner, false);
        (Background, Foreground, FontFamily, FontSize, MaxHeight) = (new SolidColorBrush(Color.FromRgb(0x0D, 0x11, 0x17)), Ink, owner.FontFamily, 14, 700);
        var page = new StackPanel { Margin = new Thickness(28, 24, 28, 24) };
        page.Children.Add(Words(title, 20, Ink, FontWeights.SemiBold));
        if (warning is not null)
            page.Children.Add(new Border { BorderBrush = Amber, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 16, 0, 0), Child = new StackPanel { Children = { Words("Warning", 14, Amber, FontWeights.SemiBold), Words(warning, 14, Ink, FontWeights.Normal, 4) } } });
        page.Children.Add(Words(text, 14, Ink, FontWeights.Normal, 14));

        var list = new StackPanel();
        foreach (var (name, size) in items)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 18, 4) };
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = name, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name, Margin = new Thickness(0, 0, 16, 0) });
            var right = new TextBlock { Text = size, Foreground = Soft };
            Grid.SetColumn(right, 1);
            row.Children.Add(right);
            list.Children.Add(row);
        }
        if (items.Count > 0) page.Children.Add(new Border { Background = Up, CornerRadius = new CornerRadius(3), Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 14, 0, 0), Child = new ScrollViewer { Content = list, MaxHeight = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });

        var go = new Button { Content = button, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 10, 0) };
        go.Click += (_, _) => DialogResult = true;
        if (mustTick is not null)
        {
            go.IsEnabled = false;
            var tick = new CheckBox { Content = mustTick, Foreground = Ink, Margin = new Thickness(0, 16, 0, 0) };
            tick.Checked += (_, _) => go.IsEnabled = true;
            tick.Unchecked += (_, _) => go.IsEnabled = false;
            page.Children.Add(tick);
        }
        var cancel = new Button { Content = cancelText, Padding = new Thickness(16, 8, 16, 8), IsCancel = true, IsDefault = true };
        page.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0), Children = { go, cancel } });
        Content = page;
        AutomationProperties.SetName(this, title);
        Loaded += (_, _) => cancel.Focus();
    }

    private static TextBlock Words(string text, double size, Brush color, FontWeight weight, double top = 0) => new() { Text = text, FontSize = size, Foreground = color, FontWeight = weight, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };

    public static bool Ask(Window owner, string title, string text, IReadOnlyList<(string, string)> items, string button, string? warning = null, string? mustTick = null, string cancel = "Cancel") =>
        new AskWindow(owner, title, text, items, warning, button, mustTick, cancel).ShowDialog() == true;
}
