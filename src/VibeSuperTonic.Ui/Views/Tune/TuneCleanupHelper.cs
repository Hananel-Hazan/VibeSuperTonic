using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Tune;

internal sealed record TuneSaveSnapshot(
    bool VoiceTouched,
    string ChosenVoice,
    SettingsScopeKind Kind,
    string ScopeEngine,
    string ScopeVoice,
    Dictionary<string, JsonNode?> ScopedValues,
    Dictionary<string, JsonNode?> GlobalUpdates,
    bool TogglesTouched,
    bool CleanupTouched,
    bool ClipFallback,
    bool AutoCopy,
    bool MprisEnabled,
    bool MprisSnippet,
    bool EarconsEnabled,
    bool GpuOnBattery,
    string Provider,
    bool CleanupEnabled,
    string CleanupCodeBlocks,
    string CleanupUrls,
    string CleanupEmails,
    string CleanupHashes,
    bool CleanupMarkdown,
    bool CleanupDividers,
    bool CleanupEmojis,
    bool CleanupTimestamps,
    bool CleanupCitations,
    bool CleanupIdentifiers,
    string UrlLabel,
    string EmailLabel,
    string CodeLabel);

/// <summary>
/// Pure JSON toggle, text-cleanup, validation, watermark, and status-formatting
/// helpers for <see cref="TuneTab"/>.
/// </summary>
internal static class TuneCleanupHelper
{
    public static void UpdateCleanupControlsEnabled(bool on, params Control[] controls)
    {
        foreach (Control c in controls)
            c.IsEnabled = on;
    }

    public static void ApplyToggles(
        JsonObject root,
        CheckBox clipboardFallback,
        CheckBox autoCopy,
        CheckBox mprisEnabled,
        CheckBox mprisShowTextSnippet,
        CheckBox earconsEnabled,
        CheckBox gpuOnBattery,
        ComboBox provider)
    {
        clipboardFallback.IsChecked = root.Bool("ClipboardFallback") ?? false;
        autoCopy.IsChecked = root.Bool("AutoCopy") ?? false;
        mprisEnabled.IsChecked = root.Bool(SettingsSchema.MprisEnabledKey) ?? true;
        mprisShowTextSnippet.IsChecked = root.Bool(SettingsSchema.MprisShowTextSnippetKey) ?? false;
        mprisShowTextSnippet.IsEnabled = mprisEnabled.IsChecked == true;
        earconsEnabled.IsChecked = root.Bool("EarconsEnabled") ?? false;
        gpuOnBattery.IsChecked = root.Bool("GpuOnBattery") ?? false;
        provider.SelectedItem = root.String("Provider") is { Length: > 0 } p && new[] { "auto", "cpu", "gpu" }.Contains(p) ? p : "auto";
    }

    public static (string UrlLabel, string EmailLabel, string CodeLabel) ApplyTextCleanup(
        JsonObject root,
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
        CheckBox cleanupIdentifiers)
    {
        var tc = root[SettingsSchema.TextCleanupKey] as JsonObject;
        cleanupEnabled.IsChecked = tc?.Bool("Enabled") ?? true;
        cleanupCodeBlocks.SelectedItem = tc?.String("CodeBlocks") is { Length: > 0 } cb && new[] { "label", "skip", "literal" }.Contains(cb) ? cb : "label";
        cleanupUrls.SelectedItem = tc?.String("Urls") is { Length: > 0 } u && new[] { "label", "domain", "skip", "literal" }.Contains(u) ? u : "label";
        cleanupEmails.SelectedItem = tc?.String("Emails") is { Length: > 0 } em && new[] { "label", "domain", "skip", "literal" }.Contains(em) ? em : "label";
        cleanupHashes.SelectedItem = tc?.String("HashesAndPaths") is { Length: > 0 } hp && new[] { "short", "skip", "literal" }.Contains(hp) ? hp : "short";
        cleanupMarkdown.IsChecked = tc?.Bool("Markdown") ?? true;
        cleanupDividers.IsChecked = tc?.Bool("Dividers") ?? true;
        cleanupEmojis.IsChecked = tc?.Bool("EmojisAndLigatures") ?? true;
        cleanupTimestamps.IsChecked = tc?.Bool("TimestampsAndQuotes") ?? false;
        cleanupCitations.IsChecked = tc?.Bool("Citations") ?? false;
        cleanupIdentifiers.IsChecked = tc?.Bool("SplitIdentifiers") ?? false;

        string urlLabel = tc?.String("UrlLabel") ?? "URL link";
        string emailLabel = tc?.String("EmailLabel") ?? "email address";
        string codeLabel = tc?.String("CodeBlockLabel") ?? "code block";
        cleanupUrlLabel.Text = urlLabel;
        cleanupEmailLabel.Text = emailLabel;
        cleanupCodeLabel.Text = codeLabel;
        return (urlLabel, emailLabel, codeLabel);
    }

