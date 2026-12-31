using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;
using VibeSuperTonic.Ui.Views.Voices;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Installed and catalog voices manager with virtualized catalog list, 150 ms debounced
/// search, live measurement badges, BlueTTS cloning, and multilingual script routing.
/// </summary>
public sealed class VoicesTab : UserControl
{
    private const int SearchDebounceMs = 150;

    private readonly DaemonClient _client;
    private readonly VoicesViewModel _vm;

    private readonly StackPanel _installed = new() { Spacing = 4 };
    private readonly ItemsControl _availableList;
    private readonly TextBlock _availableEmptyLabel = Controls.Ui.Label("nothing matches that filter.");
    private readonly TextBlock _status = Controls.Ui.Label("");
    private readonly TextBlock _notes = Controls.Ui.Body();
    private readonly TextBox _search = new() { MinWidth = 180, MaxWidth = 260, Watermark = "search" };

    private readonly ComboBox _engineFilter = VoiceRowFactory.StringCombo(140, ["all engines"], 0);
    private readonly ComboBox _language = VoiceRowFactory.StringCombo(170, ["all languages"], 0);
    private readonly ComboBox _quality = VoiceRowFactory.StringCombo(120, ["any tier", "high", "medium", "low", "x_low"], 0);

    private readonly CheckBox _autoDetectLanguage = Controls.Ui.CheckBox("Automatically switch voice by script when text mixes languages");
    private readonly ComboBox _cyrlLanguage = new() { MinWidth = 180, MaxWidth = 240 };
    private readonly ComboBox _haniLanguage = new() { MinWidth = 150, MaxWidth = 200 };
    private readonly ComboBox _mapLanguage = new() { MinWidth = 180, MaxWidth = 240 };
    private readonly ComboBox _mapVoice = new() { MinWidth = 200, MaxWidth = 300 };
    private readonly StackPanel _languageMappings = new() { Spacing = 4 };
    private readonly WrapPanel _blueTtsActions = new() { Orientation = Orientation.Horizontal, IsVisible = false };
    private readonly Button _installBlueTtsHebrew = new() { Content = "Install BlueTTS Hebrew (RenikudPlus, 297 MB)" };
    private readonly Button _cloneBlueTtsVoice = new() { Content = "Clone Voice (BlueTTS)…" };
    private readonly TextBlock _blueTtsPackStatus = Controls.Ui.Label("");

    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly VoiceDownloadTracker _tracker = new();
    private VoicesPayload? _payload;
    private string? _settingsPath;
    private (string VoiceId, Button Install, ProgressBar Bar, TextBlock Text)? _activeRow;
    private int _statusSeq;
    private int _installSeq;
    private bool _loading;
    private bool _removing;
    private readonly LanguageRoutingPanel _languageRouting;

    internal Func<VoiceEntry, Task<bool>>? ConfirmLicenceForTest { get; set; }
    internal Func<bool, Task<(string Name, string WavPath, bool AcceptLicence)?>>? PromptCloneForTest { get; set; }
    internal VoiceDownloadTracker TrackerForTest => _tracker;
    internal StackPanel InstalledPanelForTest => _installed;
    internal ItemsControl AvailableListForTest => _availableList;
    internal StackPanel LanguageMappingsPanelForTest => _languageMappings;
    internal WrapPanel BlueTtsActionsForTest => _blueTtsActions;
    internal TextBlock StatusLabelForTest => _status;
    internal TextBox SearchBoxForTest => _search;
    internal ComboBox EngineFilterForTest => _engineFilter;
    internal ComboBox LanguageFilterForTest => _language;
    internal ComboBox QualityFilterForTest => _quality;
    internal CheckBox AutoDetectLanguageForTest => _autoDetectLanguage;
    internal ComboBox CyrlLanguageForTest => _cyrlLanguage;
    internal ComboBox MapLanguageForTest => _mapLanguage;
    internal ComboBox MapVoiceForTest => _mapVoice;
    internal Button InstallBlueTtsHebrewButtonForTest => _installBlueTtsHebrew;
    internal Button CloneBlueTtsVoiceButtonForTest => _cloneBlueTtsVoice;
    internal TextBlock BlueTtsPackStatusForTest => _blueTtsPackStatus;

