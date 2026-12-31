using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Where voices are found — installed above, the catalog below.
///
/// <para><b>Every row is a verb.</b> The rule this window is built on, and here
/// it is literal: <c>voices</c>, <c>voice install</c>, <c>voice remove</c>,
/// <c>speak --voice</c>. The install streams progress the way <c>benchmark</c>
/// already does, through the same <see cref="DaemonClient.SendStreamingAsync"/>,
/// so there is no client path here that <c>vst-ctl</c> does not have.</para>
///
/// <para><b>Use is the one exception, and it is the stated one.</b> Choosing a
/// voice writes <c>settings.json</c>, because configuration is a file with
/// exactly one writer — the same arrangement the Windows Control Panel and
/// engine have. It goes through <see cref="SettingsFile.SetVoice"/>, shared with
/// the Tune tab's picker so two writers cannot disagree: the qualified
/// <c>VoiceId</c> always, and <c>DefaultVoice</c> only for a Supertonic style, so
/// a Windows install reading the same file is kept in step for the one choice it
/// can honour and left alone for the one it cannot.</para>
///
/// <para><b>The licence is shown before the bytes arrive, and the download is
/// gated on it.</b> Same principle as the OpenRAIL-M screen, a different licence,
/// and a different one per voice — trap 7. The daemon refuses an install that
/// does not carry the acceptance, so this is not politeness on the client's
/// part: the checkbox is load-bearing.</para>
/// </summary>
public sealed class VoicesTab : UserControl
{
    private readonly DaemonClient _client;

    private readonly StackPanel _installed = new() { Spacing = 4 };
    private readonly StackPanel _available = new() { Spacing = 4 };
    private readonly TextBlock _status = Ui.Label("");
    private readonly TextBlock _notes = Ui.Body();
    private readonly TextBox _search = new() { Width = 200, Watermark = "search" };

    private readonly ComboBox _engineFilter = new()
    {
        Width = 140,
        ItemsSource = new[] { "all engines" },
        SelectedIndex = 0,
    };
    private readonly ComboBox _language = new() { Width = 200, MinWidth = 160 };
    private readonly ComboBox _quality = new()
    {
        Width = 120,
        ItemsSource = new[] { "any tier", "high", "medium", "low", "x_low" },
        SelectedIndex = 0,
    };

    private readonly CheckBox _autoDetectLanguage = new()
    {
        Content = "Automatically switch voice by script when text mixes languages",
    };
    private readonly ComboBox _cyrlLanguage = new() { Width = 210 };
    private readonly ComboBox _haniLanguage = new() { Width = 170 };
    private readonly ComboBox _mapLanguage = new() { Width = 210 };
    private readonly ComboBox _mapVoice = new() { Width = 250 };
    private readonly StackPanel _languageMappings = new() { Spacing = 4 };
    private readonly WrapPanel _blueTtsActions = new() { Orientation = Orientation.Horizontal, IsVisible = false };
    private readonly Button _installBlueTtsHebrew = new() { Content = "Install BlueTTS Hebrew (RenikudPlus, 297 MB)" };
    private readonly Button _cloneBlueTtsVoice = new() { Content = "Clone Voice (BlueTTS)…" };
    private readonly TextBlock _blueTtsPackStatus = Ui.Label("");

    /// <summary>The last reply, kept so filtering does not need a round trip.</summary>
    private VoicesPayload? _payload;

    /// <summary>Where settings.json is, learned from <c>config</c>. Null until the first refresh.</summary>
    private string? _settingsPath;

    /// <summary>One install at a time here as well as in the daemon, surviving row rebuilds.</summary>
    private readonly VoiceDownloadTracker _tracker = new();
    private (string VoiceId, Button Install, ProgressBar Bar, TextBlock Text)? _activeRow;
    private int _refreshSeq;
    private int _pendingForceSeq;
    private int _statusSeq;
    private int _installSeq;
    private bool _loading;
    private bool _removing;
    internal Func<VoiceEntry, Task<bool>>? ConfirmLicenceForTest { get; set; }
    internal Func<bool, Task<(string Name, string WavPath, bool AcceptLicence)?>>? PromptCloneForTest { get; set; }

