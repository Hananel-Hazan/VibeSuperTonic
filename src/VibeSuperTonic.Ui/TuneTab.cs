using Avalonia.Automation;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The knobs, and the one place this window writes rather than asks.
///
/// <para>Every field here is a key in <c>settings.json</c>, edited through
/// <see cref="SettingsFile"/> so that saving cannot erase a key this build has
/// never heard of. Nothing is sent over the socket: the daemon notices the
/// mtime and re-reads, which is the same arrangement the Windows Control Panel
/// and engine have, and it keeps exactly one writer.</para>
///
/// <para><b>What a save does and does not reach.</b> Most values apply to the
/// next utterance. <c>MaxCpuPercent</c> does not — ORT sizes its thread pool
/// when the session is built — so the tab says so beside the field rather than
/// leaving the user to conclude the setting is broken.</para>
/// </summary>
public sealed class TuneTab : UserControl
{
    private readonly DaemonClient _client;
    private readonly TextBlock _status = Ui.Label("");
    private readonly Dictionary<string, TextBox> _fields = [];

    /// <summary>
    /// What the boxes should say, and whether anything in them is unsaved.
    ///
    /// <para><b>This tab does not decide where a value comes from, and that is
    /// deliberate.</b> Two paths used to fill these boxes — the read from disk
    /// and the scope selector — and the read ran second and always used the
    /// file's top level, so a scoped value was overwritten by the global one
    /// within the same repaint. Reported 2026-08-30 as "the volume will not
    /// stick": the file held <c>PerEngine.supertonic.VolumeTrimDb 5</c>, the box
    /// showed 0, and the next Save wrote that 0 back over the 5. It was the
    /// third bug in three days of the same family — a display disagreeing with
    /// what was saved — so the remedy is structural rather than another guard:
    /// <see cref="ScopedFields"/> derives the source from the scope, and nothing
    /// here can pass it a different one.</para>
    ///
    /// <para>It also carries the touched rule the rate bug produced: a refresh
    /// must never silently discard what somebody typed, because the read is
    /// asynchronous and lands after a person has already typed a rate. Revert is
    /// the button that discards on purpose, and it says so.</para>
    /// </summary>
    private readonly ScopedFields _state = new(["Language", "Precision", "TrimChunkEdges", "TrimLeadingSilence", .. Numbers.Select(n => n.Key)]);
    private readonly ComboBox _precision = new()
    {
        Width = 120,
        ItemsSource = EngineCapabilities.ValidPrecisions,
        SelectedIndex = 0,
    };
    private readonly Slider _pitchSlider = new()
    {
        Width = 180,
        Minimum = -6,
        Maximum = 6,
        TickFrequency = 0.5,
        IsSnapToTickEnabled = true,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly CheckBox _trimChunkEdges = new()
    {
        Content = "Trim silent edges on each synthesized chunk",
    };
    private readonly CheckBox _trimLeadingSilence = new()
    {
        Content = "Trim initial leading silence on first chunk (faster start)",
    };
    private bool _syncingPitch;
    private readonly TextBlock _benchmarkStatus = Ui.Label("");
    private readonly TextBlock _inForce = Ui.Label("");
    private readonly Button _benchmark;
    private readonly CheckBox _autoCopy = new() { Content = "Press Ctrl+C for me when the selection has not changed" };
    private readonly CheckBox _clipboardFallback = new() { Content = "Read the clipboard when I copy after selecting, or when nothing is selected" };
    private readonly CheckBox _mprisEnabled = new() { Content = "Media controls (headphones & desktop media widget, MPRIS2)" };
    private readonly CheckBox _mprisShowTextSnippet = new() { Content = "Show a short text snippet in the media widget (privacy: off by default)" };
    private readonly CheckBox _earconsEnabled = new() { Content = "Play subtle audio cues for pause/resume, speed changes, and empty selection" };

    // --- Smart speech text cleanup (settings.json → TextCleanup) ---
    private readonly CheckBox _cleanupEnabled = new() { Content = "Clean noisy formatting before speaking (URLs, Markdown, code blocks, emojis)" };
    private readonly ComboBox _cleanupCodeBlocks = new() { Width = 120, ItemsSource = new[] { "label", "skip", "literal" } };
    private readonly ComboBox _cleanupUrls = new() { Width = 120, ItemsSource = new[] { "label", "domain", "skip", "literal" } };
    private readonly ComboBox _cleanupEmails = new() { Width = 120, ItemsSource = new[] { "label", "domain", "skip", "literal" } };
    private readonly ComboBox _cleanupHashes = new() { Width = 120, ItemsSource = new[] { "short", "skip", "literal" } };
    private readonly CheckBox _cleanupMarkdown = new() { Content = "Strip Markdown formatting and keep link labels" };
    private readonly CheckBox _cleanupDividers = new() { Content = "Skip decorative dividers (====, ----) and table borders" };
    private readonly CheckBox _cleanupEmojis = new() { Content = "Strip emojis and expand PDF ligatures (fi/fl)" };
    private readonly CheckBox _cleanupTimestamps = new() { Content = "Skip chat/log timestamps and quoted email threads" };
    private readonly CheckBox _cleanupCitations = new() { Content = "Skip Wikipedia/academic citations ([1], (Smith et al., 2021))" };
    private readonly CheckBox _cleanupIdentifiers = new() { Content = "Split camelCase and snake_case code identifiers" };
    private readonly TextBox _cleanupUrlLabel = new() { Width = 160 };
    private readonly TextBox _cleanupEmailLabel = new() { Width = 160 };
    private readonly TextBox _cleanupCodeLabel = new() { Width = 160 };

    /// <summary>
    /// auto / cpu / gpu. Not a text box, because there are exactly three answers
    /// and a typo in this one silently means auto.
    /// </summary>
    private readonly ComboBox _provider = new()
    {
        Width = 120,
        ItemsSource = new[] { "auto", "cpu", "gpu" },
    };

    private readonly CheckBox _gpuOnBattery = new()
    {
        Content = "Keep using the GPU on battery",
    };

    /// <summary>
    /// Installed voices, both engines, as engine-qualified ids. A picker rather
    /// than the text box this was, because since P4 the set of valid answers is
    /// knowable — the daemon can list them — and a typo in a free-text voice
    /// field is a hotkey that refuses with a sentence about a voice nobody meant
    /// to type.
    /// </summary>
    private readonly ComboBox _voice = new() { Width = 320, MinWidth = 200 };

    /// <summary>
    /// The three levels above the voice. A flat list of everything installed is
    /// what this replaces: with the English Piper voices in, libritts and
    /// libritts_r carry 904 speakers each and vctk another 109, so "every voice
    /// and every speaker" is eighteen hundred rows with the ten Supertonic
    /// styles somewhere inside it. Each level offers only what the one above it
    /// left standing, and no control ever shows the whole catalog.
    /// </summary>
    private readonly ComboBox _engine = new() { Width = 160 };
    private readonly ComboBox _voiceLanguage = new() { Width = 220 };
    private readonly ComboBox _speaker = new() { Width = 220 };

    /// <summary>Said beside the controls a Piper voice cannot honour, and blank otherwise.</summary>
    private readonly TextBlock _engineNote = Ui.Label("");
    /// <summary>
    /// Who the settings below apply to: every voice, every voice of this engine,
    /// or this voice alone.
    ///
    /// <para>The fields always show what the CHOSEN scope resolves to, so what
    /// is on screen is what that scope will produce. Saving writes only into
    /// that scope — the numbers a voice inherits are not copied down into it,
    /// because an override that silently pins every value is one nobody can
    /// undo by changing the global setting.</para>
    /// </summary>
    private readonly ComboBox _scope = new() { Width = 320 };
    private readonly Button _clearScope = new() { Content = "Clear these overrides" };
    private readonly TextBlock _scopeNote = Ui.Label("");

    /// <summary>
    /// Reset to defaults, for the scope on screen — never "everything". Asks first,
    /// inline, because this window has no modal dialog and a second window for a
    /// yes/no is more machinery than the question deserves; the confirmation says
    /// exactly what will go, which comes from <see cref="SettingsReset.Describe"/>.
    /// </summary>
    private readonly Button _reset = new() { Content = "Reset to defaults…" };
    private readonly TextBlock _resetQuestion = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 640 };
    private readonly Button _resetYes = new() { Content = "Yes, reset" };
    private readonly Button _resetNo = new() { Content = "Cancel" };
    private readonly StackPanel _resetConfirm = new() { Spacing = 8, IsVisible = false };

    private readonly Button _test = new() { Content = "Save & test" };
    private readonly Button _stop = new() { Content = "Stop" };

    private string? _settingsPath;

    /// <summary>Suppresses the selection handler while <see cref="RefreshAsync"/> populates the picker.</summary>
    private bool _loading;
    private bool _benchmarking;
    private int _refreshSeq;
    private int _pendingForceSeq;
    private int _statusSeq;
    private Button? _measureAnyway;

