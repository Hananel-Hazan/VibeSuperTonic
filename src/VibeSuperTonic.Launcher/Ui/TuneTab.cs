using System.Windows.Forms;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Host;
using VibeSuperTonic.Launcher.Ui.Controls;

namespace VibeSuperTonic.Launcher.Ui;

internal sealed class TuneTab : UserControl
{
    private readonly GdiResourceTracker _gdi = new();
    private sealed record ScopeItem(string Label, VoiceEngine? EngineScope, Voice? VoiceScope)
    {
        public override string ToString() => Label;
    }

    private sealed record LanguageOption(string Code, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private static readonly LanguageOption[] BaseLanguages = BuildBaseLanguages();

    private static LanguageOption[] BuildBaseLanguages()
    {
        var list = new List<LanguageOption>(SupertonicLanguages.All.Length + 4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in SupertonicLanguages.All)
        {
            if (seen.Add(l.Code))
                list.Add(new LanguageOption(l.Code, l.DisplayName));
        }
        // Multi-engine languages outside SupertonicLanguages.All (Phonikud, Kokoro, BlueTTS).
        foreach (var extra in new (string Code, string Name)[]
        {
            ("he", "Hebrew"),
            ("zh", "Chinese (Mandarin)"),
            ("en-us", "English (US)"),
            ("en-gb", "English (UK)"),
        })
        {
            if (seen.Add(extra.Code))
                list.Add(new LanguageOption(extra.Code, extra.Name));
        }
        return list.ToArray();
    }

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
    private readonly ComboBox _precision;
    private readonly TrackBar _cfgScale;
    private readonly Label _cfgScaleLabel;
    private readonly ComboBox _defaultVoice;
    private readonly ComboBox _language;
    private readonly CheckBox _textCleanupEnabled;
    private readonly Button _save, _testVoice, _clearOverrides;
    private readonly Label _bannerLabel;
    private readonly Label _statusLabel;
    private readonly Label _measurementBadge;
    private IReadOnlyList<Voice> _voices = Array.Empty<Voice>();
    private bool _suppress;

    public TuneTab()
    {
        // Banner row
        _bannerLabel = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(8, 6, 8, 6),
            BackColor = Color.FromArgb(255, 248, 220),
            Text = "Tip: tune globally, per engine, or per voice. Controls that do not apply to the selected engine are automatically disabled.",
        };

        _measurementBadge = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(8, 4, 8, 4),
            BackColor = Color.FromArgb(255, 243, 205),
            ForeColor = Color.FromArgb(130, 80, 0),
            Visible = false,
            Text = "",
        };

