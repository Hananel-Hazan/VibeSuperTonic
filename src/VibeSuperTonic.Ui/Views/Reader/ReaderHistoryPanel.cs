using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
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
}