    /// <summary>The last voice list, so the engine rules can read a row's details without a round trip.</summary>
    private List<VoiceEntry> _installedVoices = [];

    /// <summary>
    /// The keys this tab owns, with the units a person needs to type one. Held
    /// as a list so the control, the read and the save cannot drift apart.
    /// </summary>
    private static readonly (string Key, string Label, string Hint)[] Numbers =
    [
        ("TotalStep", "Model steps", "8 by default (Supertonic & BlueTTS). Fewer is faster and rougher."),
        ("CfgScale", "CFG scale", "4.0 by default, 0.5 to 8.0. Classifier-free guidance strength (BlueTTS only)."),
        ("EngineSpeed", "Engine speed", "1.05 by default. The model's own rate."),
        ("DspRate", "Playback rate", "1.0 by default. Time-stretch after synthesis, up to 2.0."),
        ("PitchSemitones", "Pitch (semitones)", "0 by default, -6 to +6. Shifts pitch without changing speaking speed."),
        ("RateClampCeiling", "Rate clamp ceiling",
            "1.05 by default, 1.05 to 1.50. The fastest the Supertonic model itself is asked to speak; "
            + "the rest of a fast rate is done by time-stretch instead. Above about 1.1 the model loses the "
            + "first and last words of very short sentences. Other engines do not use it."),
        ("VolumeTrimDb", "Volume trim (dB)", "0 by default."),
        ("MaxChunkChars", "Chunk maximum (characters)", "200 by default."),
        ("MinChunkChars", "Chunk minimum (characters)", "100 by default."),
        ("InterChunkSilenceMs", "Silence between chunks (ms)", "0 by default: the voice's own pause is kept at each sentence end. Anything here is added to it."),
        ("SynthesisSilenceSec", "Silence inside a chunk (s)",
            "0.3 by default, 0 to 1. Silence the engine puts between the pieces it splits one chunk into "
            + "(for Piper, between sentences) — not the gap between chunks, which is the setting above."),
        ("MaxCpuPercent", "CPU share (%)", "20 by default. Applies on the next start, not this one — and a benchmark beats it."),
        ("OnnxInterOpThreads", "ONNX inter-op threads",
            "1 by default, 1 to 16, for this machine whichever scope is showing. Threads ORT uses across "
            + "operators; one model runs at a time, so 1 is right for almost everyone and raising it only "
            + "adds scheduler overhead. Not the CPU share above, which sizes the threads inside an operator. "
            + "Supertonic rebuilds its session (about a second) before the next utterance; other loaded "
            + "engines pick up changes when next loaded."),
        ("MaxResidentModelMb", "Model RAM budget (MB)",
            "2560 by default (750 on 32-bit), 256 to 65536. Least-recently-used idle engine unloads when exceeded."),
        ("IdleUnloadSeconds", "Idle unload timeout (s)",
            "300 by default (0 disables). Automatically suppressed for 10 min after Speech Dispatcher activity."),
        ("MaxOptCacheMb", "Graph cache budget (MB)",
            "1536 by default (0 disables), up to 16384. Disk LRU cap for CPU-optimised graphs in models/.optcache/."),
    ];

    public TuneTab(DaemonClient client)
    {
        _client = client;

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

        var language = new TextBox { Width = 120 };
        AutomationProperties.SetName(language, "Language");
        _fields["Language"] = language;
        language.TextChanged += (_, _) =>
        {
            if (!_loading && (language.Text ?? "") != _state["Language"])
                _state.Typed("Language", language.Text);
        };

        // Each level rebuilds the ones below it. Guarded by _loading so filling
        // the controls during a refresh does not look like a user choosing.
        _engine.SelectionChanged += (_, _) => { if (!_loading) { _voiceTouched = true; RebuildLanguages(); } };
        _voiceLanguage.SelectionChanged += (_, _) => { if (!_loading) { _voiceTouched = true; RebuildVoices(); } };
        _voice.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            _voiceTouched = true;
            RebuildSpeakers();
            RebuildScopes();
            ApplyEngineRules();
        };
        _speaker.SelectionChanged += (_, _) => { if (!_loading) _voiceTouched = true; };

        _scope.SelectionChanged += (_, _) => { if (!_loading) ApplyScope(); };

        // The same pending-edit rule the text boxes have, for the controls the
        // refresh on every tab attach used to overwrite from the file (item 24).
        _autoCopy.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _clipboardFallback.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _mprisEnabled.IsCheckedChanged += (_, _) =>
        {
            _mprisShowTextSnippet.IsEnabled = _mprisEnabled.IsChecked == true;
            if (!_loading) _togglesTouched = true;
        };
        _mprisShowTextSnippet.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _earconsEnabled.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _cleanupEnabled.IsCheckedChanged += (_, _) =>
        {
            UpdateCleanupControlsEnabled();
            if (!_loading) _cleanupTouched = true;
        };
        _cleanupCodeBlocks.SelectionChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupUrls.SelectionChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupEmails.SelectionChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupHashes.SelectionChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupMarkdown.IsCheckedChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupDividers.IsCheckedChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupEmojis.IsCheckedChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupTimestamps.IsCheckedChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupCitations.IsCheckedChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupIdentifiers.IsCheckedChanged += (_, _) => { if (!_loading) _cleanupTouched = true; };
        _cleanupUrlLabel.TextChanged += (_, _) =>
        {
            if (!_loading && (_cleanupUrlLabel.Text ?? "") != _loadedUrlLabel) _cleanupTouched = true;
        };
        _cleanupEmailLabel.TextChanged += (_, _) =>
        {
            if (!_loading && (_cleanupEmailLabel.Text ?? "") != _loadedEmailLabel) _cleanupTouched = true;
        };
        _cleanupCodeLabel.TextChanged += (_, _) =>
        {
            if (!_loading && (_cleanupCodeLabel.Text ?? "") != _loadedCodeLabel) _cleanupTouched = true;
        };
        _gpuOnBattery.IsCheckedChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _provider.SelectionChanged += (_, _) => { if (!_loading) _togglesTouched = true; };
        _precision.SelectionChanged += (_, _) =>
        {
            if (!_loading && _precision.SelectedItem is string p && p != _state["Precision"])
                _state.Typed("Precision", p);
        };
        _trimChunkEdges.IsCheckedChanged += (_, _) =>
        {
            if (!_loading)
                _state.Typed("TrimChunkEdges", _trimChunkEdges.IsChecked == true ? "true" : "false");
        };
        _trimLeadingSilence.IsCheckedChanged += (_, _) =>
        {
            if (!_loading)
                _state.Typed("TrimLeadingSilence", _trimLeadingSilence.IsChecked == true ? "true" : "false");
        };
        _pitchSlider.ValueChanged += (_, _) =>
        {
            if (_loading || _syncingPitch || !_fields.TryGetValue("PitchSemitones", out var pitchBox)) return;
            _syncingPitch = true;
            try
            {
                double snapped = Math.Round(_pitchSlider.Value * 2.0, MidpointRounding.AwayFromZero) / 2.0;
                string formatted = snapped.ToString("0.#", CultureInfo.InvariantCulture);
                pitchBox.Text = formatted;
                if (formatted != _state["PitchSemitones"])
                    _state.Typed("PitchSemitones", formatted);
            }
            finally
            {
                _syncingPitch = false;
            }
        };
        _clearScope.Click += async (_, _) => await ClearScopeAsync();

        var grid = new StackPanel { Spacing = 8 };
        grid.Children.Add(Row("These settings apply to", _scope,
            "Choose a voice below, then decide whether what you set here is for every voice, "
            + "for that whole engine, or for that voice alone."));
        _clearScope.SetValue(DockPanel.DockProperty, Dock.Left);
        _clearScope.VerticalAlignment = VerticalAlignment.Top;
        _clearScope.Margin = new Thickness(0, 0, 8, 0);
        grid.Children.Add(new DockPanel
        {
            Children = { _clearScope, _scopeNote },
        });
        grid.Children.Add(Row("Engine", _engine,
            "Supertonic is one model set with ten styles. Piper, Kokoro, Phonon, and BlueTTS voices "
            + "download on demand; add and remove them in the Voices tab."));
        grid.Children.Add(Row("Voice language", _voiceLanguage,
            "Piper, Kokoro, and Phonon voices have a fixed language. Supertonic and BlueTTS take "
            + "the language per utterance from the Language field below."));
        grid.Children.Add(Row("Voice", _voice,
            "Each row shows its licence: a NonCommercial voice says so here, before you use it."));
        grid.Children.Add(Row("Speaker", _speaker,
            "Only for voices that carry several. LibriTTS has 904; most voices have one and "
            + "this row is hidden."));
        grid.Children.Add(Row("Language", language, "en — a Supertonic or BlueTTS language code (e.g. en, he, es, it, de, ru), not en-US."));
        grid.Children.Add(_engineNote);