    public static bool TryBuildSaveSnapshot(
        TuneLayoutControls c,
        Dictionary<string, TextBox> fields,
        ScopedFields state,
        bool voiceTouched,
        string chosenVoice,
        SettingsScopeKind kind,
        string scopeEngine,
        string scopeVoice,
        bool togglesTouched,
        bool cleanupTouched,
        out TuneSaveSnapshot? snapshot,
        out string? error)
    {
        var scopedValues = new Dictionary<string, JsonNode?>();
        var globalUpdates = new Dictionary<string, JsonNode?>();

        void Offer(string key, JsonNode? value, bool isEnabled)
        {
            if (!isEnabled) return;
            if (SettingsScope.IsScoped(key)) scopedValues[key] = value;
            else globalUpdates[key] = value;
        }

        string? langText = fields["Language"].Text?.Trim() is { Length: > 0 } lt ? lt : null;
        Offer("Language", langText is null ? null : JsonValue.Create(langText), fields["Language"].IsEnabled);
        if (c.Precision.IsEnabled)
        {
            string precVal = state["Precision"];
            scopedValues["Precision"] = string.IsNullOrWhiteSpace(precVal) ? null : JsonValue.Create(precVal.Trim().ToLowerInvariant());
        }
        scopedValues["TrimChunkEdges"] = state["TrimChunkEdges"] switch { "true" => JsonValue.Create(true), "false" => JsonValue.Create(false), _ => null };
        scopedValues["TrimLeadingSilence"] = state["TrimLeadingSilence"] switch { "true" => JsonValue.Create(true), "false" => JsonValue.Create(false), _ => null };

        foreach (var (key, label, _) in TuneViewModel.NumberSpecs)
        {
            if (!fields[key].IsEnabled) continue;
            string raw = fields[key].Text?.Trim() ?? "";
            if (raw.Length == 0) { Offer(key, null, true); continue; }
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            {
                snapshot = null;
                error = $"{label}: \"{raw}\" is not a number. Nothing was saved.";
                return false;
            }
            if (KnobRanges.Check(key, value) is { } problem)
            {
                snapshot = null;
                error = $"{label}: {raw} {problem}. Nothing was saved.";
                return false;
            }
            bool fitsLong = value == Math.Floor(value) && value >= -9_007_199_254_740_992.0 && value <= 9_007_199_254_740_992.0;
            Offer(key, fitsLong ? JsonValue.Create((long)value) : JsonValue.Create(value), true);
        }

        snapshot = new TuneSaveSnapshot(
            voiceTouched, chosenVoice, kind, scopeEngine, scopeVoice, scopedValues, globalUpdates,
            togglesTouched, cleanupTouched,
            c.ClipboardFallback.IsChecked == true, c.AutoCopy.IsChecked == true,
            c.MprisEnabled.IsChecked == true, c.MprisShowTextSnippet.IsChecked == true,
            c.EarconsEnabled.IsChecked == true, c.GpuOnBattery.IsChecked == true,
            (string)(c.Provider.SelectedItem ?? "auto"),
            c.CleanupEnabled.IsChecked == true,
            (string)(c.CleanupCodeBlocks.SelectedItem ?? "label"),
            (string)(c.CleanupUrls.SelectedItem ?? "label"),
            (string)(c.CleanupEmails.SelectedItem ?? "label"),
            (string)(c.CleanupHashes.SelectedItem ?? "short"),
            c.CleanupMarkdown.IsChecked == true, c.CleanupDividers.IsChecked == true,
            c.CleanupEmojis.IsChecked == true, c.CleanupTimestamps.IsChecked == true,
            c.CleanupCitations.IsChecked == true, c.CleanupIdentifiers.IsChecked == true,
            c.CleanupUrlLabel.Text?.Trim() is { Length: > 0 } ul ? ul : "URL link",
            c.CleanupEmailLabel.Text?.Trim() is { Length: > 0 } el ? el : "email address",
            c.CleanupCodeLabel.Text?.Trim() is { Length: > 0 } cl ? cl : "code block");
        error = null;
        return true;
    }

