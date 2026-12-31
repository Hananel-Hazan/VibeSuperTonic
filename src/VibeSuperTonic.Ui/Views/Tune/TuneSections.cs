using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Controls;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Tune;

internal sealed record TuneLayoutControls(
    ComboBox Scope,
    Button ClearScope,
    TextBlock ScopeNote,
    ComboBox Engine,
    ComboBox VoiceLanguage,
    ComboBox Voice,
    ComboBox Speaker,
    TextBox Language,
    TextBlock EngineNote,
    Button Test,
    Button Stop,
    Slider PitchSlider,
    ComboBox Precision,
    CheckBox TrimChunkEdges,
    CheckBox TrimLeadingSilence,
    ComboBox Provider,
    CheckBox GpuOnBattery,
    CheckBox AutoCopy,
    CheckBox ClipboardFallback,
    CheckBox MprisEnabled,
    CheckBox MprisShowTextSnippet,
    CheckBox EarconsEnabled,
    CheckBox CleanupEnabled,
    ComboBox CleanupCodeBlocks,
    ComboBox CleanupUrls,
    ComboBox CleanupEmails,
    ComboBox CleanupHashes,
    TextBox CleanupUrlLabel,
    TextBox CleanupEmailLabel,
    TextBox CleanupCodeLabel,
    CheckBox CleanupMarkdown,
    CheckBox CleanupDividers,
    CheckBox CleanupEmojis,
    CheckBox CleanupTimestamps,
    CheckBox CleanupCitations,
    CheckBox CleanupIdentifiers,
    Button Save,
    Button Revert,
    Button Reset,
    StackPanel ResetConfirm,
    TextBlock ResetQuestion,
    Button ResetYes,
    Button ResetNo,
    TextBlock Status,
    TextBlock InForce,
    Button Benchmark,
    WrapPanel BenchmarkRow,
    TextBlock BenchmarkStatus,
    MeasurementDashboardPanel Dashboard);