        // HEAR IT. Every number on this tab is a claim about how a voice sounds,
        // and none of them can be judged by reading. It saves first because a
        // Speak request carries text, voice and language and nothing else — the
        // daemon speaks from settings.json, so testing an unsaved rate would
        // test the old one and quietly say so with the wrong voice. The button
        // says "Save & test" for that reason rather than hiding it.
        _test.Click += async (_, _) => await SaveAndTestAsync();
        _stop.Click += async (_, _) => await _client.SendAsync(new Request { Verb = RequestVerb.Stop });
        grid.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _test, _stop },
        });

        foreach (var (key, label, hint) in Numbers)
        {
            var box = new TextBox { Width = 120 };
            AutomationProperties.SetName(box, label);
            box.TextChanged += (_, _) =>
            {
                if (!_loading && (box.Text ?? "") != _state[key])
                    _state.Typed(key, box.Text);

                if (key == "PitchSemitones" && !_syncingPitch)
                {
                    _syncingPitch = true;
                    try
                    {
                        _pitchSlider.Value = double.TryParse(
                            box.Text,
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out double parsed)
                            ? Math.Clamp(parsed, -6.0, 6.0)
                            : 0.0;
                    }
                    finally
                    {
                        _syncingPitch = false;
                    }
                }
            };
            _fields[key] = box;
            var row = Row(label, box, hint);
            if (key == "PitchSemitones" && row is DockPanel dock)
            {
                _pitchSlider.SetValue(DockPanel.DockProperty, Dock.Left);
                _pitchSlider.Margin = new Thickness(0, 0, 10, 0);
                dock.Children.Insert(2, _pitchSlider);
            }
            grid.Children.Add(row);
        }

        grid.Children.Add(_trimChunkEdges);
        grid.Children.Add(_trimLeadingSilence);
        grid.Children.Add(Row("Model precision", _precision,
            "auto picks fp32 or int8 for this engine and CPU bitness. Applies to Kokoro, Phonon and BlueTTS."));

        grid.Children.Add(Row("Execution provider", _provider,
            "auto follows the benchmark. gpu means whichever optional GPU pack is installed — "
            + "NVIDIA (install-gpu.sh), Intel (install-openvino.sh) or any Vulkan GPU such as AMD "
            + "(install-webgpu.sh). Without one, auto and gpu "
            + "both mean CPU, and the line below says so."));
        grid.Children.Add(WrongTextGroup());
        grid.Children.Add(MprisGroup());
        grid.Children.Add(TextCleanupGroup());
        grid.Children.Add(_gpuOnBattery);

        _resetConfirm.Children.Add(_resetQuestion);
        _resetConfirm.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _resetYes, _resetNo },
        });
        _reset.Click += (_, _) =>
        {
            var (engine, voiceKey) = ScopeNames();
            string engineLabel = EngineCapabilities.TryGet(engine, out var engineDesc) ? engineDesc.DisplayName : engine;
            _resetQuestion.Text = SettingsReset.Describe(
                ScopeKind(),
                engineLabel,
                ShortVoiceName(voiceKey));
            _resetConfirm.IsVisible = true;
        };
        _resetNo.Click += (_, _) => _resetConfirm.IsVisible = false;
        _resetYes.Click += async (_, _) => await ResetAsync();

        var save = new Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += async (_, _) => await SaveAsync();

        var revert = new Button { Content = "Revert", HorizontalAlignment = HorizontalAlignment.Left };
        // The one button that discards on purpose, so force: true discards
        // pending edits only after reading settings.json succeeds.
        revert.Click += async (_, _) => await RefreshAsync(force: true);

        // WIRED IN PHASE 8B, and it was an exit criterion: parity does not
        // permit a dead control to reach v1. It calls the same verb `vst-ctl
        // benchmark` does — not a private path into the daemon — so the window
        // and the terminal cannot disagree about what a measurement is.
        _benchmark = new Button
        {
            Content = "Measure this machine…",
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _benchmark.Click += async (_, _) => await BenchmarkAsync(force: false);

        Content = new ScrollViewer
        {
            Content = Ui.Page(
                Ui.Label("Saved to data/settings.json. The daemon notices the file changing and "
                       + "re-reads it, so a save applies to the next utterance without restarting anything."),
                grid,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { save, revert, _reset },
                },
                _resetConfirm,
                _status,
                new Separator(),
                _inForce,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { _benchmark },
                },
                _benchmarkStatus,
                Ui.Label("About a minute. It renders a fixed sample at every thread count worth "
                       + "trying — and on each GPU provider this machine can actually use — three "
                       + "times each, then keeps the whole table in data/benchmark.json. The daemon "
                       + "picks the result up on the next thing you ask it to read; no restart.")),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    /// <summary>
    /// The two switches for a program whose highlight the hotkey cannot see, under
    /// one heading that says when to reach for them. Both are off by default and
    /// the wording names no program: the people who need them are the ones whose
    /// hotkey just read the wrong text, and that is the sentence they will look for.
    /// </summary>
    private Control WrongTextGroup() => new StackPanel
    {
        Spacing = 4,
        Children =
        {
            new TextBlock { Text = "If the hotkey reads the wrong text", FontWeight = FontWeight.SemiBold },
            Note("Most programs share what you highlight, so the hotkey reads it with nothing "
               + "else to do. A few do not, and the hotkey then reads what you highlighted last "
               + "somewhere else. If that happens, turn on one of these. Both are off by default, "
               + "and the daemon needs a restart to apply a change.", underCheckbox: false),
            _autoCopy,
            Note("The hotkey presses Ctrl+C for you when the selection has not changed, then reads "
               + "the copy. The desktop asks your permission the first time (Wayland only). Each "
               + "copy is added to your clipboard history, and the copied text replaces what was on "
               + "the clipboard."),
            _clipboardFallback,
            Note("You press Ctrl+C yourself, then the hotkey, and it reads the copy. Nothing is "
               + "pressed for you and no permission is needed."),
        },
    };

    private Control MprisGroup() => new StackPanel
    {
        Spacing = 4,
        Children =
        {
            new TextBlock { Text = "Media controls (MPRIS2)", FontWeight = FontWeight.SemiBold },
            _mprisEnabled,
            Note("Lets Bluetooth headphones and desktop media widgets pause, stop, skip sentences, and "
               + "adjust speed while reading. Released automatically when idle so music/video players keep control."),
            _mprisShowTextSnippet,
            Note("By default the media widget only shows \"Reading aloud\" to keep private text off the lock screen."),
            _earconsEnabled,
            Note("Short synthesized tone cues when pausing, resuming, stepping speed, or pressing the hotkey with nothing selected."),
        },
    };

    private Control TextCleanupGroup() => new StackPanel
    {
        Spacing = 4,
        Children =
        {
            new TextBlock { Text = "Text cleanup", FontWeight = FontWeight.SemiBold },
            _cleanupEnabled,
            Row("Fenced code blocks", _cleanupCodeBlocks, "label (\"code block\"), skip, or literal."),
            Row("URLs", _cleanupUrls, "label (\"URL link\"), domain (\"link to github.com\"), skip, or literal."),
            Row("Email addresses", _cleanupEmails, "label (\"email address\"), domain (\"email at host\"), skip, or literal."),
            Row("Hashes, UUIDs & paths", _cleanupHashes, "short (ID / hash / filename only), skip, or literal."),
            Row("URL spoken label", _cleanupUrlLabel, "Customizable for any language (default \"URL link\")."),
            Row("Email spoken label", _cleanupEmailLabel, "Customizable for any language (default \"email address\")."),
            Row("Code block label", _cleanupCodeLabel, "Customizable for any language (default \"code block\")."),
            _cleanupMarkdown,
            _cleanupDividers,
            _cleanupEmojis,
            _cleanupTimestamps,
            _cleanupCitations,
            _cleanupIdentifiers,
        },
    };

    private void UpdateCleanupControlsEnabled()
    {
        bool on = _cleanupEnabled.IsChecked == true;
        _cleanupCodeBlocks.IsEnabled = on;
        _cleanupUrls.IsEnabled = on;
        _cleanupEmails.IsEnabled = on;
        _cleanupHashes.IsEnabled = on;
        _cleanupMarkdown.IsEnabled = on;
        _cleanupDividers.IsEnabled = on;
        _cleanupEmojis.IsEnabled = on;
        _cleanupTimestamps.IsEnabled = on;
        _cleanupCitations.IsEnabled = on;
        _cleanupIdentifiers.IsEnabled = on;
        _cleanupUrlLabel.IsEnabled = on;
        _cleanupEmailLabel.IsEnabled = on;
        _cleanupCodeLabel.IsEnabled = on;
    }

    /// <summary>Dim explanatory text, indented under its checkbox unless it introduces the group.</summary>
    private static TextBlock Note(string text, bool underCheckbox = true) => new()
    {
        Text = text,
        Opacity = 0.6,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 640,
        Margin = new Thickness(underCheckbox ? 26 : 0, 0, 0, 6),
    };

    private static Control Row(string label, Control field, string hint)
    {
        var labelText = new TextBlock { Text = label, Width = 220, VerticalAlignment = VerticalAlignment.Center };
        labelText.SetValue(DockPanel.DockProperty, Dock.Left);
        field.SetValue(DockPanel.DockProperty, Dock.Left);
        field.Margin = new Thickness(10, 0);

        return new DockPanel
        {
            Children =
            {
                labelText,
                field,
                new TextBlock
                {
                    Text = hint,
                    Opacity = 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 420,
                },
            },
        };
    }

    /// <summary>
    /// Read the daemon's effective configuration for the paths and the truth
    /// about what is in force, and the file itself for the values to edit. Both,
    /// because they answer different questions: the file says what was asked
    /// for, and <c>config</c> says what the daemon made of it.
    /// </summary>
    public Task RefreshAsync() => RefreshCoreAsync(force: false);

    private Task<bool> RefreshAsync(bool force) => RefreshCoreAsync(force);

    private async Task<bool> RefreshCoreAsync(
        bool force,
        Func<ConfigPayload, string>? formatStatus = null,
        string? fallbackStatusOnNoDaemon = null)
    {
        bool protectNonForced = force || formatStatus is not null;
        if (!force && _pendingForceSeq != 0) return false;

        int seq = ++_refreshSeq;
        int statusSeq = ++_statusSeq;
        if (protectNonForced) _pendingForceSeq = seq;

        try
        {
            var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
            if (seq != _refreshSeq) return false;

            ConfigPayload? c = reply is { Ok: true, Config: { } cfg } ? cfg : null;
            string path;
            if (c is { DataDir: string dir })
            {
                path = Path.Combine(dir, "settings.json");
            }
            else if ((force || formatStatus is not null) && _settingsPath is not null)
            {
                path = _settingsPath;
            }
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
            try { root = SettingsFile.Read(path); }
            catch (Exception ex)
            {
                if (force || statusSeq == _statusSeq)
                {
                    _statusSeq++;
                    _status.Text = $"{path} could not be read: {ex.Message}. Saving is disabled "
                                 + "until it parses — overwriting a file we cannot read would discard settings.";
                }
                _settingsPath = null;
                return false;
            }

            _settingsPath = path;
            if (force)
            {
                _state.Discard();
                _togglesTouched = false;
                _cleanupTouched = false;
                _voiceTouched = false;
            }

            _file = root;
            _state.Load(root);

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
                    _provider.SelectedItem = root.String("Provider") is { Length: > 0 } p
                                             && new[] { "auto", "cpu", "gpu" }.Contains(p)
                        ? p
                        : "auto";
                }
                finally
                {
                    _loading = false;
                }
            }

            if (!_cleanupTouched)
            {
                _loading = true;
                try
                {
                    var tc = root[SettingsSchema.TextCleanupKey] as JsonObject;
                    _cleanupEnabled.IsChecked = tc?.Bool("Enabled") ?? true;
                    _cleanupCodeBlocks.SelectedItem = tc?.String("CodeBlocks") is { Length: > 0 } cb
                        && new[] { "label", "skip", "literal" }.Contains(cb) ? cb : "label";
                    _cleanupUrls.SelectedItem = tc?.String("Urls") is { Length: > 0 } u
                        && new[] { "label", "domain", "skip", "literal" }.Contains(u) ? u : "label";
                    _cleanupEmails.SelectedItem = tc?.String("Emails") is { Length: > 0 } em
                        && new[] { "label", "domain", "skip", "literal" }.Contains(em) ? em : "label";
                    _cleanupHashes.SelectedItem = tc?.String("HashesAndPaths") is { Length: > 0 } hp
                        && new[] { "short", "skip", "literal" }.Contains(hp) ? hp : "short";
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
                finally
                {
                    _loading = false;
                }
            }

            if (c is null)
            {
                if (_installedVoices.Count > 0 && !_voiceTouched)
                {
                    string? rawVoice = root.String("VoiceId");
                    string? rawDefault = root.String("DefaultVoice");
                    string fallbackVoice = !string.IsNullOrWhiteSpace(rawVoice) ? rawVoice
                        : !string.IsNullOrWhiteSpace(rawDefault) ? rawDefault
                        : _at.Voice;
                    if (!string.IsNullOrWhiteSpace(fallbackVoice))
                        ApplyVoicePicker(fallbackVoice);
                    else
                        ApplyScope();
                }
                else
                {
                    ApplyScope();
                }

                if (force || statusSeq == _statusSeq)
                {
                    _statusSeq++;
                    _status.Text = fallbackStatusOnNoDaemon
                        ?? $"reverted from {_settingsPath} — no daemon is running.";
                }
                return false;
            }

            // The picker cascade ends in ApplyScope, which is the ONE place the
            // boxes are filled — from whatever scope is selected, which is what this
            // read cannot know and must not assume.
            // A voice picked here and not yet saved survives the refresh: rebuilding
            // the cascade from the file would put the old voice back (item 24).
            if (_voiceTouched) ApplyScope();
            else
            {
                await RefreshVoicePickerAsync(c.Voice, seq);
                if (seq != _refreshSeq) return false;
            }

            // Blank means "not set in the file", and the placeholder shows what the
            // daemon is using instead. An empty box that silently means 8 would make
            // "clear it to get the default" indistinguishable from "it is 8".
            _fields["Language"].Watermark = c.Language;

            _fields["TotalStep"].Watermark = c.TotalStep.ToString(CultureInfo.InvariantCulture);
            _fields["MaxChunkChars"].Watermark = c.MaxChunkChars.ToString(CultureInfo.InvariantCulture);
            _fields["MinChunkChars"].Watermark = c.MinChunkChars.ToString(CultureInfo.InvariantCulture);
            _fields["InterChunkSilenceMs"].Watermark = c.InterChunkSilenceMs.ToString(CultureInfo.InvariantCulture);

            // Not in `config`, so these show the built-in defaults — the same ones
            // LinuxSettings holds. Blank still means "not set in the file".
            _fields["PitchSemitones"].Watermark = "0";
            _fields["RateClampCeiling"].Watermark = "1.05";
            _fields["CfgScale"].Watermark = "4.0";
            _fields["SynthesisSilenceSec"].Watermark = "0.3";
            _fields["OnnxInterOpThreads"].Watermark = "1";
            _fields["MaxResidentModelMb"].Watermark = Environment.Is64BitProcess ? "2560" : "750";
            _fields["IdleUnloadSeconds"].Watermark = "300";
            _fields["MaxOptCacheMb"].Watermark = "1536";

            if (force || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = formatStatus is not null
                    ? formatStatus(c)
                    : $"read from {_settingsPath}"
                      + (c.DataDirWritable ? "" : " — this data directory is NOT writable, so a save will fail");
            }

            // The daemon's answer, not the file's. "cuda (benchmark 2026-08-24)" and
            // "cpu, 2 threads (on battery, benchmark 2026-08-24)" are the same
            // profile reporting two different outcomes, and the second one is a
            // question the user would otherwise ask by unplugging things and
            // guessing.
            string threads = StatusFormat.FormatThreads(c.IntraOpThreads);
            _inForce.Text = $"In force now: {c.Provider}, {threads} ({c.ThreadsReason})."
                          + (c.Benchmark is { } b
                              ? $" Last measured {b.MeasuredUtc[..Math.Min(10, b.MeasuredUtc.Length)]}"
                                + (b.Applied ? "." : $" — not applied: {string.Join("; ", b.Staleness)}.")
                              : " This machine has never been measured.");
            return true;
        }
        finally
        {
            if (protectNonForced && _pendingForceSeq == seq) _pendingForceSeq = 0;
        }
    }

    /// <summary>
    /// Fill the picker from <c>voices</c>, keeping whatever is selected if it is
    /// still installed.
    ///
    /// <para>The daemon is asked rather than the models directory read, because
    /// this window is a client: the same rule that put the sweep behind a verb.
    /// A daemon that does not answer leaves the picker holding just the voice in
    /// force, so the tab still shows the truth and simply cannot offer
    /// alternatives.</para>
    /// </summary>
    private async Task RefreshVoicePickerAsync(string inForce, int seq)
    {
        var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Voices });
        if (seq != _refreshSeq) return;

        _installedVoices = reply?.Voices?.Installed.ToList() ?? [];

        if (_voiceTouched)
        {
            ApplyScope();
            return;
        }

        ApplyVoicePicker(inForce);
    }

    private void ApplyVoicePicker(string inForce)
    {
        // Where the cascade should stand for the voice in force — which also
        // turns a settings file still holding a bare "M4" into supertonic:M4,
        // rather than offering the same voice twice under two spellings.
        // When zero voices are installed, stay blank instead of synthesizing supertonic:M1.
        _at = _installedVoices.Count == 0
            ? new("", "", "", null)
            : VoicePicker.TryLocate(_installedVoices, inForce, out var located) && located is not null
                ? located
                : new("", "", "", null);
        _voiceTouched = false;

        _loading = true;
        try
        {
            Fill(_engine, VoicePicker.Engines(_installedVoices), _at.Engine);
        }
        finally
        {
            _loading = false;
        }

        RebuildLanguages();
    }

    /// <summary>Where the cascade currently stands. Rebuilt from the daemon's list.</summary>
    private VoiceSelection _at = new("", "", "", null);

    /// <summary>
    /// Whether the user has touched the voice ON THIS TAB.
    ///
    /// <para><b>Two tabs can set the voice, and without this they fight.</b> The
    /// Voices tab's Use button writes the voice; this tab's Save writes every
    /// setting it shows, the voice among them. So a Save here — made to change a
    /// rate, or a provider — would quietly put back whatever voice this tab was
    /// showing when it last read the file, undoing a choice made next door. The
    /// tab re-reads on every visit, which makes that window small rather than
    /// closed; this closes it. Save writes the voice only when the voice is what
    /// the user came here to change.</para>
    /// </summary>
    private bool _voiceTouched;

    /// <summary>
    /// The three checkboxes and the provider have been changed here and not
    /// saved. A refresh keeps them, like the text boxes and the voice.
    /// </summary>
    private bool _togglesTouched;
    private bool _cleanupTouched;
    private string _loadedUrlLabel = "URL link";
    private string _loadedEmailLabel = "email address";
    private string _loadedCodeLabel = "code block";

    /// <summary>
    /// The settings file as last read. Held so the scope selector can show what
    /// a scope resolves to without going back to disk on every change — and so
    /// "does this scope have overrides" is answered from the same copy the
    /// fields were filled from.
    /// </summary>
    private JsonObject? _file;

    private void RebuildLanguages()
    {
        string engine = Selected(_engine) ?? _at.Engine;
        var rows = VoicePicker.Languages(_installedVoices, engine);

        _loading = true;
        try
        {
            Fill(_voiceLanguage, rows, _at.Language);
            // Supertonic has no language LEVEL — it is one model set that takes its
            // language per utterance, in the Language field further down this tab.
            // Hiding the row is the honest form of that: an empty dropdown would
            // read as "no languages", which is the opposite of true.
            RowOf(_voiceLanguage).IsVisible = rows.Count > 0;
        }
        finally
        {
            _loading = false;
        }

        RebuildVoices();
    }

    private void RebuildVoices()
    {
        string engine = Selected(_engine) ?? _at.Engine;
        string language = Selected(_voiceLanguage) ?? _at.Language;
        var rows = VoicePicker.Voices(_installedVoices, engine, language);

        _loading = true;
        try
        {
            Fill(_voice, rows, _at.Voice);
        }
        finally
        {
            _loading = false;
        }

        RebuildSpeakers();
        RebuildScopes();
        ApplyEngineRules();
    }

    /// <summary>
    /// The three scopes, named for the voice that is selected — "all Piper
    /// voices" and "only piper:en_GB-cori-high" are only meaningful once there
    /// is a voice to point at.
    /// </summary>
    private void RebuildScopes()
    {
        var (engine, voiceKey) = ScopeNames();

        // The NAME the voice picker is showing, not the settings file's key for
        // it. "Only piper:en_GB-cori-high" is what the file needs to say and not
        // what a person choosing a scope needs to read. When zero voices are
        // installed, only offer "All voices".
        var rows = new List<PickerRow>
        {
            new(nameof(SettingsScopeKind.All), "All voices"),
        };
        if (!string.IsNullOrWhiteSpace(engine) && !string.IsNullOrWhiteSpace(voiceKey))
        {
            string engineLabel = EngineCapabilities.ForOrNull(engine)?.DisplayName ?? engine;
            rows.Add(new(nameof(SettingsScopeKind.Engine), $"All {engineLabel} voices"));
            rows.Add(new(nameof(SettingsScopeKind.Voice), $"Only {ShortVoiceName(voiceKey)}"));
        }

        _loading = true;
        try
        {
            Fill(_scope, rows, Selected(_scope) ?? nameof(SettingsScopeKind.All));
        }
        finally
        {
            _loading = false;
        }

        ApplyScope();
    }

    /// <summary>
    /// A voice's name as the picker above shows it, short enough to sit inside
    /// another sentence.
    ///
    /// <para>The voice rows carry more than a name — "cori-high · 2 speakers ·
    /// CC BY" — because a person choosing a VOICE wants the licence and the
    /// speaker count in front of them. A person choosing a SCOPE has already
    /// chosen the voice, so everything after the first separator is noise there.
    /// Falls back to the settings key, which is at least unambiguous.</para>
    /// </summary>
    private string ShortVoiceName(string fallback)
    {
        if ((_voice.SelectedItem as PickerRow)?.Label is not { Length: > 0 } label) return fallback;
        int sep = label.IndexOf('·');
        return (sep > 0 ? label[..sep] : label).Trim();
    }

    private SettingsScopeKind ScopeKind() =>
        Enum.TryParse(Selected(_scope), out SettingsScopeKind kind) ? kind : SettingsScopeKind.All;

    private (string Engine, string Voice) ScopeNames()
    {
        string engine = Selected(_engine) ?? _at.Engine;
        string voice = Selected(_voice) ?? _at.Voice;
        if (string.IsNullOrWhiteSpace(voice))
            return (engine, "");
        var id = VoiceId.Parse(voice);
        return (engine, SettingsScope.KeyFor(id));
    }

    /// <summary>
    /// Show what the chosen scope resolves to, and say whether it has anything
    /// of its own.
    ///
    /// <para>Without that second half a user cannot tell an override from an
    /// inherited value, which is the difference between "this voice is slower"
    /// and "everything is slower" — and the first thing they would do about it
    /// is set a number that was already correct, pinning it forever.</para>
    /// </summary>
    private void ApplyScope()
    {
        if (_file is null) return;

        // A pending "reset?" names the scope it was asked in; a different scope
        // must ask again rather than inherit a yes meant for another.
        _resetConfirm.IsVisible = false;

        var (engine, voiceKey) = ScopeNames();
        var kind = ScopeKind();

        // Switching scope SHOULD change these boxes — each scope has its own
        // values — but not at the cost of throwing away an edit in progress. The
        // state holds both rules; the note below says which of the two is on
        // screen, so neither is a surprise.
        _state.Scoped(kind, engine, voiceKey);
        ShowFields();
        ApplyEngineRules();

        bool has = kind != SettingsScopeKind.All
            && !string.IsNullOrEmpty(engine)
            && (kind != SettingsScopeKind.Voice || !string.IsNullOrEmpty(voiceKey))
            && SettingsScope.Has(_file, kind, engine, voiceKey);
        _clearScope.IsVisible = kind != SettingsScopeKind.All;
        _clearScope.IsEnabled = has;

        if (_state.Touched)
        {
            _scopeNote.Text = "The boxes still show YOUR unsaved values, not this scope's. "
                            + "Save writes them here; Revert discards them and shows what is on disk.";
            return;
        }

        if (kind != SettingsScopeKind.All)
        {
            _scopeNote.Text = has
                ? "This scope has values of its own. Saving writes only what is set here."
                : "Nothing is set for this scope yet — what you see is inherited. Saving writes "
                  + "these values here, and they stop following the ones above.";
            return;
        }

        // A SAVE HERE THAT CHANGES NOTHING AUDIBLE IS THE WORST OUTCOME on this
        // tab. It used to be easy to reach — saving a scope wrote every field
        // into it, so one deliberate override left the whole tab shadowed for
        // that voice, and this is what reached the user as "piper does not obey
        // the speed change". SettingsScope.Save now keeps only what the scope
        // does not inherit, so a scope holds what somebody meant by it. This note
        // stays because a hand-edited file can still shadow anything, and because
        // a deliberate override IS a reason a global edit will not be heard.
        IReadOnlyList<string> shadowed = !string.IsNullOrEmpty(engine) && !string.IsNullOrEmpty(voiceKey)
            ? SettingsScope.Shadowed(_file, engine, voiceKey)
            : [];
        _scopeNote.Text = shadowed.Count == 0
            ? "The values every voice starts from."
            : $"The values every voice starts from — but {voiceKey} does not take all of them: "
              + $"{string.Join(", ", shadowed)} {(shadowed.Count == 1 ? "is" : "are")} set for that "
              + "voice or its engine, so changing them here will not change how it sounds. Pick that "
              + "scope above to change them.";
    }

    /// <summary>
    /// Put the state on screen. The one place these boxes are written, and it
    /// takes no argument on purpose — see <see cref="_state"/>.
    /// </summary>
    private void ShowFields()
    {
        _loading = true;
        try
        {
            foreach (var (key, box) in _fields) box.Text = _state[key];

            _syncingPitch = true;
            try
            {
                _pitchSlider.Value = double.TryParse(
                    _state["PitchSemitones"],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double parsed)
                    ? Math.Clamp(parsed, -6.0, 6.0)
                    : 0.0;
            }
            finally
            {
                _syncingPitch = false;
            }

            _trimChunkEdges.IsChecked = _state["TrimChunkEdges"] switch
            {
                "false" => false,
                _ => true,
            };
            _trimLeadingSilence.IsChecked = _state["TrimLeadingSilence"] switch
            {
                "true" => true,
                _ => false,
            };
            string prec = _state["Precision"];
            _precision.SelectedItem = EngineCapabilities.IsValidPrecision(prec)
                ? prec.Trim().ToLowerInvariant()
                : EngineCapabilities.PrecisionAuto;
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task ClearScopeAsync()
    {
        int seq = ++_refreshSeq;
        _statusSeq++;
        _pendingForceSeq = 0;
        if (_settingsPath is null) return;

        var (engine, voiceKey) = ScopeNames();
        var kind = ScopeKind();
        if (kind != SettingsScopeKind.All && (string.IsNullOrEmpty(engine) || (kind == SettingsScopeKind.Voice && string.IsNullOrEmpty(voiceKey))))
            return;

        JsonObject root;
        try { root = SettingsFile.Read(_settingsPath); }
        catch (Exception ex) { _status.Text = $"could not re-read the file: {ex.Message}"; return; }

        SettingsScope.Clear(root, kind, engine, voiceKey);
        try { SettingsFile.Write(_settingsPath, root); }
        catch (Exception ex) { _status.Text = $"could not write {_settingsPath}: {ex.Message}"; return; }

        _state.Discard();
        _pendingForceSeq = seq;
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
            if (seq != _refreshSeq) return;
        }
        finally
        {
            if (_pendingForceSeq == seq) _pendingForceSeq = 0;
        }

        await RefreshCoreAsync(
            force: false,
            formatStatus: _ => "overrides cleared — this scope follows the ones above it again.",
            fallbackStatusOnNoDaemon: "overrides cleared — this scope follows the ones above it again.");
    }

    /// <summary>
    /// Carry out the reset the confirmation described. Re-reads the file first, for
    /// the same reason Save does, and discards unsaved edits afterwards: the boxes
    /// must show what is now on disk, and "reset" with a typed-but-unsaved value
    /// surviving it would be the worst of both.
    /// </summary>
    private async Task ResetAsync()
    {
        int seq = ++_refreshSeq;
        _statusSeq++;
        _pendingForceSeq = 0;
        _resetConfirm.IsVisible = false;
        if (_settingsPath is null) { _status.Text = "nothing to reset."; return; }

        var (engine, voiceKey) = ScopeNames();
        var kind = ScopeKind();
        if (kind != SettingsScopeKind.All && (string.IsNullOrEmpty(engine) || (kind == SettingsScopeKind.Voice && string.IsNullOrEmpty(voiceKey))))
            return;

        JsonObject root;
        try { root = SettingsFile.Read(_settingsPath); }
        catch (Exception ex) { _status.Text = $"could not re-read the file: {ex.Message}"; return; }

        var removed = SettingsReset.Apply(root, kind, engine, voiceKey);
        if (removed.Count == 0)
        {
            _status.Text = "nothing was set in this scope, so there was nothing to reset.";
            return;
        }

        try { SettingsFile.Write(_settingsPath, root); }
        catch (Exception ex) { _status.Text = $"could not write {_settingsPath}: {ex.Message}"; return; }

        _state.Discard();
        if (kind == SettingsScopeKind.All)
        {
            _togglesTouched = false;
            _cleanupTouched = false;
        }
        _pendingForceSeq = seq;
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
            if (seq != _refreshSeq) return;
        }
        finally
        {
            if (_pendingForceSeq == seq) _pendingForceSeq = 0;
        }

        string msg = $"reset to defaults: {string.Join(", ", removed)}.";
        await RefreshCoreAsync(
            force: false,
            formatStatus: _ => msg,
            fallbackStatusOnNoDaemon: msg);
    }

    private void RebuildSpeakers()
    {
        var rows = VoicePicker.Speakers(_installedVoices, Selected(_voice) ?? "");

        _loading = true;
        try
        {
            Fill(_speaker, rows, _at.Speaker?.ToString() ?? "0");
            RowOf(_speaker).IsVisible = rows.Count > 0;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>The id the settings file should hold, from where the cascade stands.</summary>
    private string ChosenVoice()
    {
        string voice = Selected(_voice) ?? "";
        int? speaker = null;
        if (RowOf(_speaker).IsVisible && int.TryParse(Selected(_speaker), out int sid)) speaker = sid;
        return VoicePicker.Compose(voice, speaker);
    }

    private static string? Selected(ComboBox box) => (box.SelectedItem as PickerRow)?.Value;

    /// <summary>
    /// Fill a level, keeping <paramref name="want"/> selected when it survived
    /// and falling to the first row when it did not — which is what happens when
    /// the level above changes and the old choice belongs to another engine.
    /// </summary>
    private static void Fill(ComboBox box, IReadOnlyList<PickerRow> rows, string want)
    {
        box.ItemsSource = rows;
        box.SelectedItem = rows.FirstOrDefault(r => r.Value == want) ?? rows.FirstOrDefault();
    }

    /// <summary>
    /// The row a control sits in, so a whole line can be hidden rather than left
    /// empty. Row() builds a two-column grid, so the control's parent IS it.
    /// </summary>
    private static Control RowOf(Control control) => control.Parent as Control ?? control;

    /// <summary>
    /// Grey out what the selected engine cannot honour, and say why.
    ///
    /// <para>A Piper voice IS a language and it has no diffusion steps — asking
    /// it for either is not a thing that can be done, rather than a thing that is
    /// ignored. The tab already does this for <c>MaxCpuPercent</c>, whose value
    /// is real but does not apply until the next start; the principle is the
    /// same and so is the remedy: a control that cannot apply must say so, not
    /// sit there accepting input.</para>
    /// </summary>
    private void ApplyEngineRules()
    {
        if (ScopeKind() == SettingsScopeKind.All)
        {
            _fields["Language"].IsEnabled = true;
            _fields["TotalStep"].IsEnabled = true;
            _fields["RateClampCeiling"].IsEnabled = true;
            _fields["CfgScale"].IsEnabled = true;
            _precision.IsEnabled = true;
            _engineNote.Text =
                "\"All voices\" edits shared global defaults across engines. "
                + "Choose an engine or voice scope above to see and edit only what that engine supports.";
            return;
        }

        string? selected = Selected(_voice);
        string engineKey = Selected(_engine)
            ?? (selected is not null && VoiceId.TryParse(selected, out var parsedVoice) && parsedVoice.Engine != VoiceEngine.Unspecified
                ? EngineCapabilities.KeyFor(parsedVoice.Engine)
                : _at.Engine);
        if (!EngineCapabilities.TryGet(engineKey, out var desc))
        {
            _fields["Language"].IsEnabled = true;
            _fields["TotalStep"].IsEnabled = true;
            _fields["RateClampCeiling"].IsEnabled = true;
            _fields["CfgScale"].IsEnabled = true;
            _precision.IsEnabled = true;
            _engineNote.Text = "";
            return;
        }

        _fields["Language"].IsEnabled = desc.SupportsPerUtteranceLanguage;
        _fields["TotalStep"].IsEnabled = desc.SupportsDiffusionSteps;
        _fields["RateClampCeiling"].IsEnabled = desc.SupportsRateClampCeiling;
        _fields["CfgScale"].IsEnabled = desc.SupportsCfgScale;
        _precision.IsEnabled = desc.SupportsPrecisionOverride;

        var entry = _installedVoices.FirstOrDefault(v =>
            selected is not null
            && VoiceId.Parse(v.Id).WithSpeaker(null).ToString()
               == VoiceId.Parse(selected).WithSpeaker(null).ToString());

        if (desc.Engine == VoiceEngine.Piper)
        {
            _engineNote.Text =
                "Language, Model steps and Rate clamp ceiling do not apply to a Piper voice: it is "
                + "trained for one language, which is baked into its own config, it has no diffusion "
                + "steps, and it takes its whole rate through length_scale rather than a clamped model speed."
                + (entry?.Calibrated == false
                    ? "  This voice has not been calibrated yet, so a requested rate is approximate "
                      + "until the daemon finishes measuring it."
                    : "");
            return;
        }

        var notes = new List<string>();
        if (!desc.SupportsPerUtteranceLanguage)
            notes.Add($"Language is fixed by the {desc.DisplayName} voice.");
        if (!desc.SupportsDiffusionSteps)
            notes.Add($"{desc.DisplayName} has no diffusion steps.");
        if (desc.SpeedMode == EngineSpeedMode.DspOnly)
            notes.Add($"{desc.DisplayName} adjusts speaking speed via pitch-preserving DSP time-stretch.");
        if (desc.SupportsStreaming)
            notes.Add($"{desc.DisplayName} streams audio blocks incrementally for low latency.");
        if (desc.SupportsInlineCodeSwitch)
            notes.Add($"{desc.DisplayName} natively handles inline Hebrew + English code-switching.");
        _engineNote.Text = string.Join("  ", notes);
    }

    private string ResolveTestLanguage(string? chosenVoice)
    {
        if (!string.IsNullOrWhiteSpace(chosenVoice))
        {
            var parsed = VoiceId.Parse(chosenVoice);
            var desc = EngineCapabilities.ForOrNull(parsed.Engine);

            // Engines that take language per utterance (Supertonic, BlueTTS) honor the
            // Language field first so testing BlueTTS in English/German speaks that language.
            if (desc?.SupportsPerUtteranceLanguage == true)
            {
                string typedLang = _fields["Language"].Text?.Trim() ?? "";
                if (typedLang.Length > 0) return typedLang;
            }

            var entry = _installedVoices.FirstOrDefault(v =>
                string.Equals(v.Id, chosenVoice, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    VoiceId.Parse(v.Id).WithSpeaker(null).ToString(),
                    parsed.WithSpeaker(null).ToString(),
                    StringComparison.OrdinalIgnoreCase));
            if (entry?.LanguageCode is { Length: > 0 } code) return code;

            if (parsed.Engine == VoiceEngine.Piper)
            {
                int dash = parsed.Bare.IndexOf('-');
                if (dash > 0) return parsed.Bare[..dash];
            }
            if (parsed.Engine == VoiceEngine.Kokoro && parsed.Bare.Length > 0)
            {
                return char.ToLowerInvariant(parsed.Bare[0]) switch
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
                };
            }
            if (parsed.Engine == VoiceEngine.Phonon)
                return "en";
            if (parsed.Engine == VoiceEngine.BlueTts)
                return "he";
        }

        string fieldLang = _fields["Language"].Text?.Trim() ?? "";
        return fieldLang.Length > 0 ? fieldLang : (_fields["Language"].Watermark ?? "en");
    }

    private async Task SaveAndTestAsync()
    {
        _test.IsEnabled = false;
        try
        {
            if (!await SaveAsync()) return;
            int statusSeq = _statusSeq;
            string? chosenVoice = ChosenVoice() is { Length: > 0 } v ? v : null;
            string sampleText = VoiceSampleText.ForLanguage(ResolveTestLanguage(chosenVoice), tuneTest: true);
            var reply = await _client.SendAsync(new Request
            {
                Verb = RequestVerb.Seek,
                Offset = 0,
                Voice = chosenVoice,
                Text = sampleText,
            });
            if (statusSeq != _statusSeq) return;
            if (reply is null) { _statusSeq++; _status.Text = "no daemon is running."; }
            else if (!reply.Ok) { _statusSeq++; _status.Text = reply.Error ?? "the daemon refused to speak."; }
        }
        finally
        {
            _test.IsEnabled = true;
        }
    }

    private async Task<bool> SaveAsync()
    {
        int saveSeq = ++_refreshSeq;
        _statusSeq++;
        _pendingForceSeq = 0;

        if (_settingsPath is null) { _status.Text = "nothing to save to."; return false; }

        JsonObject root;
        try { root = SettingsFile.Read(_settingsPath); }
        catch (Exception ex) { _status.Text = $"could not re-read the file: {ex.Message}"; return false; }

        // Re-read immediately before writing rather than editing the copy loaded
        // when the tab opened: settings.json is a file a person also edits in an
        // editor, and a save that silently reverts a hand edit made five minutes
        // ago is the worst kind of correct.
        // The shared writer, so this picker and the Voices tab's Use button
        // cannot disagree about what choosing a voice means.
        // From the whole cascade, not the voice row alone: a Piper voice with a
        // chosen speaker is saved as piper:<id>#<sid>.
        if (_voiceTouched && ChosenVoice() is { Length: > 0 } chosen) root.SetVoice(chosen);

        // WHERE the scoped values land. "All voices" is the file itself, which is
        // what every save did before this existed; the others are sections, made
        // only when something is actually written into them.
        var (scopeEngine, scopeVoice) = ScopeNames();
        var kind = ScopeKind();

        // WHAT THE SCOPE IS ASKED TO HOLD, collected before anything is written.
        // SettingsScope.Save then keeps only the values the scope does not
        // already inherit — see it for the report this answers: writing every
        // field into a scope pinned all nine of them, and left the "All voices"
        // boxes unable to change how that voice sounded.
        var scoped = new Dictionary<string, JsonNode?>();

        void Offer(string key, JsonNode? value)
        {
            // A GREYED-OUT BOX IS NOT AN ANSWER. Language and Model steps are
            // disabled for a Piper voice because it has neither, and saving them
            // anyway is how PerEngine.piper acquired the TotalStep that made the
            // benchmark warn about a step count nothing runs. Left untouched
            // rather than cleared: with "All voices" selected the box is still
            // disabled, and the file's own value is what Supertonic speaks at.
            if (!_fields[key].IsEnabled) return;

            if (SettingsScope.IsScoped(key)) scoped[key] = value;
            // Unscoped numbers always belong to the file: a thread budget or a
            // provider is about this machine, and a voice cannot have its own.
            else if (value is null) root.Remove(key);
            else root.Set(key, value);
        }

        Offer("Language", Text(_fields["Language"]));
        if (_precision.IsEnabled)
        {
            string precVal = _state["Precision"];
            scoped["Precision"] = string.IsNullOrWhiteSpace(precVal)
                ? null
                : JsonValue.Create(precVal.Trim().ToLowerInvariant());
        }
        scoped["TrimChunkEdges"] = _state["TrimChunkEdges"] switch
        {
            "true" => JsonValue.Create(true),
            "false" => JsonValue.Create(false),
            _ => null,
        };
        scoped["TrimLeadingSilence"] = _state["TrimLeadingSilence"] switch
        {
            "true" => JsonValue.Create(true),
            "false" => JsonValue.Create(false),
            _ => null,
        };

        foreach (var (key, label, _) in Numbers)
        {
            if (!_fields[key].IsEnabled) continue;

            string raw = _fields[key].Text?.Trim() ?? "";
            if (raw.Length == 0) { Offer(key, null); continue; }

            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                || !double.IsFinite(value))
            {
                _status.Text = $"{label}: \"{raw}\" is not a number. Nothing was saved.";
                return false;
            }

            // The ranges the Windows Advanced tab's up-downs enforce. A text box
            // cannot clamp, and a RateClampCeiling of 13 for 1.3 would save
            // without complaint and then garble every utterance.
            if (KnobRanges.Check(key, value) is { } problem)
            {
                _status.Text = $"{label}: {raw} {problem}. Nothing was saved.";
                return false;
            }

            // Integers stay integers on the wire. A TotalStep of 8.0 parses
            // everywhere but reads as a mistake in a file people open.
            bool fitsLong = value == Math.Floor(value) && value >= -9_007_199_254_740_992.0 && value <= 9_007_199_254_740_992.0;
            Offer(key, fitsLong
                ? JsonValue.Create((long)value)
                : JsonValue.Create(value));
        }

        SettingsScope.Save(root, kind, scopeEngine, scopeVoice, scoped);

        if (_togglesTouched)
        {
            root.Set("ClipboardFallback", JsonValue.Create(_clipboardFallback.IsChecked == true));
            root.Set("AutoCopy", JsonValue.Create(_autoCopy.IsChecked == true));
            root.Set(SettingsSchema.MprisEnabledKey, JsonValue.Create(_mprisEnabled.IsChecked == true));
            root.Set(SettingsSchema.MprisShowTextSnippetKey, JsonValue.Create(_mprisShowTextSnippet.IsChecked == true));
            root.Set("EarconsEnabled", JsonValue.Create(_earconsEnabled.IsChecked == true));
            root.Set("GpuOnBattery", JsonValue.Create(_gpuOnBattery.IsChecked == true));

            // Written even when it is "auto", which is the default: it is a setting a
            // person went looking for, and a key that vanishes when set back to its
            // default reads as a save that did not take.
            root.Set("Provider", JsonValue.Create((string)(_provider.SelectedItem ?? "auto")));
        }

        if (_cleanupTouched)
        {
            var tcObj = root[SettingsSchema.TextCleanupKey] as JsonObject ?? new JsonObject();
            tcObj["Enabled"] = JsonValue.Create(_cleanupEnabled.IsChecked == true);
            tcObj["CodeBlocks"] = JsonValue.Create((string)(_cleanupCodeBlocks.SelectedItem ?? "label"));
            tcObj["Urls"] = JsonValue.Create((string)(_cleanupUrls.SelectedItem ?? "label"));
            tcObj["Emails"] = JsonValue.Create((string)(_cleanupEmails.SelectedItem ?? "label"));
            tcObj["HashesAndPaths"] = JsonValue.Create((string)(_cleanupHashes.SelectedItem ?? "short"));
            tcObj["Markdown"] = JsonValue.Create(_cleanupMarkdown.IsChecked == true);
            tcObj["Dividers"] = JsonValue.Create(_cleanupDividers.IsChecked == true);
            tcObj["EmojisAndLigatures"] = JsonValue.Create(_cleanupEmojis.IsChecked == true);
            tcObj["TimestampsAndQuotes"] = JsonValue.Create(_cleanupTimestamps.IsChecked == true);
            tcObj["Citations"] = JsonValue.Create(_cleanupCitations.IsChecked == true);
            tcObj["SplitIdentifiers"] = JsonValue.Create(_cleanupIdentifiers.IsChecked == true);
            string urlLbl = _cleanupUrlLabel.Text?.Trim() ?? "";
            string emailLbl = _cleanupEmailLabel.Text?.Trim() ?? "";
            string codeLbl = _cleanupCodeLabel.Text?.Trim() ?? "";
            tcObj["UrlLabel"] = JsonValue.Create(urlLbl.Length > 0 ? urlLbl : "URL link");
            tcObj["EmailLabel"] = JsonValue.Create(emailLbl.Length > 0 ? emailLbl : "email address");
            tcObj["CodeBlockLabel"] = JsonValue.Create(codeLbl.Length > 0 ? codeLbl : "code block");
            root[SettingsSchema.TextCleanupKey] = tcObj;
        }

        try { SettingsFile.Write(_settingsPath, root); }
        catch (Exception ex) { _status.Text = $"could not write {_settingsPath}: {ex.Message}"; return false; }

        _state.Committed();
        _togglesTouched = false;
        _cleanupTouched = false;
        _voiceTouched = false;
        _status.Text = "saved — waiting for the daemon to pick it up…";

        // Ask the daemon rather than asserting. `reload` is a verb vst-ctl has,
        // and the answer that follows is the daemon's own reading of the file,
        // which is the only report worth showing.
        _pendingForceSeq = saveSeq;
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
            if (saveSeq != _refreshSeq) return false;
        }
        finally
        {
            if (_pendingForceSeq == saveSeq) _pendingForceSeq = 0;
        }

        int beforeRefreshSeq = _refreshSeq;
        await RefreshCoreAsync(
            force: false,
            formatStatus: after =>
            {
                string stepsPart = ResolveEngineDescriptor(after.Voice)?.SupportsDiffusionSteps == true
                    ? $"{after.TotalStep} steps, "
                    : "";
                return $"saved. In force now: voice {after.Voice}/{after.Language}, "
                       + $"{stepsPart}chunks {after.MinChunkChars}–{after.MaxChunkChars}, "
                       + $"{after.InterChunkSilenceMs} ms between them."
                       + (after.Notes.Count > 0 ? " " + string.Join(" ", after.Notes) : "");
            },
            fallbackStatusOnNoDaemon: "saved.");
        return _refreshSeq == beforeRefreshSeq + 1;
    }

    private EngineDescriptor? ResolveEngineDescriptor(string? voiceId)
    {
        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            var exact = _installedVoices.FirstOrDefault(v =>
                string.Equals(v.Id, voiceId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null && EngineCapabilities.TryGet(exact.Engine, out var exactDesc))
                return exactDesc;

            if (VoiceId.TryParse(voiceId, out var parsed))
            {
                string noSpeaker = parsed.WithSpeaker(null).ToString();
                var byVoice = _installedVoices.FirstOrDefault(v =>
                {
                    var vd = EngineCapabilities.ForOrNull(v.Engine);
                    if (vd is null) return false;
                    if (vd.ExpandsStylesAsVoices
                        && (v.SpeakerNames ?? []).Any(s => string.Equals(s, parsed.Bare, StringComparison.OrdinalIgnoreCase)))
                        return true;
                    if (parsed.Engine != VoiceEngine.Unspecified)
                        return string.Equals(VoiceId.Parse(v.Id).WithSpeaker(null).ToString(), noSpeaker, StringComparison.OrdinalIgnoreCase);
                    return string.Equals(VoiceId.Parse(v.Id).Bare, parsed.Bare, StringComparison.OrdinalIgnoreCase);
                });
                if (byVoice is not null && EngineCapabilities.TryGet(byVoice.Engine, out var byVoiceDesc))
                    return byVoiceDesc;

                if (parsed.Engine != VoiceEngine.Unspecified)
                    return EngineCapabilities.ForOrNull(parsed.Engine);
            }
        }
        return null;
    }

    /// <summary>
    /// Run the sweep, showing each row as it lands.
    ///
    /// <para><b>The refusals are the interesting part.</b> The daemon declines to
    /// measure a machine that is busy, or one that is speaking, because a sweep
    /// run then records whatever else was running and stamps it with a timestamp
    /// as though it were sound. Those come back as ordinary failures with a
    /// sentence, and the sentence is shown verbatim rather than replaced with
    /// "benchmark failed" — the load guard in particular is one the user can
    /// answer, either by waiting or by insisting.</para>
    /// </summary>
    /// <summary>
    /// Run the sweep from outside this tab — the install banner's "Re-measure"
    /// button, which fires when a move or a new machine invalidated the profile.
    ///
    /// <para>Routed through the tab's own method rather than sending the verb
    /// directly, so the progress, the disabled button and the result all land in
    /// the one place that already renders them. A second caller with its own
    /// progress reporting would be a second opinion about the same sweep.</para>
    /// </summary>
    internal event Action? BenchmarkCompleted;

    internal Task RunBenchmarkAsync() => BenchmarkAsync(force: false);

    private async Task BenchmarkAsync(bool force)
    {
        if (_benchmarking) return;
        _benchmarking = true;
        if (_measureAnyway is { } stale)
        {
            ((StackPanel?)stale.Parent)?.Children.Remove(stale);
            _measureAnyway = null;
        }

        _benchmark.IsEnabled = false;
        _benchmarkStatus.Text = force
            ? "measuring anyway…"
            : "measuring… this takes about a minute, and the daemon cannot speak while it runs.";

        bool streamDone = false;
        try
        {
            var reply = await _client.SendStreamingAsync(
                new Request { Verb = RequestVerb.Benchmark, Force = force ? true : null },
                progress =>
                {
                    if (progress.Progress is not { } p) return;

                    // Off the socket's thread and onto the UI's. Avalonia controls
                    // are single-threaded and this is the one place in the window
                    // where something else is talking.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (streamDone) return;
                        _benchmarkStatus.Text = p.Row.Failed
                            ? $"{p.Index} of {p.Total}: {p.Row.Label} could not be measured ({p.Row.Error})"
                            : $"{p.Index} of {p.Total}: {p.Row.Label} — "
                              + $"{p.Row.MedianWallMs:F0} ms, RTF {p.Row.Rtf:F3}, "
                              + $"{p.Row.AvgCores:F1} cores busy";
                    });
                });
            streamDone = true;

            if (reply is null)
            {
                _benchmarkStatus.Text = "no daemon answered, so nothing was measured.";
                return;
            }

            if (!reply.Ok)
            {
                _benchmarkStatus.Text = reply.Error ?? "the benchmark failed without saying why.";

                // Only the load guard can be overridden, and only deliberately.
                // A second button beats a checkbox nobody reads before clicking.
                if (!force && (reply.Error?.Contains("busy") ?? false))
                {
                    _benchmarkStatus.Text += " A result measured now is worth less; measure anyway?";
                    var anyway = new Button
                    {
                        Content = "Measure anyway",
                        HorizontalAlignment = HorizontalAlignment.Left,
                    };
                    _measureAnyway = anyway;
                    anyway.Click += async (_, _) =>
                    {
                        ((StackPanel?)anyway.Parent)?.Children.Remove(anyway);
                        _measureAnyway = null;
                        await BenchmarkAsync(force: true);
                    };
                    ((StackPanel)_benchmark.Parent!).Children.Add(anyway);
                }
                return;
            }

            if (reply.Benchmark is not { } result)
            {
                _benchmarkStatus.Text = "the daemon ended the sweep without a result.";
                return;
            }

            string picked = StatusFormat.FormatThreads(result.Profile.Threads);
            _benchmarkStatus.Text =
                $"measured: {result.Profile.Provider}, {picked}"
                + (result.Profile.Winner is { } w ? $" — RTF {w.Rtf:F3}, {w.AvgCores:F1} cores busy" : "")
                + (result.Saved ? $". Saved to {result.Path}." : ". NOT saved — this install is read-only.")
                + (result.Notes.Count > 0 ? " " + string.Join(" ", result.Notes) : "");

            await RefreshAsync();
            BenchmarkCompleted?.Invoke();
        }
        catch (Exception ex)
        {
            streamDone = true;
            _benchmarkStatus.Text = $"the sweep could not be run: {ex.Message}";
        }
        finally
        {
            _benchmarking = false;
            _benchmark.IsEnabled = true;
        }
    }

    private static JsonNode? Text(TextBox box) =>
        box.Text?.Trim() is { Length: > 0 } value ? JsonValue.Create(value) : null;
}
