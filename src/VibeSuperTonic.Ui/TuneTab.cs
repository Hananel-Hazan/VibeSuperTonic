using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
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

    private readonly ComboBox _precision = TuneSections.ComboWithEllipsis(120, EngineCapabilities.ValidPrecisions, 0);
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
    private readonly ComboBox _cleanupCodeBlocks = TuneSections.ComboWithEllipsis(120, new[] { "label", "skip", "literal" });
    private readonly ComboBox _cleanupUrls = TuneSections.ComboWithEllipsis(120, new[] { "label", "domain", "skip", "literal" });
    private readonly ComboBox _cleanupEmails = TuneSections.ComboWithEllipsis(120, new[] { "label", "domain", "skip", "literal" });
    private readonly ComboBox _cleanupHashes = TuneSections.ComboWithEllipsis(120, new[] { "short", "skip", "literal" });
    private readonly CheckBox _cleanupMarkdown = Controls.Ui.CheckBox("Strip Markdown formatting and keep link labels");
    private readonly CheckBox _cleanupDividers = Controls.Ui.CheckBox("Skip decorative dividers (====, ----) and table borders");
    private readonly CheckBox _cleanupEmojis = Controls.Ui.CheckBox("Strip emojis and expand PDF ligatures (fi/fl)");
    private readonly CheckBox _cleanupTimestamps = Controls.Ui.CheckBox("Skip chat/log timestamps and quoted email threads");
    private readonly CheckBox _cleanupCitations = Controls.Ui.CheckBox("Skip Wikipedia/academic citations ([1], (Smith et al., 2021))");
    private readonly CheckBox _cleanupIdentifiers = Controls.Ui.CheckBox("Split camelCase and snake_case code identifiers");
    private readonly TextBox _cleanupUrlLabel = new() { MinWidth = 140, MaxWidth = 220 };
    private readonly TextBox _cleanupEmailLabel = new() { MinWidth = 140, MaxWidth = 220 };
    private readonly TextBox _cleanupCodeLabel = new() { MinWidth = 140, MaxWidth = 220 };
    private readonly ComboBox _provider = TuneSections.ComboWithEllipsis(120, new[] { "auto", "cpu", "gpu" });
    private readonly CheckBox _gpuOnBattery = Controls.Ui.CheckBox("Keep using the GPU on battery");

    private readonly ComboBox _voice = TuneSections.PickerCombo(200, 340);
    private readonly ComboBox _engine = TuneSections.PickerCombo(150, 240);
    private readonly ComboBox _voiceLanguage = TuneSections.PickerCombo(180, 280);
    private readonly ComboBox _speaker = TuneSections.PickerCombo(180, 280);
    private readonly TextBlock _engineNote = Controls.Ui.Label("");
    private readonly ComboBox _scope = TuneSections.PickerCombo(200, 340);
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
    private readonly TuneLayoutControls _layout;

    public TuneTab(DaemonClient client)
    {
        _client = client;
        _vm = new TuneViewModel(client);
        _dashboard = new MeasurementDashboardPanel(client);

        var language = WireControlEvents();
        var numberRows = new Dictionary<string, Control>();
        foreach (var (key, label, hint) in TuneViewModel.NumberSpecs)
        {
            var box = TuneSections.CreateNumberBox(
                key, label, _fields, _pitchSlider, _state,
                () => _loading, () => _syncingPitch, v => _syncingPitch = v);
            numberRows[key] = key == "PitchSemitones"
                ? Controls.Ui.FormRow(label, box, hint, _pitchSlider)
                : Controls.Ui.FormRow(label, box, hint);
        }

        var save = new Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += async (_, _) => await SaveAsync();
        var revert = new Button { Content = "Revert", HorizontalAlignment = HorizontalAlignment.Left };
        revert.Click += async (_, _) => await RefreshAsync(force: true);

        _layout = new TuneLayoutControls(
            _scope, _clearScope, _scopeNote, _engine, _voiceLanguage, _voice, _speaker, language,
            _engineNote, _test, _stop, _pitchSlider, _precision, _trimChunkEdges, _trimLeadingSilence,
            _provider, _gpuOnBattery, _autoCopy, _clipboardFallback, _mprisEnabled, _mprisShowTextSnippet,
            _earconsEnabled, _cleanupEnabled, _cleanupCodeBlocks, _cleanupUrls, _cleanupEmails, _cleanupHashes,
            _cleanupUrlLabel, _cleanupEmailLabel, _cleanupCodeLabel, _cleanupMarkdown, _cleanupDividers,
            _cleanupEmojis, _cleanupTimestamps, _cleanupCitations, _cleanupIdentifiers,
            save, revert, _reset, _resetConfirm, _resetQuestion, _resetYes, _resetNo,
            _status, _inForce, _benchmark, _benchmarkRow, _benchmarkStatus, _dashboard);

        TuneSections.SetAutomationNames(_layout);
        TuneSections.WireToggleAndCleanupEvents(
            _layout, () => _loading,
            () => _togglesTouched = true, () => _cleanupTouched = true, UpdateCleanupControlsEnabled,
            () => _loadedUrlLabel, () => _loadedEmailLabel, () => _loadedCodeLabel);
        Content = TuneSections.BuildContent(_layout, numberRows);
        AttachedToVisualTree += async (_, _) => await RefreshAsync();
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

        _precision.SelectionChanged += (_, _) => { if (!_loading && _precision.SelectedItem is string p && p != _state["Precision"]) _state.Typed("Precision", p); };
        _trimChunkEdges.IsCheckedChanged += (_, _) => { if (!_loading) _state.Typed("TrimChunkEdges", _trimChunkEdges.IsChecked == true ? "true" : "false"); };
        _trimLeadingSilence.IsCheckedChanged += (_, _) => { if (!_loading) _state.Typed("TrimLeadingSilence", _trimLeadingSilence.IsChecked == true ? "true" : "false"); };
        _pitchSlider.ValueChanged += (_, _) =>
        {
            if (!_loading && !_syncingPitch)
                TuneCleanupHelper.HandlePitchSliderChanged(_pitchSlider, _fields, _state, v => _syncingPitch = v);
        };

        _clearScope.Click += async (_, _) => await ClearScopeAsync();
        _test.Click += async (_, _) => await SaveAndTestAsync();
        _stop.Click += async (_, _) => await _client.SendAsync(new Request { Verb = RequestVerb.Stop });
        _reset.Click += (_, _) =>
        {
            var (engine, voiceKey) = ScopeNames();
            string engineLabel = EngineCapabilities.TryGet(engine, out var engineDesc) ? engineDesc.DisplayName : engine;
            _resetQuestion.Text = SettingsReset.Describe(ScopeKind(), engineLabel, TuneCleanupHelper.ShortVoiceName(_voice, voiceKey));
            _resetConfirm.IsVisible = true;
        };
        _resetNo.Click += (_, _) => _resetConfirm.IsVisible = false;
        _resetYes.Click += async (_, _) => await ResetAsync();
        _benchmark.Click += async (_, _) => await BenchmarkAsync(force: false);
        return language;
    }

    private void UpdateCleanupControlsEnabled() => TuneCleanupHelper.UpdateCleanupControlsEnabled(
        _cleanupEnabled.IsChecked == true,
        _cleanupCodeBlocks, _cleanupUrls, _cleanupEmails, _cleanupHashes,
        _cleanupMarkdown, _cleanupDividers, _cleanupEmojis, _cleanupTimestamps,
        _cleanupCitations, _cleanupIdentifiers, _cleanupUrlLabel, _cleanupEmailLabel, _cleanupCodeLabel);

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
                if (_installedVoices.Count > 0 && !_voiceTouched)
                {
                    string fb = TuneCleanupHelper.ResolveOfflineFallbackVoice(root, _at.Voice);
                    if (!string.IsNullOrWhiteSpace(fb)) ApplyVoicePicker(fb);
                    else ApplyScope();
                }
                else ApplyScope();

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

            TuneCleanupHelper.ApplyWatermarks(_fields, c);
            if (force || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = formatStatus is not null
                    ? formatStatus(c)
                    : $"read from {_settingsPath}" + (c.DataDirWritable ? "" : " — this data directory is NOT writable, so a save will fail");
            }
            _inForce.Text = TuneCleanupHelper.FormatInForceLine(c);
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
                TuneCleanupHelper.ApplyToggles(
                    root, _clipboardFallback, _autoCopy, _mprisEnabled,
                    _mprisShowTextSnippet, _earconsEnabled, _gpuOnBattery, _provider);
            }
            finally { _loading = false; }
        }
        if (!_cleanupTouched)
        {
            _loading = true;
            try
            {
                (_loadedUrlLabel, _loadedEmailLabel, _loadedCodeLabel) = TuneCleanupHelper.ApplyTextCleanup(
                    root, _cleanupEnabled, _cleanupCodeBlocks, _cleanupUrls, _cleanupEmails, _cleanupHashes,
                    _cleanupUrlLabel, _cleanupEmailLabel, _cleanupCodeLabel,
                    _cleanupMarkdown, _cleanupDividers, _cleanupEmojis, _cleanupTimestamps, _cleanupCitations, _cleanupIdentifiers);
                UpdateCleanupControlsEnabled();
            }
            finally { _loading = false; }
        }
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
        try { TuneCleanupHelper.Fill(_engine, VoicePicker.Engines(_installedVoices), _at.Engine); }
        finally { _loading = false; }
        RebuildLanguages();
    }

    private void RebuildLanguages()
    {
        string engine = TuneCleanupHelper.Selected(_engine) ?? _at.Engine;
        var rows = VoicePicker.Languages(_installedVoices, engine);
        _loading = true;
        try { TuneCleanupHelper.Fill(_voiceLanguage, rows, _at.Language); TuneCleanupHelper.RowOf(_voiceLanguage).IsVisible = rows.Count > 0; }
        finally { _loading = false; }
        RebuildVoices();
    }

    private void RebuildVoices()
    {
        string engine = TuneCleanupHelper.Selected(_engine) ?? _at.Engine;
        string language = TuneCleanupHelper.Selected(_voiceLanguage) ?? _at.Language;
        var rows = VoicePicker.Voices(_installedVoices, engine, language);
        _loading = true;
        try { TuneCleanupHelper.Fill(_voice, rows, _at.Voice); }
        finally { _loading = false; }
        RebuildSpeakers(); RebuildScopes(); ApplyEngineRules();
    }

    private void RebuildScopes()
    {
        var (engine, voiceKey) = ScopeNames();
        var rows = TuneCleanupHelper.BuildScopeRows(engine, voiceKey, TuneCleanupHelper.ShortVoiceName(_voice, voiceKey));
        _loading = true;
        try { TuneCleanupHelper.Fill(_scope, rows, TuneCleanupHelper.Selected(_scope) ?? nameof(SettingsScopeKind.All)); }
        finally { _loading = false; }
        ApplyScope();
    }

    private SettingsScopeKind ScopeKind() => Enum.TryParse(TuneCleanupHelper.Selected(_scope), out SettingsScopeKind kind) ? kind : SettingsScopeKind.All;
    private (string Engine, string Voice) ScopeNames() => TuneCleanupHelper.ScopeNames(_engine, _voice, _at);

    private void ApplyScope()
    {
        if (_file is null) return;
        _resetConfirm.IsVisible = false;
        var (engine, voiceKey) = ScopeNames();
        var kind = ScopeKind();
        _state.Scoped(kind, engine, voiceKey);
        _loading = true;
        try { TuneCleanupHelper.ShowFields(_state, _fields, _pitchSlider, _trimChunkEdges, _trimLeadingSilence, _precision, v => _syncingPitch = v); }
        finally { _loading = false; }
        ApplyEngineRules();

        bool has = kind != SettingsScopeKind.All && !string.IsNullOrEmpty(engine)
            && (kind != SettingsScopeKind.Voice || !string.IsNullOrEmpty(voiceKey))
            && SettingsScope.Has(_file, kind, engine, voiceKey);
        _clearScope.IsVisible = kind != SettingsScopeKind.All;
        _clearScope.IsEnabled = has;
        _scopeNote.Text = TuneCleanupHelper.FormatScopeNote(kind, engine, voiceKey, _state.Touched, has, _file);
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
        var rows = VoicePicker.Speakers(_installedVoices, TuneCleanupHelper.Selected(_voice) ?? "");
        _loading = true;
        try { TuneCleanupHelper.Fill(_speaker, rows, _at.Speaker?.ToString() ?? "0"); TuneCleanupHelper.RowOf(_speaker).IsVisible = rows.Count > 0; }
        finally { _loading = false; }
    }

    private void ApplyEngineRules() => TuneCleanupHelper.ApplyEngineRules(
        ScopeKind(), TuneCleanupHelper.Selected(_engine), TuneCleanupHelper.Selected(_voice), _at, _installedVoices, _fields, _precision, _engineNote);

    private async Task SaveAndTestAsync()
    {
        _test.IsEnabled = false;
        try
        {
            if (!await SaveAsync()) return;
            int statusSeq = _statusSeq;
            string? chosenVoice = TuneCleanupHelper.ChosenVoice(_voice, _speaker) is { Length: > 0 } v ? v : null;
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

        var (scopeEngine, scopeVoice) = ScopeNames();
        if (!TuneCleanupHelper.TryBuildSaveSnapshot(
                _layout, _fields, _state, _voiceTouched, TuneCleanupHelper.ChosenVoice(_voice, _speaker),
                ScopeKind(), scopeEngine, scopeVoice, _togglesTouched, _cleanupTouched,
                out var snapshot, out string? error))
        {
            _vm.Gate.EndProtected(lease.Sequence);
            _status.Text = error;
            return false;
        }

        try { await SettingsStore.UpdateAsync(_settingsPath, root => { TuneCleanupHelper.ApplySaveSnapshot(root, snapshot!); return true; }); }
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
            formatStatus: after => TuneCleanupHelper.FormatSavedStatus(_installedVoices, after),
            fallbackStatusOnNoDaemon: "saved.");
        return _vm.Gate.CurrentSequence == beforeSeq + 1;
    }

    internal TuneLayoutControls LayoutForTest => _layout;
    internal Dictionary<string, TextBox> FieldsForTest => _fields;
    internal ScopedFields StateForTest => _state;
    internal bool TogglesTouchedForTest => _togglesTouched;
    internal bool VoiceTouchedForTest => _voiceTouched;
    internal bool IsLoadingForTest => _loading;
    internal void NotifyBenchmarkCompletedForTest() => BenchmarkCompleted?.Invoke();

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
                    anyway.Click += async (_, _) => { _benchmarkRow.Children.Remove(anyway); _measureAnyway = null; await BenchmarkAsync(force: true); };
                    _benchmarkRow.Children.Add(anyway);
                }
                return;
            }
            if (reply.Benchmark is not { } result) { _benchmarkStatus.Text = "the daemon ended the sweep without a result."; return; }

            _benchmarkStatus.Text = TuneCleanupHelper.FormatBenchmarkResult(result);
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