    public VoicesTab(DaemonClient client)
    {
        _client = client;
        AutomationProperties.SetName(_search, "Search voices");
        AutomationProperties.SetName(_engineFilter, "Filter by engine");
        AutomationProperties.SetName(_language, "Filter by language");
        AutomationProperties.SetName(_quality, "Filter by quality");
        AutomationProperties.SetName(_autoDetectLanguage, "Automatically switch voice by script");
        AutomationProperties.SetName(_cyrlLanguage, "Cyrillic script default language");
        AutomationProperties.SetName(_haniLanguage, "CJK Han script default language");
        AutomationProperties.SetName(_mapLanguage, "Language for voice mapping");
        AutomationProperties.SetName(_mapVoice, "Installed voice for language mapping");
        AutomationProperties.SetName(_installBlueTtsHebrew, "Install BlueTTS Hebrew pack");
        AutomationProperties.SetName(_cloneBlueTtsVoice, "Clone local WAV voice for BlueTTS");

        _installBlueTtsHebrew.Click += async (_, _) => await InstallBlueTtsHebrewAsync();
        _cloneBlueTtsVoice.Click += async (_, _) => await CloneBlueTtsVoiceAsync();
        _installBlueTtsHebrew.Margin = new Thickness(0, 0, 8, 4);
        _cloneBlueTtsVoice.Margin = new Thickness(0, 0, 8, 4);
        _blueTtsPackStatus.Margin = new Thickness(0, 4, 0, 4);
        _blueTtsPackStatus.MaxWidth = 820;
        _blueTtsActions.Children.Add(_installBlueTtsHebrew);
        _blueTtsActions.Children.Add(_cloneBlueTtsVoice);
        _blueTtsActions.Children.Add(_blueTtsPackStatus);

        _cyrlLanguage.ItemsSource = CyrlScriptOptions;
        _cyrlLanguage.SelectedIndex = 0;
        _haniLanguage.ItemsSource = HaniScriptOptions;
        _haniLanguage.SelectedIndex = 0;
        _mapLanguage.ItemsSource = ScriptDetector.Languages
            .Select(l => new PickerRow(l.Code, $"{l.DisplayName} ({l.Code})"))
            .ToList();
        _mapLanguage.SelectedIndex = 0;

        var assignVoice = new Button { Content = "Assign voice" };
        assignVoice.Click += async (_, _) => await AssignLanguageVoiceAsync();
        _autoDetectLanguage.IsCheckedChanged += async (_, _) =>
        {
            if (!_loading) await SaveLanguageRoutingControlsAsync();
        };
        _cyrlLanguage.SelectionChanged += async (_, _) =>
        {
            if (!_loading) await SaveLanguageRoutingControlsAsync();
        };
        _haniLanguage.SelectionChanged += async (_, _) =>
        {
            if (!_loading) await SaveLanguageRoutingControlsAsync();
        };

        var refresh = new Button { Content = "Refresh" };
        refresh.Click += async (_, _) => await RefreshAsync(null, force: true);

        _search.TextChanged += (_, _) => RenderAvailable();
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

        var cyrlLabel = new TextBlock { Text = "Cyrillic:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 4) };
        var haniLabel = new TextBlock { Text = "CJK Han:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 4) };
        _cyrlLanguage.Margin = new Thickness(0, 0, 8, 4);
        _haniLanguage.Margin = new Thickness(0, 0, 8, 4);
        _mapLanguage.Margin = new Thickness(0, 0, 8, 4);
        _mapVoice.Margin = new Thickness(0, 0, 8, 4);
        assignVoice.Margin = new Thickness(0, 0, 8, 4);

        var availableHeading = Heading("AVAILABLE");
        availableHeading.Margin = new Thickness(0, 0, 8, 4);
        _search.Margin = new Thickness(0, 0, 8, 4);
        _engineFilter.Margin = new Thickness(0, 0, 8, 4);
        _language.Margin = new Thickness(0, 0, 8, 4);
        _quality.Margin = new Thickness(0, 0, 8, 4);

        Content = new ScrollViewer
        {
            Content = Ui.Page(
                new DockPanel
                {
                    Children = { refresh, _status },
                },
                Heading("INSTALLED"),
                _installed,
                _blueTtsActions,
                new StackPanel
                {
                    Spacing = 6,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children =
                    {
                        Heading("LANGUAGE VOICES"),
                        Ui.Label("Route each script in multilingual text to its own installed voice (saved to data/settings.json)."),
                        _autoDetectLanguage,
                        new WrapPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children =
                            {
                                cyrlLabel,
                                _cyrlLanguage,
                                haniLabel,
                                _haniLanguage,
                            },
                        },
                        new WrapPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children =
                            {
                                _mapLanguage,
                                _mapVoice,
                                assignVoice,
                            },
                        },
                        _languageMappings,
                    },
                },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children =
                    {
                        availableHeading,
                        _search,
                        _engineFilter,
                        _language,
                        _quality,
                    },
                },
                _available,
                _notes),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    private static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontWeight = FontWeight.Bold,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // ------------------------------------------------------------------ refresh

    public Task RefreshAsync() => RefreshAsync(null, force: false);

    private async Task RefreshAsync(string? statusOverride = null, bool force = false)
    {
        bool protect = force || statusOverride is not null;
        if (!protect && _pendingForceSeq != 0) return;

        int seq = ++_refreshSeq;
        int statusSeq = ++_statusSeq;
        if (protect) _pendingForceSeq = seq;

        try
        {
            // Ask voices and config concurrently so refreshing the tab takes one
            // IPC round trip instead of two.
            var voicesTask = _client.SendAsync(new Request { Verb = RequestVerb.Voices });
            var configTask = _client.SendAsync(new Request { Verb = RequestVerb.Config });
            await Task.WhenAll(voicesTask, configTask);
            var reply = voicesTask.Result;
            var config = configTask.Result;
            if (seq != _refreshSeq) return;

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
                _available.Children.Clear();
                _languageMappings.Children.Clear();
                _blueTtsActions.IsVisible = false;
                return;
            }

            _payload = payload;
            _settingsPath = config?.Config is { } c ? Path.Combine(c.DataDir, "settings.json") : null;
            LoadLanguageRoutingFromSettings();

            var engines = payload.Installed.Concat(payload.Available)
                .Select(v => v.Engine)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(EngineOrder)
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
        finally
        {
            if (protect && _pendingForceSeq == seq) _pendingForceSeq = 0;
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

    private static int EngineOrder(string engineKey)
    {
        for (int i = 0; i < EngineCapabilities.All.Count; i++)
            if (string.Equals(EngineCapabilities.All[i].Key, engineKey, StringComparison.OrdinalIgnoreCase))
                return i;
        return EngineCapabilities.All.Count;
    }

    private static TextBlock EngineGroupHeader(string engineKey, int count)
    {
        string display = EngineCapabilities.ForOrNull(engineKey)?.DisplayName ?? engineKey;
        return new TextBlock
        {
            Text = $"{display} ({count})",
            FontWeight = FontWeight.SemiBold,
            Opacity = 0.8,
            Margin = new Thickness(0, 6, 0, 2),
        };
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
            .OrderBy(g => EngineOrder(g.Key))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in groups)
        {
            if (groups.Count > 1)
                _installed.Children.Add(EngineGroupHeader(group.Key, group.Count()));
            foreach (var v in group)
                _installed.Children.Add(InstalledRow(v));
        }

        if (filtered.Count == 0 && payload.Installed.Count > 0 && selectedEngine != "all engines")
        {
            string engineName = EngineCapabilities.ForOrNull(selectedEngine)?.DisplayName ?? selectedEngine;
            _installed.Children.Add(Ui.Label(
                $"No {engineName} voices installed yet — download one under AVAILABLE below."));
        }

        _notes.Text = string.Join("\n", (payload.Notes ?? Array.Empty<string>())
            .Prepend($"store: {payload.StoreRoot}"));

        bool hasBlueTtsInstalled = payload.Installed.Any(v =>
            string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase));
        bool hasBlueTtsAvailable = payload.Available.Any(v =>
            string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase));
        bool showBlueTtsActions = hasBlueTtsInstalled || hasBlueTtsAvailable
                                  || payload.BlueTtsHebrewInstalled is not null
                                  || payload.BlueTtsClonerInstalled is not null;
        _blueTtsActions.IsVisible = showBlueTtsActions;
        if (showBlueTtsActions)
        {
            bool heInstalled = payload.BlueTtsHebrewInstalled == true;
            bool clonerInstalled = payload.BlueTtsClonerInstalled == true;
            _installBlueTtsHebrew.IsVisible = !heInstalled;
            _installBlueTtsHebrew.IsEnabled = !_tracker.IsActive;
            _cloneBlueTtsVoice.IsEnabled = hasBlueTtsInstalled && !_tracker.IsActive;
            ToolTip.SetTip(_cloneBlueTtsVoice, hasBlueTtsInstalled
                ? "Create a local BlueTTS voice from a clean 8-10 s WAV clip"
                : "Download any BlueTTS voice under AVAILABLE below first to enable voice cloning");
            if (!hasBlueTtsInstalled)
            {
                _blueTtsPackStatus.Text = heInstalled
                    ? "BlueTTS Hebrew add-on (RenikudPlus): installed · Download any BlueTTS voice below to use Hebrew or clone a voice."
                    : "BlueTTS Hebrew add-on (RenikudPlus): not installed · Download any BlueTTS voice below to use BlueTTS or clone a voice.";
            }
            else
            {
                _blueTtsPackStatus.Text =
                    $"BlueTTS Hebrew (RenikudPlus): {(heInstalled ? "installed" : "not installed")} · "
                    + $"Voice cloner: {(clonerInstalled ? "ready" : "downloads ~129 MB on first clone")}";
            }
        }
    }

