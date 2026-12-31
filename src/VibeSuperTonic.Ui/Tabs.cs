using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The four tabs that are views over <c>status</c> and <c>config</c>. They share
/// a file because they share a shape — ask a verb, render the reply — and
/// splitting four thin readers across four files would suggest four ideas.
/// </summary>
internal static class Ui
{
    public static TextBlock Label(string text) => new()
    {
        Text = text,
        Opacity = 0.7,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock Body(string text = "") => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontFamily = new FontFamily("monospace"),
    };

    public static StackPanel Page(params Control[] children)
    {
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }
}

/// <summary>
/// What this daemon is, where it read its configuration, and what it made of it.
/// Monitor folded into here: there is one daemon, and "which host is speaking"
/// stopped being a question when the N SAPI hosts went away. Its live numbers are
/// the <see cref="DiagnosticsPanel"/> at the bottom.
/// </summary>
public sealed class StatusTab : UserControl
{
    private readonly DaemonClient _client;
    private readonly ReaderTab _reader;
    private readonly TextBlock _body = Ui.Body();
    private int _refreshSeq;

    public StatusTab(DaemonClient client, ReaderTab reader)
    {
        _client = client;
        _reader = reader;

        var refresh = new Button { Content = "Refresh", HorizontalAlignment = HorizontalAlignment.Left };
        refresh.Click += async (_, _) => await RefreshAsync();

        Content = new ScrollViewer { Content = Ui.Page(refresh, _body, new Separator(), new DiagnosticsPanel(client)) };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        int seq = ++_refreshSeq;
        var status = await _client.SendAsync(new Request { Verb = RequestVerb.Status });
        if (seq != _refreshSeq) return;

        if (status?.Status is not { } s)
        {
            _body.Text = "no daemon is running.\n\n"
                       + "the next hotkey press starts one; this window reconnects by itself.";
            return;
        }

        var configTask = _client.SendAsync(new Request { Verb = RequestVerb.Config });
        var voicesTask = _client.SendAsync(new Request { Verb = RequestVerb.Voices });
        await Task.WhenAll(configTask, voicesTask);
        if (seq != _refreshSeq) return;

        var config = configTask.Result;
        var voices = voicesTask.Result;

        if (config?.Config is not { } c)
        {
            _body.Text = "no daemon is running.\n\n"
                       + "the next hotkey press starts one; this window reconnects by itself.";
            return;
        }

        string benchmark = c.Benchmark is { } b
            ? FormatBenchmarkSummary(b)
            : "never measured on this machine — run `vst-ctl benchmark`";

        // The reason travels with the number. "cpu, 2 threads (benchmark
        // 2026-08-17)" and "cpu, 4 threads (20% of 20 logical processors, never
        // benchmarked)" are the same field answered two different ways, and only
        // one of them is a measurement.
        string residentLine = s.ResidentModelMb is > 0 && s.MaxResidentModelMb is > 0
            ? $"\nmodels ram  ~{s.ResidentModelMb} / {s.MaxResidentModelMb} MB budget"
              + (s.LoadedEngines is { Count: > 0 } loaded ? $" ({string.Join(", ", loaded)})" : "")
            : "";

        string stepsLine = EngineCapabilities.TryGet(s.Engine, out var stepsDesc) && stepsDesc.SupportsDiffusionSteps
            ? $"\nsteps       {c.TotalStep}"
            : "";

        _body.Text = $"""
            daemon      {s.Version}, {s.State}{(s.Paused ? " (paused)" : "")}
            model       {(s.ModelLoaded ? "loaded" : "not loaded yet")}
            voice       {s.Voice}{EngineSuffix(s)}
            output      {Rate(voices, s)}{residentLine}

            inference   {c.Provider}, {StatusFormat.FormatThreads(c.IntraOpThreads)} ({c.ThreadsReason})
            benchmark   {benchmark}

            base dir    {c.BaseDir}
            data dir    {c.DataDir}{(c.DataDirWritable ? "" : "   (NOT writable)")}
            models      {c.ModelsRoot}
            settings    {(c.SettingsFound ? "found" : "not found — defaults in use")}
            rules       {c.RuleCount} loaded, {(c.RulesEnabled ? "applied" : "disabled")}

            chunking    {c.MinChunkChars}–{c.MaxChunkChars} chars, {c.InterChunkSilenceMs} ms between chunks{stepsLine}

            acknowledge → painted   {Latency()}
            {string.Join("\n", c.Notes.Select(n => "note        " + n))}
            """;
    }

