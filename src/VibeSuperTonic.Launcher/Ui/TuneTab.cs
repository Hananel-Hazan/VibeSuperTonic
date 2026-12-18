using System.Windows.Forms;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Host;

namespace VibeSuperTonic.Launcher.Ui;

internal sealed class TuneTab : UserControl
{
    private readonly ComboBox _scope;
    private readonly RadioButton _rDraft, _rBalanced, _rQuality, _rHiFi, _rCustom;
    private readonly TrackBar _totalStep;
    private readonly Label _totalStepLabel;
    private readonly TrackBar _engineSpeed;
    private readonly Label _engineSpeedLabel;
    private readonly TrackBar _dspRate;
    private readonly Label _dspRateLabel;
    private readonly TrackBar _pitch;
    private readonly Label _pitchLabel;
    private readonly TrackBar _volumeTrim;
    private readonly Label _volumeTrimLabel;
    private readonly ComboBox _defaultVoice;
    private readonly ComboBox _language;
    private readonly CheckBox _textCleanupEnabled;
    private readonly Button _save, _testVoice, _clearOverrides;
    private readonly Label _bannerLabel;
    private bool _suppress;

    public TuneTab()
    {
        var settings = EngineSettingsRegistry.Load();

        // Banner row
        _bannerLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 32,
            Padding = new Padding(8, 6, 8, 6),
            BackColor = Color.FromArgb(255, 248, 220),
            Text = "Tip: open the Benchmark tab to find the best preset for *this* hardware. Balanced works fine if you skip it.",
        };

