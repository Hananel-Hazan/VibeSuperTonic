using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Pronunciations;

/// <summary>
/// Responsive rule-editor fields sub-view and pure form/layout helpers for <see cref="PronunciationsTab"/>.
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
        CheckBox caseSensitive,
        CheckBox isRegex)
    {
        match.HorizontalAlignment = HorizontalAlignment.Stretch;
        replace.HorizontalAlignment = HorizontalAlignment.Stretch;
        notes.HorizontalAlignment = HorizontalAlignment.Stretch;

        foreach (var cb in new Control[] { ruleEnabled, wholeWord, caseSensitive, isRegex })
            cb.Margin = new Thickness(0, 2, 16, 2);

        var flagsRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { ruleEnabled, wholeWord, caseSensitive, isRegex },
        };

        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Field("Match", match, "Literal text by default (Whole word matches at word boundaries). Turn on Regular expression to use .NET regex patterns such as \\([^)]*\\)."),
                Field("Replace with", replace, "What the model should say instead (leave blank to skip matched text; regex mode supports $1, $2)."),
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
            new TextBlock { Text = label, Opacity = 0.7, TextWrapping = TextWrapping.Wrap },
            field,
            new TextBlock { Text = hint, Opacity = 0.5, FontSize = 11, TextWrapping = TextWrapping.Wrap },
        },
    };

    public static void ConfigureEllipsisTemplate(ComboBox box)
    {
        box.ItemTemplate = new FuncDataTemplate<PickerRow>((r, _) => new TextBlock
        {
            Text = r?.Label ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
    }

    public static WrapPanel WrapRow(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in controls)
        {
            c.Margin = new Thickness(0, 2, 10, 2);
            wrap.Children.Add(c);
        }
        return wrap;
    }

    public static void SetAutomationNames(
        ListBox list,
        ComboBox languageFilter,
        TextBox match,
        TextBox replace,
        TextBox notes,
        ComboBox ruleLanguage,
        TextBox sample,
        ComboBox previewLanguage,
        CheckBox? enabledAll = null,
        CheckBox? ruleEnabled = null,
        TextBlock? preview = null,
        TextBlock? status = null,
        CheckBox? isRegex = null)
    {
        AutomationProperties.SetName(list, "Pronunciation rules");
        AutomationProperties.SetName(languageFilter, "Filter rules by language");
        AutomationProperties.SetName(match, "Match: the text to replace");
        AutomationProperties.SetName(replace, "Replace with");
        AutomationProperties.SetName(notes, "Notes");
        AutomationProperties.SetName(ruleLanguage, "Rule language");
        AutomationProperties.SetName(sample, "Sample text to preview the rules on");
        AutomationProperties.SetName(previewLanguage, "Preview language");
        if (enabledAll is not null) AutomationProperties.SetName(enabledAll, "Apply pronunciation rules");
        if (ruleEnabled is not null) AutomationProperties.SetName(ruleEnabled, "Rule enabled");
        if (isRegex is not null) AutomationProperties.SetName(isRegex, "Regular expression");
        if (preview is not null) AutomationProperties.SetName(preview, "Pronunciation preview output");
        if (status is not null) AutomationProperties.SetName(status, "Pronunciations status");
    }

    public static Control BuildPageContent(
        CheckBox enabledAll,
        ComboBox languageFilter,
        ListBox list,
        PronunciationsRuleEditor ruleEditor,
        TextBlock status,
        TextBox sample,
        ComboBox previewLanguage,
        TextBlock preview,
        params Button[] buttons)
    {
        var filterRow = WrapRow(
            enabledAll,
            new TextBlock { Text = "Show:", VerticalAlignment = VerticalAlignment.Center },
            languageFilter);
        var buttonRow = WrapRow(buttons);
        var tryItRow = WrapRow(
            new TextBlock { Text = "Try it", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = "Language:", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 },
            previewLanguage);

        return new ScrollViewer
        {
            Content = Controls.Ui.Page(
                Controls.Ui.Label("Saved to data/pronunciations.json and applied from the next utterance, "
                       + "never the one in flight."),
                filterRow,
                list,
                buttonRow,
                ruleEditor,
                status,
                new Separator(),
                tryItRow,
                sample,
                preview),
        };
    }

    public static void EnsureLanguageOptions(
        IReadOnlyList<JsonObject> rules,
        ComboBox languageFilter,
        ComboBox ruleLanguage,
        ComboBox previewLanguage)
    {
        var extras = rules
            .Select(PronunciationRuleImport.SafeLanguage)
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        SelectPickerValue(languageFilter, PronunciationsViewModel.BuildFilterRows(extras),
            (languageFilter.SelectedItem as PickerRow)?.Value ?? "");
        SelectPickerValue(ruleLanguage, PronunciationsViewModel.BuildRuleLanguageRows(extras),
            (ruleLanguage.SelectedItem as PickerRow)?.Value ?? "");
        SelectPickerValue(previewLanguage, PronunciationsViewModel.BuildRuleLanguageRows(extras),
            (previewLanguage.SelectedItem as PickerRow)?.Value ?? "");
    }

    private static void SelectPickerValue(ComboBox box, IReadOnlyList<PickerRow> rows, string current)
    {
        box.ItemsSource = rows;
        box.SelectedItem = rows.FirstOrDefault(r =>
            string.Equals(r.Value, current, StringComparison.OrdinalIgnoreCase)) ?? rows[0];
    }

    public static void ShowRule(
        JsonObject? rule,
        TextBox match,
        TextBox replace,
        TextBox notes,
        ComboBox ruleLanguage,
        CheckBox ruleEnabled,
        CheckBox wholeWord,
        CheckBox caseSensitive,
        CheckBox isRegex)
    {
        bool has = rule is not null;
        bool isRegexOn = PronunciationRuleImport.SafeBool(rule, "IsRegex", false);
        match.Text = PronunciationRuleImport.SafeString(rule, "Match");
        replace.Text = PronunciationRuleImport.SafeString(rule, "Replace");
        notes.Text = PronunciationRuleImport.SafeString(rule, "Notes");
        ruleEnabled.IsChecked = PronunciationRuleImport.SafeBool(rule, "Enabled", true);
        wholeWord.IsChecked = PronunciationRuleImport.SafeBool(rule, "WholeWord", true);
        caseSensitive.IsChecked = PronunciationRuleImport.SafeBool(rule, "CaseSensitive", true);
        isRegex.IsChecked = isRegexOn;

        string ruleLang = PronunciationRuleImport.SafeLanguage(rule);
        if (ruleLanguage.ItemsSource is IReadOnlyList<PickerRow> langRows)
        {
            ruleLanguage.SelectedItem = langRows.FirstOrDefault(r =>
                string.Equals(r.Value, ruleLang, StringComparison.OrdinalIgnoreCase)) ?? langRows[0];
        }

        foreach (var control in new Control[] { match, replace, notes, ruleLanguage, ruleEnabled, caseSensitive, isRegex })
            control.IsEnabled = has;
        wholeWord.IsEnabled = has && !isRegexOn;
    }

    public static (bool SpeechFieldsChanged, bool NotesChanged) ApplyRuleEdits(
        JsonObject rule,
        TextBox matchBox,
        TextBox replaceBox,
        TextBox notesBox,
        ComboBox ruleLanguageBox,
        CheckBox ruleEnabledBox,
        CheckBox wholeWordBox,
        CheckBox caseSensitiveBox,
        CheckBox isRegexBox)
    {
        string match = matchBox.Text ?? "";
        string replace = replaceBox.Text ?? "";
        string notes = notesBox.Text ?? "";
        string ruleLang = (ruleLanguageBox.SelectedItem as PickerRow)?.Value ?? "";
        bool enabled = ruleEnabledBox.IsChecked != false;
        bool wholeWord = wholeWordBox.IsChecked != false;
        bool caseSensitive = caseSensitiveBox.IsChecked != false;
        bool isRegex = isRegexBox.IsChecked == true;
        wholeWordBox.IsEnabled = !isRegex;

        bool speechFieldsChanged =
            match != PronunciationRuleImport.SafeString(rule, "Match")
            || replace != PronunciationRuleImport.SafeString(rule, "Replace")
            || !string.Equals(ruleLang, PronunciationRuleImport.SafeLanguage(rule), StringComparison.OrdinalIgnoreCase)
            || enabled != PronunciationRuleImport.SafeBool(rule, "Enabled", true)
            || wholeWord != PronunciationRuleImport.SafeBool(rule, "WholeWord", true)
            || caseSensitive != PronunciationRuleImport.SafeBool(rule, "CaseSensitive", true)
            || isRegex != PronunciationRuleImport.SafeBool(rule, "IsRegex", false);
        bool notesChanged = notes != PronunciationRuleImport.SafeString(rule, "Notes");

        if (!speechFieldsChanged && !notesChanged)
            return (false, false);

        rule["Match"] = match;
        rule["Replace"] = replace;
        rule["Notes"] = notes;
        if (ruleLang.Length == 0) rule.Remove("Language");
        else rule["Language"] = ruleLang;
        rule["Enabled"] = enabled;
        rule["WholeWord"] = wholeWord;
        rule["CaseSensitive"] = caseSensitive;
        if (isRegex) rule["IsRegex"] = true;
        else rule.Remove("IsRegex");
        return (speechFieldsChanged, notesChanged);
    }

    public static int PopulateVisibleRules(
        IReadOnlyList<JsonObject> rules,
        string filter,
        ObservableCollection<string> labels,
        List<int> visibleIndices,
        int selectRule,
        int selectVisibleFallback)
    {
        labels.Clear();
        visibleIndices.Clear();
        for (int i = 0; i < rules.Count; i++)
        {
            if (!PronunciationsViewModel.MatchesFilter(rules[i], filter)) continue;
            visibleIndices.Add(i);
            labels.Add(PronunciationsViewModel.Describe(rules[i]));
        }

        int targetVis = selectRule >= 0 ? visibleIndices.IndexOf(selectRule) : -1;
        if (targetVis < 0 && selectVisibleFallback >= 0 && visibleIndices.Count > 0)
            targetVis = Math.Min(selectVisibleFallback, visibleIndices.Count - 1);
        if (targetVis < 0 && selectRule >= 0 && visibleIndices.Count > 0)
            targetVis = 0;
        return targetVis;
    }
}
