using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.Controls;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;
using VibeSuperTonic.Ui.Views.Tune;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Voice, synthesis, hardware, cleanup, and live measurement dashboard coordinator tab.
/// </summary>
public sealed class TuneTab : UserControl
{
    private readonly DaemonClient _client;
    private readonly TuneViewModel _vm;
    private readonly MeasurementDashboardPanel _dashboard;
    private readonly TextBlock _status = Controls.Ui.Label("");
    private readonly Dictionary<string, TextBox> _fields = [];
    private readonly ScopedFields _state = new(["Language", "Precision", "TrimChunkEdges", "TrimLeadingSilence", .. TuneViewModel.NumberSpecs.Select(n => n.Key)]);

    private readonly ComboBox _precision = ComboWithEllipsis(120, EngineCapabilities.ValidPrecisions, 0);
    private readonly Slider _pitchSlider = new() { Width = 180, Minimum = -6, Maximum = 6, TickFrequency = 0.5, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _trimChunkEdges = Controls.Ui.CheckBox("Trim silent edges on each synthesized chunk");
    private readonly CheckBox _trimLeadingSilence = Controls.Ui.CheckBox("Trim initial leading silence on first chunk (faster start)");
    private bool _syncingPitch;

    private readonly TextBlock _benchmarkStatus = Controls.Ui.Label("");
    private readonly TextBlock _inForce = Controls.Ui.Label("");
    private readonly Button _benchmark = new() { Content = "Measure this machine…", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly WrapPanel _benchmarkRow = new() { Orientation = Orientation.Horizontal };
    private readonly CheckBox _autoCopy = Controls.Ui.CheckBox("Press Ctrl+C for me when the selection has not changed");
    private readonly CheckBox _clipboardFallback = Controls.Ui.CheckBox("Read the clipboard when I copy after selecting, or when nothing is selected");
    private readonly CheckBox _mprisEnabled = Controls.Ui.CheckBox("Media controls (headphones & desktop media widget, MPRIS2)");
    private readonly CheckBox _mprisShowTextSnippet = Controls.Ui.CheckBox("Show a short text snippet in the media widget (privacy: off by default)");
    private readonly CheckBox _earconsEnabled = Controls.Ui.CheckBox("Play subtle audio cues for pause/resume, speed changes, and empty selection");

    private readonly CheckBox _cleanupEnabled = Controls.Ui.CheckBox("Clean noisy formatting before speaking (URLs, Markdown, code blocks, emojis)");
    private readonly ComboBox _cleanupCodeBlocks = ComboWithEllipsis(120, new[] { "label", "skip", "literal" });
    private readonly ComboBox _cleanupUrls = ComboWithEllipsis(120, new[] { "label", "domain", "skip", "literal" });
    private readonly ComboBox _cleanupEmails = ComboWithEllipsis(120, new[] { "label", "domain", "skip", "literal" });
    private readonly ComboBox _cleanupHashes = ComboWithEllipsis(120, new[] { "short", "skip", "literal" });
    private readonly CheckBox _cleanupMarkdown = Controls.Ui.CheckBox("Strip Markdown formatting and keep link labels");
    private readonly CheckBox _cleanupDividers = Controls.Ui.CheckBox("Skip decorative dividers (====, ----) and table borders");
    private readonly CheckBox _cleanupEmojis = Controls.Ui.CheckBox("Strip emojis and expand PDF ligatures (fi/fl)");
    private readonly CheckBox _cleanupTimestamps = Controls.Ui.CheckBox("Skip chat/log timestamps and quoted email threads");
    private readonly CheckBox _cleanupCitations = Controls.Ui.CheckBox("Skip Wikipedia/academic citations ([1], (Smith et al., 2021))");
    private readonly CheckBox _cleanupIdentifiers = Controls.Ui.CheckBox("Split camelCase and snake_case code identifiers");
    private readonly TextBox _cleanupUrlLabel = new() { MinWidth = 140, MaxWidth = 220 };
    private readonly TextBox _cleanupEmailLabel = new() { MinWidth = 140, MaxWidth = 220 };
    private readonly TextBox _cleanupCodeLabel = new() { MinWidth = 140, MaxWidth = 220 };
    private readonly ComboBox _provider = ComboWithEllipsis(120, new[] { "auto", "cpu", "gpu" });
    private readonly CheckBox _gpuOnBattery = Controls.Ui.CheckBox("Keep using the GPU on battery");

    private readonly ComboBox _voice = PickerCombo(200, 340);
    private readonly ComboBox _engine = PickerCombo(150, 240);
    private readonly ComboBox _voiceLanguage = PickerCombo(180, 280);
    private readonly ComboBox _speaker = PickerCombo(180, 280);
    private readonly TextBlock _engineNote = Controls.Ui.Label("");
    private readonly ComboBox _scope = PickerCombo(200, 340);
    private readonly Button _clearScope = new() { Content = "Clear these overrides" };
    private readonly TextBlock _scopeNote = Controls.Ui.Label("");

    private readonly Button _reset = new() { Content = "Reset to defaults…" };
    private readonly TextBlock _resetQuestion = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _resetYes = new() { Content = "Yes, reset" };
    private readonly Button _resetNo = new() { Content = "Cancel" };
    private readonly StackPanel _resetConfirm = new() { Spacing = 8, IsVisible = false };
    private readonly Button _test = new() { Content = "Save & test" };
    private readonly Button _stop = new() { Content = "Stop" };

    private string? _settingsPath;
    private bool _loading;
    private bool _benchmarking;
    private int _statusSeq;
    private Button? _measureAnyway;
    private List<VoiceEntry> _installedVoices = [];
    private VoiceSelection _at = new("", "", "", null);
    private bool _voiceTouched;
    private bool _togglesTouched;
    private bool _cleanupTouched;
    private string _loadedUrlLabel = "URL link";
    private string _loadedEmailLabel = "email address";
    private string _loadedCodeLabel = "code block";
    private JsonObject? _file;

    public TuneTab(DaemonClient client)
    {
        _client = client;
        _vm = new TuneViewModel(client);
        _dashboard = new MeasurementDashboardPanel(client);

        SetAutomationNames();
        var language = WireControlEvents();

        var scopeRow = Controls.Ui.FormRow("These settings apply to", _scope,
            "Choose a voice below, then decide whether what you set here is for every voice, "
            + "for that whole engine, or for that voice alone.");
        _clearScope.SetValue(DockPanel.DockProperty, Dock.Left);
        _clearScope.VerticalAlignment = VerticalAlignment.Top;
        _clearScope.Margin = new Thickness(0, 0, 8, 0);

        var voiceSection = TuneSections.Section("Voice & Scope", TuneSections.Stack(
            scopeRow,
            new DockPanel { Children = { _clearScope, _scopeNote } },
            Controls.Ui.FormRow("Engine", _engine, "Supertonic is one model set with ten styles. Piper, Kokoro, Phonon, and BlueTTS voices download on demand; add and remove them in the Voices tab."),
            Controls.Ui.FormRow("Voice language", _voiceLanguage, "Piper, Kokoro, and Phonon voices have a fixed language. Supertonic and BlueTTS take the language per utterance from the Language field below."),
            Controls.Ui.FormRow("Voice", _voice, "Each row shows its licence: a NonCommercial voice says so here, before you use it."),
            Controls.Ui.FormRow("Speaker", _speaker, "Only for voices that carry several. LibriTTS has 904; most voices have one and this row is hidden."),
            Controls.Ui.FormRow("Language", language, "en — a Supertonic or BlueTTS language code (e.g. en, he, es, it, de, ru), not en-US."),
            _engineNote,
            WrapRow(_test, _stop)));

        var numberRows = new Dictionary<string, Control>();
        foreach (var (key, label, hint) in TuneViewModel.NumberSpecs)
        {
            var box = CreateNumberBox(key, label);
            numberRows[key] = key == "PitchSemitones"
                ? Controls.Ui.FormRow(label, box, hint, _pitchSlider)
                : Controls.Ui.FormRow(label, box, hint);
        }

        var speedSection = TuneSections.Section("Speech Speed & Quality", TuneSections.Stack(
            numberRows["TotalStep"],
            numberRows["CfgScale"],
            numberRows["EngineSpeed"],
            numberRows["DspRate"],
            numberRows["PitchSemitones"],
            numberRows["RateClampCeiling"],
            Controls.Ui.FormRow("Model precision", _precision, "auto picks fp32 or int8 for this engine and CPU bitness. Applies to Kokoro, Phonon and BlueTTS.")));

        var audioSection = TuneSections.Section("Audio & Chunking", TuneSections.Stack(
            numberRows["VolumeTrimDb"],
            numberRows["MaxChunkChars"],
            numberRows["MinChunkChars"],
            numberRows["InterChunkSilenceMs"],
            numberRows["SynthesisSilenceSec"],
            _trimChunkEdges,
            _trimLeadingSilence));

        var hardwareSection = TuneSections.Section("Hardware & Memory", TuneSections.Stack(
            Controls.Ui.FormRow("Execution provider", _provider,
                "auto follows the benchmark. gpu means whichever optional GPU pack is installed — "
                + "NVIDIA (install-gpu.sh), Intel (install-openvino.sh) or any Vulkan GPU such as AMD "
                + "(install-webgpu.sh). Without one, auto and gpu both mean CPU, and the line below says so."),
            _gpuOnBattery,
            numberRows["MaxCpuPercent"],
            numberRows["OnnxInterOpThreads"],
            numberRows["MaxResidentModelMb"],
            numberRows["IdleUnloadSeconds"],
            numberRows["MaxOptCacheMb"]));

        var hotkeysSection = TuneSections.Section("Hotkeys & Media", TuneSections.Stack(
            TuneSections.BuildWrongTextGroup(_autoCopy, _clipboardFallback),
            TuneSections.BuildMprisGroup(_mprisEnabled, _mprisShowTextSnippet, _earconsEnabled)));

        var cleanupSection = TuneSections.Section("Text Cleanup", TuneSections.BuildTextCleanupGroup(
            _cleanupEnabled, _cleanupCodeBlocks, _cleanupUrls, _cleanupEmails, _cleanupHashes,
            _cleanupUrlLabel, _cleanupEmailLabel, _cleanupCodeLabel,
            _cleanupMarkdown, _cleanupDividers, _cleanupEmojis, _cleanupTimestamps, _cleanupCitations, _cleanupIdentifiers));

        _resetConfirm.Children.Add(_resetQuestion);
        _resetConfirm.Children.Add(WrapRow(_resetYes, _resetNo));
        var save = new Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += async (_, _) => await SaveAsync();
        var revert = new Button { Content = "Revert", HorizontalAlignment = HorizontalAlignment.Left };
        revert.Click += async (_, _) => await RefreshAsync(force: true);

        _benchmark.Margin = new Thickness(0, 2, 8, 2);
        _benchmarkRow.Children.Add(_benchmark);
        var benchmarkSection = TuneSections.Section("Machine Benchmark", TuneSections.Stack(
            _inForce,
            _benchmarkRow,
            _benchmarkStatus,
            _dashboard,
            Controls.Ui.Label("About a minute per downloaded voice. Renders a fixed sample at every candidate thread count and eligible GPU provider, then saves to data/benchmark.json and data/measurement-state.json.")));

        Content = new ScrollViewer
        {
            Content = Controls.Ui.Page(
                Controls.Ui.Label("Saved to data/settings.json. The daemon notices the file changing and re-reads it, so a save applies to the next utterance without restarting anything."),
                voiceSection,
                speedSection,
                audioSection,
                hardwareSection,
                hotkeysSection,
                cleanupSection,
                WrapRow(save, revert, _reset),
                _resetConfirm,
                _status,
                new Separator(),
                benchmarkSection),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    private static ComboBox ComboWithEllipsis(double minWidth, IEnumerable<string> items, int? selectedIndex = null)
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

    private static ComboBox PickerCombo(double minWidth, double maxWidth) => new()
    {
        MinWidth = minWidth,
        MaxWidth = maxWidth,
        ItemTemplate = new FuncDataTemplate<PickerRow>((r, _) => new TextBlock { Text = r?.Label ?? "", TextTrimming = TextTrimming.CharacterEllipsis }),
    };

    private static WrapPanel WrapRow(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in controls)
        {
            c.Margin = new Thickness(0, 2, 8, 2);
            wrap.Children.Add(c);
        }
        return wrap;
    }

    private void SetAutomationNames()
    {
        AutomationProperties.SetName(_provider, "Execution provider");
        AutomationProperties.SetName(_precision, "Model precision");
        AutomationProperties.SetName(_voice, "Voice");
        AutomationProperties.SetName(_engine, "Engine");
        AutomationProperties.SetName(_voiceLanguage, "Voice language");
        AutomationProperties.SetName(_speaker, "Speaker");
        AutomationProperties.SetName(_scope, "These settings apply to");
        AutomationProperties.SetName(_pitchSlider, "Pitch slider (semitones)");
        AutomationProperties.SetName(_trimChunkEdges, "Trim silent edges on each synthesized chunk");
        AutomationProperties.SetName(_trimLeadingSilence, "Trim initial leading silence on first chunk");
        AutomationProperties.SetName(_mprisEnabled, "Media controls (MPRIS2)");
        AutomationProperties.SetName(_mprisShowTextSnippet, "Show short text snippet in media widget");
        AutomationProperties.SetName(_earconsEnabled, "Play subtle audio cues");
        AutomationProperties.SetName(_cleanupEnabled, "Smart speech text cleanup");
        AutomationProperties.SetName(_cleanupCodeBlocks, "Fenced code blocks cleanup mode");
        AutomationProperties.SetName(_cleanupUrls, "URLs cleanup mode");
        AutomationProperties.SetName(_cleanupEmails, "Emails cleanup mode");
        AutomationProperties.SetName(_cleanupHashes, "Hashes and paths cleanup mode");
        AutomationProperties.SetName(_cleanupUrlLabel, "Spoken URL label");
        AutomationProperties.SetName(_cleanupEmailLabel, "Spoken email label");
        AutomationProperties.SetName(_cleanupCodeLabel, "Spoken code block label");
    }

    private TextBox WireControlEvents()
    {
        var language = new TextBox { MinWidth = 100, MaxWidth = 140 };
        AutomationProperties.SetName(language, "Language");
        _fields["Language"] = language;
        language.TextChanged += (_, _) => { if (!_loading && (language.Text ?? "") != _state["Language"]) _state.Typed("Language", language.Text); };

        _engine.SelectionChanged += (_, _) => { if (!_loading) { _voiceTouched = true; RebuildLanguages(); } };
        _voiceLanguage.SelectionChanged += (_, _) => { if (!_loading) { _voiceTouched = true; RebuildVoices(); } };
        _voice.SelectionChanged += (_, _) => { if (!_loading) { _voiceTouched = true; RebuildSpeakers(); RebuildScopes(); ApplyEngineRules(); } };
        _speaker.SelectionChanged += (_, _) => { if (!_loading) _voiceTouched = true; };
        _scope.SelectionChanged += (_, _) => { if (!_loading) ApplyScope(); };

        _autoCopy.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _clipboardFallback.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _mprisEnabled.IsCheckedChanged += (_, _) => { _mprisShowTextSnippet.IsEnabled = _mprisEnabled.IsChecked == true; if (!_loading) _togglesTouched = true; };
        _mprisShowTextSnippet.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _earconsEnabled.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _gpuOnBattery.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _provider.SelectionChanged += (_, _) => { if (!_loading) _togglesTouched = true; };

        _cleanupEnabled.IsCheckedChanged += (_, _) => { UpdateCleanupControlsEnabled(); if (!_loading) _cleanupTouched = true; };
        foreach (var cb in new[] { _cleanupCodeBlocks, _cleanupUrls, _cleanupEmails, _cleanupHashes })
            cb.SelectionChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        foreach (var chk in new[] { _cleanupMarkdown, _cleanupDividers, _cleanupEmojis, _cleanupTimestamps, _cleanupCitations, _cleanupIdentifiers })
            chk.IsCheckedChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupUrlLabel.TextChanged += (_, _) => { if (!_loading && (_cleanupUrlLabel.Text ?? "") != _loadedUrlLabel) _cleanupTouched = true; };
        _cleanupEmailLabel.TextChanged += (_, _) => { if (!_loading && (_cleanupEmailLabel.Text ?? "") != _loadedEmailLabel) _cleanupTouched = true; };
        _cleanupCodeLabel.TextChanged += (_, _) => { if (!_loading && (_cleanupCodeLabel.Text ?? "") != _loadedCodeLabel) _cleanupTouched = true; };

        _precision.SelectionChanged += (_, _) => { if (!_loading && _precision.SelectedItem is string p && p != _state["Precision"]) _state.Typed("Precision", p); };
        _trimChunkEdges.IsCheckedChanged += (_, _) => { if (!_loading) _state.Typed("TrimChunkEdges", _trimChunkEdges.IsChecked == true ? "true" : "false"); };
        _trimLeadingSilence.IsCheckedChanged += (_, _) => { if (!_loading) _state.Typed("TrimLeadingSilence", _trimLeadingSilence.IsChecked == true ? "true" : "false"); };
        _pitchSlider.ValueChanged += (_, _) =>
        {
            if (_loading || _syncingPitch || !_fields.TryGetValue("PitchSemitones", out var pitchBox)) return;
            _syncingPitch = true;
            try
            {
                double snapped = Math.Round(_pitchSlider.Value * 2.0, MidpointRounding.AwayFromZero) / 2.0;
                string formatted = snapped.ToString("0.#", CultureInfo.InvariantCulture);
                pitchBox.Text = formatted;
                if (formatted != _state["PitchSemitones"]) _state.Typed("PitchSemitones", formatted);
            }
            finally { _syncingPitch = false; }
        };

        _clearScope.Click += async (_, _) => await ClearScopeAsync();
        _test.Click += async (_, _) => await SaveAndTestAsync();
        _stop.Click += async (_, _) => await _client.SendAsync(new Request { Verb = RequestVerb.Stop });
        _reset.Click += (_, _) =>
        {
            var (engine, voiceKey) = ScopeNames();
            string engineLabel = EngineCapabilities.TryGet(engine, out var engineDesc) ? engineDesc.DisplayName : engine;
            _resetQuestion.Text = SettingsReset.Describe(ScopeKind(), engineLabel, ShortVoiceName(voiceKey));
            _resetConfirm.IsVisible = true;
        };
        _resetNo.Click += (_, _) => _resetConfirm.IsVisible = false;
        _resetYes.Click += async (_, _) => await ResetAsync();
        _benchmark.Click += async (_, _) => await BenchmarkAsync(force: false);

        return language;
    }

    private TextBox CreateNumberBox(string key, string label)
    {
        var box = new TextBox { MinWidth = 100, MaxWidth = 140 };
        AutomationProperties.SetName(box, label);
        box.TextChanged += (_, _) =>
        {
            if (!_loading && (box.Text ?? "") != _state[key]) _state.Typed(key, box.Text);
            if (key == "PitchSemitones" && !_syncingPitch)
            {
                _syncingPitch = true;
                try
                {
                    _pitchSlider.Value = double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                        ? Math.Clamp(parsed, -6.0, 6.0)
                        : 0.0;
                }
                finally { _syncingPitch = false; }
            }
        };
        _fields[key] = box;
        return box;
    }

    private void UpdateCleanupControlsEnabled()
    {
        bool on = _cleanupEnabled.IsChecked == true;
        foreach (Control c in new Control[]
                 {
                     _cleanupCodeBlocks, _cleanupUrls, _cleanupEmails, _cleanupHashes,
                     _cleanupMarkdown, _cleanupDividers, _cleanupEmojis, _cleanupTimestamps,
                     _cleanupCitations, _cleanupIdentifiers, _cleanupUrlLabel, _cleanupEmailLabel, _cleanupCodeLabel,
                 })
        {
            c.IsEnabled = on;
        }
    }

    public Task RefreshAsync() => RefreshCoreAsync(force: false);

    private Task<bool> RefreshAsync(bool force) => RefreshCoreAsync(force);

    private async Task<bool> RefreshCoreAsync(
        bool force,
        Func<ConfigPayload, string>? formatStatus = null,
        string? fallbackStatusOnNoDaemon = null)
    {
        bool protectNonForced = force || formatStatus is not null;
        if (!_vm.Gate.TryBegin(force, out var lease, protect: protectNonForced))
            return false;

        int statusSeq = ++_statusSeq;
        try
        {
            var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return false;

            ConfigPayload? c = reply is { Ok: true, Config: { } cfg } ? cfg : null;
            if (c is not null) _vm.Store.UpdateConfig(c);

            string path;
            if (c is { DataDir: string dir }) path = Path.Combine(dir, "settings.json");
            else if ((force || formatStatus is not null) && _settingsPath is not null) path = _settingsPath;
            else
            {
                if (force || statusSeq == _statusSeq)
                {
                    _statusSeq++;
                    _status.Text = fallbackStatusOnNoDaemon
                        ?? (reply is null
                            ? "no daemon is running, so there is nothing to read or write yet."
                            : (reply.Error ?? "no daemon is running, so there is nothing to read or write yet."));
                }
                return false;
            }

            JsonObject root;
            try { root = await SettingsStore.ReadAsync(path, lease.Token); }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                if (force || statusSeq == _statusSeq)
                {
                    _statusSeq++;
                    _status.Text = $"{path} could not be read: {ex.Message}. Saving is disabled until it parses — overwriting a file we cannot read would discard settings.";
                }
                _settingsPath = null;
                return false;
            }
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return false;

            _settingsPath = path;
            if (force) { _state.Discard(); _togglesTouched = false; _cleanupTouched = false; _voiceTouched = false; }
            _file = root;
            _state.Load(root);

            ApplyLoadedTogglesAndCleanup(root);

            if (c is null)
            {
                ApplyOfflineFallbackVoice(root);
                if (force || statusSeq == _statusSeq)
                {
                    _statusSeq++;
                    _status.Text = fallbackStatusOnNoDaemon ?? $"reverted from {_settingsPath} — no daemon is running.";
                }
                return false;
            }

            if (_voiceTouched) ApplyScope();
            else
            {
                await RefreshVoicePickerAsync(c.Voice, lease.Sequence, lease.Token);
                if (!_vm.Gate.IsCurrent(lease.Sequence)) return false;
            }

            ApplyWatermarks(c);
            if (force || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = formatStatus is not null
                    ? formatStatus(c)
                    : $"read from {_settingsPath}" + (c.DataDirWritable ? "" : " — this data directory is NOT writable, so a save will fail");
            }

            string threads = StatusFormat.FormatThreads(c.IntraOpThreads);
            _inForce.Text = $"In force now: {c.Provider}, {threads} ({c.ThreadsReason})."
                          + (c.Benchmark is { } b
                              ? $" Last measured {b.MeasuredUtc[..Math.Min(10, b.MeasuredUtc.Length)]}"
                                + (b.Applied ? "." : $" — not applied: {string.Join("; ", b.Staleness)}.")
                              : " This machine has never been measured.");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        finally { _vm.Gate.EndProtected(lease.Sequence); }
    }

    private void ApplyLoadedTogglesAndCleanup(JsonObject root)
    {
        if (!_togglesTouched)
        {
            _loading = true;
            try
            {
                _clipboardFallback.IsChecked = root.Bool("ClipboardFallback") ?? false;
                _autoCopy.IsChecked = root.Bool("AutoCopy") ?? false;
                _mprisEnabled.IsChecked = root.Bool(SettingsSchema.MprisEnabledKey) ?? true;
                _mprisShowTextSnippet.IsChecked = root.Bool(SettingsSchema.MprisShowTextSnippetKey) ?? false;
                _mprisShowTextSnippet.IsEnabled = _mprisEnabled.IsChecked == true;
                _earconsEnabled.IsChecked = root.Bool("EarconsEnabled") ?? false;
                _gpuOnBattery.IsChecked = root.Bool("GpuOnBattery") ?? false;
                _provider.SelectedItem = root.String("Provider") is { Length: > 0 } p && new[] { "auto", "cpu", "gpu" }.Contains(p) ? p : "auto";
            }
            finally { _loading = false; }
        }

        if (!_cleanupTouched)
        {
            _loading = true;
            try
            {
                var tc = root[SettingsSchema.TextCleanupKey] as JsonObject;
                _cleanupEnabled.IsChecked = tc?.Bool("Enabled") ?? true;
                _cleanupCodeBlocks.SelectedItem = tc?.String("CodeBlocks") is { Length: > 0 } cb && new[] { "label", "skip", "literal" }.Contains(cb) ? cb : "label";
                _cleanupUrls.SelectedItem = tc?.String("Urls") is { Length: > 0 } u && new[] { "label", "domain", "skip", "literal" }.Contains(u) ? u : "label";
                _cleanupEmails.SelectedItem = tc?.String("Emails") is { Length: > 0 } em && new[] { "label", "domain", "skip", "literal" }.Contains(em) ? em : "label";
                _cleanupHashes.SelectedItem = tc?.String("HashesAndPaths") is { Length: > 0 } hp && new[] { "short", "skip", "literal" }.Contains(hp) ? hp : "short";
                _cleanupMarkdown.IsChecked = tc?.Bool("Markdown") ?? true;
                _cleanupDividers.IsChecked = tc?.Bool("Dividers") ?? true;
                _cleanupEmojis.IsChecked = tc?.Bool("EmojisAndLigatures") ?? true;
                _cleanupTimestamps.IsChecked = tc?.Bool("TimestampsAndQuotes") ?? false;
                _cleanupCitations.IsChecked = tc?.Bool("Citations") ?? false;
                _cleanupIdentifiers.IsChecked = tc?.Bool("SplitIdentifiers") ?? false;
                _loadedUrlLabel = tc?.String("UrlLabel") ?? "URL link";
                _loadedEmailLabel = tc?.String("EmailLabel") ?? "email address";
                _loadedCodeLabel = tc?.String("CodeBlockLabel") ?? "code block";
                _cleanupUrlLabel.Text = _loadedUrlLabel;
                _cleanupEmailLabel.Text = _loadedEmailLabel;
                _cleanupCodeLabel.Text = _loadedCodeLabel;
                UpdateCleanupControlsEnabled();
            }
            finally { _loading = false; }
        }
    }

    private void ApplyOfflineFallbackVoice(JsonObject root)
    {
        if (_installedVoices.Count > 0 && !_voiceTouched)
        {
            string fallbackVoice = !string.IsNullOrWhiteSpace(root.String("VoiceId")) ? root.String("VoiceId")!
                : !string.IsNullOrWhiteSpace(root.String("DefaultVoice")) ? root.String("DefaultVoice")!
                : _at.Voice;
            if (!string.IsNullOrWhiteSpace(fallbackVoice)) ApplyVoicePicker(fallbackVoice);
            else ApplyScope();
        }
        else ApplyScope();
    }

    private void ApplyWatermarks(ConfigPayload c)
    {
        _fields["Language"].Watermark = c.Language;
        _fields["TotalStep"].Watermark = c.TotalStep.ToString(CultureInfo.InvariantCulture);
        _fields["MaxChunkChars"].Watermark = c.MaxChunkChars.ToString(CultureInfo.InvariantCulture);
        _fields["MinChunkChars"].Watermark = c.MinChunkChars.ToString(CultureInfo.InvariantCulture);
        _fields["InterChunkSilenceMs"].Watermark = c.InterChunkSilenceMs.ToString(CultureInfo.InvariantCulture);
        _fields["PitchSemitones"].Watermark = "0";
        _fields["RateClampCeiling"].Watermark = "1.05";
        _fields["CfgScale"].Watermark = "4.0";
        _fields["SynthesisSilenceSec"].Watermark = "0.3";
        _fields["OnnxInterOpThreads"].Watermark = "1";
        _fields["MaxResidentModelMb"].Watermark = Environment.Is64BitProcess ? "2560" : "750";
        _fields["IdleUnloadSeconds"].Watermark = "300";
        _fields["MaxOptCacheMb"].Watermark = "1536";
    }

    private async Task RefreshVoicePickerAsync(string inForce, long seq, CancellationToken token)
    {
        var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Voices }, token);
        if (!_vm.Gate.IsCurrent(seq)) return;
        if (reply?.Voices is { } payload) _vm.Store.UpdateVoices(payload);
        _installedVoices = reply?.Voices?.Installed.ToList() ?? [];
        if (_voiceTouched) { ApplyScope(); return; }
        ApplyVoicePicker(inForce);
    }

    private void ApplyVoicePicker(string inForce)
    {
        _at = _installedVoices.Count == 0
            ? new("", "", "", null)
            : VoicePicker.TryLocate(_installedVoices, inForce, out var located) && located is not null ? located : new("", "", "", null);
        _voiceTouched = false;
        _loading = true;
        try { Fill(_engine, VoicePicker.Engines(_installedVoices), _at.Engine); }
        finally { _loading = false; }
        RebuildLanguages();
    }

    private void RebuildLanguages()
    {
        string engine = Selected(_engine) ?? _at.Engine;
        var rows = VoicePicker.Languages(_installedVoices, engine);
        _loading = true;
        try { Fill(_voiceLanguage, rows, _at.Language); RowOf(_voiceLanguage).IsVisible = rows.Count > 0; }
        finally { _loading = false; }
        RebuildVoices();
    }

    private void RebuildVoices()
    {
        string engine = Selected(_engine) ?? _at.Engine;
        string language = Selected(_voiceLanguage) ?? _at.Language;
        var rows = VoicePicker.Voices(_installedVoices, engine, language);
        _loading = true;
        try { Fill(_voice, rows, _at.Voice); }
        finally { _loading = false; }
        RebuildSpeakers(); RebuildScopes(); ApplyEngineRules();
    }

    private void RebuildScopes()
    {
        var (engine, voiceKey) = ScopeNames();
        var rows = new List<PickerRow> { new(nameof(SettingsScopeKind.All), "All voices") };
        if (!string.IsNullOrWhiteSpace(engine) && !string.IsNullOrWhiteSpace(voiceKey))
        {
            string engineLabel = EngineCapabilities.ForOrNull(engine)?.DisplayName ?? engine;
            rows.Add(new(nameof(SettingsScopeKind.Engine), $"All {engineLabel} voices"));
            rows.Add(new(nameof(SettingsScopeKind.Voice), $"Only {ShortVoiceName(voiceKey)}"));
        }
        _loading = true;
        try { Fill(_scope, rows, Selected(_scope) ?? nameof(SettingsScopeKind.All)); }
        finally { _loading = false; }
        ApplyScope();
    }

    private string ShortVoiceName(string fallback)
    {
        if ((_voice.SelectedItem as PickerRow)?.Label is not { Length: > 0 } label) return fallback;
        int sep = label.IndexOf('·');
        return (sep > 0 ? label[..sep] : label).Trim();
    }

    private SettingsScopeKind ScopeKind() => Enum.TryParse(Selected(_scope), out SettingsScopeKind kind) ? kind : SettingsScopeKind.All;

    private (string Engine, string Voice) ScopeNames()
    {
        string engine = Selected(_engine) ?? _at.Engine;
        string voice = Selected(_voice) ?? _at.Voice;
        return string.IsNullOrWhiteSpace(voice) ? (engine, "") : (engine, SettingsScope.KeyFor(VoiceId.Parse(voice)));
    }

    private void ApplyScope()
    {
        if (_file is null) return;
        _resetConfirm.IsVisible = false;
        var (engine, voiceKey) = ScopeNames();
        var kind = ScopeKind();
        _state.Scoped(kind, engine, voiceKey);
        ShowFields();
        ApplyEngineRules();

        bool has = kind != SettingsScopeKind.All && !string.IsNullOrEmpty(engine)
            && (kind != SettingsScopeKind.Voice || !string.IsNullOrEmpty(voiceKey))
            && SettingsScope.Has(_file, kind, engine, voiceKey);
        _clearScope.IsVisible = kind != SettingsScopeKind.All;
        _clearScope.IsEnabled = has;

        if (_state.Touched)
        {
            _scopeNote.Text = "The boxes still show YOUR unsaved values, not this scope's. Save writes them here; Revert discards them and shows what is on disk.";
            return;
        }
        if (kind != SettingsScopeKind.All)
        {
            _scopeNote.Text = has
                ? "This scope has values of its own. Saving writes only what is set here."
                : "Nothing is set for this scope yet — what you see is inherited. Saving writes these values here, and they stop following the ones above.";
            return;
        }
        IReadOnlyList<string> shadowed = !string.IsNullOrEmpty(engine) && !string.IsNullOrEmpty(voiceKey)
            ? SettingsScope.Shadowed(_file, engine, voiceKey) : [];
        _scopeNote.Text = shadowed.Count == 0
            ? "The values every voice starts from."
            : $"The values every voice starts from — but {voiceKey} does not take all of them: "
              + $"{string.Join(", ", shadowed)} {(shadowed.Count == 1 ? "is" : "are")} set for that "
              + "voice or its engine, so changing them here will not change how it sounds. Pick that scope above to change them.";
    }

    private void ShowFields()
    {
        _loading = true;
        try
        {
            foreach (var (key, box) in _fields) box.Text = _state[key];
            _syncingPitch = true;
            try
            {
                _pitchSlider.Value = double.TryParse(_state["PitchSemitones"], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                    ? Math.Clamp(parsed, -6.0, 6.0) : 0.0;
            }
            finally { _syncingPitch = false; }
            _trimChunkEdges.IsChecked = _state["TrimChunkEdges"] switch { "false" => false, _ => true };
            _trimLeadingSilence.IsChecked = _state["TrimLeadingSilence"] switch { "true" => true, _ => false };
            string prec = _state["Precision"];
            _precision.SelectedItem = EngineCapabilities.IsValidPrecision(prec) ? prec.Trim().ToLowerInvariant() : EngineCapabilities.PrecisionAuto;
        }
        finally { _loading = false; }
    }

    private async Task ClearScopeAsync()
    {
        var lease = _vm.Gate.Begin(protect: true);
        _statusSeq++;
        if (_settingsPath is null) { _vm.Gate.EndProtected(lease.Sequence); return; }
        var (engine, voiceKey) = ScopeNames();
        var kind = ScopeKind();
        if (kind != SettingsScopeKind.All && (string.IsNullOrEmpty(engine) || (kind == SettingsScopeKind.Voice && string.IsNullOrEmpty(voiceKey))))
        {
            _vm.Gate.EndProtected(lease.Sequence);
            return;
        }
        try { await SettingsStore.UpdateAsync(_settingsPath, root => { SettingsScope.Clear(root, kind, engine, voiceKey); return true; }); }
        catch (Exception ex) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = $"could not write {_settingsPath}: {ex.Message}"; return; }

        _state.Discard();
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;
        }
        catch (OperationCanceledException) { return; }
        finally { _vm.Gate.EndProtected(lease.Sequence); }

        await RefreshCoreAsync(force: false, formatStatus: _ => "overrides cleared — this scope follows the ones above it again.", fallbackStatusOnNoDaemon: "overrides cleared — this scope follows the ones above it again.");
    }