        // Scope row
        var scopeRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            ColumnCount = 3,
        };
        scopeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scopeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scopeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scopeRow.Controls.Add(new Label { Text = "Apply to:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 8, 4, 0) }, 0, 0);
        _scope = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 320,
            DropDownWidth = 360,
        };
        _scope.Items.Add("All voices (global)");
        foreach (var v in Voices.All) _scope.Items.Add($"Per voice: {v.DisplayName}");
        _scope.SelectedIndex = 0;
        _scope.SelectedIndexChanged += (_, _) => LoadFromSettings();
        scopeRow.Controls.Add(_scope, 1, 0);

        _clearOverrides = new Button { Text = "Clear all per-voice overrides", AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(0, 4, 8, 0) };
        _clearOverrides.Click += (_, _) =>
        {
            var s = EngineSettingsRegistry.Load();
            s.PerVoice.Clear();
            EngineSettingsRegistry.Save(s);
            LoadFromSettings();
        };
        scopeRow.Controls.Add(_clearOverrides, 2, 0);

        // Body — preset radios + sliders
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(8),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        body.Controls.Add(new Label { Text = "Quality preset", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, 0);
        var presetPanel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        _rDraft    = MakeRadio("Draft");
        _rBalanced = MakeRadio("Balanced");
        _rQuality  = MakeRadio("Quality");
        _rHiFi     = MakeRadio("HiFi");
        _rCustom   = MakeRadio("Custom");
        presetPanel.Controls.AddRange(new Control[] { _rDraft, _rBalanced, _rQuality, _rHiFi, _rCustom });
        body.Controls.Add(presetPanel, 1, 0);

        (_totalStep,    _totalStepLabel)    = AddSliderRow(body, 1, "Diffusion steps (CPU)", 2, 16, helpText:
            "How many denoising iterations the model runs per chunk. Linear CPU cost — 8 takes 2x longer than 4. Below 6, you may hear dropped syllables; 8+ is the model's sweet spot. 12+ has diminishing returns.");
        // Engine speed locked at 1.0x: the Supertonic duration predictor under-renders
        // the trailing phoneme at speeds > 1.0, which manifests as the last word being
        // truncated. We always render at 1.0x and route any user-requested speedup
        // through the DSP path (Sonic pitch-synchronous overlap-add), which preserves
        // the full audio AND keeps the voice's formants intact.
        (_engineSpeed,  _engineSpeedLabel)  = AddSliderRow(body, 2, "Engine speed (model)",   100, 100, 100, helpText:
            "Locked at 1.0x. The Supertonic model truncates the last phoneme at higher engine speeds. All speed adjustments now go through DSP rate, which handles them cleanly.");
        _engineSpeed.Enabled = false;
        (_dspRate,      _dspRateLabel)      = AddSliderRow(body, 3, "DSP rate (post)",        50, 200, 100, helpText:
            "Pitch-preserving time-stretch applied after the model. 1.0 = no DSP. Sonic (pitch-synchronous overlap-add) handles 0.5x - 2x cleanly — formants stay put because each output pitch period is bit-perfect from the input.");
        (_pitch,        _pitchLabel)        = AddSliderRow(body, 4, "Pitch (semitones)",     -12, 12,    0, helpText:
            "Duration-preserving pitch shift in half-semitone steps (-6.0 to +6.0 semitones). Combines with any SAPI <pitch> tag from the calling app.");
        (_volumeTrim,   _volumeTrimLabel)   = AddSliderRow(body, 5, "Volume trim (dB)",      -12, 6,    1, helpText:
            "Pre-output gain on top of the SAPI client's volume slider. -6 dB = half volume; +6 dB = double (may clip).");

        body.Controls.Add(new Label { Text = "Default voice", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, 6);
        _defaultVoice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        foreach (var v in Voices.All) _defaultVoice.Items.Add(v.DisplayName);
        _defaultVoice.SelectedIndexChanged += (_, _) => OnAnyChanged();
        body.Controls.Add(_defaultVoice, 1, 6);

        var languageLabel = new Label { Text = "Language", AutoSize = true, Margin = new Padding(0, 8, 12, 0) };
        var languageTip = new ToolTip { AutoPopDelay = 30000, InitialDelay = 400, ReshowDelay = 400 };
        languageTip.SetToolTip(languageLabel,
            "Which language the model speaks when the app sending the text doesn't say. " +
            "All 10 voices speak all 31 languages — this is not a voice change, it's how " +
            "the same voice pronounces the words. An app that sends SSML with xml:lang " +
            "overrides this for the tagged passage.");
        body.Controls.Add(languageLabel, 0, 7);
        _language = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        foreach (var l in SupertonicLanguages.All) _language.Items.Add(l.DisplayName);
        languageTip.SetToolTip(_language, "Applies to the scope selected above — globally, or to one voice.");
        _language.SelectedIndexChanged += (_, _) => OnAnyChanged();
        body.Controls.Add(_language, 1, 7);

        body.Controls.Add(new Label { Text = "Text cleanup", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, 8);
        _textCleanupEnabled = new CheckBox
        {
            Text = "Clean noisy formatting before speaking (URLs, Markdown, code blocks, emojis)",
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        body.Controls.Add(_textCleanupEnabled, 1, 8);

        // Buttons
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(8) };
        _save = new Button { Text = "Save", AutoSize = true };
        _save.Click += (_, _) => SaveSettings();
        _testVoice = new Button { Text = "Test voice", AutoSize = true };
        _testVoice.Click += async (_, _) => await TestAsync();
        buttons.Controls.Add(_save);
        buttons.Controls.Add(_testVoice);

        // Wiring radios
        _rDraft.CheckedChanged    += (_, _) => { if (_rDraft.Checked    && !_suppress) ApplyPreset(QualityPreset.Draft); };
        _rBalanced.CheckedChanged += (_, _) => { if (_rBalanced.Checked && !_suppress) ApplyPreset(QualityPreset.Balanced); };
        _rQuality.CheckedChanged  += (_, _) => { if (_rQuality.Checked  && !_suppress) ApplyPreset(QualityPreset.Quality); };
        _rHiFi.CheckedChanged     += (_, _) => { if (_rHiFi.Checked     && !_suppress) ApplyPreset(QualityPreset.HiFi); };

        _totalStep.ValueChanged    += (_, _) => OnAnyChanged();
        _engineSpeed.ValueChanged  += (_, _) => OnAnyChanged();
        _dspRate.ValueChanged      += (_, _) => OnAnyChanged();
        _pitch.ValueChanged        += (_, _) => { if (!_suppress) UpdateLabels(); };
        _volumeTrim.ValueChanged   += (_, _) => OnAnyChanged();

        Controls.Add(body);
        Controls.Add(buttons);
        Controls.Add(scopeRow);
        Controls.Add(_bannerLabel);

        LoadFromSettings();
    }

    private static RadioButton MakeRadio(string text) =>
        new RadioButton { Text = text, AutoSize = true, Margin = new Padding(8, 6, 8, 0) };

    private static (TrackBar tb, Label lbl) AddSliderRow(TableLayoutPanel body, int row, string title, int min, int max, int defaultValue = -1, string? helpText = null)
    {
        var titleLabel = new Label { Text = title, AutoSize = true, Margin = new Padding(0, 8, 12, 0) };
        if (!string.IsNullOrEmpty(helpText))
        {
            var tip = new ToolTip { AutoPopDelay = 30000, InitialDelay = 400, ReshowDelay = 400 };
            tip.SetToolTip(titleLabel, helpText);
        }
        body.Controls.Add(titleLabel, 0, row);
        var pane = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 4, 0, 0) };
        // Pin the tooltip to the slider container too — hovering anywhere on the row shows help.
        if (!string.IsNullOrEmpty(helpText))
        {
            var tip2 = new ToolTip { AutoPopDelay = 30000, InitialDelay = 400, ReshowDelay = 400 };
            tip2.SetToolTip(pane, helpText);
        }
        var tb = new TrackBar { Minimum = min, Maximum = max, Width = 360, TickFrequency = Math.Max(1, (max - min) / 12) };
        if (defaultValue >= 0) tb.Value = Math.Clamp(defaultValue, min, max);
        var lbl = new Label { AutoSize = true, MinimumSize = new Size(80, 0), Margin = new Padding(8, 8, 0, 0) };
        pane.Controls.Add(tb);
        pane.Controls.Add(lbl);
        body.Controls.Add(pane, 1, row);
        return (tb, lbl);
    }

    private void OnAnyChanged()
    {
        if (_suppress) return;
        // Adjusting a slider implies "Custom" preset.
        _suppress = true;
        try { _rCustom.Checked = true; } finally { _suppress = false; }
        UpdateLabels();
    }

    private void ApplyPreset(QualityPreset p)
    {
        _suppress = true;
        try
        {
            switch (p)
            {
                case QualityPreset.Draft:    SetSliders(4,  100, 100); break;
                case QualityPreset.Balanced: SetSliders(6,  100, 100); break;
                case QualityPreset.Quality:  SetSliders(8,  100, 100); break;
                case QualityPreset.HiFi:     SetSliders(12, 100, 100); break;
            }
            UpdateLabels();
        }
        finally { _suppress = false; }
    }

    private void SetSliders(int totalStep, int engineSpeedX100, int dspRateX100)
    {
        _totalStep.Value = totalStep;
        _engineSpeed.Value = engineSpeedX100;
        _dspRate.Value = dspRateX100;
    }

    private void UpdateLabels()
    {
        _totalStepLabel.Text   = $"{_totalStep.Value}";
        _engineSpeedLabel.Text = $"{_engineSpeed.Value / 100.0:F2}x";
        _dspRateLabel.Text     = $"{_dspRate.Value / 100.0:F2}x";
        double pitchSt         = _pitch.Value * 0.5;
        _pitchLabel.Text       = $"{pitchSt:+0.0;-0.0;0.0} st";
        _volumeTrimLabel.Text  = $"{_volumeTrim.Value:+#;-#;0} dB";
    }

    private void LoadFromSettings()
    {
        _suppress = true;
        try
        {
            var s = EngineSettingsRegistry.Load();
            EngineSettings target = s;
            if (_scope.SelectedIndex > 0)
            {
                var voiceId = Voices.All[_scope.SelectedIndex - 1].Id;
                target = s.PerVoice.TryGetValue(voiceId, out var pv) ? pv.Over(s) : s.Clone();
                if (!s.PerVoice.ContainsKey(voiceId)) target.Preset = s.Preset; // start from global
            }
            _totalStep.Value   = Math.Clamp(target.TotalStep, _totalStep.Minimum, _totalStep.Maximum);
            _engineSpeed.Value = Math.Clamp((int)Math.Round(target.EngineSpeed * 100), _engineSpeed.Minimum, _engineSpeed.Maximum);
            _dspRate.Value     = Math.Clamp((int)Math.Round(target.DspRate * 100), _dspRate.Minimum, _dspRate.Maximum);
            _pitch.Value       = Math.Clamp((int)Math.Round((target.PitchSemitones ?? 0f) * 2f), _pitch.Minimum, _pitch.Maximum);
            _volumeTrim.Value  = Math.Clamp((int)Math.Round(target.VolumeTrimDb), _volumeTrim.Minimum, _volumeTrim.Maximum);

            int idx = Array.FindIndex(Voices.All, v => v.Id == target.DefaultVoice);
            _defaultVoice.SelectedIndex = idx < 0 ? 0 : idx;

            string langCode = SupertonicLanguages.Normalize(target.Language);
            int langIdx = Array.FindIndex(SupertonicLanguages.All, l => l.Code == langCode);
            _language.SelectedIndex = langIdx < 0 ? 0 : langIdx;

            switch (target.Preset)
            {
                case QualityPreset.Draft:    _rDraft.Checked    = true; break;
                case QualityPreset.Balanced: _rBalanced.Checked = true; break;
                case QualityPreset.Quality:  _rQuality.Checked  = true; break;
                case QualityPreset.HiFi:     _rHiFi.Checked     = true; break;
                default:                     _rCustom.Checked   = true; break;
            }
            UpdateLabels();
            _textCleanupEnabled.Checked = s.TextCleanup?.Enabled ?? true;
            _textCleanupEnabled.Enabled = _scope.SelectedIndex == 0;
            _clearOverrides.Visible = s.PerVoice.Count > 0;
        }
        finally { _suppress = false; }
    }

    private void SaveSettings()
    {
        var s = EngineSettingsRegistry.Load();
        // This tab's knobs (Tier A) over everything else as it stands: the
        // Advanced tab's values, GpuOnBattery, TailSilenceMs, the schema version
        // and keys another host wrote. Built from scratch, as it was until 0.3.0,
        // a global save quietly reset the ones nobody listed.
        var snapshot = s.Clone();
        float pitchSemitones = _pitch.Value * 0.5f;
        snapshot.TotalStep = _totalStep.Value;
        snapshot.EngineSpeed = _engineSpeed.Value / 100f;
        snapshot.DspRate = _dspRate.Value / 100f;
        snapshot.PitchSemitones = Math.Abs(pitchSemitones) < 0.0001f ? null : pitchSemitones;
        snapshot.VolumeTrimDb = _volumeTrim.Value;
        snapshot.DefaultVoice = Voices.All[Math.Max(0, _defaultVoice.SelectedIndex)].Id;
        snapshot.Language = SupertonicLanguages.All[Math.Max(0, _language.SelectedIndex)].Code;
        snapshot.Preset = CurrentPreset();

        if (_scope.SelectedIndex == 0)
        {
            // Global write — per-voice overrides come along in the clone.
            snapshot.TextCleanup ??= new TextCleanupOptions();
            snapshot.TextCleanup.Enabled = _textCleanupEnabled.Checked;
            EngineSettingsRegistry.Save(snapshot);
        }
        else
        {
            // A voice gets this tab's knobs and nothing else. Copying the Tier B
            // globals in as well — what this did until 0.3.0 — pinned them for
            // that voice, so the Advanced tab stopped reaching it (review item 32).
            var voiceId = Voices.All[_scope.SelectedIndex - 1].Id;
            s.PerVoice.TryGetValue(voiceId, out var existing);
            var entry = VoiceOverride.FromTierA(snapshot);
            float globalPitch = s.PitchSemitones ?? 0f;
            entry.PitchSemitones = Math.Abs(pitchSemitones - globalPitch) < 0.0001f ? null : pitchSemitones;
            if (existing is not null)
            {
                // Keep anything a hand edit set for this voice.
                entry.MaxChunkChars = existing.MaxChunkChars; entry.MinChunkChars = existing.MinChunkChars;
                entry.InterChunkSilenceMs = existing.InterChunkSilenceMs; entry.SynthesisSilenceSec = existing.SynthesisSilenceSec;
                entry.RateClampCeiling = existing.RateClampCeiling; entry.OnnxThreads = existing.OnnxThreads;
                entry.OnnxInterOpThreads = existing.OnnxInterOpThreads;
                entry.TrimChunkEdges = existing.TrimChunkEdges;
                entry.TrimLeadingSilence = existing.TrimLeadingSilence;
                entry.Extra = existing.Extra;
            }
            s.PerVoice[voiceId] = entry;
            EngineSettingsRegistry.Save(s);
        }
        LoadFromSettings();
    }

    private QualityPreset CurrentPreset()
    {
        if (_rDraft.Checked) return QualityPreset.Draft;
        if (_rBalanced.Checked) return QualityPreset.Balanced;
        if (_rQuality.Checked) return QualityPreset.Quality;
        if (_rHiFi.Checked) return QualityPreset.HiFi;
        return QualityPreset.Custom;
    }

    private const string TestPhrase =
        "This is a test of the VibeSuperTonic voice with current settings.";

    /// <summary>
    /// Speaks the test phrase through <see cref="RenderHostProcess"/>.
    ///
    /// This used to activate SAPI.SpVoice right here, which took the whole
    /// Control Panel down with an access violation inside ONNX Runtime the
    /// moment the engine started inference — the Control Panel is a
    /// self-contained single-file host and the engine cannot run in one. Settings
    /// are saved first, and the helper's engine reads them on activation.
    /// </summary>
    private async Task TestAsync()
    {
        SaveSettings();
        _testVoice.Enabled = false;
        try
        {
            string voiceId = _scope.SelectedIndex > 0
                ? Voices.All[_scope.SelectedIndex - 1].Id
                : Voices.All[Math.Max(0, _defaultVoice.SelectedIndex)].Id;
            await Task.Run(() => RenderHostProcess.Speak(voiceId, TestPhrase, null, CancellationToken.None));
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Test failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { _testVoice.Enabled = true; }
    }
}