/// <summary>
/// Builds the collapsible <see cref="Expander"/> sections and shared widget factories
/// for <see cref="TuneTab"/>.
/// </summary>
internal static class TuneSections
{
    public static ComboBox ComboWithEllipsis(double minWidth, IEnumerable<string> items, int? selectedIndex = null)
    {
        var box = new ComboBox
        {
            MinWidth = minWidth,
            ItemsSource = items,
            ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock { Text = s ?? "", TextTrimming = TextTrimming.CharacterEllipsis }),
        };
        if (selectedIndex.HasValue) box.SelectedIndex = selectedIndex.Value;
        return box;
    }

    public static ComboBox PickerCombo(double minWidth, double maxWidth) => new()
    {
        MinWidth = minWidth,
        MaxWidth = maxWidth,
        ItemTemplate = new FuncDataTemplate<PickerRow>((r, _) => new TextBlock { Text = r?.Label ?? "", TextTrimming = TextTrimming.CharacterEllipsis }),
    };

    public static TextBox CreateNumberBox(
        string key,
        string label,
        Dictionary<string, TextBox> fields,
        Slider pitchSlider,
        ScopedFields state,
        Func<bool> isLoading,
        Func<bool> isSyncingPitch,
        Action<bool> setSyncingPitch)
    {
        var box = new TextBox { MinWidth = 100, MaxWidth = 140 };
        AutomationProperties.SetName(box, label);
        box.TextChanged += (_, _) =>
        {
            if (!isLoading() && (box.Text ?? "") != state[key]) state.Typed(key, box.Text);
            if (key == "PitchSemitones" && !isSyncingPitch())
            {
                setSyncingPitch(true);
                try
                {
                    pitchSlider.Value = double.TryParse(box.Text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double parsed)
                        ? Math.Clamp(parsed, -6.0, 6.0) : 0.0;
                }
                finally { setSyncingPitch(false); }
            }
        };
        fields[key] = box;
        return box;
    }

    public static WrapPanel WrapRow(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in controls)
        {
            c.Margin = new Thickness(0, 2, 8, 2);
            wrap.Children.Add(c);
        }
        return wrap;
    }

    public static void SetAutomationNames(TuneLayoutControls c)
    {
        AutomationProperties.SetName(c.Provider, "Execution provider");
        AutomationProperties.SetName(c.Precision, "Model precision");
        AutomationProperties.SetName(c.Voice, "Voice");
        AutomationProperties.SetName(c.Engine, "Engine");
        AutomationProperties.SetName(c.VoiceLanguage, "Voice language");
        AutomationProperties.SetName(c.Speaker, "Speaker");
        AutomationProperties.SetName(c.Scope, "These settings apply to");
        AutomationProperties.SetName(c.PitchSlider, "Pitch slider (semitones)");
        AutomationProperties.SetName(c.TrimChunkEdges, "Trim silent edges on each synthesized chunk");
        AutomationProperties.SetName(c.TrimLeadingSilence, "Trim initial leading silence on first chunk");
        AutomationProperties.SetName(c.MprisEnabled, "Media controls (MPRIS2)");
        AutomationProperties.SetName(c.MprisShowTextSnippet, "Show short text snippet in media widget");
        AutomationProperties.SetName(c.EarconsEnabled, "Play subtle audio cues");
        AutomationProperties.SetName(c.CleanupEnabled, "Smart speech text cleanup");
        AutomationProperties.SetName(c.CleanupCodeBlocks, "Fenced code blocks cleanup mode");
        AutomationProperties.SetName(c.CleanupUrls, "URLs cleanup mode");
        AutomationProperties.SetName(c.CleanupEmails, "Emails cleanup mode");
        AutomationProperties.SetName(c.CleanupHashes, "Hashes and paths cleanup mode");
        AutomationProperties.SetName(c.CleanupUrlLabel, "Spoken URL label");
        AutomationProperties.SetName(c.CleanupEmailLabel, "Spoken email label");
        AutomationProperties.SetName(c.CleanupCodeLabel, "Spoken code block label");
        AutomationProperties.SetName(c.Status, "Tune status");
        AutomationProperties.SetName(c.BenchmarkStatus, "Benchmark status");
        AutomationProperties.SetName(c.ScopeNote, "Scope override note");
        AutomationProperties.SetName(c.ClearScope, "Clear these overrides");
        AutomationProperties.SetName(c.Test, "Save and test voice");
        AutomationProperties.SetName(c.Stop, "Stop test speech");
        AutomationProperties.SetName(c.Save, "Save tune settings");
        AutomationProperties.SetName(c.Revert, "Revert tune settings");
        AutomationProperties.SetName(c.Reset, "Reset tune settings to defaults");
        AutomationProperties.SetName(c.Benchmark, "Measure this machine");
        AutomationProperties.SetName(c.InForce, "Active benchmark profile");
    }

    public static void WireToggleAndCleanupEvents(
        TuneLayoutControls c,
        Func<bool> isLoading,
        Action markTogglesTouched,
        Action markCleanupTouched,
        Action updateCleanupEnabled,
        Func<string> getLoadedUrlLabel,
        Func<string> getLoadedEmailLabel,
        Func<string> getLoadedCodeLabel)
    {
        c.AutoCopy.IsCheckedChanged += (_, _) => { if (!isLoading()) markTogglesTouched(); };
        c.ClipboardFallback.IsCheckedChanged += (_, _) => { if (!isLoading()) markTogglesTouched(); };
        c.MprisEnabled.IsCheckedChanged += (_, _) =>
        {
            c.MprisShowTextSnippet.IsEnabled = c.MprisEnabled.IsChecked == true;
            if (!isLoading()) markTogglesTouched();
        };
        c.MprisShowTextSnippet.IsCheckedChanged += (_, _) => { if (!isLoading()) markTogglesTouched(); };
        c.EarconsEnabled.IsCheckedChanged += (_, _) => { if (!isLoading()) markTogglesTouched(); };
        c.GpuOnBattery.IsCheckedChanged += (_, _) => { if (!isLoading()) markTogglesTouched(); };
        c.Provider.SelectionChanged += (_, _) => { if (!isLoading()) markTogglesTouched(); };

        c.CleanupEnabled.IsCheckedChanged += (_, _) => { updateCleanupEnabled(); if (!isLoading()) markCleanupTouched(); };
        foreach (var cb in new[] { c.CleanupCodeBlocks, c.CleanupUrls, c.CleanupEmails, c.CleanupHashes })
            cb.SelectionChanged += (_, _) => { if (!isLoading()) markCleanupTouched(); };
        foreach (var chk in new[] { c.CleanupMarkdown, c.CleanupDividers, c.CleanupEmojis, c.CleanupTimestamps, c.CleanupCitations, c.CleanupIdentifiers })
            chk.IsCheckedChanged += (_, _) => { if (!isLoading()) markCleanupTouched(); };
        c.CleanupUrlLabel.TextChanged += (_, _) => { if (!isLoading() && (c.CleanupUrlLabel.Text ?? "") != getLoadedUrlLabel()) markCleanupTouched(); };
        c.CleanupEmailLabel.TextChanged += (_, _) => { if (!isLoading() && (c.CleanupEmailLabel.Text ?? "") != getLoadedEmailLabel()) markCleanupTouched(); };
        c.CleanupCodeLabel.TextChanged += (_, _) => { if (!isLoading() && (c.CleanupCodeLabel.Text ?? "") != getLoadedCodeLabel()) markCleanupTouched(); };
    }

    public static Control BuildContent(TuneLayoutControls c, Dictionary<string, Control> numberRows)
    {
        var scopeRow = Controls.Ui.FormRow("These settings apply to", c.Scope,
            "Choose a voice below, then decide whether what you set here is for every voice, "
            + "for that whole engine, or for that voice alone.");
        c.ClearScope.SetValue(DockPanel.DockProperty, Dock.Left);
        c.ClearScope.VerticalAlignment = VerticalAlignment.Top;
        c.ClearScope.Margin = new Thickness(0, 0, 8, 0);

        var voiceSection = Section("Voice & Scope", Stack(
            scopeRow,
            new DockPanel { Children = { c.ClearScope, c.ScopeNote } },
            Controls.Ui.FormRow("Engine", c.Engine, "Supertonic is one model set with ten styles. Piper, Kokoro, Phonon, and BlueTTS voices download on demand; add and remove them in the Voices tab."),
            Controls.Ui.FormRow("Voice language", c.VoiceLanguage, "Piper, Kokoro, and Phonon voices have a fixed language. Supertonic and BlueTTS take the language per utterance from the Language field below."),
            Controls.Ui.FormRow("Voice", c.Voice, "Each row shows its licence: a NonCommercial voice says so here, before you use it."),
            Controls.Ui.FormRow("Speaker", c.Speaker, "Only for voices that carry several. LibriTTS has 904; most voices have one and this row is hidden."),
            Controls.Ui.FormRow("Language", c.Language, "en — a Supertonic or BlueTTS language code (e.g. en, he, es, it, de, ru), not en-US."),
            c.EngineNote,
            WrapRow(c.Test, c.Stop)));

        var speedSection = Section("Speech Speed & Quality", Stack(
            numberRows["TotalStep"],
            numberRows["CfgScale"],
            numberRows["EngineSpeed"],
            numberRows["DspRate"],
            numberRows["PitchSemitones"],
            numberRows["RateClampCeiling"],
            Controls.Ui.FormRow("Model precision", c.Precision, "auto picks fp32 or int8 for this engine and CPU bitness. Applies to Kokoro, Phonon and BlueTTS.")));

        var audioSection = Section("Audio & Chunking", Stack(
            numberRows["VolumeTrimDb"],
            numberRows["MaxChunkChars"],
            numberRows["MinChunkChars"],
            numberRows["InterChunkSilenceMs"],
            numberRows["SynthesisSilenceSec"],
            c.TrimChunkEdges,
            c.TrimLeadingSilence));

        var hardwareSection = Section("Hardware & Memory", Stack(
            Controls.Ui.FormRow("Execution provider", c.Provider,
                "auto follows the benchmark. gpu means whichever optional GPU pack is installed — "
                + "NVIDIA (install-gpu.sh), Intel (install-openvino.sh) or any Vulkan GPU such as AMD "
                + "(install-webgpu.sh). Without one, auto and gpu both mean CPU, and the line below says so."),
            c.GpuOnBattery,
            numberRows["MaxCpuPercent"],
            numberRows["OnnxInterOpThreads"],
            numberRows["MaxResidentModelMb"],
            numberRows["IdleUnloadSeconds"],
            numberRows["MaxOptCacheMb"]));

        var hotkeysSection = Section("Hotkeys & Media", Stack(
            BuildWrongTextGroup(c.AutoCopy, c.ClipboardFallback),
            BuildMprisGroup(c.MprisEnabled, c.MprisShowTextSnippet, c.EarconsEnabled)));

        var cleanupSection = Section("Text Cleanup", BuildTextCleanupGroup(
            c.CleanupEnabled, c.CleanupCodeBlocks, c.CleanupUrls, c.CleanupEmails, c.CleanupHashes,
            c.CleanupUrlLabel, c.CleanupEmailLabel, c.CleanupCodeLabel,
            c.CleanupMarkdown, c.CleanupDividers, c.CleanupEmojis, c.CleanupTimestamps, c.CleanupCitations, c.CleanupIdentifiers));

        c.ResetConfirm.Children.Add(c.ResetQuestion);
        c.ResetConfirm.Children.Add(WrapRow(c.ResetYes, c.ResetNo));
        c.Benchmark.Margin = new Thickness(0, 2, 8, 2);
        c.BenchmarkRow.Children.Add(c.Benchmark);

        var benchmarkSection = Section("Machine Benchmark", Stack(
            c.InForce,
            c.BenchmarkRow,
            c.BenchmarkStatus,
            c.Dashboard,
            Controls.Ui.Label("About a minute per downloaded voice. Renders a fixed sample at every candidate thread count and eligible GPU provider, then saves to data/benchmark.json and data/measurement-state.json.")));

        return new ScrollViewer
        {
            Content = Controls.Ui.Page(
                Controls.Ui.Label("Saved to data/settings.json. The daemon notices the file changing and re-reads it, so a save applies to the next utterance without restarting anything."),
                voiceSection,
                speedSection,
                audioSection,
                hardwareSection,
                hotkeysSection,
                cleanupSection,
                WrapRow(c.Save, c.Revert, c.Reset),
                c.ResetConfirm,
                c.Status,
                new Separator(),
                benchmarkSection),
        };
    }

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