    private static readonly string[] BlueTtsSupportedLanguagePrefixes =
    [
        "English",
        "Hebrew",
        "Spanish",
        "Italian",
        "German",
        "Russian",
    ];

    private static bool MatchesLanguageFilter(VoiceEntry v, string selectedLanguage)
    {
        if (selectedLanguage == "all languages") return true;
        if (string.Equals(v.Language, selectedLanguage, StringComparison.CurrentCultureIgnoreCase))
            return true;
        if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
            && (v.Language ?? "").StartsWith("Multilingual", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string prefix in BlueTtsSupportedLanguagePrefixes)
            {
                if (selectedLanguage.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(prefix + "(", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        if (string.Equals(v.Engine, EngineCapabilities.Supertonic.Key, StringComparison.OrdinalIgnoreCase)
            && (v.Language ?? "").StartsWith("Multilingual", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var lang in SupertonicLanguages.All)
            {
                if (selectedLanguage.Equals(lang.DisplayName, StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(lang.DisplayName + " ", StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(lang.DisplayName + "(", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void RenderAvailable()
    {
        _available.Children.Clear();
        _activeRow = null;

        if (_payload is not { } payload) return;

        string search = _search.Text?.Trim() ?? "";
        string engineFilter = _engineFilter.SelectedItem as string ?? "all engines";
        string language = _language.SelectedItem as string ?? "all languages";
        string quality = _quality.SelectedItem as string ?? "any tier";

        var shown = payload.Available.Where(v =>
            (engineFilter == "all engines" || string.Equals(v.Engine, engineFilter, StringComparison.OrdinalIgnoreCase)) &&
            MatchesLanguageFilter(v, language) &&
            (quality == "any tier" || string.Equals(v.Quality, quality, StringComparison.OrdinalIgnoreCase)) &&
            (search.Length == 0
             || v.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
             || (v.Name ?? "").Contains(search, StringComparison.OrdinalIgnoreCase)
             || (v.Language ?? "").Contains(search, StringComparison.OrdinalIgnoreCase)
             || (v.Engine ?? "").Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();

        var groups = shown
            .GroupBy(v => v.Engine ?? "piper", StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => EngineOrder(g.Key))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in groups)
        {
            if (groups.Count > 1)
                _available.Children.Add(EngineGroupHeader(group.Key, group.Count()));
            foreach (var v in group)
                _available.Children.Add(AvailableRow(v));
        }

        if (_available.Children.Count == 0 && payload.Available.Count > 0)
            _available.Children.Add(Ui.Label("nothing matches that filter."));
    }

    // --------------------------------------------------------------------- rows

    private Control InstalledRow(VoiceEntry v)
    {
        var desc = EngineCapabilities.ForOrNull(v.Engine);
        var bits = new List<string> { desc?.DisplayName ?? v.Engine ?? "unknown" };
        if (v.Quality is { } q) bits.Add(q);
        if (v.Language is { } lang) bits.Add(lang);
        if (v.SampleRate is { } rate) bits.Add($"{rate / 1000} kHz");
        if (v.Bytes is > 0) bits.Add(FormatSize(v.Bytes.Value));
        int ramMb = v.EstimatedRamMb ?? desc?.EstimatedRamMb() ?? 0;
        if (ramMb > 0) bits.Add($"~{ramMb} MB RAM");
        if (v.Licence is { } lic) bits.Add(lic);

        // "styles" and "speakers" are not the same thing and the row should not
        // pretend they are: a style is a separate voice file, a speaker is a sid
        // inside one graph.
        if (v.Speakers is > 1)
            bits.Add($"{v.Speakers} {(desc?.ExpandsStylesAsVoices == true ? "styles" : "speakers")}");

        // Worth its own mark rather than a footnote: until the curve is measured
        // a requested rate is served by the reciprocal and can be 20% out, which
        // is audible and would otherwise have no name.
        if (v.Calibrated == false) bits.Add("not yet calibrated");

        var bullet = new TextBlock
        {
            Text = v.IsDefault ? "●" : "○",
            Width = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            [AutomationProperties.NameProperty] = v.IsDefault ? "default voice" : "not the default voice",
        };
        var idCell = Cell(v.Id, v.IsDefault ? FontWeight.Bold : FontWeight.Normal);
        idCell.Margin = new Thickness(0, 0, 8, 0);
        var detailsCell = Cell(string.Join(" · ", bits), opacity: 0.7, wrap: true);
        detailsCell.Margin = new Thickness(0, 0, 8, 0);

        var row = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(2, GridUnitType.Star) { MinWidth = 140 },
                new ColumnDefinition(3, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        Grid.SetColumn(bullet, 0);
        Grid.SetColumn(idCell, 1);
        Grid.SetColumn(detailsCell, 2);
        row.Children.Add(bullet);
        row.Children.Add(idCell);
        row.Children.Add(detailsCell);

        var buttons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            MaxWidth = 400,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // A voice holding more than one speaker needs somewhere to choose, and
        // this is it — en_GB-vctk-medium has 109. The choice rides in the id as a
        // #N suffix rather than in a setting of its own, so it cannot outlive the
        // voice it describes. Supertonic's styles are not speakers and are not
        // offered here: each is its own voice file, and the Voices tab lists the
        // family as one row.
        ComboBox? speakers = null;
        if (desc is not null && desc.SupportsSpeakers && v.Speakers is > 1)
        {
            var names = v.SpeakerNames is { Count: > 0 } given
                ? given.Select((n, i) => $"{i}: {n}").ToList()
                // A hand-installed voice the catalog does not carry has a count
                // from its config and no names. Numbers still let it be used.
                : Enumerable.Range(0, v.Speakers.Value).Select(i => i.ToString()).ToList();

            speakers = new ComboBox
            {
                ItemsSource = names,
                Width = 160,
                Margin = new Thickness(0, 0, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(speakers, $"Speaker for {v.Id}");
            speakers.SelectedIndex = VibeSuperTonic.Core.Synthesis.VoicePicker.SpeakerIndex(v);
            buttons.Children.Add(speakers);
        }

        // The id as the buttons should use it: the row's voice, plus whichever
        // speaker is showing right now.
        string Chosen() => speakers is null
            ? v.Id
            : VibeSuperTonic.Core.Synthesis.VoiceId.Parse(v.Id)
                .WithSpeaker(speakers.SelectedIndex >= 0 ? speakers.SelectedIndex : null)
                .ToString();

        var use = new Button
        {
            Content = "Use",
            Margin = new Thickness(0, 0, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(use, $"Use {v.Id}");
        use.Click += async (_, _) => await UseAsync(Chosen());
        buttons.Children.Add(use);

        var sample = new Button
        {
            Content = "Sample",
            Margin = new Thickness(0, 0, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(sample, $"Sample {v.Id}");
        sample.Click += async (_, _) =>
        {
            int statusSeq = ++_statusSeq;
            string? sampleLang = SampleLanguage(v);
            var reply = await _client.SendAsync(new Request
            {
                Verb = RequestVerb.Seek,
                Offset = 0,
                Voice = Chosen(),
                Language = sampleLang,
                Text = VoiceSampleText.ForLanguage(sampleLang, tuneTest: false),
            });
            if (statusSeq != _statusSeq) return;
            if (reply is null) { _statusSeq++; _status.Text = "no daemon is running — the next hotkey press starts one."; }
            else if (!reply.Ok) { _statusSeq++; _status.Text = reply.Error ?? "the daemon refused to speak."; }
        };
        buttons.Children.Add(sample);

        var remove = new Button
        {
            Content = "Remove",
            Margin = new Thickness(0, 0, 0, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(remove, $"Remove {v.Id}");
        remove.Click += async (_, _) => await RemoveAsync(v);
        buttons.Children.Add(remove);

        Grid.SetColumn(buttons, 3);
        row.Children.Add(buttons);
        return row;
    }

    private Control AvailableRow(VoiceEntry v)
    {
        var licence = new TextBlock
        {
            // The class, not the URL: a Creative Commons URL ran past the window's
            // edge. The URL is on hover, and in full in the download dialog.
            Text = v.LicenceClass == "nc" ? "NON-COMMERCIAL use only" : v.Licence ?? "",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2),
            Opacity = 0.7,
        };
        // Only assign Foreground for non-commercial warnings; setting null in Avalonia 11
        // sets a LocalValue(null) that overrides theme inheritance and renders blank text.
        if (v.LicenceClass == "nc") licence.Foreground = Brushes.OrangeRed;
        if (!string.IsNullOrEmpty(v.Licence)) ToolTip.SetTip(licence, v.Licence);

        var progress = new ProgressBar
        {
            Width = 160,
            Minimum = 0,
            Maximum = 1,
            IsVisible = false,
            Margin = new Thickness(0, 0, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(progress, $"Download progress for {v.Id}");
        var progressText = Ui.Label("");
        progressText.Margin = new Thickness(0, 0, 8, 2);

        var install = new Button
        {
            Content = "Download",
            Margin = new Thickness(0, 0, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(install, $"Download {v.Id}");
        install.Click += async (_, _) => await InstallAsync(v);

        if (_tracker.IsDownloading(v.Id))
        {
            install.IsEnabled = false;
            install.Content = "Downloading…";
            progress.IsVisible = true;
            progress.Value = _tracker.ProgressFraction;
            progressText.Text = _tracker.StatusText;
            _activeRow = (v.Id, install, progress, progressText);
        }

        // Responsive star-sized columns, and the button before the licence. The licence text runs
        // from nothing to a full Creative Commons URL, so with it in front every
        // Download landed somewhere different, which is the first thing the
        // store screenshot showed (2026-09-26). The id is trimmed with an ellipsis
        // and the full text stays on hover.
        var detailBits = new List<string>();
        var availDesc = EngineCapabilities.ForOrNull(v.Engine);
        if (!string.IsNullOrWhiteSpace(v.Quality)) detailBits.Add(v.Quality);
        if (v.SampleRate is > 0) detailBits.Add($"{v.SampleRate.Value / 1000} kHz");
        if (v.Bytes is > 0) detailBits.Add(FormatSize(v.Bytes.Value));
        int availRam = v.EstimatedRamMb ?? availDesc?.EstimatedRamMb() ?? 0;
        if (availRam > 0) detailBits.Add($"~{availRam} MB RAM");
        var details = string.Join(" · ", detailBits);

        var idCell = Cell(v.Id);
        idCell.Margin = new Thickness(0, 0, 8, 0);
        var detailsCell = Cell(details, opacity: 0.7, wrap: true);
        detailsCell.Margin = new Thickness(0, 0, 8, 0);
        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { install, progress, progressText, licence },
        };

        var row = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ColumnDefinitions =
            {
                new ColumnDefinition(2, GridUnitType.Star) { MinWidth = 140 },
                new ColumnDefinition(2, GridUnitType.Star),
                new ColumnDefinition(3, GridUnitType.Star),
            },
        };
        Grid.SetColumn(idCell, 0);
        Grid.SetColumn(detailsCell, 1);
        Grid.SetColumn(actions, 2);
        row.Children.Add(idCell);
        row.Children.Add(detailsCell);
        row.Children.Add(actions);
        return row;
    }

    /// <summary>One responsive cell: either wrapped or trimmed with an ellipsis, the whole text on hover.</summary>
    private static TextBlock Cell(string text, FontWeight weight = FontWeight.Normal, double opacity = 1, bool wrap = false)
    {
        var cell = new TextBlock
        {
            Text = text,
            FontWeight = weight,
            Opacity = opacity,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(cell, text);
        return cell;
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024 * 1024)} MB"
            : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

    /// <summary>
    /// Language-appropriate sample sentence so Hebrew, Japanese, Ukrainian, etc.
    /// voices are auditioned in their own language rather than English.
    /// </summary>
    private static string? SampleLanguage(VoiceEntry v)
    {
        string? lang = v.LanguageCode;
        if (string.IsNullOrWhiteSpace(lang))
        {
            if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase))
                lang = "he";
            else if (string.Equals(v.Engine, EngineCapabilities.Phonon.Key, StringComparison.OrdinalIgnoreCase))
                lang = "en";
            else if (string.Equals(v.Engine, EngineCapabilities.Kokoro.Key, StringComparison.OrdinalIgnoreCase))
            {
                string bare = VoiceId.Parse(v.Id).Bare;
                lang = bare.Length > 0 ? char.ToLowerInvariant(bare[0]) switch
                {
                    'a' => "en-US",
                    'b' => "en-GB",
                    'e' => "es",
                    'f' => "fr",
                    'h' => "hi",
                    'i' => "it",
                    'j' => "ja",
                    'p' => "pt",
                    'z' => "zh",
                    _ => "en-US",
                } : "en-US";
            }
            else if (string.Equals(v.Engine, EngineCapabilities.Piper.Key, StringComparison.OrdinalIgnoreCase))
            {
                string bare = VoiceId.Parse(v.Id).Bare;
                int dash = bare.IndexOf('-');
                if (dash > 0) lang = bare[..dash];
            }
        }
        return lang;
    }

    private static string SampleText(VoiceEntry v) =>
        VoiceSampleText.ForLanguage(SampleLanguage(v), tuneTest: false);

    private static readonly PickerRow[] CyrlScriptOptions =
    [
        new("", "Auto (Russian / Ukrainian)"),
        new("ru", "Russian (ru)"),
        new("uk", "Ukrainian (uk)"),
        new("bg", "Bulgarian (bg)"),
    ];

    private static readonly PickerRow[] HaniScriptOptions =
    [
        new("", "Chinese (zh)"),
        new("ja", "Japanese (ja)"),
    ];

    private void LoadLanguageRoutingFromSettings()
    {
        var voiceRows = new List<PickerRow>();
        var installedBareSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasUnexpandedSupertonic = false;
        if (_payload is { } payload)
        {
            foreach (var entry in payload.Installed)
            {
                if (EngineCapabilities.TryGet(entry.Engine, out var entryDesc)
                    && entryDesc.ExpandsStylesAsVoices
                    && entry.SpeakerNames is { Count: > 0 } styles)
                {
                    foreach (string style in styles)
                    {
                        string qualified = VoiceId.For(entryDesc.Engine, style).ToString();
                        voiceRows.Add(new PickerRow(qualified, qualified));
                        installedBareSet.Add(qualified);
                    }
                }
                else
                {
                    if (string.Equals(entry.Engine, EngineCapabilities.Supertonic.Key, StringComparison.OrdinalIgnoreCase))
                        hasUnexpandedSupertonic = true;
                    string cleanId = VoiceId.Parse(entry.Id).WithSpeaker(null).ToString();
                    voiceRows.Add(new PickerRow(entry.Id, entry.Id));
                    installedBareSet.Add(cleanId);
                    installedBareSet.Add(entry.Id);
                }
            }
        }

        JsonObject root = new();
        if (_settingsPath is { } path)
        {
            try { root = SettingsFile.Read(path); }
            catch { root = new JsonObject(); }
        }

        string cyrl = (root[SettingsSchema.ScriptLanguagesKey] as JsonObject)?["Cyrl"]?.ToString()?.Trim() ?? "";
        string hani = (root[SettingsSchema.ScriptLanguagesKey] as JsonObject)?["Hani"]?.ToString()?.Trim() ?? "";
        if (string.Equals(hani, "zh", StringComparison.OrdinalIgnoreCase)) hani = "";

        _loading = true;
        try
        {
            string? priorVoice = (_mapVoice.SelectedItem as PickerRow)?.Value;
            _mapVoice.ItemsSource = voiceRows;
            _mapVoice.SelectedItem = voiceRows.FirstOrDefault(r => r.Value == priorVoice) ?? voiceRows.FirstOrDefault();

            _autoDetectLanguage.IsChecked = root.Bool(SettingsSchema.AutoDetectLanguageKey) ?? false;
            _cyrlLanguage.SelectedItem = CyrlScriptOptions.FirstOrDefault(r =>
                string.Equals(r.Value, cyrl, StringComparison.OrdinalIgnoreCase)) ?? CyrlScriptOptions[0];
            _haniLanguage.SelectedItem = HaniScriptOptions.FirstOrDefault(r =>
                string.Equals(r.Value, hani, StringComparison.OrdinalIgnoreCase)) ?? HaniScriptOptions[0];
        }
        finally
        {
            _loading = false;
        }

        _languageMappings.Children.Clear();
        if (root[SettingsSchema.LanguageVoicesKey] is JsonObject mapObj && mapObj.Count > 0)
        {
            foreach (var (langKey, node) in mapObj.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                string voiceVal = node?.ToString()?.Trim() ?? "";
                if (voiceVal.Length == 0) continue;

                string checkId = VoiceId.Parse(voiceVal).WithSpeaker(null).ToString();
                bool present = installedBareSet.Count == 0
                               || installedBareSet.Contains(voiceVal)
                               || installedBareSet.Contains(checkId)
                               || (hasUnexpandedSupertonic
                                   && VoiceId.Parse(voiceVal).Engine == VoiceEngine.Supertonic
                                   && installedBareSet.Any(x => x.StartsWith("supertonic:", StringComparison.OrdinalIgnoreCase)));

                var clearBtn = new Button { Content = "Clear mapping" };
                AutomationProperties.SetName(clearBtn, $"Clear mapping for {langKey}");
                string capturedKey = langKey;
                clearBtn.Click += async (_, _) => await ClearLanguageVoiceAsync(capturedKey);

                string label = present
                    ? $"{langKey}  →  {voiceVal}"
                    : $"{langKey}  →  {voiceVal}  (not installed — falls back to default voice)";
                var mappingText = Cell(label, opacity: present ? 0.9 : 0.7, wrap: true);
                mappingText.Margin = new Thickness(0, 0, 8, 0);
                var mappingRow = new Grid
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ColumnDefinitions =
                    {
                        new ColumnDefinition(1, GridUnitType.Star),
                        new ColumnDefinition(GridLength.Auto),
                    },
                };
                Grid.SetColumn(mappingText, 0);
                Grid.SetColumn(clearBtn, 1);
                mappingRow.Children.Add(mappingText);
                mappingRow.Children.Add(clearBtn);
                _languageMappings.Children.Add(mappingRow);
            }
        }
    }

    private async Task SaveLanguageRoutingControlsAsync()
    {
        if (_settingsPath is not { } path)
        {
            _statusSeq++;
            _status.Text = "cannot write settings — no daemon answered `config`.";
            return;
        }

        try
        {
            var root = SettingsFile.Read(path);
            root.Set(SettingsSchema.AutoDetectLanguageKey, JsonValue.Create(_autoDetectLanguage.IsChecked == true));

            var scripts = root[SettingsSchema.ScriptLanguagesKey] as JsonObject ?? new JsonObject();
            string cyrl = (_cyrlLanguage.SelectedItem as PickerRow)?.Value ?? "";
            string hani = (_haniLanguage.SelectedItem as PickerRow)?.Value ?? "";

            if (cyrl.Length > 0) scripts["Cyrl"] = cyrl;
            else scripts.Remove("Cyrl");

            if (hani.Length > 0) scripts["Hani"] = hani;
            else scripts.Remove("Hani");

            root.Set(SettingsSchema.ScriptLanguagesKey, scripts.Count > 0 ? scripts : null);
            SettingsFile.Write(path, root);
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        LoadLanguageRoutingFromSettings();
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
            var root = SettingsFile.Read(path);
            var map = root[SettingsSchema.LanguageVoicesKey] as JsonObject ?? new JsonObject();
            map[lang] = voice;
            root[SettingsSchema.LanguageVoicesKey] = map;
            SettingsFile.Write(path, root);
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        LoadLanguageRoutingFromSettings();
        _statusSeq++;
        _status.Text = $"mapped {lang} to {voice}.";
    }

    private async Task ClearLanguageVoiceAsync(string langKey)
    {
        if (_settingsPath is not { } path) return;

        try
        {
            var root = SettingsFile.Read(path);
            if (root[SettingsSchema.LanguageVoicesKey] is JsonObject map)
            {
                map.Remove(langKey);
                root.Set(SettingsSchema.LanguageVoicesKey, map.Count > 0 ? map : null);
            }
            SettingsFile.Write(path, root);
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        LoadLanguageRoutingFromSettings();
        _statusSeq++;
        _status.Text = $"cleared voice mapping for {langKey}.";
    }

    // ------------------------------------------------------------------ actions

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
            var root = SettingsFile.Read(path);

            // One helper, shared with the Tune tab's picker, so the two writers
            // cannot disagree about what choosing a voice means. See SetVoice for
            // why DefaultVoice moves for a Supertonic style and not for a Piper
            // voice.
            root.SetVoice(qualifiedId);
            SettingsFile.Write(path, root);
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"could not write {path}: {ex.Message}";
            return;
        }

        // No verb needed: the daemon notices the mtime and re-reads. The refresh
        // is so the dot moves now rather than at the next press.
        await RefreshAsync($"{qualifiedId} will be used from the next utterance.", force: true);
    }

    private async Task RemoveAsync(VoiceEntry v)
    {
        if (_removing) return;
        _removing = true;
        try
        {
            var reply = await _client.SendAsync(new Request
            {
                Verb = RequestVerb.VoiceRemove,
                Voice = v.Id,
            });

            // The daemon refuses to remove the configured default, and that refusal
            // is the useful one — it is shown rather than swallowed, and the fix is
            // to click Use on another row first.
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
            : await ConfirmLicenceAsync(v);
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
                new Request
                {
                    Verb = RequestVerb.VoiceInstall,
                    Voice = v.Id,
                    AcceptLicence = true,
                },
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

            if (final is null)
            {
                status = "the daemon closed the connection mid-download.";
                return;
            }

            status = final.Voice?.Message ?? final.Error ?? "install finished.";

            // Calibration continues in the background after the reply, so the row
            // is refreshed and the notice kept: the voice works now, and its rate
            // is approximate for the next few seconds.
            if (final.Notice is { } notice) status += "  " + notice;
        }
        catch (Exception ex)
        {
            status = $"install failed: {ex.Message}";
        }
        finally
        {
            ++_installSeq;
            _tracker.Complete();
            _activeRow = null;
            await RefreshAsync(status, force: true);
        }
    }

    /// <summary>
    /// Show this voice's terms and require an explicit acceptance.
    ///
    /// <para>Trap 7, in front of the user rather than in a comment: the engine's
    /// licence and the voices' are two different axes, each voice differs, and
    /// three of the ones on offer are NonCommercial. The daemon refuses an
    /// install without the acceptance flag, so this dialog is the only thing that
    /// can honestly set it.</para>
    /// </summary>
    private async Task<bool> ConfirmLicenceAsync(VoiceEntry v)
    {
        var accepted = new TaskCompletionSource<bool>();

        var agree = new CheckBox { Content = "I accept these terms" };
        var download = new Button { Content = "Download", IsEnabled = false };
        var cancel = new Button { Content = "Cancel" };

        agree.IsCheckedChanged += (_, _) => download.IsEnabled = agree.IsChecked == true;

        var dialog = new Window
        {
            Title = $"{v.Id} — licence",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var licenceNote = new TextBlock
        {
            Text = v.LicenceClass == "nc"
                ? "This voice is licensed for NON-COMMERCIAL use only. That is a term on "
                  + "what you may do with the audio it produces, not on this program."
                : "The voice's terms are its own, and separate from this program's licence.",
            TextWrapping = TextWrapping.Wrap,
        };
        if (v.LicenceClass == "nc") licenceNote.Foreground = Brushes.OrangeRed;

        var summaryBits = new List<string>();
        if (!string.IsNullOrWhiteSpace(v.Language)) summaryBits.Add(v.Language);
        if (!string.IsNullOrWhiteSpace(v.Quality)) summaryBits.Add(v.Quality);
        if (v.Bytes is > 0) summaryBits.Add(FormatSize(v.Bytes.Value));
        int confirmRam = v.EstimatedRamMb ?? EngineCapabilities.ForOrNull(v.Engine)?.EstimatedRamMb() ?? 0;
        if (confirmRam > 0) summaryBits.Add($"~{confirmRam} MB RAM");
        if (v.SampleRate is > 0) summaryBits.Add($"at {v.SampleRate.Value / 1000} kHz");
        string headerSummary = summaryBits.Count > 0 ? $"{v.Id} — {string.Join(", ", summaryBits)}" : v.Id;

        var body = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = headerSummary,
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock
                {
                    Text = v.Licence ?? "",
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = FontWeight.Bold,
                },
                new TextBlock
                {
                    Text = v.LicenceUrl ?? "",
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7,
                },
                licenceNote,
                agree,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancel, download },
                },
            },
        };

        dialog.Content = body;
        download.Click += (_, _) => { accepted.TrySetResult(true); dialog.Close(); };
        cancel.Click += (_, _) => { accepted.TrySetResult(false); dialog.Close(); };
        dialog.Closed += (_, _) => accepted.TrySetResult(false);

        if (TopLevel.GetTopLevel(this) is Window owner) await dialog.ShowDialog(owner);
        else dialog.Show();

        return await accepted.Task;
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
            // Refuse overwriting a built-in catalog BlueTTS voice.
            foreach (var v in p.Available)
            {
                if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(VoiceId.Parse(v.Id).Bare, bare, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            foreach (var v in p.Installed)
            {
                if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(VoiceId.Parse(v.Id).Bare, bare, StringComparison.OrdinalIgnoreCase)
                    && !(v.Name ?? "").Contains("(cloned)", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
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
            : await PromptCloneVoiceDialogAsync(clonerInstalled);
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
        try
        {
            wavPath = rawWav.Length > 0 ? Path.GetFullPath(rawWav) : "";
        }
        catch
        {
            wavPath = "";
        }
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
                new Request
                {
                    Verb = RequestVerb.VoiceClone,
                    Voice = bare,
                    Text = wavPath,
                    AcceptLicence = choice.Value.AcceptLicence ? true : null,
                },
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
        catch (Exception ex)
        {
            status = $"voice clone failed: {ex.Message}";
        }
        finally
        {
            ++_installSeq;
            _tracker.Complete();
            await RefreshAsync(status, force: true);
        }
    }

    private async Task<(string Name, string WavPath, bool AcceptLicence)?> PromptCloneVoiceDialogAsync(bool clonerInstalled)
    {
        var tcs = new TaskCompletionSource<(string Name, string WavPath, bool AcceptLicence)?>();

        var nameBox = new TextBox { Watermark = "e.g. my_voice" };
        var wavBox = new TextBox { Watermark = "Path to local clean 8–10 s WAV file", Width = 360 };
        var browse = new Button { Content = "Browse…" };
        var agree = new CheckBox
        {
            Content = "I accept the MIT licence to download reference_encoder.onnx (~129 MB) once",
            IsChecked = clonerInstalled,
            IsVisible = !clonerInstalled,
        };
        var errLabel = new TextBlock { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var cloneBtn = new Button { Content = "Clone voice", IsEnabled = false };
        var cancelBtn = new Button { Content = "Cancel" };

        void UpdateEnabled()
        {
            bool nameOk = IsAllowedCloneName(VoiceId.Parse(nameBox.Text ?? "").Bare);
            bool wavOk = !string.IsNullOrWhiteSpace(wavBox.Text);
            bool licOk = clonerInstalled || agree.IsChecked == true;
            cloneBtn.IsEnabled = nameOk && wavOk && licOk;
        }

        nameBox.TextChanged += (_, _) => UpdateEnabled();
        wavBox.TextChanged += (_, _) => UpdateEnabled();
        agree.IsCheckedChanged += (_, _) => UpdateEnabled();

        var dialog = new Window
        {
            Title = "Clone Voice (BlueTTS V3 — offline)",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        browse.Click += async (_, _) =>
        {
            try
            {
                var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Select reference WAV clip (8–10 s clean speech)",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("WAV audio") { Patterns = ["*.wav", "*.WAV"] },
                    ],
                });
                if (files.Count > 0)
                    wavBox.Text = files[0].TryGetLocalPath() ?? files[0].Path.LocalPath;
            }
            catch (Exception ex)
            {
                errLabel.Text = ex.Message;
                errLabel.IsVisible = true;
            }
        };

        cloneBtn.Click += (_, _) =>
        {
            string bare = VoiceId.Parse(nameBox.Text ?? "").Bare.Trim();
            string wav = wavBox.Text?.Trim() ?? "";
            if (!File.Exists(wav))
            {
                errLabel.Text = $"WAV file not found: {wav}";
                errLabel.IsVisible = true;
                return;
            }
            tcs.TrySetResult((bare, wav, clonerInstalled || agree.IsChecked == true));
            dialog.Close();
        };
        cancelBtn.Click += (_, _) => { tcs.TrySetResult(null); dialog.Close(); };
        dialog.Closed += (_, _) => tcs.TrySetResult(null);

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = "Create a local BlueTTS voice style from a clean 8–10 second WAV recording. "
                           + "Everything runs offline on this machine and writes models/bluetts/voices/<name>.json.",
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock { Text = "Voice name (letters, digits, hyphens, underscores):" },
                nameBox,
                new TextBlock { Text = "Reference WAV file:" },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { wavBox, browse },
                },
                agree,
                errLabel,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancelBtn, cloneBtn },
                },
            },
        };

        if (TopLevel.GetTopLevel(this) is Window owner) await dialog.ShowDialog(owner);
        else dialog.Show();

        return await tcs.Task;
    }
}