        // Scope row
        var scopeRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            Padding = new Padding(0, 2, 0, 2),
        };
        scopeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scopeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scopeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scopeRow.Controls.Add(new Label { Text = "Apply to:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 8, 4, 0) }, 0, 0);
        _scope = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 340,
            DropDownWidth = 380,
        };
        _scope.SelectedIndexChanged += (_, _) => LoadFromSettings();
        scopeRow.Controls.Add(_scope, 1, 0);

        _clearOverrides = new Button { Text = "Clear all engine && voice overrides", AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(0, 4, 8, 0) };
        _clearOverrides.Click += (_, _) =>
        {
            var s = EngineSettingsRegistry.Load();
            s.PerEngine.Clear();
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
            AutoScroll = true,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        int row = 0;
        body.Controls.Add(new Label { Text = "Quality preset", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, row);
        var presetPanel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        _rDraft    = MakeRadio("Draft");
        _rBalanced = MakeRadio("Balanced");
        _rQuality  = MakeRadio("Quality");
        _rHiFi     = MakeRadio("HiFi");
        _rCustom   = MakeRadio("Custom");
        presetPanel.Controls.AddRange(new Control[] { _rDraft, _rBalanced, _rQuality, _rHiFi, _rCustom });
        body.Controls.Add(presetPanel, 1, row++);

        (_totalStep, _totalStepLabel) = AddSliderRow(body, row++, "Diffusion steps (CPU)", 2, 24, 6, helpText:
            "Denoising iterations per chunk (Supertonic 3 and BlueTTS V3). Ignored by Piper, Kokoro, and Phonon.");
        (_engineSpeed, _engineSpeedLabel) = AddSliderRow(body, row++, "Engine speed (model)", 100, 100, 100, helpText:
            "Model speaking speed (0.50x – 2.00x) for Kokoro, Piper, and BlueTTS; locked at 1.00x for Supertonic, Phonon, and Global.");
        _engineSpeed.Enabled = false;
        (_dspRate, _dspRateLabel) = AddSliderRow(body, row++, "DSP rate (post)", 50, 200, 100, helpText:
            "Pitch-preserving time-stretch applied after synthesis (0.5x – 2.0x). Works across all engines.");
        (_pitch, _pitchLabel) = AddSliderRow(body, row++, "Pitch (semitones)", -12, 12, 0, helpText:
            "Duration-preserving pitch shift in half-semitone steps (-6.0 to +6.0 semitones).");
        (_volumeTrim, _volumeTrimLabel) = AddSliderRow(body, row++, "Volume trim (dB)", -12, 6, 0, helpText:
            "Pre-output gain on top of the SAPI client's volume slider.");

        body.Controls.Add(new Label { Text = "Model precision", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, row);
        _precision = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        _precision.Items.AddRange(new object[] { "auto (engine default)", "int8 (lower RAM)", "fp32 (full precision)" });
        _precision.SelectedIndex = 0;
        body.Controls.Add(_precision, 1, row++);

        (_cfgScale, _cfgScaleLabel) = AddSliderRow(body, row++, "CFG guidance (BlueTTS)", 10, 80, (int)Math.Round(BlueTtsAssets.DefaultCfgScale * 10f), helpText:
            $"Classifier-free guidance scale for BlueTTS V3 (1.0 – 8.0, default {BlueTtsAssets.DefaultCfgScale:F1}). Higher = crisper articulation.");

        body.Controls.Add(new Label { Text = "Default voice", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, row);
        _defaultVoice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        _defaultVoice.SelectedIndexChanged += (_, _) => OnAnyChanged();
        body.Controls.Add(_defaultVoice, 1, row++);

        var languageLabel = new Label { Text = "Language", AutoSize = true, Margin = new Padding(0, 8, 12, 0) };
        var languageTip = _gdi.CreateToolTip();
        languageTip.SetToolTip(languageLabel,
            "Default language for multilingual voices (Supertonic 3 / BlueTTS V3) when the app does not send xml:lang.");
        body.Controls.Add(languageLabel, 0, row);
        _language = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        foreach (var l in BaseLanguages) _language.Items.Add(l);
        _language.SelectedIndexChanged += (_, _) => OnAnyChanged();
        body.Controls.Add(_language, 1, row++);

        body.Controls.Add(new Label { Text = "Text cleanup", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, row);
        _textCleanupEnabled = new CheckBox
        {
            Text = "Clean noisy formatting before speaking (URLs, Markdown, code blocks, emojis)",
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        body.Controls.Add(_textCleanupEnabled, 1, row++);

        // Buttons + live test status
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(8),
        };
        _save = new Button { Text = "Save", AutoSize = true };
        _save.Click += (_, _) => SaveSettings();
        _testVoice = new Button { Text = "Test voice", AutoSize = true };
        _testVoice.Click += async (_, _) => await TestAsync();
        _statusLabel = new Label
        {
            AutoSize = true,
            Margin = new Padding(12, 6, 0, 0),
            ForeColor = Color.DimGray,
            Text = "Ready.",
        };
        buttons.Controls.Add(_save);
        buttons.Controls.Add(_testVoice);
        buttons.Controls.Add(_statusLabel);

        // Wiring radios
        _rDraft.CheckedChanged    += (_, _) => { if (_rDraft.Checked    && !_suppress) ApplyPreset(QualityPreset.Draft); };
        _rBalanced.CheckedChanged += (_, _) => { if (_rBalanced.Checked && !_suppress) ApplyPreset(QualityPreset.Balanced); };
        _rQuality.CheckedChanged  += (_, _) => { if (_rQuality.Checked  && !_suppress) ApplyPreset(QualityPreset.Quality); };
        _rHiFi.CheckedChanged     += (_, _) => { if (_rHiFi.Checked     && !_suppress) ApplyPreset(QualityPreset.HiFi); };

        _totalStep.ValueChanged   += (_, _) => OnAnyChanged();
        _engineSpeed.ValueChanged += (_, _) => OnAnyChanged();
        _dspRate.ValueChanged     += (_, _) => OnAnyChanged();
        _pitch.ValueChanged       += (_, _) => { if (!_suppress) UpdateLabels(); };
        _volumeTrim.ValueChanged  += (_, _) => OnAnyChanged();
        _cfgScale.ValueChanged    += (_, _) => { if (!_suppress) UpdateLabels(); };

        // Populate controls before parenting body into TuneTab so TrackBar range/value
        // initialization does not eagerly force Win32 HWND creation before MainForm adds the tab.
        RefreshVoices();
        ApplyMeasurementBadge(MeasurementCoordinator.Shared.CurrentSnapshot);

        Controls.Add(body);
        Controls.Add(buttons);
        Controls.Add(scopeRow);
        Controls.Add(_measurementBadge);
        Controls.Add(_bannerLabel);

        MeasurementCoordinator.Shared.SnapshotChanged += OnCoordinatorSnapshotChanged;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!IsDisposed && !Disposing)
            ApplyMeasurementBadge(MeasurementCoordinator.Shared.CurrentSnapshot);
    }

    private void OnCoordinatorSnapshotChanged(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<MeasurementQueueSnapshot>(ApplyMeasurementBadge), snap); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        ApplyMeasurementBadge(snap);
    }

    private void ApplyMeasurementBadge(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing) return;
        if (snap.IsBusy)
        {
            string active = string.IsNullOrWhiteSpace(snap.ActiveVoiceId) ? "" : $" ({snap.ActiveVoiceId})";
            string step = string.IsNullOrWhiteSpace(snap.ActiveStep) ? "" : $" — {snap.ActiveStep}";
            _measurementBadge.Text = $"Measurement in progress{active}{step}";
            _measurementBadge.BackColor = Color.FromArgb(225, 240, 255);
            _measurementBadge.ForeColor = Color.FromArgb(16, 62, 102);
            _measurementBadge.Visible = true;
            return;
        }

        int pending = snap.Pending.Count;
        if (pending > 0)
        {
            _measurementBadge.Text = $"{pending} downloaded voice(s) need measurement — open Benchmark → This machine to measure.";
            _measurementBadge.BackColor = Color.FromArgb(255, 243, 205);
            _measurementBadge.ForeColor = Color.FromArgb(130, 80, 0);
            _measurementBadge.Visible = true;
        }
        else
        {
            _measurementBadge.Text = "";
            _measurementBadge.Visible = false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            MeasurementCoordinator.Shared.SnapshotChanged -= OnCoordinatorSnapshotChanged;
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }

    public void RefreshVoices()
    {
        _suppress = true;
        try
        {
            string? prevScope = (_scope.SelectedItem as ScopeItem)?.Label;
            _voices = Voices.ForRegistration(DataPaths.BaseDir);

            _scope.Items.Clear();
            _scope.Items.Add(new ScopeItem("All voices (global)", null, null));
            foreach (var eng in new[] { VoiceEngine.Supertonic, VoiceEngine.Piper, VoiceEngine.Kokoro, VoiceEngine.Phonon, VoiceEngine.BlueTts })
                _scope.Items.Add(new ScopeItem($"Per engine: {Voices.EngineDisplayName(eng)}", eng, null));
            foreach (var v in _voices)
                _scope.Items.Add(new ScopeItem($"Per voice: {v.DisplayName}", v.Engine, v));

            int scopeIdx = 0;
            if (prevScope is not null)
            {
                for (int i = 0; i < _scope.Items.Count; i++)
                {
                    if (_scope.Items[i] is ScopeItem si && si.Label == prevScope) { scopeIdx = i; break; }
                }
            }
            _scope.SelectedIndex = scopeIdx;

            _defaultVoice.Items.Clear();
            foreach (var v in _voices) _defaultVoice.Items.Add(v.DisplayName);
        }
        finally { _suppress = false; }

        LoadFromSettings();
        _ = MeasurementCoordinator.Shared.RefreshAsync();
    }

    private static RadioButton MakeRadio(string text) =>
        new RadioButton { Text = text, AutoSize = true, Margin = new Padding(8, 6, 8, 0) };

    private (TrackBar tb, Label lbl) AddSliderRow(TableLayoutPanel body, int row, string title, int min, int max, int defaultValue = -1, string? helpText = null)
    {
        var titleLabel = new Label { Text = title, AutoSize = true, Margin = new Padding(0, 8, 12, 0) };
        if (!string.IsNullOrEmpty(helpText))
        {
            var tip = _gdi.CreateToolTip();
            tip.SetToolTip(titleLabel, helpText);
        }
        body.Controls.Add(titleLabel, 0, row);
        var pane = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 4, 0, 0) };
        if (!string.IsNullOrEmpty(helpText))
        {
            var tip2 = _gdi.CreateToolTip();
            tip2.SetToolTip(pane, helpText);
        }
        var tb = new TrackBar { Minimum = min, Maximum = max, Width = 340, TickFrequency = Math.Max(1, (max - min) / 12) };
        if (defaultValue >= min && defaultValue <= max) tb.Value = defaultValue;
        var lbl = new Label { AutoSize = true, MinimumSize = new Size(80, 0), Margin = new Padding(8, 8, 0, 0) };
        pane.Controls.Add(tb);
        pane.Controls.Add(lbl);
        body.Controls.Add(pane, 1, row);
        return (tb, lbl);
    }

    private void OnAnyChanged()
    {
        if (_suppress) return;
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
        _totalStep.Value = Math.Clamp(totalStep, _totalStep.Minimum, _totalStep.Maximum);
        _engineSpeed.Value = Math.Clamp(engineSpeedX100, _engineSpeed.Minimum, _engineSpeed.Maximum);
        _dspRate.Value = Math.Clamp(dspRateX100, _dspRate.Minimum, _dspRate.Maximum);
    }

    private void UpdateLabels()
    {
        _totalStepLabel.Text   = $"{_totalStep.Value}";
        _engineSpeedLabel.Text = $"{_engineSpeed.Value / 100.0:F2}x";
        _dspRateLabel.Text     = $"{_dspRate.Value / 100.0:F2}x";
        double pitchSt         = _pitch.Value * 0.5;
        _pitchLabel.Text       = $"{pitchSt:+0.0;-0.0;0.0} st";
        _volumeTrimLabel.Text  = $"{_volumeTrim.Value:+#;-#;0} dB";
        _cfgScaleLabel.Text    = $"{_cfgScale.Value / 10.0:F1}";
    }

    private ScopeItem CurrentScope =>
        _scope.SelectedItem as ScopeItem ?? new ScopeItem("All voices (global)", null, null);

    private void LoadFromSettings()
    {
        _suppress = true;
        try
        {
            var s = EngineSettingsRegistry.Load();
            var scope = CurrentScope;
            EngineSettings target = s;
            if (scope.VoiceScope is { } vs)
            {
                target = s.ResolveFor(vs.QualifiedId);
            }
            else if (scope.EngineScope is { } es)
            {
                string ek = Voices.EngineTag(es);
                target = s.PerEngine.TryGetValue(ek, out var ov) ? ov.Over(s) : s.Clone();
            }

            // Capability-driven enabling when scoped to a specific engine or voice.
            // Update _engineSpeed range & enabled BEFORE assigning _engineSpeed.Value
            // so saved non-1.0 speeds (e.g. 1.25x on Kokoro/Piper) are not clamped to 100.
            bool isGlobal = scope.EngineScope is null && scope.VoiceScope is null;
            var caps = scope.EngineScope is { } eng ? EngineCapabilities.ForOrNull(eng) : null;
            bool stepsEnabled = isGlobal || (caps?.SupportsDiffusionSteps ?? true);
            bool engineSpeedEnabled = !isGlobal && caps is not null
                && caps.SpeedMode is EngineSpeedMode.NativeSpeed or EngineSpeedMode.CalibratedLengthScale;
            bool precisionEnabled = isGlobal || (caps?.SupportsPrecisionOverride ?? false);
            bool cfgEnabled = isGlobal || (caps?.SupportsCfgScale ?? false);
            bool langEnabled = isGlobal || (caps?.SupportsPerUtteranceLanguage ?? false);

            if (engineSpeedEnabled)
            {
                _engineSpeed.Minimum = 50;
                _engineSpeed.Maximum = 200;
                _engineSpeed.TickFrequency = 10;
                _engineSpeed.Enabled = true;
            }
            else
            {
                _engineSpeed.Minimum = 100;
                _engineSpeed.Maximum = 100;
                _engineSpeed.TickFrequency = 1;
                _engineSpeed.Enabled = false;
            }

            _totalStep.Value   = Math.Clamp(target.TotalStep, _totalStep.Minimum, _totalStep.Maximum);
            _engineSpeed.Value = Math.Clamp((int)Math.Round(target.EngineSpeed * 100), _engineSpeed.Minimum, _engineSpeed.Maximum);
            _dspRate.Value     = Math.Clamp((int)Math.Round(target.DspRate * 100), _dspRate.Minimum, _dspRate.Maximum);
            _pitch.Value       = Math.Clamp((int)Math.Round((target.PitchSemitones ?? 0f) * 2f), _pitch.Minimum, _pitch.Maximum);
            _volumeTrim.Value  = Math.Clamp((int)Math.Round(target.VolumeTrimDb), _volumeTrim.Minimum, _volumeTrim.Maximum);
            _cfgScale.Value    = Math.Clamp((int)Math.Round((target.CfgScale ?? BlueTtsAssets.DefaultCfgScale) * 10f), _cfgScale.Minimum, _cfgScale.Maximum);

            _precision.SelectedIndex = (target.Precision ?? "").Trim().ToLowerInvariant() switch
            {
                "int8" => 1,
                "fp32" => 2,
                _ => 0,
            };

            int defIdx = -1;
            string activeVoiceId = target.EffectiveVoice;
            for (int i = 0; i < _voices.Count; i++)
            {
                if (_voices[i].QualifiedId.Equals(activeVoiceId, StringComparison.OrdinalIgnoreCase)
                    || _voices[i].Id.Equals(activeVoiceId, StringComparison.OrdinalIgnoreCase))
                { defIdx = i; break; }
            }
            if (_defaultVoice.Items.Count > 0)
                _defaultVoice.SelectedIndex = defIdx < 0 ? 0 : defIdx;

            // Preserve any valid multi-engine or custom language code without silently
            // coercing he / zh / en-gb / en-us back to "en".
            string langCode = string.IsNullOrWhiteSpace(target.Language)
                ? SupertonicLanguages.Default
                : target.Language.Trim().ToLowerInvariant();
            int langIdx = -1;
            for (int i = 0; i < _language.Items.Count; i++)
            {
                if (_language.Items[i] is LanguageOption lo
                    && string.Equals(lo.Code, langCode, StringComparison.OrdinalIgnoreCase))
                { langIdx = i; break; }
            }
            if (langIdx < 0)
            {
                langIdx = _language.Items.Add(new LanguageOption(langCode, langCode));
            }
            _language.SelectedIndex = langIdx;

            switch (target.Preset)
            {
                case QualityPreset.Draft:    _rDraft.Checked    = true; break;
                case QualityPreset.Balanced: _rBalanced.Checked = true; break;
                case QualityPreset.Quality:  _rQuality.Checked  = true; break;
                case QualityPreset.HiFi:     _rHiFi.Checked     = true; break;
                default:                     _rCustom.Checked   = true; break;
            }

            _rDraft.Enabled = _rBalanced.Enabled = _rQuality.Enabled = _rHiFi.Enabled = _rCustom.Enabled = stepsEnabled;
            _totalStep.Enabled = stepsEnabled;
            _precision.Enabled = precisionEnabled;
            _cfgScale.Enabled = cfgEnabled;
            _language.Enabled = langEnabled;
            _defaultVoice.Enabled = isGlobal;
            _textCleanupEnabled.Checked = s.TextCleanup?.Enabled ?? true;
            _textCleanupEnabled.Enabled = isGlobal;
            _clearOverrides.Visible = s.PerVoice.Count > 0 || s.PerEngine.Count > 0;
            UpdateLabels();
        }
        finally { _suppress = false; }
    }

    private void SaveSettings()
    {
        var s = EngineSettingsRegistry.Load();
        var scope = CurrentScope;
        var snapshot = s.Clone();
        float pitchSemitones = _pitch.Value * 0.5f;
        string? precisionVal = _precision.SelectedIndex switch { 1 => "int8", 2 => "fp32", _ => null };
        float cfgVal = _cfgScale.Value / 10f;

        snapshot.TotalStep = _totalStep.Value;
        snapshot.EngineSpeed = _engineSpeed.Value / 100f;
        snapshot.DspRate = _dspRate.Value / 100f;
        snapshot.PitchSemitones = Math.Abs(pitchSemitones) < 0.0001f ? null : pitchSemitones;
        snapshot.VolumeTrimDb = _volumeTrim.Value;
        snapshot.Precision = precisionVal;
        snapshot.CfgScale = Math.Abs(cfgVal - BlueTtsAssets.DefaultCfgScale) < 0.01f ? null : cfgVal;
        if (_voices.Count > 0 && _defaultVoice.SelectedIndex >= 0 && _defaultVoice.SelectedIndex < _voices.Count)
            snapshot.SetVoice(_voices[_defaultVoice.SelectedIndex].QualifiedId);
        snapshot.Language = (_language.SelectedItem as LanguageOption)?.Code ?? SupertonicLanguages.Default;
        snapshot.Preset = CurrentPreset();

        if (scope.EngineScope is null && scope.VoiceScope is null)
        {
            snapshot.TextCleanup ??= new TextCleanupOptions();
            snapshot.TextCleanup.Enabled = _textCleanupEnabled.Checked;
            EngineSettingsRegistry.Save(snapshot);
        }
        else if (scope.VoiceScope is { } vs)
        {
            string engineKey = Voices.EngineTag(vs.Engine);
            string key = SettingsScope.KeyFor(VoiceId.Parse(vs.QualifiedId));
            // Diff against global + PerEngine[engineKey] so voice overrides only store
            // what differs for this voice rather than pinning unrelated engine/global defaults.
            var baseline = s.PerEngine.TryGetValue(engineKey, out var engOv) ? engOv.Over(s) : s;
            s.PerVoice.TryGetValue(key, out var existing);
            var entry = BuildOverride(snapshot, baseline, engineKey, existing);
            s.PerVoice[key] = entry;
            EngineSettingsRegistry.Save(s);
        }
        else if (scope.EngineScope is { } es)
        {
            string key = Voices.EngineTag(es);
            s.PerEngine.TryGetValue(key, out var existing);
            var entry = BuildOverride(snapshot, s, key, existing);
            s.PerEngine[key] = entry;
            EngineSettingsRegistry.Save(s);
        }
        LoadFromSettings();
    }

    private static VoiceOverride BuildOverride(
        EngineSettings snapshot, EngineSettings baseline, string engineKey, VoiceOverride? existing)
    {
        var entry = VoiceOverride.FromDiff(snapshot, baseline, engineKey);
        if (existing is not null)
        {
            entry.MaxChunkChars = existing.MaxChunkChars;
            entry.MinChunkChars = existing.MinChunkChars;
            entry.InterChunkSilenceMs = existing.InterChunkSilenceMs;
            entry.SynthesisSilenceSec = existing.SynthesisSilenceSec;
            entry.RateClampCeiling = existing.RateClampCeiling;
            entry.OnnxThreads = existing.OnnxThreads;
            entry.OnnxInterOpThreads = existing.OnnxInterOpThreads;
            entry.TrimChunkEdges = existing.TrimChunkEdges;
            entry.TrimLeadingSilence = existing.TrimLeadingSilence;
            entry.Extra = existing.Extra;
        }
        return entry;
    }

    private QualityPreset CurrentPreset()
    {
        if (_rDraft.Checked) return QualityPreset.Draft;
        if (_rBalanced.Checked) return QualityPreset.Balanced;
        if (_rQuality.Checked) return QualityPreset.Quality;
        if (_rHiFi.Checked) return QualityPreset.HiFi;
        return QualityPreset.Custom;
    }

    private async Task TestAsync()
    {
        SaveSettings();
        _testVoice.Enabled = false;
        _statusLabel.Text = "Loading voice and speaking test...";
        _statusLabel.ForeColor = Color.FromArgb(16, 62, 102);
        try
        {
            var scope = CurrentScope;
            Voice? chosen = scope.VoiceScope;
            if (chosen is null && scope.EngineScope is { } eng)
                chosen = _voices.FirstOrDefault(v => v.Engine == eng);
            if (chosen is null && _voices.Count > 0)
                chosen = _voices[Math.Clamp(_defaultVoice.SelectedIndex, 0, _voices.Count - 1)];
            if (chosen is null)
            {
                MessageBox.Show(this, "No voices are installed yet. Install a voice on the Voices tab first.",
                    "Test voice", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _statusLabel.Text = "No voices installed.";
                _statusLabel.ForeColor = Color.DimGray;
                return;
            }

            _statusLabel.Text = $"Loading {chosen.DisplayName} and speaking test...";
            string phrase = VoiceSampleText.ForLanguage(chosen.PrimaryIsoCode, tuneTest: true);
            await Task.Run(() => RenderHostProcess.Speak(chosen.QualifiedId, phrase, null, CancellationToken.None));
            if (!IsDisposed && !Disposing)
            {
                _statusLabel.Text = "Test completed.";
                _statusLabel.ForeColor = Color.ForestGreen;
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                _statusLabel.Text = "Test failed.";
                _statusLabel.ForeColor = Color.Firebrick;
                MessageBox.Show(this, ex.Message, "Test failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            if (!IsDisposed && !Disposing)
                _testVoice.Enabled = true;
        }
    }
}
