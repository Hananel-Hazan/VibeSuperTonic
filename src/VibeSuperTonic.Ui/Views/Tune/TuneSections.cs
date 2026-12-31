using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Ui.Controls;

namespace VibeSuperTonic.Ui.Views.Tune;

/// <summary>
/// Builds the collapsible <see cref="Expander"/> sections for <see cref="TuneTab"/>.
/// Every section defaults to <c>IsExpanded = true</c> so keyboard users, screen
/// readers, and visual-descendant queries see all controls immediately while allowing
/// the user to collapse sections they are not currently editing.
/// </summary>
internal static class TuneSections
{
    public static Expander Section(string header, Control content) => new()
    {
        Header = header,
        IsExpanded = true,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Content = content,
    };

    public static Control Stack(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 4) };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    public static TextBlock Note(string text, bool underCheckbox = true) => new()
    {
        Text = text,
        Opacity = 0.6,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(underCheckbox ? 26 : 0, 0, 0, 6),
    };

    public static Control BuildWrongTextGroup(CheckBox autoCopy, CheckBox clipboardFallback) => new StackPanel
    {
        Spacing = 4,
        Children =
        {
            new TextBlock { Text = "If the hotkey reads the wrong text", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
            Note("Most programs share what you highlight, so the hotkey reads it with nothing "
               + "else to do. A few do not, and the hotkey then reads what you highlighted last "
               + "somewhere else. If that happens, turn on one of these. Both are off by default, "
               + "and the daemon needs a restart to apply a change.", underCheckbox: false),
            autoCopy,
            Note("The hotkey presses Ctrl+C for you when the selection has not changed, then reads "
               + "the copy. The desktop asks your permission the first time (Wayland only). Each "
               + "copy is added to your clipboard history, and the copied text replaces what was on "
               + "the clipboard."),
            clipboardFallback,
            Note("You press Ctrl+C yourself, then the hotkey, and it reads the copy. Nothing is "
               + "pressed for you and no permission is needed."),
        },
    };

    public static Control BuildMprisGroup(CheckBox mprisEnabled, CheckBox mprisShowTextSnippet, CheckBox earconsEnabled) => new StackPanel
    {
        Spacing = 4,
        Children =
        {
            new TextBlock { Text = "Media controls (MPRIS2)", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
            mprisEnabled,
            Note("Lets Bluetooth headphones and desktop media widgets pause, stop, skip sentences, and "
               + "adjust speed while reading. Released automatically when idle so music/video players keep control."),
            mprisShowTextSnippet,
            Note("By default the media widget only shows \"Reading aloud\" to keep private text off the lock screen."),
            earconsEnabled,
            Note("Short synthesized tone cues when pausing, resuming, stepping speed, or pressing the hotkey with nothing selected."),
        },
    };

    public static Control BuildTextCleanupGroup(
        CheckBox cleanupEnabled,
        ComboBox cleanupCodeBlocks,
        ComboBox cleanupUrls,
        ComboBox cleanupEmails,
        ComboBox cleanupHashes,
        TextBox cleanupUrlLabel,
        TextBox cleanupEmailLabel,
        TextBox cleanupCodeLabel,
        CheckBox cleanupMarkdown,
        CheckBox cleanupDividers,
        CheckBox cleanupEmojis,
        CheckBox cleanupTimestamps,
        CheckBox cleanupCitations,
        CheckBox cleanupIdentifiers) => new StackPanel
    {
        Spacing = 6,
        Children =
        {
            cleanupEnabled,
            Controls.Ui.FormRow("Fenced code blocks", cleanupCodeBlocks, "label (\"code block\"), skip, or literal."),
            Controls.Ui.FormRow("URLs", cleanupUrls, "label (\"URL link\"), domain (\"link to github.com\"), skip, or literal."),
            Controls.Ui.FormRow("Email addresses", cleanupEmails, "label (\"email address\"), domain (\"email at host\"), skip, or literal."),
            Controls.Ui.FormRow("Hashes, UUIDs & paths", cleanupHashes, "short (ID / hash / filename only), skip, or literal."),
            Controls.Ui.FormRow("URL spoken label", cleanupUrlLabel, "Customizable for any language (default \"URL link\")."),
            Controls.Ui.FormRow("Email spoken label", cleanupEmailLabel, "Customizable for any language (default \"email address\")."),
            Controls.Ui.FormRow("Code block label", cleanupCodeLabel, "Customizable for any language (default \"code block\")."),
            cleanupMarkdown,
            cleanupDividers,
            cleanupEmojis,
            cleanupTimestamps,
            cleanupCitations,
            cleanupIdentifiers,
        },
    };
}