    /// <summary>
    /// Which engine will speak, and the language only when it means something.
    ///
    /// <para>A Supertonic voice takes a language per utterance and a Piper voice
    /// IS one, so "en_US-ljspeech-high / en" would report a setting that the
    /// voice cannot be asked to honour — see the Tune tab, which greys the field
    /// for the same reason.</para>
    /// </summary>
    private static string EngineSuffix(StatusPayload s)
    {
        if (!EngineCapabilities.TryGet(s.Engine, out var desc))
        {
            string unknownLabel = string.IsNullOrWhiteSpace(s.Engine) ? "unknown" : s.Engine;
            return $"   ({unknownLabel})";
        }
        string prec = !string.IsNullOrWhiteSpace(s.Precision) && desc.SupportsPrecisionOverride
            ? $", {s.Precision}"
            : "";
        string engLabel = s.Engine ?? desc.Key;
        return desc.SupportsPerUtteranceLanguage
            ? $" / {s.Language}   ({engLabel}{prec})"
            : $"   ({engLabel}{prec})";
    }

    internal static string FormatBenchmarkSummary(BenchmarkSummary b)
    {
        string date = b.MeasuredUtc.Length >= 10 ? b.MeasuredUtc[..10] : b.MeasuredUtc;
        string threads = StatusFormat.FormatThreads(b.Threads);
        string status = b.Applied
            ? "applied"
            : b.Staleness is { Count: > 0 }
                ? $"not applied: {string.Join("; ", b.Staleness)}"
                : "not applied";
        return $"{date} — {b.Provider}, {threads} ({status})";
    }

    /// <summary>
    /// The rate the sink is tuned to, which since P3 is the VOICE's own rate
    /// rather than a constant.
    ///
    /// <para>Worth reporting for exactly that reason: 44.1 kHz used to be a
    /// property of the program and is now a property of whichever voice is
    /// selected, so "why does this voice sound different" has an answer here
    /// instead of nowhere.</para>
    /// </summary>
    private static string Rate(Response? voices, StatusPayload s)
    {
        var installed = voices?.Voices?.Installed;
        VoiceEntry? entry = null;
        if (installed is not null)
        {
            string activeBase = string.IsNullOrWhiteSpace(s.Voice)
                ? ""
                : VoiceId.Parse(s.Voice).WithSpeaker(null).ToString();
            bool statusExpandsStyles = EngineCapabilities.TryGet(s.Engine, out var statusDesc)
                && statusDesc.ExpandsStylesAsVoices;
            entry = installed.FirstOrDefault(v =>
                !string.IsNullOrWhiteSpace(s.Voice)
                && (string.Equals(v.Id, s.Voice, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(VoiceId.Parse(v.Id).WithSpeaker(null).ToString(), activeBase, StringComparison.OrdinalIgnoreCase)
                    || (statusExpandsStyles
                        && EngineCapabilities.TryGet(v.Engine, out var entryDesc)
                        && entryDesc.ExpandsStylesAsVoices
                        && string.Equals(v.Engine, s.Engine, StringComparison.OrdinalIgnoreCase))))
                ?? installed.FirstOrDefault(v => v.IsDefault);
        }
        if (entry?.SampleRate is not { } rate) return "unknown";

        string calibration = EngineCapabilities.TryGet(entry.Engine, out var entryCap)
                             && entryCap.SpeedMode == EngineSpeedMode.CalibratedLengthScale
                             && entry.Calibrated == false
            ? "   (rate curve not yet measured — a requested speed is approximate)"
            : "";

        return $"{rate} Hz{calibration}";
    }

    /// <summary>
    /// The half of Phase 6's latency criterion this process can see. The other
    /// half — press → acknowledge — was measured at 28 ms in Phase 3 and belongs
    /// to the daemon. Two numbers that can each be wrong on their own beat one
    /// number nothing can check.
    /// </summary>
    private string Latency() => double.IsNaN(_reader.LastPaintLatencyMs)
        ? "nothing has been read yet this session"
        : $"{_reader.LastPaintLatencyMs:F1} ms (last utterance)";
}

/// <summary>What this is and how it is driven.</summary>
public sealed class AboutTab : UserControl
{
    /// <summary>
    /// Kept in step with the Windows Control Panel's About tab, deliberately:
    /// two products out of one repository, and a user who reads one of them
    /// should not learn something different from the other. What differs between
    /// the two screens is only what is genuinely different — how the engine is
    /// hosted, and which GPU providers exist on that platform.
    ///
    /// <para>What is IN FORCE lives on the Status tab, which asks the daemon.
    /// This screen says what the product is, and it must not paraphrase a live
    /// value: an About tab claiming "CUDA" while the machine is on battery would
    /// be wrong in exactly the way the provider work exists to prevent.</para>
    /// </summary>
    private readonly DaemonClient? _client;
    private readonly TextBlock _updateStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hygieneStatus = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private readonly Button _checkBtn = new() { Content = "Check for updates" };
    private readonly Button _applyBtn = new() { Content = "Update & restart", IsVisible = false };
    private readonly Button _releaseBtn = new() { Content = "Open release page", IsVisible = false };
    private readonly Button _previewHygieneBtn = new() { Content = "Preview cleanup" };
    private readonly Button _runHygieneBtn = new() { Content = "Clean up old files" };
    private readonly ComboBox _modeBox = new() { MinWidth = 240 };
    private readonly ComboBox _intervalBox = new() { MinWidth = 140 };
    private readonly CheckBox _prereleaseBox = new() { Content = "Include pre-release builds" };
    private readonly CheckBox _autoCleanBox = new() { Content = "Clean up leftover caches and backups automatically after updates" };
    private readonly CheckBox _keepRollbackBox = new() { Content = "Keep previous AppImage backup after updating" };
    private readonly TextBlock _saveNote = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap };

    private string? _settingsPath;
    private UpdateCheckResult? _lastUpdate;
    private bool _loadingOptions;

    private static readonly (string Mode, string Label)[] ModeChoices =
    [
        (UpdateModes.Notify, "Check automatically and ask before updating"),
        (UpdateModes.Auto, "Update automatically when idle (AppImage)"),
        (UpdateModes.Off, "Off (manual checks only)"),
    ];

    private static readonly (int Hours, string Label)[] IntervalChoices =
    [
        (24, "Every day"),
        (72, "Every 3 days"),
        (168, "Every week"),
    ];

    public AboutTab(DaemonClient? client = null)
    {
        _client = client;
        string version = AppVersion.Current();

        var page = Ui.Page(
            new TextBlock { Text = "VibeSuperTonic", FontSize = 20, FontWeight = FontWeight.SemiBold });

        if (_client is not null)
        {
            page.Children.Add(BuildUpdatesAndMaintenanceSection());
            page.Children.Add(new Separator());
            AttachedToVisualTree += async (_, _) => await LoadUpdateSectionAsync();
        }

        page.Children.Add(Ui.Body($"""
                    Reads what you select, out loud, in a neural voice that runs entirely on
                    this machine. Nothing is sent anywhere.

                    window      {version}

                    Select text anywhere and press the hotkey. The engine loads itself on the
                    first press and stays resident afterwards; nothing starts at login unless
                    you ran ./install.sh --autostart.

                    This window is a client. Everything it does, `vst-ctl` does too — and
                    the tray icon belongs to the engine, so it is there whether this window
                    is open or not.

                    SPEED. The engine measures this machine and uses what it measured:
                    `vst-ctl benchmark`, or the button on the Tune tab, tries every thread
                    count worth trying and keeps the whole table in data/benchmark.json. It
                    applies to the next thing you ask it to read — no restart.

                    An NVIDIA GPU can do the work instead, and on the machine this was
                    developed on it takes the wait before the first word from 802 ms to
                    77 ms. It is not in the download: run ./install-gpu.sh once, which
                    fetches about 3.1 GB, then benchmark again. An Intel GPU can too, through
                    ./install-openvino.sh (about 64 MB; not yet measured on Intel hardware).
                    Any other GPU with a Vulkan driver, AMD above all, can through
                    ./install-webgpu.sh (about 25 MB; needs libvulkan1 and a Vulkan driver,
                    not yet measured on AMD hardware), and the Status tab points an AMD
                    machine at it. ON BATTERY THE ENGINE STAYS
                    ON THE CPU — a discrete GPU is the difference between a laptop that
                    lasts an afternoon and one that does not — unless you set GpuOnBattery.
                    The Status tab says which is in force and why.

                    LICENCES. The program's own source is MIT. The Linux packages (since
                    0.2.11) are GPL-3.0-or-later as a whole, because they include espeak-ng;
                    see LICENSE-PHONEMIZER.txt. Linux packages also include the Apache-2.0
                    polyg2p G2P library for BlueTTS (see LICENSE-POLYG2P.txt). No voice models
                    are shipped in the package: Supertonic downloads on first run under
                    Supertone's OpenRAIL-M licence (LICENSE-MODELS.txt), Piper voices each
                    carry their own licence, Kokoro 82M and Phonon 31M download on demand
                    under Apache-2.0, and BlueTTS V3 downloads on demand (MIT acoustic graphs,
                    OpenRAIL-M vocoder, CC BY 4.0 voices, optional Apache-2.0 / CC BY 4.0
                    RenikudPlus Hebrew G2P) — all shown to you before download in the Voices tab.

                    https://github.com/Hananel-Hazan/VibeSuperTonic
                    """));

        Content = new ScrollViewer { Content = page };
    }