    public static void ApplySaveSnapshot(JsonObject root, TuneSaveSnapshot s)
    {
        if (s.VoiceTouched && !string.IsNullOrEmpty(s.ChosenVoice))
            root.SetVoice(s.ChosenVoice);
        foreach (var (k, v) in s.GlobalUpdates)
        {
            if (v is null) root.Remove(k);
            else root.Set(k, v.DeepClone());
        }
        SettingsScope.Save(root, s.Kind, s.ScopeEngine, s.ScopeVoice,
            s.ScopedValues.ToDictionary(kv => kv.Key, kv => kv.Value?.DeepClone()));

        if (s.TogglesTouched)
        {
            root.Set("ClipboardFallback", JsonValue.Create(s.ClipFallback));
            root.Set("AutoCopy", JsonValue.Create(s.AutoCopy));
            root.Set(SettingsSchema.MprisEnabledKey, JsonValue.Create(s.MprisEnabled));
            root.Set(SettingsSchema.MprisShowTextSnippetKey, JsonValue.Create(s.MprisSnippet));
            root.Set("EarconsEnabled", JsonValue.Create(s.EarconsEnabled));
            root.Set("GpuOnBattery", JsonValue.Create(s.GpuOnBattery));
            root.Set("Provider", JsonValue.Create(s.Provider));
        }

        if (s.CleanupTouched)
        {
            var tcObj = root[SettingsSchema.TextCleanupKey] as JsonObject ?? new JsonObject();
            tcObj["Enabled"] = JsonValue.Create(s.CleanupEnabled);
            tcObj["CodeBlocks"] = JsonValue.Create(s.CleanupCodeBlocks);
            tcObj["Urls"] = JsonValue.Create(s.CleanupUrls);
            tcObj["Emails"] = JsonValue.Create(s.CleanupEmails);
            tcObj["HashesAndPaths"] = JsonValue.Create(s.CleanupHashes);
            tcObj["Markdown"] = JsonValue.Create(s.CleanupMarkdown);
            tcObj["Dividers"] = JsonValue.Create(s.CleanupDividers);
            tcObj["EmojisAndLigatures"] = JsonValue.Create(s.CleanupEmojis);
            tcObj["TimestampsAndQuotes"] = JsonValue.Create(s.CleanupTimestamps);
            tcObj["Citations"] = JsonValue.Create(s.CleanupCitations);
            tcObj["SplitIdentifiers"] = JsonValue.Create(s.CleanupIdentifiers);
            tcObj["UrlLabel"] = JsonValue.Create(s.UrlLabel);
            tcObj["EmailLabel"] = JsonValue.Create(s.EmailLabel);
            tcObj["CodeBlockLabel"] = JsonValue.Create(s.CodeLabel);
            root[SettingsSchema.TextCleanupKey] = tcObj;
        }
    }

    public static void ApplyWatermarks(Dictionary<string, TextBox> fields, ConfigPayload c)
    {
        fields["Language"].Watermark = c.Language;
        fields["TotalStep"].Watermark = c.TotalStep.ToString(CultureInfo.InvariantCulture);
        fields["MaxChunkChars"].Watermark = c.MaxChunkChars.ToString(CultureInfo.InvariantCulture);
        fields["MinChunkChars"].Watermark = c.MinChunkChars.ToString(CultureInfo.InvariantCulture);
        fields["InterChunkSilenceMs"].Watermark = c.InterChunkSilenceMs.ToString(CultureInfo.InvariantCulture);
        fields["PitchSemitones"].Watermark = "0";
        fields["RateClampCeiling"].Watermark = "1.05";
        fields["CfgScale"].Watermark = "4.0";
        fields["SynthesisSilenceSec"].Watermark = "0.3";
        fields["OnnxInterOpThreads"].Watermark = "1";
        fields["MaxResidentModelMb"].Watermark = Environment.Is64BitProcess ? "2560" : "750";
        fields["IdleUnloadSeconds"].Watermark = "300";
        fields["MaxOptCacheMb"].Watermark = "1536";
    }

