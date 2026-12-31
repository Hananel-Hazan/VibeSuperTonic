using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Reader;

/// <summary>
/// "Recently read" bounded history panel hosted at the bottom of <see cref="ReaderTab"/>.
/// </summary>
internal sealed class ReaderHistoryPanel : UserControl
{
    private const int HistoryLimit = 20;

    private readonly List<string> _historyTexts = [];

    public ReaderHistoryPanel(ListBox historyList)
    {
        List = historyList;
        AutomationProperties.SetName(List, "Recently read. Press Enter to read the selected one again");

        List.DoubleTapped += async (_, _) => await ActivateSelectedAsync();
        List.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await ActivateSelectedAsync();
        };

        Content = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "Recently read", Opacity = 0.7, Margin = new Thickness(0, 8, 0, 0), TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                List,
            },
        };
    }

    public ListBox List { get; }

    public event Func<string, Task>? EntryActivated;

    public void Remember(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        ReaderHistory.Push(_historyTexts, List.Items, text, ReaderViewModel.Summarize, HistoryLimit);
    }

    private async Task ActivateSelectedAsync()
    {
        int i = List.SelectedIndex;
        if (i < 0 || i >= _historyTexts.Count) return;
        if (EntryActivated is { } handler)
            await handler(_historyTexts[i]);
    }

    public static Control BuildLayout(
        SelectableTextBlock text,
        ScrollViewer scroller,
        Button pasteAndRead,
        Button readClipboard,
        TextBlock state,
        TextBlock progress,
        TextBlock notice,
        ReaderHistoryPanel historyPanel)
    {
        text.Focusable = true;
        AutomationProperties.SetName(text, "Text being read");
        AutomationProperties.SetName(scroller, "Text being read, scrollable");
        AutomationProperties.SetName(pasteAndRead, "Paste from clipboard and read aloud");
        AutomationProperties.SetName(readClipboard, "Ask daemon to read system clipboard");
        AutomationProperties.SetName(state, "Reader state");
        AutomationProperties.SetName(progress, "Reading progress");
        AutomationProperties.SetName(notice, "Reader notice");

        pasteAndRead.Margin = new Thickness(0, 2, 6, 2);
        readClipboard.Margin = new Thickness(0, 2, 0, 2);
        var clipButtons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { pasteAndRead, readClipboard },
        };
        clipButtons.SetValue(DockPanel.DockProperty, Dock.Right);

        state.Margin = new Thickness(0, 2, 12, 2);
        progress.Margin = new Thickness(0, 2, 0, 2);
        var stateWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { state, progress },
        };

        var headerBar = new DockPanel { LastChildFill = true };
        headerBar.Children.Add(clipButtons);
        headerBar.Children.Add(stateWrap);
        historyPanel.SetValue(DockPanel.DockProperty, Dock.Bottom);

        return new DockPanel
        {
            Background = Brushes.Transparent,
            Margin = new Thickness(12),
            Children =
            {
                new StackPanel
                {
                    [DockPanel.DockProperty] = Dock.Top,
                    Spacing = 4,
                    Children = { headerBar, notice },
                },
                historyPanel,
                scroller,
            },
        };
    }
}