    private Control BuildUpdatesAndMaintenanceSection()
    {
        foreach (var (_, label) in ModeChoices) _modeBox.Items.Add(label);
        foreach (var (_, label) in IntervalChoices) _intervalBox.Items.Add(label);
        _modeBox.SelectedIndex = 0;
        _intervalBox.SelectedIndex = 0;
        _autoCleanBox.IsChecked = true;

        _checkBtn.Click += async (_, _) => await CheckNowAsync();
        _applyBtn.Click += async (_, _) => await ApplyNowAsync();
        _releaseBtn.Click += (_, _) =>
        {
            if (_lastUpdate?.ReleaseUrl is { Length: > 0 } url)
                UpdateBanner.OpenExternalUrl(url);
        };
        _previewHygieneBtn.Click += async (_, _) => await RunHygieneAsync(dryRun: true);
        _runHygieneBtn.Click += async (_, _) => await RunHygieneAsync(dryRun: false);

        _modeBox.SelectionChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _intervalBox.SelectionChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _prereleaseBox.IsCheckedChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _autoCleanBox.IsCheckedChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _keepRollbackBox.IsCheckedChanged += async (_, _) => await SaveUpdateOptionsAsync();

        var updateButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new Control[] { _checkBtn, _applyBtn, _releaseBtn })
        {
            b.Margin = new Thickness(0, 0, 8, 4);
            updateButtons.Children.Add(b);
        }