    public VoicesTab(DaemonClient client)
    {
        _client = client;
        _vm = new VoicesViewModel(client);

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SearchDebounceMs) };
        _searchDebounceTimer.Tick += (_, _) => { _searchDebounceTimer.Stop(); RenderAvailable(); };

        _availableEmptyLabel.IsVisible = false;
        _availableList = VoiceRowFactory.CreateAvailableList(
            _tracker, (id, btn, bar, txt) => _activeRow = (id, btn, bar, txt), InstallAsync);

        AutomationProperties.SetName(_search, "Search voices");
        AutomationProperties.SetName(_engineFilter, "Filter by engine");
        AutomationProperties.SetName(_language, "Filter by language");
        AutomationProperties.SetName(_quality, "Filter by quality");
        AutomationProperties.SetName(_installBlueTtsHebrew, "Install BlueTTS Hebrew pack");
        AutomationProperties.SetName(_cloneBlueTtsVoice, "Clone local WAV voice for BlueTTS");
        AutomationProperties.SetName(_status, "Voices status");
        AutomationProperties.SetName(_blueTtsPackStatus, "BlueTTS pack status");

        _installBlueTtsHebrew.Click += async (_, _) => await InstallBlueTtsHebrewAsync();
        _cloneBlueTtsVoice.Click += async (_, _) => await CloneBlueTtsVoiceAsync();
        _installBlueTtsHebrew.Margin = new Thickness(0, 0, 8, 4);
        _cloneBlueTtsVoice.Margin = new Thickness(0, 0, 8, 4);
        _blueTtsPackStatus.Margin = new Thickness(0, 4, 0, 4);
        _blueTtsActions.Children.Add(_installBlueTtsHebrew);
        _blueTtsActions.Children.Add(_cloneBlueTtsVoice);
        _blueTtsActions.Children.Add(_blueTtsPackStatus);

        _languageRouting = new LanguageRoutingPanel(
            client, _autoDetectLanguage, _cyrlLanguage, _haniLanguage,
            _mapLanguage, _mapVoice, _languageMappings,
            SaveLanguageRoutingControlsAsync, AssignLanguageVoiceAsync);

        _autoDetectLanguage.IsCheckedChanged += async (_, _) => { if (!_loading) await SaveLanguageRoutingControlsAsync(); };
        _cyrlLanguage.SelectionChanged += async (_, _) => { if (!_loading) await SaveLanguageRoutingControlsAsync(); };
        _haniLanguage.SelectionChanged += async (_, _) => { if (!_loading) await SaveLanguageRoutingControlsAsync(); };

        var refresh = new Button { Content = "Refresh" };
        refresh.Click += async (_, _) => await RefreshAsync(null, force: true);

        _search.TextChanged += (_, _) => { if (!_loading) { _searchDebounceTimer.Stop(); _searchDebounceTimer.Start(); } };
        _engineFilter.SelectionChanged += (_, _) => { if (!_loading) { UpdateAvailableFilterChoices(); Render(); } };
        _language.SelectionChanged += (_, _) => { if (!_loading) RenderAvailable(); };
        _quality.SelectionChanged += (_, _) => { if (!_loading) RenderAvailable(); };

        Content = VoiceRowFactory.BuildPageContent(
            refresh, _status, _installed, _blueTtsActions, _languageRouting,
            _search, _engineFilter, _language, _quality, _availableList, _availableEmptyLabel, _notes);

        AttachedToVisualTree += async (_, _) =>
        {
            _vm.Measurements.StateChanged -= OnMeasurementStateChanged;
            _vm.Measurements.StateChanged += OnMeasurementStateChanged;
            await RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _vm.Measurements.StateChanged -= OnMeasurementStateChanged;
            _searchDebounceTimer.Stop();
        };
    }

    internal void FlushSearchDebounceForTest()
    {
        _searchDebounceTimer.Stop();
        RenderAvailable();
    }

    private void OnMeasurementStateChanged()
    {
        if (_payload is not null) RenderInstalled();
    }

    public Task RefreshAsync() => RefreshAsync(null, force: false);

    private async Task RefreshAsync(string? statusOverride = null, bool force = false)
    {
        bool protect = force || statusOverride is not null;
        if (!_vm.Gate.TryBegin(force, out var lease, protect: protect))
            return;

        int statusSeq = ++_statusSeq;
        try
        {
            var voicesTask = _client.SendAsync(new Request { Verb = RequestVerb.Voices }, lease.Token);
            var configTask = _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            await Task.WhenAll(voicesTask, configTask);
            var reply = voicesTask.Result;
            var config = configTask.Result;
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;

            if (reply?.Voices is not { } payload)
            {
                if (statusOverride is not null || statusSeq == _statusSeq)
                {
                    _statusSeq++;
                    _status.Text = statusOverride ?? "no daemon is running — the next hotkey press starts one.";
                }
                _payload = null;
                _activeRow = null;
                _installed.Children.Clear();
                _availableList.ItemsSource = Array.Empty<AvailableListItem>();
                _availableEmptyLabel.IsVisible = false;
                _languageMappings.Children.Clear();
                _blueTtsActions.IsVisible = false;
                return;
            }

            _payload = payload;
            _vm.Store.UpdateVoices(payload);
            _settingsPath = config?.Config is { } cfg ? Path.Combine(cfg.DataDir, "settings.json") : null;
            if (config?.Config is { } cfgUpdate) _vm.Store.UpdateConfig(cfgUpdate);

            await LoadLanguageRoutingFromSettingsAsync();
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;

            var engines = payload.Installed.Concat(payload.Available)
                .Select(v => v.Engine)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(VoicesViewModel.EngineOrder)
                .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();
            engines.Insert(0, "all engines");

            _loading = true;
            try
            {
                string? chosenEngine = _engineFilter.SelectedItem as string;
                _engineFilter.ItemsSource = engines;
                _engineFilter.SelectedItem = chosenEngine is not null && engines.Contains(chosenEngine) ? chosenEngine : engines[0];
                UpdateAvailableFilterChoices();
            }
            finally { _loading = false; }

            if (statusOverride is not null || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = statusOverride
                    ?? $"{payload.Installed.Count} installed, {payload.Available.Count} available" +
                       (payload.CatalogRevision is { } rev ? $" (catalog pinned to {rev})" : "");
            }

            Render();
        }
        catch (OperationCanceledException) { }
        finally { _vm.Gate.EndProtected(lease.Sequence); }
    }

    private void UpdateAvailableFilterChoices()
    {
        if (_payload is not { } payload) return;
        bool wasLoading = _loading;
        _loading = true;
        try { VoiceRowFactory.UpdateAvailableFilterChoices(payload, _engineFilter, _language, _quality); }
        finally { _loading = wasLoading; }
    }

    private void Render()
    {
        RenderInstalled();
        RenderAvailable();
    }

    private void RenderInstalled()
    {
        _installed.Children.Clear();
        if (_payload is not { } payload)
        {
            _notes.Text = "";
            return;
        }

        string selectedEngine = _engineFilter.SelectedItem as string ?? "all engines";
        _notes.Text = VoiceRowFactory.RenderInstalledRows(
            _installed, payload, selectedEngine, _vm.Measurements, UseAsync, SampleAsync, RemoveAsync);
        BlueTtsCloneDialog.UpdateActionStrip(
            payload, _tracker, _blueTtsActions, _installBlueTtsHebrew, _cloneBlueTtsVoice, _blueTtsPackStatus);
    }

    private void RenderAvailable()
    {
        _activeRow = null;
        if (_payload is not { } payload)
        {
            _availableList.ItemsSource = Array.Empty<AvailableListItem>();
            _availableEmptyLabel.IsVisible = false;
            return;
        }

        string search = _search.Text?.Trim() ?? "";
        string engineFilter = _engineFilter.SelectedItem as string ?? "all engines";
        string language = _language.SelectedItem as string ?? "all languages";
        string quality = _quality.SelectedItem as string ?? "any tier";

        var items = VoicesViewModel.BuildAvailableItems(payload, search, engineFilter, language, quality);
        _availableList.ItemsSource = items;
        _availableEmptyLabel.IsVisible = items.Count == 0 && payload.Available.Count > 0;
    }

    private async Task LoadLanguageRoutingFromSettingsAsync()
    {
        JsonObject root = new();
        if (_settingsPath is { } path)
        {
            try { root = await SettingsStore.ReadAsync(path); }
            catch { root = new JsonObject(); }
        }

        _languageRouting.ApplyLoadedSettings(
            _payload, root, () => _loading, val => _loading = val, ClearLanguageVoiceAsync);
    }

    private async Task SaveLanguageRoutingControlsAsync()
    {
        if (_settingsPath is not { } path)
        {
            _statusSeq++;
            _status.Text = "cannot write settings — no daemon answered `config`.";
            return;
        }

        string? error = await LanguageRoutingPanel.SaveRoutingAsync(
            path,
            _autoDetectLanguage.IsChecked == true,
            (_cyrlLanguage.SelectedItem as PickerRow)?.Value ?? "",
            (_haniLanguage.SelectedItem as PickerRow)?.Value ?? "");
        if (error is not null) { _statusSeq++; _status.Text = error; return; }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        await LoadLanguageRoutingFromSettingsAsync();
    }

    private async Task AssignLanguageVoiceAsync()
    {
        if (_settingsPath is not { } path)
        {
            _statusSeq++;
            _status.Text = "cannot write settings — no daemon answered `config`.";
            return;
        }

        string lang = (_mapLanguage.SelectedItem as PickerRow)?.Value ?? "";
        string voice = (_mapVoice.SelectedItem as PickerRow)?.Value ?? "";
        if (lang.Length == 0 || voice.Length == 0) return;

        string? error = await LanguageRoutingPanel.AssignLanguageVoiceAsync(path, lang, voice);
        if (error is not null) { _statusSeq++; _status.Text = error; return; }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        await LoadLanguageRoutingFromSettingsAsync();
        _statusSeq++;
        _status.Text = $"mapped {lang} to {voice}.";
    }

    private async Task ClearLanguageVoiceAsync(string langKey)
    {
        if (_settingsPath is not { } path) return;
        string? error = await LanguageRoutingPanel.ClearLanguageVoiceAsync(path, langKey);
        if (error is not null) { _statusSeq++; _status.Text = error; return; }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        await LoadLanguageRoutingFromSettingsAsync();
        _statusSeq++;
        _status.Text = $"cleared voice mapping for {langKey}.";
    }

    private async Task UseAsync(string qualifiedId)
    {
        if (_settingsPath is not { } path)
        {
            _statusSeq++;
            _status.Text = "cannot write settings — no daemon answered `config`.";
            return;
        }

        try { await SettingsStore.UpdateAsync(path, root => { root.SetVoice(qualifiedId); return true; }); }
        catch (Exception ex) { _statusSeq++; _status.Text = $"could not write {path}: {ex.Message}"; return; }

        await RefreshAsync($"{qualifiedId} will be used from the next utterance.", force: true);
    }

    private async Task SampleAsync(VoiceEntry v, string chosenId)
    {
        int statusSeq = ++_statusSeq;
        string? sampleLang = VoicesViewModel.SampleLanguage(v);
        var reply = await _client.SendAsync(new Request
        {
            Verb = RequestVerb.Seek,
            Offset = 0,
            Voice = chosenId,
            Language = sampleLang,
            Text = VoiceSampleText.ForLanguage(sampleLang, tuneTest: false),
        });
        if (statusSeq != _statusSeq) return;
        if (reply is null) { _statusSeq++; _status.Text = "no daemon is running — the next hotkey press starts one."; }
        else if (!reply.Ok) { _statusSeq++; _status.Text = reply.Error ?? "the daemon refused to speak."; }
    }

    private async Task RemoveAsync(VoiceEntry v)
    {
        if (_removing) return;
        _removing = true;
        try
        {
            var reply = await _client.SendAsync(new Request { Verb = RequestVerb.VoiceRemove, Voice = v.Id });
            string status = reply?.Voice?.Message ?? reply?.Error ?? "no daemon answered.";
            await RefreshAsync(status, force: true);
        }
        finally { _removing = false; }
    }

    private async Task InstallAsync(VoiceEntry v)
    {
        if (_tracker.IsActive) { _statusSeq++; _status.Text = "one download at a time."; return; }

        bool accepted = ConfirmLicenceForTest is { } testConfirm
            ? await testConfirm(v)
            : await LicenceConfirmDialog.ShowAsync(this, v);
        if (!accepted) return;

        if (!_tracker.TryBegin(v.Id)) { _statusSeq++; _status.Text = "one download at a time."; return; }

        int installSeq = ++_installSeq;
        _installBlueTtsHebrew.IsEnabled = false;
        _cloneBlueTtsVoice.IsEnabled = false;
        RenderAvailable();
        if (_activeRow is null) { _statusSeq++; _status.Text = $"downloading {v.Name}…"; }
        string? status = null;

        try
        {
            var final = await _client.SendStreamingAsync(
                new Request { Verb = RequestVerb.VoiceInstall, Voice = v.Id, AcceptLicence = true },
                reply => Dispatcher.UIThread.Post(() =>
                {
                    if (installSeq != _installSeq || reply.VoiceProgress is not { } p) return;
                    _tracker.Update(p);
                    if (_activeRow is { } row && _tracker.IsDownloading(row.VoiceId))
                    {
                        row.Bar.Value = _tracker.ProgressFraction;
                        row.Text.Text = _tracker.StatusText;
                    }
                    else
                    {
                        _statusSeq++;
                        _status.Text = p.Message ?? $"{v.Name}: {_tracker.StatusText}";
                    }
                }));

            status = final is null
                ? "the daemon closed the connection mid-download."
                : (final.Voice?.Message ?? final.Error ?? "install finished.") + (final.Notice is { } n ? "  " + n : "");
        }
        catch (Exception ex) { status = $"install failed: {ex.Message}"; }
        finally
        {
            ++_installSeq;
            _tracker.Complete();
            _activeRow = null;
            await RefreshAsync(status, force: true);
        }
    }

    private bool IsAllowedCloneName(string bare) => BlueTtsCloneDialog.IsAllowedCloneName(_payload, bare);

    private Task InstallBlueTtsHebrewAsync() => InstallAsync(BlueTtsCloneDialog.BuildHebrewPackEntry());

    private async Task CloneBlueTtsVoiceAsync()
    {
        if (_tracker.IsActive) { _statusSeq++; _status.Text = "one download or clone at a time."; return; }

        bool clonerInstalled = _payload?.BlueTtsClonerInstalled == true;
        var choice = PromptCloneForTest is { } testPrompt
            ? await testPrompt(clonerInstalled)
            : await BlueTtsCloneDialog.PromptAsync(this, clonerInstalled, IsAllowedCloneName);
        if (choice is null) return;

        string bare = VoiceId.Parse(choice.Value.Name).Bare.Trim();
        string rawWav = choice.Value.WavPath.Trim();
        if (!IsAllowedCloneName(bare))
        {
            _statusSeq++;
            _status.Text = $"'{choice.Value.Name}' is not a valid custom voice name (use letters, digits, hyphens, or underscores, and avoid built-in or pack names).";
            return;
        }

        string wavPath;
        try { wavPath = rawWav.Length > 0 ? Path.GetFullPath(rawWav) : ""; }
        catch { wavPath = ""; }
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            _statusSeq++;
            _status.Text = $"reference WAV file not found: '{rawWav}'.";
            return;
        }

        string qualified = VoiceId.ForBlueTts(bare).ToString();
        if (!_tracker.TryBegin(qualified)) { _statusSeq++; _status.Text = "one download or clone at a time."; return; }

        int cloneSeq = ++_installSeq;
        _cloneBlueTtsVoice.IsEnabled = false;
        _installBlueTtsHebrew.IsEnabled = false;
        _statusSeq++;
        _status.Text = $"cloning {qualified}…";
        string? status = null;

        try
        {
            var final = await _client.SendStreamingAsync(
                new Request { Verb = RequestVerb.VoiceClone, Voice = bare, Text = wavPath, AcceptLicence = choice.Value.AcceptLicence ? true : null },
                reply => Dispatcher.UIThread.Post(() =>
                {
                    if (cloneSeq != _installSeq || reply.VoiceProgress is not { } p) return;
                    _tracker.Update(p);
                    _statusSeq++;
                    _status.Text = p.Message ?? $"{qualified}: {_tracker.StatusText}";
                }));

            status = final is null
                ? "the daemon closed the connection mid-clone."
                : final.Voice?.Message ?? final.Error ?? "voice clone finished.";
        }
        catch (Exception ex) { status = $"voice clone failed: {ex.Message}"; }
        finally
        {
            ++_installSeq;
            _tracker.Complete();
            await RefreshAsync(status, force: true);
        }
    }
}