    public static void ApplyEngineRules(
        SettingsScopeKind scopeKind,
        string? selectedEngine,
        string? selectedVoice,
        VoiceSelection at,
        IReadOnlyList<VoiceEntry> installedVoices,
        Dictionary<string, TextBox> fields,
        ComboBox precision,
        TextBlock engineNote)
    {
        if (scopeKind == SettingsScopeKind.All)
        {
            fields["Language"].IsEnabled = true; fields["TotalStep"].IsEnabled = true;
            fields["RateClampCeiling"].IsEnabled = true; fields["CfgScale"].IsEnabled = true; precision.IsEnabled = true;
            engineNote.Text = "\"All voices\" edits shared global defaults across engines. Choose an engine or voice scope above to see and edit only what that engine supports.";
            return;
        }
        string engineKey = selectedEngine
            ?? (selectedVoice is not null && VoiceId.TryParse(selectedVoice, out var pv) && pv.Engine != VoiceEngine.Unspecified ? EngineCapabilities.KeyFor(pv.Engine) : at.Engine);
        if (!EngineCapabilities.TryGet(engineKey, out var desc))
        {
            fields["Language"].IsEnabled = true; fields["TotalStep"].IsEnabled = true;
            fields["RateClampCeiling"].IsEnabled = true; fields["CfgScale"].IsEnabled = true; precision.IsEnabled = true;
            engineNote.Text = "";
            return;
        }
        fields["Language"].IsEnabled = desc.SupportsPerUtteranceLanguage;
        fields["TotalStep"].IsEnabled = desc.SupportsDiffusionSteps;
        fields["RateClampCeiling"].IsEnabled = desc.SupportsRateClampCeiling;
        fields["CfgScale"].IsEnabled = desc.SupportsCfgScale;
        precision.IsEnabled = desc.SupportsPrecisionOverride;
        var entry = installedVoices.FirstOrDefault(v => selectedVoice is not null && VoiceId.Parse(v.Id).WithSpeaker(null).ToString() == VoiceId.Parse(selectedVoice).WithSpeaker(null).ToString());
        engineNote.Text = TuneViewModel.FormatEngineNote(desc, entry);
    }

    public static string FormatInForceLine(ConfigPayload c)
    {
        string threads = StatusFormat.FormatThreads(c.IntraOpThreads);
        return $"In force now: {c.Provider}, {threads} ({c.ThreadsReason})."
            + (c.Benchmark is { } b
                ? $" Last measured {b.MeasuredUtc[..Math.Min(10, b.MeasuredUtc.Length)]}"
                  + (b.Applied ? "." : $" — not applied: {string.Join("; ", b.Staleness)}.")
                : " This machine has never been measured.");
    }

    public static string FormatScopeNote(
        SettingsScopeKind kind,
        string engine,
        string voiceKey,
        bool touched,
        bool has,
        JsonObject file)
    {
        if (touched)
            return "The boxes still show YOUR unsaved values, not this scope's. Save writes them here; Revert discards them and shows what is on disk.";

        if (kind != SettingsScopeKind.All)
        {
            return has
                ? "This scope has values of its own. Saving writes only what is set here."
                : "Nothing is set for this scope yet — what you see is inherited. Saving writes these values here, and they stop following the ones above.";
        }

        IReadOnlyList<string> shadowed = !string.IsNullOrEmpty(engine) && !string.IsNullOrEmpty(voiceKey)
            ? SettingsScope.Shadowed(file, engine, voiceKey)
            : [];
        return shadowed.Count == 0
            ? "The values every voice starts from."
            : $"The values every voice starts from — but {voiceKey} does not take all of them: "
              + $"{string.Join(", ", shadowed)} {(shadowed.Count == 1 ? "is" : "are")} set for that "
              + "voice or its engine, so changing them here will not change how it sounds. Pick that scope above to change them.";
    }

    public static string FormatSavedStatus(IReadOnlyList<VoiceEntry> installedVoices, ConfigPayload after)
    {
        string stepsPart = TuneViewModel.ResolveEngineDescriptor(installedVoices, after.Voice)?.SupportsDiffusionSteps == true ? $"{after.TotalStep} steps, " : "";
        return $"saved. In force now: voice {after.Voice}/{after.Language}, {stepsPart}chunks {after.MinChunkChars}–{after.MaxChunkChars}, {after.InterChunkSilenceMs} ms between them."
               + (after.Notes.Count > 0 ? " " + string.Join(" ", after.Notes) : "");
    }

    public static string FormatBenchmarkResult(BenchmarkPayload result)
    {
        string picked = StatusFormat.FormatThreads(result.Profile.Threads);
        return $"measured: {result.Profile.Provider}, {picked}"
            + (result.Profile.Winner is { } w ? $" — RTF {w.Rtf:F3}, {w.AvgCores:F1} cores busy" : "")
            + (result.Saved ? $". Saved to {result.Path}." : ". NOT saved — this install is read-only.")
            + (result.Notes.Count > 0 ? " " + string.Join(" ", result.Notes) : "");
    }

