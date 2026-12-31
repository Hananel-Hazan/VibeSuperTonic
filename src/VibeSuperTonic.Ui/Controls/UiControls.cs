using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace VibeSuperTonic.Ui.Controls;

/// <summary>
/// Wrapping <see cref="TextBlock"/> used inside <see cref="CheckBox"/> content
/// so long option labels wrap cleanly at narrow widths and high DPI while keeping
/// <c>checkBox.Content?.ToString()</c> equal to the plain label string.
/// </summary>
public sealed class WrappingTextBlock : TextBlock
{
    public WrappingTextBlock()
    {
        TextWrapping = TextWrapping.Wrap;
    }

    public override string ToString() => Text ?? "";
}

/// <summary>
/// Shared responsive Avalonia layout primitives for the Linux UI.
/// </summary>
internal static class Ui
{
    public static TextBlock Label(string text) => new()
    {
        Text = text,
        Opacity = 0.7,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock Body(string text = "") => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontFamily = new FontFamily("monospace"),
    };

    public static StackPanel Page(params Control[] children)
    {
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    public static CheckBox CheckBox(string text, bool isChecked = false)
    {
        var label = new WrappingTextBlock { Text = text };
        var box = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
        };
        AutomationProperties.SetName(box, text);
        return box;
    }

    public static Border Banner(Color bg, Color border, Control body, params Control[] actions)
    {
        var banner = new Border();
        ApplyBanner(banner, bg, border, body, actions);
        return banner;
    }

    public static void ApplyBanner(Border banner, Color bg, Color border, Control body, params Control[] actions)
    {
        var dock = new DockPanel { LastChildFill = true };

        if (actions.Length > 0)
        {
            var actionBar = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            actionBar.SetValue(DockPanel.DockProperty, Dock.Right);
            foreach (var action in actions)
            {
                action.Margin = new Thickness(0, 2, 6, 2);
                actionBar.Children.Add(action);
            }
            dock.Children.Add(actionBar);
        }

        dock.Children.Add(body);

        banner.Background = new SolidColorBrush(bg);
        banner.BorderBrush = new SolidColorBrush(border);
        banner.BorderThickness = new Thickness(0, 0, 0, 1);
        banner.Padding = new Thickness(12, 9);
        banner.IsVisible = false;
        banner.Child = dock;
        banner.SetValue(DockPanel.DockProperty, Dock.Top);
    }

    public static Grid FormRow(string label, Control field, string? hint = null, Control? inlineExtra = null)
    {
        var grid = new Grid
        {
            ColumnSpacing = 10,
            RowSpacing = 4,
            ColumnDefinitions =
            {
                new ColumnDefinition(1.2, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(2.0, GridUnitType.Star),
            },
        };

        var labelBlock = new TextBlock
        {
            Text = label,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(labelBlock, 0);
        grid.Children.Add(labelBlock);

        Control fieldHost;
        if (inlineExtra is not null)
        {
            var wrap = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            field.Margin = new Thickness(0, 2, 8, 2);
            inlineExtra.Margin = new Thickness(0, 2, 0, 2);
            wrap.Children.Add(field);
            wrap.Children.Add(inlineExtra);
            fieldHost = wrap;
        }
        else
        {
            field.VerticalAlignment = VerticalAlignment.Center;
            fieldHost = field;
        }

        Grid.SetColumn(fieldHost, 1);
        grid.Children.Add(fieldHost);

        if (!string.IsNullOrEmpty(hint))
        {
            var hintBlock = new TextBlock
            {
                Text = hint,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(hintBlock, 2);
            grid.Children.Add(hintBlock);
        }

        return grid;
    }

    public static SelectableTextBlock SelectableReadOnly(string initial = "") => new()
    {
        Text = initial,
        TextWrapping = TextWrapping.Wrap,
        FontFamily = new FontFamily("monospace"),
    };

    public static (double MaxWidth, double MaxHeight) ComputeDialogBounds(
        Visual? anchor,
        double defaultCap = 600,
        double margin = 40)
    {
        double availW = double.PositiveInfinity;
        double availH = double.PositiveInfinity;
        if (anchor is not null && (anchor as Window ?? TopLevel.GetTopLevel(anchor) as Window) is { } owner)
        {
            double ow = owner.Bounds.Width > 0 ? owner.Bounds.Width : owner.Width;
            double oh = owner.Bounds.Height > 0 ? owner.Bounds.Height : owner.Height;
            if (!double.IsNaN(ow) && ow > 0) availW = Math.Min(availW, ow);
            if (!double.IsNaN(oh) && oh > 0) availH = Math.Min(availH, oh);

            if (owner.Screens?.ScreenFromVisual(owner) is { } screen
                && screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0)
            {
                double scale = owner.RenderScaling > 0 ? owner.RenderScaling : (screen.Scaling > 0 ? screen.Scaling : 1.0);
                availW = Math.Min(availW, screen.WorkingArea.Width / scale);
                availH = Math.Min(availH, screen.WorkingArea.Height / scale);
            }
        }

        double maxW = double.IsInfinity(availW) ? defaultCap : Math.Clamp(availW - margin, 320, defaultCap);
        double maxH = double.IsInfinity(availH) ? defaultCap : Math.Clamp(availH - margin, 200, defaultCap);
        return (maxW, maxH);
    }
}