    private async Task ResetAsync()
    {
        var lease = _vm.Gate.Begin(protect: true);
        _statusSeq++;
        _resetConfirm.IsVisible = false;
        if (_settingsPath is null) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = "nothing to reset."; return; }
        var (engine, voiceKey) = ScopeNames();
        var kind = ScopeKind();
        if (kind != SettingsScopeKind.All && (string.IsNullOrEmpty(engine) || (kind == SettingsScopeKind.Voice && string.IsNullOrEmpty(voiceKey))))
        {
            _vm.Gate.EndProtected(lease.Sequence);
            return;
        }
        IReadOnlyList<string> removed = [];
        try
        {
            await SettingsStore.UpdateAsync(_settingsPath, root =>
            {
                removed = SettingsReset.Apply(root, kind, engine, voiceKey);
                return removed.Count > 0;
            });
        }
        catch (Exception ex) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = $"could not write {_settingsPath}: {ex.Message}"; return; }

        if (removed.Count == 0) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = "nothing was set in this scope, so there was nothing to reset."; return; }
        _state.Discard();
        if (kind == SettingsScopeKind.All) { _togglesTouched = false; _cleanupTouched = false; }
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;
        }
        catch (OperationCanceledException) { return; }
        finally { _vm.Gate.EndProtected(lease.Sequence); }

        string msg = $"reset to defaults: {string.Join(", ", removed)}.";
        await RefreshCoreAsync(force: false, formatStatus: _ => msg, fallbackStatusOnNoDaemon: msg);
    }

    private void RebuildSpeakers()
    {
        var rows = VoicePicker.Speakers(_installedVoices, Selected(_voice) ?? "");
        _loading = true;
        try { Fill(_speaker, rows, _at.Speaker?.ToString() ?? "0"); RowOf(_speaker).IsVisible = rows.Count > 0; }
        finally { _loading = false; }
    }

    private string ChosenVoice()
    {
        string voice = Selected(_voice) ?? "";
        int? speaker = RowOf(_speaker).IsVisible && int.TryParse(Selected(_speaker), out int sid) ? sid : null;
        return VoicePicker.Compose(voice, speaker);
    }

    private static string? Selected(ComboBox box) => (box.SelectedItem as PickerRow)?.Value;

    private static void Fill(ComboBox box, IReadOnlyList<PickerRow> rows, string want)
    {
        box.ItemsSource = rows;
        box.SelectedItem = rows.FirstOrDefault(r => r.Value == want) ?? rows.FirstOrDefault();
    }

    private static Control RowOf(Control control) => control.Parent as Control ?? control;

    private void ApplyEngineRules()
    {
        if (ScopeKind() == SettingsScopeKind.All)
        {
            _fields["Language"].IsEnabled = true; _fields["TotalStep"].IsEnabled = true;
            _fields["RateClampCeiling"].IsEnabled = true; _fields["CfgScale"].IsEnabled = true; _precision.IsEnabled = true;
            _engineNote.Text = "\"All voices\" edits shared global defaults across engines. Choose an engine or voice scope above to see and edit only what that engine supports.";
            return;
        }
        string? selected = Selected(_voice);
        string engineKey = Selected(_engine)
            ?? (selected is not null && VoiceId.TryParse(selected, out var pv) && pv.Engine != VoiceEngine.Unspecified ? EngineCapabilities.KeyFor(pv.Engine) : _at.Engine);
        if (!EngineCapabilities.TryGet(engineKey, out var desc))
        {
            _fields["Language"].IsEnabled = true; _fields["TotalStep"].IsEnabled = true;
            _fields["RateClampCeiling"].IsEnabled = true; _fields["CfgScale"].IsEnabled = true; _precision.IsEnabled = true;
            _engineNote.Text = "";
            return;
        }
        _fields["Language"].IsEnabled = desc.SupportsPerUtteranceLanguage;
        _fields["TotalStep"].IsEnabled = desc.SupportsDiffusionSteps;
        _fields["RateClampCeiling"].IsEnabled = desc.SupportsRateClampCeiling;
        _fields["CfgScale"].IsEnabled = desc.SupportsCfgScale;
        _precision.IsEnabled = desc.SupportsPrecisionOverride;
        var entry = _installedVoices.FirstOrDefault(v => selected is not null && VoiceId.Parse(v.Id).WithSpeaker(null).ToString() == VoiceId.Parse(selected).WithSpeaker(null).ToString());
        _engineNote.Text = TuneViewModel.FormatEngineNote(desc, entry);
    }

    private async Task SaveAndTestAsync()
    {
        _test.IsEnabled = false;
        try
        {
            if (!await SaveAsync()) return;
            int statusSeq = _statusSeq;
            string? chosenVoice = ChosenVoice() is { Length: > 0 } v ? v : null;
            string lang = TuneViewModel.ResolveTestLanguage(_installedVoices, chosenVoice, _fields["Language"].Text ?? "", _fields["Language"].Watermark);
            var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Seek, Offset = 0, Voice = chosenVoice, Text = VoiceSampleText.ForLanguage(lang, tuneTest: true) });
            if (statusSeq != _statusSeq) return;
            if (reply is null) { _statusSeq++; _status.Text = "no daemon is running."; }
            else if (!reply.Ok) { _statusSeq++; _status.Text = reply.Error ?? "the daemon refused to speak."; }
        }
        finally { _test.IsEnabled = true; }
    }

    private async Task<bool> SaveAsync()
    {
        var lease = _vm.Gate.Begin(protect: true);
        _statusSeq++;
        if (_settingsPath is null) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = "nothing to save to."; return false; }

        bool voiceTouched = _voiceTouched;
        string chosenVoice = ChosenVoice();
        var (scopeEngine, scopeVoice) = ScopeNames();
        var kind = ScopeKind();
        var scopedValues = new Dictionary<string, JsonNode?>();
        var globalUpdates = new Dictionary<string, JsonNode?>();

        void Offer(string key, JsonNode? value, bool isEnabled)
        {
            if (!isEnabled) return;
            if (SettingsScope.IsScoped(key)) scopedValues[key] = value;
            else globalUpdates[key] = value;
        }

        string? langText = _fields["Language"].Text?.Trim() is { Length: > 0 } lt ? lt : null;
        Offer("Language", langText is null ? null : JsonValue.Create(langText), _fields["Language"].IsEnabled);
        if (_precision.IsEnabled)
        {
            string precVal = _state["Precision"];
            scopedValues["Precision"] = string.IsNullOrWhiteSpace(precVal) ? null : JsonValue.Create(precVal.Trim().ToLowerInvariant());
        }
        scopedValues["TrimChunkEdges"] = _state["TrimChunkEdges"] switch { "true" => JsonValue.Create(true), "false" => JsonValue.Create(false), _ => null };
        scopedValues["TrimLeadingSilence"] = _state["TrimLeadingSilence"] switch { "true" => JsonValue.Create(true), "false" => JsonValue.Create(false), _ => null };

        foreach (var (key, label, _) in TuneViewModel.NumberSpecs)
        {
            if (!_fields[key].IsEnabled) continue;
            string raw = _fields[key].Text?.Trim() ?? "";
            if (raw.Length == 0) { Offer(key, null, true); continue; }
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            {
                _vm.Gate.EndProtected(lease.Sequence); _status.Text = $"{label}: \"{raw}\" is not a number. Nothing was saved."; return false;
            }
            if (KnobRanges.Check(key, value) is { } problem)
            {
                _vm.Gate.EndProtected(lease.Sequence); _status.Text = $"{label}: {raw} {problem}. Nothing was saved."; return false;
            }
            bool fitsLong = value == Math.Floor(value) && value >= -9_007_199_254_740_992.0 && value <= 9_007_199_254_740_992.0;
            Offer(key, fitsLong ? JsonValue.Create((long)value) : JsonValue.Create(value), true);
        }

        bool togglesTouched = _togglesTouched, cleanupTouched = _cleanupTouched;
        bool clipFallback = _clipboardFallback.IsChecked == true, autoCopy = _autoCopy.IsChecked == true;
        bool mprisEn = _mprisEnabled.IsChecked == true, mprisSnip = _mprisShowTextSnippet.IsChecked == true;
        bool earconsEn = _earconsEnabled.IsChecked == true, gpuBat = _gpuOnBattery.IsChecked == true;
        string providerVal = (string)(_provider.SelectedItem ?? "auto");

        bool clEn = _cleanupEnabled.IsChecked == true;
        string clCode = (string)(_cleanupCodeBlocks.SelectedItem ?? "label"), clUrl = (string)(_cleanupUrls.SelectedItem ?? "label");
        string clEmail = (string)(_cleanupEmails.SelectedItem ?? "label"), clHash = (string)(_cleanupHashes.SelectedItem ?? "short");
        bool clMd = _cleanupMarkdown.IsChecked == true, clDiv = _cleanupDividers.IsChecked == true, clEmoji = _cleanupEmojis.IsChecked == true;
        bool clTs = _cleanupTimestamps.IsChecked == true, clCit = _cleanupCitations.IsChecked == true, clId = _cleanupIdentifiers.IsChecked == true;
        string urlLbl = _cleanupUrlLabel.Text?.Trim() is { Length: > 0 } ul ? ul : "URL link";
        string emailLbl = _cleanupEmailLabel.Text?.Trim() is { Length: > 0 } el ? el : "email address";
        string codeLbl = _cleanupCodeLabel.Text?.Trim() is { Length: > 0 } cl ? cl : "code block";

        try
        {
            await SettingsStore.UpdateAsync(_settingsPath, root =>
            {
                if (voiceTouched && !string.IsNullOrEmpty(chosenVoice)) root.SetVoice(chosenVoice);
                foreach (var (k, v) in globalUpdates) { if (v is null) root.Remove(k); else root.Set(k, v.DeepClone()); }
                var clonedScoped = scopedValues.ToDictionary(kv => kv.Key, kv => kv.Value?.DeepClone());
                SettingsScope.Save(root, kind, scopeEngine, scopeVoice, clonedScoped);
                if (togglesTouched)
                {
                    root.Set("ClipboardFallback", JsonValue.Create(clipFallback));
                    root.Set("AutoCopy", JsonValue.Create(autoCopy));
                    root.Set(SettingsSchema.MprisEnabledKey, JsonValue.Create(mprisEn));
                    root.Set(SettingsSchema.MprisShowTextSnippetKey, JsonValue.Create(mprisSnip));
                    root.Set("EarconsEnabled", JsonValue.Create(earconsEn));
                    root.Set("GpuOnBattery", JsonValue.Create(gpuBat));
                    root.Set("Provider", JsonValue.Create(providerVal));
                }
                if (cleanupTouched)
                {
                    var tcObj = root[SettingsSchema.TextCleanupKey] as JsonObject ?? new JsonObject();
                    tcObj["Enabled"] = JsonValue.Create(clEn); tcObj["CodeBlocks"] = JsonValue.Create(clCode);
                    tcObj["Urls"] = JsonValue.Create(clUrl); tcObj["Emails"] = JsonValue.Create(clEmail);
                    tcObj["HashesAndPaths"] = JsonValue.Create(clHash); tcObj["Markdown"] = JsonValue.Create(clMd);
                    tcObj["Dividers"] = JsonValue.Create(clDiv); tcObj["EmojisAndLigatures"] = JsonValue.Create(clEmoji);
                    tcObj["TimestampsAndQuotes"] = JsonValue.Create(clTs); tcObj["Citations"] = JsonValue.Create(clCit);
                    tcObj["SplitIdentifiers"] = JsonValue.Create(clId); tcObj["UrlLabel"] = JsonValue.Create(urlLbl);
                    tcObj["EmailLabel"] = JsonValue.Create(emailLbl); tcObj["CodeBlockLabel"] = JsonValue.Create(codeLbl);
                    root[SettingsSchema.TextCleanupKey] = tcObj;
                }
                return true;
            });
        }
        catch (Exception ex) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = $"could not write {_settingsPath}: {ex.Message}"; return false; }

        _state.Committed();
        _togglesTouched = false; _cleanupTouched = false; _voiceTouched = false;
        _status.Text = "saved — waiting for the daemon to pick it up…";

        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return false;
        }
        catch (OperationCanceledException) { return false; }
        finally { _vm.Gate.EndProtected(lease.Sequence); }

        long beforeSeq = _vm.Gate.CurrentSequence;
        await RefreshCoreAsync(
            force: false,
            formatStatus: after =>
            {
                string stepsPart = TuneViewModel.ResolveEngineDescriptor(_installedVoices, after.Voice)?.SupportsDiffusionSteps == true ? $"{after.TotalStep} steps, " : "";
                return $"saved. In force now: voice {after.Voice}/{after.Language}, {stepsPart}chunks {after.MinChunkChars}–{after.MaxChunkChars}, {after.InterChunkSilenceMs} ms between them."
                       + (after.Notes.Count > 0 ? " " + string.Join(" ", after.Notes) : "");
            },
            fallbackStatusOnNoDaemon: "saved.");
        return _vm.Gate.CurrentSequence == beforeSeq + 1;
    }

    internal event Action? BenchmarkCompleted;
    internal Task RunBenchmarkAsync() => BenchmarkAsync(force: false);

    private async Task BenchmarkAsync(bool force)
    {
        if (_benchmarking) return;
        _benchmarking = true;
        if (_measureAnyway is { } stale) { _benchmarkRow.Children.Remove(stale); _measureAnyway = null; }

        _benchmark.IsEnabled = false;
        _benchmarkStatus.Text = force
            ? "measuring anyway…"
            : "measuring… this takes about a minute, and the daemon cannot speak while it runs.";

        void OnCoordChanged()
        {
            if (_benchmarking && _vm.Measurements.IsRunning && !string.IsNullOrWhiteSpace(_vm.Measurements.StatusHeadline))
                _benchmarkStatus.Text = _vm.Measurements.StatusHeadline;
        }

        _vm.Measurements.StateChanged += OnCoordChanged;
        try
        {
            var (reply, cancelled, alreadyRunning) = await _vm.Measurements.RunSingleAsync(voiceId: null, force: force);
            if (alreadyRunning) return;

            if (cancelled) { _benchmarkStatus.Text = "benchmark cancelled"; return; }
            if (reply is null) { _benchmarkStatus.Text = "no daemon answered, so nothing was measured."; return; }
            if (!reply.Ok)
            {
                _benchmarkStatus.Text = reply.Error ?? "the benchmark failed without saying why.";
                if (!force && (reply.Error?.Contains("busy") ?? false))
                {
                    _benchmarkStatus.Text += " A result measured now is worth less; measure anyway?";
                    var anyway = new Button { Content = "Measure anyway", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 2) };
                    _measureAnyway = anyway;
                    anyway.Click += async (_, _) =>
                    {
                        _benchmarkRow.Children.Remove(anyway);
                        _measureAnyway = null;
                        await BenchmarkAsync(force: true);
                    };
                    _benchmarkRow.Children.Add(anyway);
                }
                return;
            }
            if (reply.Benchmark is not { } result) { _benchmarkStatus.Text = "the daemon ended the sweep without a result."; return; }

            string picked = StatusFormat.FormatThreads(result.Profile.Threads);
            _benchmarkStatus.Text = $"measured: {result.Profile.Provider}, {picked}"
                + (result.Profile.Winner is { } w ? $" — RTF {w.Rtf:F3}, {w.AvgCores:F1} cores busy" : "")
                + (result.Saved ? $". Saved to {result.Path}." : ". NOT saved — this install is read-only.")
                + (result.Notes.Count > 0 ? " " + string.Join(" ", result.Notes) : "");

            await RefreshAsync();
            BenchmarkCompleted?.Invoke();
        }
        catch (Exception ex) { _benchmarkStatus.Text = $"the sweep could not be run: {ex.Message}"; }
        finally
        {
            _vm.Measurements.StateChanged -= OnCoordChanged;
            _benchmarking = false;
            _benchmark.IsEnabled = true;
        }
    }
}