    public static void ShowFields(
        ScopedFields state,
        Dictionary<string, TextBox> fields,
        Slider pitchSlider,
        CheckBox trimChunkEdges,
        CheckBox trimLeadingSilence,
        ComboBox precision,
        Action<bool> setSyncingPitch)
    {
        foreach (var (key, box) in fields) box.Text = state[key];
        setSyncingPitch(true);
        try
        {
            pitchSlider.Value = double.TryParse(state["PitchSemitones"], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                ? Math.Clamp(parsed, -6.0, 6.0) : 0.0;
        }
        finally { setSyncingPitch(false); }
        trimChunkEdges.IsChecked = state["TrimChunkEdges"] switch { "false" => false, _ => true };
        trimLeadingSilence.IsChecked = state["TrimLeadingSilence"] switch { "true" => true, _ => false };
        string prec = state["Precision"];
        precision.SelectedItem = EngineCapabilities.IsValidPrecision(prec) ? prec.Trim().ToLowerInvariant() : EngineCapabilities.PrecisionAuto;
    }

    public static string? Selected(ComboBox box) => (box.SelectedItem as PickerRow)?.Value;

    public static void Fill(ComboBox box, IReadOnlyList<PickerRow> rows, string want)
    {
        box.ItemsSource = rows;
        box.SelectedItem = rows.FirstOrDefault(r => r.Value == want) ?? rows.FirstOrDefault();
    }

    public static Control RowOf(Control control) => control.Parent as Control ?? control;

    public static string ShortVoiceName(ComboBox voiceBox, string fallback)
    {
        if ((voiceBox.SelectedItem as PickerRow)?.Label is not { Length: > 0 } label) return fallback;
        int sep = label.IndexOf('·');
        return (sep > 0 ? label[..sep] : label).Trim();
    }

    public static (string Engine, string Voice) ScopeNames(ComboBox engineBox, ComboBox voiceBox, VoiceSelection at)
    {
        string engine = Selected(engineBox) ?? at.Engine;
        string voice = Selected(voiceBox) ?? at.Voice;
        return string.IsNullOrWhiteSpace(voice) ? (engine, "") : (engine, SettingsScope.KeyFor(VoiceId.Parse(voice)));
    }

    public static List<PickerRow> BuildScopeRows(string engine, string voiceKey, string shortVoiceName)
    {
        var rows = new List<PickerRow> { new(nameof(SettingsScopeKind.All), "All voices") };
        if (!string.IsNullOrWhiteSpace(engine) && !string.IsNullOrWhiteSpace(voiceKey))
        {
            string engineLabel = EngineCapabilities.ForOrNull(engine)?.DisplayName ?? engine;
            rows.Add(new(nameof(SettingsScopeKind.Engine), $"All {engineLabel} voices"));
            rows.Add(new(nameof(SettingsScopeKind.Voice), $"Only {shortVoiceName}"));
        }
        return rows;
    }

    public static string ChosenVoice(ComboBox voiceBox, ComboBox speakerBox)
    {
        string voice = Selected(voiceBox) ?? "";
        int? speaker = RowOf(speakerBox).IsVisible && int.TryParse(Selected(speakerBox), out int sid) ? sid : null;
        return VoicePicker.Compose(voice, speaker);
    }

    public static string ResolveOfflineFallbackVoice(JsonObject root, string currentAtVoice) =>
        !string.IsNullOrWhiteSpace(root.String("VoiceId")) ? root.String("VoiceId")!
        : !string.IsNullOrWhiteSpace(root.String("DefaultVoice")) ? root.String("DefaultVoice")!
        : currentAtVoice;

    public static void HandlePitchSliderChanged(
        Slider pitchSlider,
        Dictionary<string, TextBox> fields,
        ScopedFields state,
        Action<bool> setSyncingPitch)
    {
        if (!fields.TryGetValue("PitchSemitones", out var pitchBox)) return;
        setSyncingPitch(true);
        try
        {
            string formatted = (Math.Round(pitchSlider.Value * 2.0, MidpointRounding.AwayFromZero) / 2.0)
                .ToString("0.#", CultureInfo.InvariantCulture);
            pitchBox.Text = formatted;
            if (formatted != state["PitchSemitones"]) state.Typed("PitchSemitones", formatted);
        }
        finally { setSyncingPitch(false); }
    }
}
