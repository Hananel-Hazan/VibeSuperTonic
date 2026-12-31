using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace VibeSuperTonic.Ui.Views.Pronunciations;

/// <summary>
/// Responsive rule-editor fields sub-view for <see cref="PronunciationsTab"/>.
/// </summary>
internal sealed class PronunciationsRuleEditor : UserControl
{
    public PronunciationsRuleEditor(
        TextBox match,
        TextBox replace,
        ComboBox ruleLanguage,
        TextBox notes,
        CheckBox ruleEnabled,
        CheckBox wholeWord,
        CheckBox caseSensitive)
    {
        match.HorizontalAlignment = HorizontalAlignment.Stretch;
        replace.HorizontalAlignment = HorizontalAlignment.Stretch;
        notes.HorizontalAlignment = HorizontalAlignment.Stretch;

        foreach (var cb in new Control[] { ruleEnabled, wholeWord, caseSensitive })
            cb.Margin = new Thickness(0, 2, 16, 2);

        var flagsRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { ruleEnabled, wholeWord, caseSensitive },
        };

        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Field("Match", match, "Literal text match (special characters are matched literally, not as regular expressions); Whole word matches at word boundaries."),
                Field("Replace with", replace, "What the model should say instead."),
                Field("Language", ruleLanguage, "All languages by default, or limit this rule to one language."),
                Field("Notes", notes, "For you, not for the model."),
                flagsRow,
            },
        };
    }

    private static Control Field(string label, Control field, string hint) => new StackPanel
    {
        Spacing = 2,
        Children =
        {
            new TextBlock { Text = label, Opacity = 0.7, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            field,
            new TextBlock { Text = hint, Opacity = 0.5, FontSize = 11, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
        },
    };
}