        var hygieneButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new Control[] { _previewHygieneBtn, _runHygieneBtn })
        {
            b.Margin = new Thickness(0, 0, 8, 4);
            hygieneButtons.Children.Add(b);
        }

        var modeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { Ui.Label("Updates:"), _modeBox, Ui.Label("Frequency:"), _intervalBox },
        };

        return new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Updates & file hygiene", FontWeight = FontWeight.SemiBold, FontSize = 15 },
                    _updateStatus,
                    updateButtons,
                    modeRow,
                    _prereleaseBox,
                    _autoCleanBox,
                    _keepRollbackBox,
                    _saveNote,
                    new Separator(),
                    new TextBlock { Text = "Storage cleanup", FontWeight = FontWeight.SemiBold },
                    _hygieneStatus,
                    hygieneButtons,
                },
            },
        };
    }

    private async Task LoadUpdateSectionAsync()
    {
        if (_client is null) return;

        var configResp = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
        if (configResp?.Config is { } cfg && !string.IsNullOrWhiteSpace(cfg.DataDir))
        {
            _settingsPath = Path.Combine(cfg.DataDir, "settings.json");
            LoadUpdateOptionsFromFile(_settingsPath);
        }

        var cached = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Text = "cached" });
        if (cached?.Update is { } u)
            ApplyUpdateStatus(u);
        else
            _updateStatus.Text = "Connect to the daemon to check for updates.";
    }

    private void LoadUpdateOptionsFromFile(string path)
    {
        _loadingOptions = true;
        try
        {
            var root = SettingsFile.Read(path);
            var upd = root[SettingsSchema.UpdatesKey] as JsonObject;
            string mode = UpdateModes.Normalize(upd?.String("Mode"));
            int interval = (int)(upd?.Number("CheckIntervalHours") ?? UpdateOptions.DefaultCheckIntervalHours);
            bool pre = upd?.Bool("IncludePrereleases") ?? false;
            bool autoClean = upd?.Bool("AutoCleanupAfterUpdate") ?? true;
            bool keepBak = upd?.Bool("KeepRollbackBackup") ?? false;

            int modeIdx = Array.FindIndex(ModeChoices, c => c.Mode == mode);
            _modeBox.SelectedIndex = modeIdx >= 0 ? modeIdx : 0;

            int intIdx = Array.FindIndex(IntervalChoices, c => c.Hours == interval);
            _intervalBox.SelectedIndex = intIdx >= 0 ? intIdx : 0;

            _prereleaseBox.IsChecked = pre;
            _autoCleanBox.IsChecked = autoClean;
            _keepRollbackBox.IsChecked = keepBak;
        }
        catch { /* leave defaults */ }
        finally { _loadingOptions = false; }
    }

    private async Task SaveUpdateOptionsAsync()
    {
        if (_loadingOptions || _client is null || string.IsNullOrWhiteSpace(_settingsPath)) return;

        try
        {
            var root = SettingsFile.Read(_settingsPath);
            var upd = root[SettingsSchema.UpdatesKey] as JsonObject ?? new JsonObject();
            int mIdx = Math.Clamp(_modeBox.SelectedIndex, 0, ModeChoices.Length - 1);
            int iIdx = Math.Clamp(_intervalBox.SelectedIndex, 0, IntervalChoices.Length - 1);

            upd["Mode"] = ModeChoices[mIdx].Mode;
            upd["CheckIntervalHours"] = IntervalChoices[iIdx].Hours;
            upd["IncludePrereleases"] = _prereleaseBox.IsChecked == true;
            upd["AutoCleanupAfterUpdate"] = _autoCleanBox.IsChecked != false;
            upd["KeepRollbackBackup"] = _keepRollbackBox.IsChecked == true;
            root[SettingsSchema.UpdatesKey] = upd;

            SettingsFile.Write(_settingsPath, root);
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
            _saveNote.Text = "Update preferences saved.";
        }
        catch (Exception ex)
        {
            _saveNote.Text = $"Could not save update preferences: {ex.Message}";
        }
    }

    private async Task CheckNowAsync()
    {
        if (_client is null) return;
        _checkBtn.IsEnabled = false;
        _updateStatus.Text = "Checking GitHub for updates...";
        try
        {
            var resp = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Force = true });
            if (resp?.Update is { } u)
                ApplyUpdateStatus(u);
            else
                _updateStatus.Text = resp?.Error ?? "Could not reach the daemon.";
        }
        finally { _checkBtn.IsEnabled = true; }
    }

    private async Task ApplyNowAsync()
    {
        if (_client is null) return;
        _applyBtn.IsEnabled = false;
        _checkBtn.IsEnabled = false;
        _updateStatus.Text = "Starting update...";
        try
        {
            var final = await _client.SendStreamingAsync(
                new Request { Verb = RequestVerb.UpdateApply, AcceptLicence = true },
                reply =>
                {
                    if (reply.UpdateProgress is { } p)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            _updateStatus.Text = !string.IsNullOrWhiteSpace(p.Message)
                                ? p.Message
                                : p.BytesTotal > 0
                                    ? $"Downloading update: {p.BytesReceived / (1024.0 * 1024.0):F1} / {p.BytesTotal / (1024.0 * 1024.0):F1} MB"
                                    : p.Stage;
                        });
                    }
                });

            if (final is null)
                _updateStatus.Text = "Daemon restarted to complete the update.";
            else if (!final.Ok)
                _updateStatus.Text = $"Update failed: {final.Error}";
            else
                _updateStatus.Text = final.Update?.StatusMessage ?? final.Notice ?? "Updated.";
        }
        finally
        {
            _applyBtn.IsEnabled = true;
            _checkBtn.IsEnabled = true;
        }
    }

    private async Task RunHygieneAsync(bool dryRun)
    {
        if (_client is null) return;
        _previewHygieneBtn.IsEnabled = false;
        _runHygieneBtn.IsEnabled = false;
        _hygieneStatus.Text = dryRun ? "Scanning store..." : "Cleaning leftover files...";
        try
        {
            var resp = await _client.SendAsync(new Request { Verb = RequestVerb.Hygiene, DryRun = dryRun });
            if (resp?.Hygiene is { } r)
            {
                string lines = r.Items.Count == 0
                    ? r.Summary
                    : r.Summary + "\n" + string.Join("\n", r.Items.Take(8).Select(i => $"• {Path.GetFileName(i.Path)} ({i.Reason})"))
                      + (r.Items.Count > 8 ? $"\n• …and {r.Items.Count - 8} more" : "");
                _hygieneStatus.Text = lines;
            }
            else
            {
                _hygieneStatus.Text = resp?.Error ?? "Could not run cleanup.";
            }
        }
        finally
        {
            _previewHygieneBtn.IsEnabled = true;
            _runHygieneBtn.IsEnabled = true;
        }
    }

    private void ApplyUpdateStatus(UpdateCheckResult u)
    {
        _lastUpdate = u;
        _updateStatus.Text = u.Ok
            ? (u.StatusMessage ?? $"Running {u.CurrentVersion}.")
            : $"Update check failed: {u.Error}";
        _applyBtn.IsVisible = u.Ok && u.UpdateAvailable && u.CanSelfUpdate;
        _releaseBtn.IsVisible = u.Ok && !string.IsNullOrWhiteSpace(u.ReleaseUrl);
    }
}
