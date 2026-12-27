using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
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
        _engineFilter.SelectionChanged += (_, _) => { if (!_loading) Render(); };
        _language.SelectionChanged += (_, _) => { if (!_loading) RenderAvailable(); };
        _quality.SelectionChanged += (_, _) => { if (!_loading) RenderAvailable(); };

        refresh.SetValue(DockPanel.DockProperty, Dock.Left);
        refresh.Margin = new Thickness(0, 0, 8, 0);

        Content = new ScrollViewer
        {
            Content = Ui.Page(
                new DockPanel
                {
                    Children = { refresh, _status },
                },
                Heading("INSTALLED"),
                _installed,
                new StackPanel
                {
                    Spacing = 6,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children =
                    {
                        Heading("LANGUAGE VOICES"),
                        Ui.Label("Route each script in multilingual text to its own installed voice (saved to data/settings.json)."),
                        _autoDetectLanguage,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children =
                            {
                                new TextBlock { Text = "Cyrillic:", VerticalAlignment = VerticalAlignment.Center },
                                _cyrlLanguage,
                                new TextBlock { Text = "CJK Han:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) },
                                _haniLanguage,
                            },
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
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
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children =
                    {
                        Heading("AVAILABLE"),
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
                return;
            }

            _payload = payload;
            _settingsPath = config?.Config is { } c ? Path.Combine(c.DataDir, "settings.json") : null;
            LoadLanguageRoutingFromSettings();

            var languages = payload.Available
                .Select(v => v.Language)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Distinct()
                .OrderBy(l => l, StringComparer.CurrentCulture)
                .ToList();
            languages.Insert(0, "all languages");

            var engines = payload.Installed.Concat(payload.Available)
                .Select(v => v.Engine)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(EngineOrder)
                .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();
            engines.Insert(0, "all engines");

            var standardTiers = new[] { "high", "medium", "low", "x_low" };
            var availableTiers = payload.Available
                .Select(v => v.Quality)
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Select(q => q!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var tiers = new List<string> { "any tier" };
            foreach (string t in standardTiers)
                if (availableTiers.Count == 0 || availableTiers.Contains(t, StringComparer.OrdinalIgnoreCase))
                    tiers.Add(t);
            foreach (string t in availableTiers
                .Where(q => !standardTiers.Contains(q, StringComparer.OrdinalIgnoreCase))
                .OrderBy(q => q, StringComparer.OrdinalIgnoreCase))
                tiers.Add(t);

            _loading = true;
            try
            {
                string? chosenEngine = _engineFilter.SelectedItem as string;
                _engineFilter.ItemsSource = engines;
                _engineFilter.SelectedItem = chosenEngine is not null && engines.Contains(chosenEngine) ? chosenEngine : engines[0];

                string? chosen = _language.SelectedItem as string;
                _language.ItemsSource = languages;
                _language.SelectedItem = chosen is not null && languages.Contains(chosen) ? chosen : languages[0];

                string? chosenTier = _quality.SelectedItem as string;
                _quality.ItemsSource = tiers;
                _quality.SelectedItem = chosenTier is not null
                    ? tiers.FirstOrDefault(t => string.Equals(t, chosenTier, StringComparison.OrdinalIgnoreCase)) ?? tiers[0]
                    : tiers[0];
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
        var desc = EngineCapabilities.For(engineKey);
        return new TextBlock
        {
            Text = $"{desc.DisplayName} ({count})",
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

        _notes.Text = string.Join("\n", (payload.Notes ?? Array.Empty<string>())
            .Prepend($"store: {payload.StoreRoot}"));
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
            (language == "all languages" || v.Language == language) &&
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
        var desc = EngineCapabilities.For(v.Engine);
        var bits = new List<string> { desc.DisplayName };
        if (v.Quality is { } q) bits.Add(q);
        if (v.Language is { } lang) bits.Add(lang);
        if (v.SampleRate is { } rate) bits.Add($"{rate / 1000} kHz");
        if (v.Bytes is > 0) bits.Add(FormatSize(v.Bytes.Value));
        int ramMb = v.EstimatedRamMb ?? desc.EstimatedRamMb();
        if (ramMb > 0) bits.Add($"~{ramMb} MB RAM");
        if (v.Licence is { } lic) bits.Add(lic);

        // "styles" and "speakers" are not the same thing and the row should not
        // pretend they are: a style is a separate voice file, a speaker is a sid
        // inside one graph.
        if (v.Speakers is > 1)
            bits.Add($"{v.Speakers} {(desc.ExpandsStylesAsVoices ? "styles" : "speakers")}");

        // Worth its own mark rather than a footnote: until the curve is measured
        // a requested rate is served by the reciprocal and can be 20% out, which
        // is audible and would otherwise have no name.
        if (v.Calibrated == false) bits.Add("not yet calibrated");

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = v.IsDefault ? "●" : "○",
                    Width = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    [AutomationProperties.NameProperty] = v.IsDefault ? "default voice" : "not the default voice",
                },
                Column(v.Id, IdWidth - 22, v.IsDefault ? FontWeight.Bold : FontWeight.Normal),
                Column(string.Join(" · ", bits), InstalledDetailsWidth, opacity: 0.7),
            },
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        // A voice holding more than one speaker needs somewhere to choose, and
        // this is it — en_GB-vctk-medium has 109. The choice rides in the id as a
        // #N suffix rather than in a setting of its own, so it cannot outlive the
        // voice it describes. Supertonic's styles are not speakers and are not
        // offered here: each is its own voice file, and the Voices tab lists the
        // family as one row.
        ComboBox? speakers = null;
        if (desc.SupportsSpeakers && v.Speakers is > 1)
        {
            var names = v.SpeakerNames is { Count: > 0 } given
                ? given.Select((n, i) => $"{i}: {n}").ToList()
                // A hand-installed voice the catalog does not carry has a count
                // from its config and no names. Numbers still let it be used.
                : Enumerable.Range(0, v.Speakers.Value).Select(i => i.ToString()).ToList();

            speakers = new ComboBox { ItemsSource = names, Width = 160 };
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

        // ONLY WHERE THERE IS A SPEAKER TO CARRY. Which voice speaks is chosen
        // in the Tune tab, in one place, with the engine and language above it;
        // a second Use button on every row was the same decision offered twice
        // and the two could disagree. What Tune has no answer for is a voice
        // with 904 speakers you want to AUDITION before adopting — Sample is
        // here, next to the dropdown — so Use survives exactly where it says
        // something Tune's picker cannot: this voice, with this speaker.
        if (speakers is not null)
        {
            var use = new Button { Content = "Use" };
            AutomationProperties.SetName(use, $"Use {v.Id}");
            use.Click += async (_, _) => await UseAsync(Chosen());
            buttons.Children.Add(use);
        }

        var sample = new Button { Content = "Sample" };
        AutomationProperties.SetName(sample, $"Sample {v.Id}");
        sample.Click += async (_, _) =>
        {
            int statusSeq = ++_statusSeq;
            var reply = await _client.SendAsync(new Request
            {
                Verb = RequestVerb.Seek,
                Offset = 0,
                Voice = Chosen(),
                Text = SampleText(v),
            });
            if (statusSeq != _statusSeq) return;
            if (reply is null) { _statusSeq++; _status.Text = "no daemon is running — the next hotkey press starts one."; }
            else if (!reply.Ok) { _statusSeq++; _status.Text = reply.Error ?? "the daemon refused to speak."; }
        };
        buttons.Children.Add(sample);

        // Supertonic has no Remove: it is the product's default engine and one
        // shared model set, and a button that deleted 383 MB of it from a voice
        // list would be a different feature wearing this one's clothes.
        if (!string.Equals(v.Engine, EngineCapabilities.Supertonic.Key, StringComparison.OrdinalIgnoreCase))
        {
            var remove = new Button { Content = "Remove" };
            AutomationProperties.SetName(remove, $"Remove {v.Id}");
            remove.Click += async (_, _) => await RemoveAsync(v);
            buttons.Children.Add(remove);
        }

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
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.7,
        };
        // Only assign Foreground for non-commercial warnings; setting null in Avalonia 11
        // sets a LocalValue(null) that overrides theme inheritance and renders blank text.
        if (v.LicenceClass == "nc") licence.Foreground = Brushes.OrangeRed;
        if (!string.IsNullOrEmpty(v.Licence)) ToolTip.SetTip(licence, v.Licence);

        var progress = new ProgressBar { Width = 160, Minimum = 0, Maximum = 1, IsVisible = false };
        AutomationProperties.SetName(progress, $"Download progress for {v.Id}");
        var progressText = Ui.Label("");

        var install = new Button { Content = "Download" };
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

        // FIXED COLUMNS, and the button before the licence. The licence text runs
        // from nothing to a full Creative Commons URL, so with it in front every
        // Download landed somewhere different, which is the first thing the
        // store screenshot showed (2026-09-26). The id and the details are
        // trimmed to their column, with the whole text on hover.
        var detailBits = new List<string>();
        var availDesc = EngineCapabilities.For(v.Engine);
        if (!string.IsNullOrWhiteSpace(v.Quality)) detailBits.Add(v.Quality);
        if (v.SampleRate is > 0) detailBits.Add($"{v.SampleRate.Value / 1000} kHz");
        if (v.Bytes is > 0) detailBits.Add(FormatSize(v.Bytes.Value));
        int availRam = v.EstimatedRamMb ?? availDesc.EstimatedRamMb();
        if (availRam > 0) detailBits.Add($"~{availRam} MB RAM");
        var details = string.Join(" · ", detailBits);
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                Column(v.Id, IdWidth),
                Column(details, DetailsWidth, opacity: 0.7),
                install,
                progress,
                progressText,
                licence,
            },
        };
    }

    // The row's columns. The ● and its spacing make up the 22 an installed row's
    // id gives back, so the two lists' columns start at the same x.
    private const double IdWidth = 300;
    private const double DetailsWidth = 210;
    private const double InstalledDetailsWidth = 420;

    /// <summary>One fixed-width cell: trimmed with an ellipsis, the whole text on hover.</summary>
    private static TextBlock Column(string text, double width, FontWeight weight = FontWeight.Normal, double opacity = 1)
    {
        var cell = new TextBlock
        {
            Text = text,
            Width = width,
            FontWeight = weight,
            Opacity = opacity,
            TextTrimming = TextTrimming.CharacterEllipsis,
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
    private static string SampleText(VoiceEntry v)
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
        return VoiceSampleText.ForLanguage(lang, tuneTest: false);
    }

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
        if (_payload is { } payload)
        {
            foreach (var entry in payload.Installed)
            {
                if (EngineCapabilities.For(entry.Engine).ExpandsStylesAsVoices
                    && entry.SpeakerNames is { Count: > 0 } styles)
                {
                    foreach (string style in styles)
                    {
                        string qualified = VoiceId.ForSupertonic(style).ToString();
                        voiceRows.Add(new PickerRow(qualified, qualified));
                        installedBareSet.Add(qualified);
                    }
                }
                else
                {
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
                               || (VoiceId.Parse(voiceVal).Engine == VoiceEngine.Supertonic
                                   && installedBareSet.Any(x => x.StartsWith("supertonic:", StringComparison.OrdinalIgnoreCase)));

                var clearBtn = new Button { Content = "Clear mapping" };
                AutomationProperties.SetName(clearBtn, $"Clear mapping for {langKey}");
                string capturedKey = langKey;
                clearBtn.Click += async (_, _) => await ClearLanguageVoiceAsync(capturedKey);

                string label = present
                    ? $"{langKey}  →  {voiceVal}"
                    : $"{langKey}  →  {voiceVal}  (not installed — falls back to default voice)";
                _languageMappings.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        Column(label, IdWidth + DetailsWidth, opacity: present ? 0.9 : 0.7),
                        clearBtn,
                    },
                });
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
        RenderAvailable();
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
        int confirmRam = v.EstimatedRamMb ?? EngineCapabilities.For(v.Engine).EstimatedRamMb();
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
}
