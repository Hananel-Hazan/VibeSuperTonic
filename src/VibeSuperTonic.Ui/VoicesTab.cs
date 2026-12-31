using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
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

    private readonly ComboBox _engineFilter = StringCombo(140, ["all engines"], 0);
    private readonly ComboBox _language = StringCombo(170, ["all languages"], 0);
    private readonly ComboBox _quality = StringCombo(120, ["any tier", "high", "medium", "low", "x_low"], 0);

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

    internal Func<VoiceEntry, Task<bool>>? ConfirmLicenceForTest { get; set; }
    internal Func<bool, Task<(string Name, string WavPath, bool AcceptLicence)?>>? PromptCloneForTest { get; set; }

    public VoicesTab(DaemonClient client)
    {
        _client = client;
        _vm = new VoicesViewModel(client);

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SearchDebounceMs) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RenderAvailable();
        };

        _availableEmptyLabel.IsVisible = false;
        _availableList = new ItemsControl
        {
            MaxHeight = 440,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            Template = new FuncControlTemplate<ItemsControl>((owner, ns) =>
            {
                var presenter = new ItemsPresenter { Name = "PART_ItemsPresenter" }.RegisterInNameScope(ns);
                presenter[~ItemsPresenter.ItemsPanelProperty] = owner[~ItemsControl.ItemsPanelProperty];
                return new ScrollViewer
                {
                    MaxHeight = 440,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = presenter,
                };
            }),
            ItemTemplate = new FuncDataTemplate<AvailableListItem>((item, _) =>
            {
                if (item is null) return new Panel();
                if (item.IsHeader)
                    return VoiceRowFactory.EngineGroupHeader(item.EngineKey ?? "piper", item.GroupCount);
                return VoiceRowFactory.CreateAvailableRow(
                    item.Voice!,
                    _tracker,
                    (id, btn, bar, txt) => _activeRow = (id, btn, bar, txt),
                    InstallAsync);
            }),
        };

        AutomationProperties.SetName(_search, "Search voices");
        AutomationProperties.SetName(_engineFilter, "Filter by engine");
        AutomationProperties.SetName(_language, "Filter by language");
        AutomationProperties.SetName(_quality, "Filter by quality");
        AutomationProperties.SetName(_installBlueTtsHebrew, "Install BlueTTS Hebrew pack");
        AutomationProperties.SetName(_cloneBlueTtsVoice, "Clone local WAV voice for BlueTTS");

        _installBlueTtsHebrew.Click += async (_, _) => await InstallBlueTtsHebrewAsync();
        _cloneBlueTtsVoice.Click += async (_, _) => await CloneBlueTtsVoiceAsync();
        _installBlueTtsHebrew.Margin = new Thickness(0, 0, 8, 4);
        _cloneBlueTtsVoice.Margin = new Thickness(0, 0, 8, 4);
        _blueTtsPackStatus.Margin = new Thickness(0, 4, 0, 4);
        _blueTtsActions.Children.Add(_installBlueTtsHebrew);
        _blueTtsActions.Children.Add(_cloneBlueTtsVoice);
        _blueTtsActions.Children.Add(_blueTtsPackStatus);

        var languageRouting = new LanguageRoutingPanel(
            client,
            _autoDetectLanguage,
            _cyrlLanguage,
            _haniLanguage,
            _mapLanguage,
            _mapVoice,
            _languageMappings,
            SaveLanguageRoutingControlsAsync,
            AssignLanguageVoiceAsync);

        _autoDetectLanguage.IsCheckedChanged += async (_, _) => { if (!_loading) await SaveLanguageRoutingControlsAsync(); };
        _cyrlLanguage.SelectionChanged += async (_, _) => { if (!_loading) await SaveLanguageRoutingControlsAsync(); };
        _haniLanguage.SelectionChanged += async (_, _) => { if (!_loading) await SaveLanguageRoutingControlsAsync(); };

        var refresh = new Button { Content = "Refresh" };
        refresh.Click += async (_, _) => await RefreshAsync(null, force: true);

        _search.TextChanged += (_, _) =>
        {
            if (_loading) return;
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        };
        _engineFilter.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            UpdateAvailableFilterChoices();
            Render();
        };
        _language.SelectionChanged += (_, _) => { if (!_loading) RenderAvailable(); };
        _quality.SelectionChanged += (_, _) => { if (!_loading) RenderAvailable(); };

        refresh.SetValue(DockPanel.DockProperty, Dock.Left);
        refresh.Margin = new Thickness(0, 0, 8, 0);

        var availableHeading = Heading("AVAILABLE");
        availableHeading.Margin = new Thickness(0, 0, 8, 4);
        _search.Margin = new Thickness(0, 0, 8, 4);
        _engineFilter.Margin = new Thickness(0, 0, 8, 4);
        _language.Margin = new Thickness(0, 0, 8, 4);
        _quality.Margin = new Thickness(0, 0, 8, 4);

        Content = new ScrollViewer
        {
            Content = Controls.Ui.Page(
                new DockPanel { Children = { refresh, _status } },
                Heading("INSTALLED"),
                _installed,
                _blueTtsActions,
                languageRouting,
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children = { availableHeading, _search, _engineFilter, _language, _quality },
                },
                _availableList,
                _availableEmptyLabel,
                _notes),
        };

        _languageRouting = languageRouting;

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

    private readonly LanguageRoutingPanel _languageRouting;

    private static ComboBox StringCombo(double minWidth, IEnumerable<string> items, int selectedIndex) => new()
    {
        MinWidth = minWidth,
        MaxWidth = 240,
        ItemsSource = items,
        SelectedIndex = selectedIndex,
        ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock
        {
            Text = s ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        }),
    };

    private static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontWeight = FontWeight.Bold,
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal void FlushSearchDebounceForTest()
    {
        _searchDebounceTimer.Stop();
        RenderAvailable();
    }

    private void OnMeasurementStateChanged()
    {
        if (_payload is not null)
            RenderInstalled();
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
            if (config?.Config is { } cfg)
            {
                _vm.Store.UpdateConfig(cfg);
                _settingsPath = Path.Combine(cfg.DataDir, "settings.json");
            }
            else
            {
                _settingsPath = null;
            }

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
            finally
            {
                _loading = false;
            }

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
        finally
        {
            _vm.Gate.EndProtected(lease.Sequence);
        }
    }

    private void UpdateAvailableFilterChoices()
    {
        if (_payload is not { } payload) return;

        string selectedEngine = _engineFilter.SelectedItem as string ?? "all engines";
        var engineVoices = payload.Available
            .Where(v => selectedEngine == "all engines"
                        || string.Equals(v.Engine, selectedEngine, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var languages = engineVoices
            .Select(v => v.Language)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.CurrentCulture)
            .OrderBy(l => l, StringComparer.CurrentCulture)
            .ToList();
        languages.Insert(0, "all languages");

        var standardTiers = new[] { "high", "medium", "low", "x_low" };
        var availableTiers = engineVoices
            .Select(v => v.Quality)
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var tiers = new List<string> { "any tier" };
        foreach (string t in standardTiers)
            if (availableTiers.Contains(t, StringComparer.OrdinalIgnoreCase))
                tiers.Add(t);
        foreach (string t in availableTiers
            .Where(q => !standardTiers.Contains(q, StringComparer.OrdinalIgnoreCase))
            .OrderBy(q => q, StringComparer.OrdinalIgnoreCase))
            tiers.Add(t);

        bool wasLoading = _loading;
        _loading = true;
        try
        {
            string? chosen = _language.SelectedItem as string;
            _language.ItemsSource = languages;
            _language.SelectedItem = chosen is not null && languages.Contains(chosen) ? chosen : languages[0];
            _language.IsEnabled = languages.Count > 1;

            string? chosenTier = _quality.SelectedItem as string;
            _quality.ItemsSource = tiers;
            _quality.SelectedItem = chosenTier is not null
                ? tiers.FirstOrDefault(t => string.Equals(t, chosenTier, StringComparison.OrdinalIgnoreCase)) ?? tiers[0]
                : tiers[0];
            _quality.IsEnabled = tiers.Count > 1;
        }
        finally
        {
            _loading = wasLoading;
        }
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
        var filtered = payload.Installed
            .Where(v => selectedEngine == "all engines"
                        || string.Equals(v.Engine, selectedEngine, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var groups = filtered
            .GroupBy(v => v.Engine ?? "supertonic", StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => VoicesViewModel.EngineOrder(g.Key))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in groups)
        {
            if (groups.Count > 1)
                _installed.Children.Add(VoiceRowFactory.EngineGroupHeader(group.Key, group.Count()));
            foreach (var v in group)
            {
                var measurement = _vm.Measurements.FindInstalled(v.Id);
                _installed.Children.Add(VoiceRowFactory.CreateInstalledRow(
                    v, measurement, UseAsync, SampleAsync, RemoveAsync));
            }
        }

        if (filtered.Count == 0 && payload.Installed.Count > 0 && selectedEngine != "all engines")
        {
            string engineName = EngineCapabilities.ForOrNull(selectedEngine)?.DisplayName ?? selectedEngine;
            _installed.Children.Add(Controls.Ui.Label(
                $"No {engineName} voices installed yet — download one under AVAILABLE below."));
        }

        _notes.Text = string.Join("\n", (payload.Notes ?? Array.Empty<string>())
            .Prepend($"store: {payload.StoreRoot}"));

        UpdateBlueTtsActionStrip(payload);
    }

    private void UpdateBlueTtsActionStrip(VoicesPayload payload)
    {
        bool hasBlueTtsInstalled = payload.Installed.Any(v =>
            string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase));
        bool hasBlueTtsAvailable = payload.Available.Any(v =>
            string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase));
        bool showBlueTtsActions = hasBlueTtsInstalled || hasBlueTtsAvailable
                                  || payload.BlueTtsHebrewInstalled is not null
                                  || payload.BlueTtsClonerInstalled is not null;
        _blueTtsActions.IsVisible = showBlueTtsActions;
        if (!showBlueTtsActions) return;

        bool heInstalled = payload.BlueTtsHebrewInstalled == true;
        bool clonerInstalled = payload.BlueTtsClonerInstalled == true;
        _installBlueTtsHebrew.IsVisible = !heInstalled;
        _installBlueTtsHebrew.IsEnabled = !_tracker.IsActive;
        _cloneBlueTtsVoice.IsEnabled = hasBlueTtsInstalled && !_tracker.IsActive;
        ToolTip.SetTip(_cloneBlueTtsVoice, hasBlueTtsInstalled
            ? "Create a local BlueTTS voice from a clean 8-10 s WAV clip"
            : "Download any BlueTTS voice under AVAILABLE below first to enable voice cloning");
        _blueTtsPackStatus.Text = !hasBlueTtsInstalled
            ? (heInstalled
                ? "BlueTTS Hebrew add-on (RenikudPlus): installed · Download any BlueTTS voice below to use Hebrew or clone a voice."
                : "BlueTTS Hebrew add-on (RenikudPlus): not installed · Download any BlueTTS voice below to use BlueTTS or clone a voice.")
            : $"BlueTTS Hebrew (RenikudPlus): {(heInstalled ? "installed" : "not installed")} · "
              + $"Voice cloner: {(clonerInstalled ? "ready" : "downloads ~129 MB on first clone")}";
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
            _payload,
            root,
            () => _loading,
            val => _loading = val,
            ClearLanguageVoiceAsync);
    }

    private async Task SaveLanguageRoutingControlsAsync()
    {
        if (_settingsPath is not { } path)
        {
            _statusSeq++;
            _status.Text = "cannot write settings — no daemon answered `config`.";
            return;
        }

        bool autoDetect = _autoDetectLanguage.IsChecked == true;
        string cyrl = (_cyrlLanguage.SelectedItem as PickerRow)?.Value ?? "";
        string hani = (_haniLanguage.SelectedItem as PickerRow)?.Value ?? "";

        try
        {
            await SettingsStore.UpdateAsync(path, root =>
            {
                root.Set(SettingsSchema.AutoDetectLanguageKey, JsonValue.Create(autoDetect));
                var scripts = root[SettingsSchema.ScriptLanguagesKey] as JsonObject ?? new JsonObject();
                if (cyrl.Length > 0) scripts["Cyrl"] = cyrl;
                else scripts.Remove("Cyrl");
                if (hani.Length > 0) scripts["Hani"] = hani;
                else scripts.Remove("Hani");
                root.Set(SettingsSchema.ScriptLanguagesKey, scripts.Count > 0 ? scripts : null);
                return true;
            });
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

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

        try
        {
            await SettingsStore.UpdateAsync(path, root =>
            {
                var map = root[SettingsSchema.LanguageVoicesKey] as JsonObject ?? new JsonObject();
                map[lang] = voice;
                root[SettingsSchema.LanguageVoicesKey] = map;
                return true;
            });
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        await LoadLanguageRoutingFromSettingsAsync();
        _statusSeq++;
        _status.Text = $"mapped {lang} to {voice}.";
    }

    private async Task ClearLanguageVoiceAsync(string langKey)
    {
        if (_settingsPath is not { } path) return;

        try
        {
            await SettingsStore.UpdateAsync(path, root =>
            {
                if (root[SettingsSchema.LanguageVoicesKey] is JsonObject map)
                {
                    map.Remove(langKey);
                    root.Set(SettingsSchema.LanguageVoicesKey, map.Count > 0 ? map : null);
                }
                return true;
            });
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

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

        try
        {
            await SettingsStore.UpdateAsync(path, root =>
            {
                root.SetVoice(qualifiedId);
                return true;
            });
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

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
        finally
        {
            _removing = false;
        }
    }

    private async Task InstallAsync(VoiceEntry v)
    {
        if (_tracker.IsActive)
        {
            _statusSeq++;
            _status.Text = "one download at a time.";
            return;
        }

        bool accepted = ConfirmLicenceForTest is { } testConfirm
            ? await testConfirm(v)
            : await LicenceConfirmDialog.ShowAsync(this, v);
        if (!accepted) return;

        if (!_tracker.TryBegin(v.Id))
        {
            _statusSeq++;
            _status.Text = "one download at a time.";
            return;
        }

        int installSeq = ++_installSeq;
        _installBlueTtsHebrew.IsEnabled = false;
        _cloneBlueTtsVoice.IsEnabled = false;
        RenderAvailable();
        if (_activeRow is null)
        {
            _statusSeq++;
            _status.Text = $"downloading {v.Name}…";
        }
        string? status = null;

        try
        {
            var final = await _client.SendStreamingAsync(
                new Request { Verb = RequestVerb.VoiceInstall, Voice = v.Id, AcceptLicence = true },
                reply => Dispatcher.UIThread.Post(() =>
                {
                    if (installSeq != _installSeq) return;
                    if (reply.VoiceProgress is not { } p) return;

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

            if (final is null) status = "the daemon closed the connection mid-download.";
            else
            {
                status = final.Voice?.Message ?? final.Error ?? "install finished.";
                if (final.Notice is { } notice) status += "  " + notice;
            }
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

    private bool IsAllowedCloneName(string bare)
    {
        if (!StorePath.IsSafeVoiceId(bare)) return false;
        string lower = bare.Trim().ToLowerInvariant();
        if (lower is "hebrew" or "renikud" or "cloner" or "reference_encoder"
            or "fp32" or "int8" or "bluetts-hebrew" or "bluetts-cloner" or "bluetts-fp32" or "bluetts-int8")
            return false;
        if (_payload is { } p)
        {
            foreach (var v in p.Available)
                if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(VoiceId.Parse(v.Id).Bare, bare, StringComparison.OrdinalIgnoreCase))
                    return false;
            foreach (var v in p.Installed)
                if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(VoiceId.Parse(v.Id).Bare, bare, StringComparison.OrdinalIgnoreCase)
                    && !(v.Name ?? "").Contains("(cloned)", StringComparison.OrdinalIgnoreCase))
                    return false;
        }
        return true;
    }

    private async Task InstallBlueTtsHebrewAsync()
    {
        var packEntry = new VoiceEntry(
            Id: "bluetts:hebrew",
            Engine: EngineCapabilities.BlueTts.Key,
            Name: "BlueTTS Hebrew G2P (RenikudPlus)",
            Installed: false,
            IsDefault: false,
            LanguageCode: "he",
            Language: "Hebrew",
            SampleRate: BlueTtsAssets.SampleRate,
            Bytes: 311_605_741,
            Licence: "Apache-2.0 (model weights) / CC BY 4.0 (G2P attribution)",
            LicenceClass: "apache",
            LicenceUrl: "https://huggingface.co/notmax123/RenikudPlus",
            EstimatedRamMb: BlueTtsAssets.RenikudEstimatedRamMb);
        await InstallAsync(packEntry);
    }

    private async Task CloneBlueTtsVoiceAsync()
    {
        if (_tracker.IsActive)
        {
            _statusSeq++;
            _status.Text = "one download or clone at a time.";
            return;
        }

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
        if (!_tracker.TryBegin(qualified))
        {
            _statusSeq++;
            _status.Text = "one download or clone at a time.";
            return;
        }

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
                    if (cloneSeq != _installSeq) return;
                    if (reply.VoiceProgress is not { } p) return;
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
