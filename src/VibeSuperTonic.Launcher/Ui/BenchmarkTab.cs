using System.Windows.Forms;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Ui.Controls;

namespace VibeSuperTonic.Launcher.Ui;

internal sealed class BenchmarkTab : UserControl
{
    private readonly GdiResourceTracker _gdi = new();
    private readonly TextBox _text;
    private readonly ComboBox _wordCount;
    private readonly ComboBox _voicePicker;
    private readonly CheckedListBox _presetPicker;
    private readonly Button _run;
    private readonly Button _stop;
    private readonly Label _progressLabel;
    private readonly ListView _results;
    private readonly TextBox _log;
    private IReadOnlyList<Voice> _voices = Array.Empty<Voice>();
    private CancellationTokenSource? _cts;
    private bool _textEditedByUser;
    private bool _suppressTextChanged;
    private bool _isRunningSelf;

    public BenchmarkTab()
    {
        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 2,
            Padding = new Padding(0, 0, 0, 4),
        };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        top.Controls.Add(new Label { Text = "Words:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 8, 4, 0) }, 0, 0);
        _wordCount = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90 };
        _wordCount.Items.AddRange(new object[] { 50, 100, 500, 1000, 5000, 10_000, 100_000 });
        _wordCount.SelectedIndex = 2;
        top.Controls.Add(_wordCount, 1, 0);

        top.Controls.Add(new Label { Text = "Voice:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 8, 4, 0) }, 2, 0);
        _voicePicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        _voicePicker.SelectedIndexChanged += (_, _) => OnSelectedVoiceChanged();
        top.Controls.Add(_voicePicker, 3, 0);

        top.Controls.Add(new Label { Text = "Presets:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 8, 4, 0) }, 0, 1);
        _presetPicker = new CheckedListBox
        {
            CheckOnClick = true,
            Width = 360,
            Height = 60,
            MultiColumn = true,
            ColumnWidth = 90,
        };
        _presetPicker.Items.Add("Draft", true);
        _presetPicker.Items.Add("Balanced", true);
        _presetPicker.Items.Add("Quality", true);
        _presetPicker.Items.Add("HiFi", true);
        top.Controls.Add(_presetPicker, 1, 1);
        top.SetColumnSpan(_presetPicker, 2);

        var buttonsPanel = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(8, 12, 0, 0),
            Anchor = AnchorStyles.Top | AnchorStyles.Left,
        };
        _run = new Button { Text = "Run", AutoSize = true };
        _run.Click += async (_, _) => await RunAsync();
        _stop = new Button { Text = "Stop", AutoSize = true, Enabled = false };
        _stop.Click += (_, _) =>
        {
            _cts?.Cancel();
            _stop.Enabled = false;
            _log?.AppendText("--- cancel requested ---" + Environment.NewLine);
        };
        buttonsPanel.Controls.Add(_run);
        buttonsPanel.Controls.Add(_stop);
        top.Controls.Add(buttonsPanel, 3, 1);

        _progressLabel = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(8, 4, 8, 4),
            Text = "Idle.",
            Font = _gdi.CreateFont(SystemFonts.DefaultFont, FontStyle.Bold),
            BackColor = Color.FromArgb(245, 248, 252),
        };

        _text = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            Height = 130,
            ScrollBars = ScrollBars.Vertical,
            Font = _gdi.CreateFont(FontFamily.GenericSerif, 9.5f),
            Text = LoadSampleText(),
        };
        _text.TextChanged += (_, _) =>
        {
            if (!_suppressTextChanged) _textEditedByUser = true;
        };

        _results = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        _results.Columns.Add("Preset", 90);
        _results.Columns.Add("Steps", 60);
        _results.Columns.Add("RTF", 80);
        _results.Columns.Add("CPU %", 70);
        _results.Columns.Add("Peak RAM", 90);
        _results.Columns.Add("Verdict", 220);
        _results.Columns.Add("Notes", 300);

        _log = new TextBox
        {
            Dock = DockStyle.Bottom,
            Multiline = true,
            Height = 90,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = _gdi.CreateFont(FontFamily.GenericMonospace, 8.25f),
        };

        var help = new Label
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            MaximumSize = new Size(1000, 0),
            Padding = new Padding(8, 6, 8, 6),
            BackColor = Color.FromArgb(248, 250, 255),
            Text = "How to read this:  RTF is the engine's synthesis speed — seconds of compute per second of speech.  < 0.5 = plenty of headroom (green).  0.5–1.0 = real-time but tight (yellow).  ≥ 1.0 = will not keep up (red, drop a preset).  CPU and RAM affect comfort, not whether playback works.  Pick the highest preset that stays green.\r\n"
                 + "Runs happen in the render helper, not in this window, and each one plays no audio.  Elapsed time is NOT the measurement: the engine paces its output to real time so playback keeps its last word, so a run always takes about as long as the speech it produces.",
        };

        Controls.Add(_results);
        Controls.Add(help);
        Controls.Add(_log);
        Controls.Add(_text);
        Controls.Add(_progressLabel);
        Controls.Add(top);

        SizeChanged += (_, _) =>
        {
            if (Width > 32)
                help.MaximumSize = new Size(Math.Max(320, Width - 20), 0);
        };

        MeasurementCoordinator.Shared.SnapshotChanged += OnCoordinatorSnapshotChanged;

        RefreshVoices();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!IsDisposed && !Disposing && !_isRunningSelf)
            ApplyCoordinatorState(MeasurementCoordinator.Shared.CurrentSnapshot);
    }

    private void OnCoordinatorSnapshotChanged(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<MeasurementQueueSnapshot>(ApplyCoordinatorState), snap); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        ApplyCoordinatorState(snap);
    }

    private void ApplyCoordinatorState(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing || _isRunningSelf) return;

        if (snap.IsBusy)
        {
            _run.Enabled = false;
            string who = string.IsNullOrWhiteSpace(snap.ActiveVoiceId) ? "" : $" ({snap.ActiveVoiceId})";
            string step = string.IsNullOrWhiteSpace(snap.ActiveStep) ? "" : $" — {snap.ActiveStep}";
            _progressLabel.Text = $"Busy: {snap.ActiveOperation ?? "Measurement running"}{who}{step}";
        }
        else
        {
            _run.Enabled = true;
            UpdateIdleStatusLabel(snap);
        }
    }

    private void UpdateIdleStatusLabel(MeasurementQueueSnapshot snap)
    {
        var selected = SelectedVoice();
        if (selected is null)
        {
            _progressLabel.Text = "Idle — install a voice on the Voices tab first.";
            return;
        }

        string canonical = MeasurementStateStore.NormalizeVoiceId(selected.QualifiedId);
        var rec = snap.Voices.FirstOrDefault(v => string.Equals(v.VoiceId, canonical, StringComparison.OrdinalIgnoreCase));
        if (rec is null)
        {
            _progressLabel.Text = $"Idle — {selected.DisplayName}.";
        }
        else
        {
            _progressLabel.Text = rec.Status == MeasurementStatus.Measured
                ? $"Idle — {selected.DisplayName} (machine profile: {rec.Summary ?? "measured"})."
                : $"Idle — {selected.DisplayName} ({MeasurementQueuePanel.FormatStatus(rec.Status)} on This machine tab).";
        }
    }

    private static string LoadSampleText()
    {
        try
        {
            string p = Path.Combine(AppContext.BaseDirectory, "samples", "twenty-thousand-leagues.txt");
            if (File.Exists(p)) return File.ReadAllText(p);
        }
        catch { }
        return DefaultSample;
    }

    public void RefreshVoices()
    {
        string? prev = _voices.Count > 0 && _voicePicker.SelectedIndex >= 0 && _voicePicker.SelectedIndex < _voices.Count
            ? _voices[_voicePicker.SelectedIndex].QualifiedId
            : null;
        _voices = Voices.ForRegistration(DataPaths.BaseDir);
        _voicePicker.Items.Clear();
        foreach (var v in _voices) _voicePicker.Items.Add(v.DisplayName);
        int idx = 0;
        if (prev is not null)
        {
            for (int i = 0; i < _voices.Count; i++)
            {
                if (_voices[i].QualifiedId.Equals(prev, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
            }
        }
        if (_voicePicker.Items.Count > 0) _voicePicker.SelectedIndex = idx;
        OnSelectedVoiceChanged();
    }

    private Voice? SelectedVoice() =>
        _voices.Count > 0 && _voicePicker.SelectedIndex >= 0 && _voicePicker.SelectedIndex < _voices.Count
            ? _voices[_voicePicker.SelectedIndex]
            : null;

    private void OnSelectedVoiceChanged()
    {
        var selected = SelectedVoice();
        bool supportsSteps = selected is null || EngineCapabilities.For(selected.Engine).SupportsDiffusionSteps;
        _presetPicker.Enabled = supportsSteps;

        if (!_textEditedByUser && selected is not null)
        {
            string? primary = VoiceSampleText.NormalizePrimary(selected.PrimaryIsoCode);
            string sample = primary is null or "en"
                ? LoadSampleText()
                : VoiceSampleText.ForLanguage(selected.PrimaryIsoCode, tuneTest: false);
            _suppressTextChanged = true;
            try { _text.Text = sample; }
            finally { _suppressTextChanged = false; }
        }

        if (!_isRunningSelf)
            ApplyCoordinatorState(MeasurementCoordinator.Shared.CurrentSnapshot);
    }

    private async Task RunAsync()
    {
        var selected = SelectedVoice();
        if (selected is null)
        {
            _results.Items.Clear();
            _log.Clear();
            _progressLabel.Text = "No voices installed — install a voice from the Voices tab first.";
            _log.AppendText("No voices installed yet. Open the Voices tab to install a voice before running benchmarks." + Environment.NewLine);
            return;
        }

        if (MeasurementCoordinator.Shared.IsBusy)
        {
            _progressLabel.Text = "Another measurement is already running — wait or cancel it first.";
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _isRunningSelf = true;
        _results.Items.Clear();
        _log.Clear();
        _run.Enabled = false;
        _stop.Enabled = true;

        string voiceId = selected.QualifiedId;
        int wordCap = _wordCount.SelectedItem is int w ? w : 500;
        string text = _text.Text;

        bool supportsSteps = EngineCapabilities.For(selected.Engine).SupportsDiffusionSteps;
        var presets = new List<QualityPreset>();
        if (!supportsSteps)
        {
            presets.Add(QualityPreset.Balanced);
        }
        else
        {
            for (int i = 0; i < _presetPicker.Items.Count; i++)
                if (_presetPicker.GetItemChecked(i))
                    presets.Add(Enum.Parse<QualityPreset>((string)_presetPicker.Items[i]));
        }

        var progress = new Progress<string>(msg =>
        {
            if (!IsDisposed && !Disposing) _log.AppendText(msg + Environment.NewLine);
        });

        try
        {
            await MeasurementCoordinator.Shared.RunExclusiveAsync(
                "Preset benchmark",
                voiceId,
                async runCt =>
                {
                    using var restore = EngineSettingsRegistry.BeginTemporaryChange(progress);
                    int idx = 0;
                    int benchWords = Bench.Benchmark.CountWords(Bench.Benchmark.TrimToWords(text, wordCap));
                    foreach (var preset in presets)
                    {
                        idx++;
                        if (runCt.IsCancellationRequested) break;
                        string prefix = $"Running {preset} ({idx}/{presets.Count}) on {voiceId} — {benchWords} words";
                        DispatchUi(() => _progressLabel.Text = prefix + "…");
                        var pct = new InlineProgress<int>(p => DispatchUi(() => _progressLabel.Text = $"{prefix} — {p}%"));
                        var r = await Benchmark.RunAsync(preset, voiceId, text, wordCap, progress, runCt, pct);
                        if (IsDisposed || Disposing) return 0;
                        DispatchUi(() => AddResultRow(r));
                        if (runCt.IsCancellationRequested)
                        {
                            DispatchUi(() => _progressLabel.Text = $"Cancelled at {preset} ({idx}/{presets.Count}).");
                            break;
                        }
                    }
                    if (!runCt.IsCancellationRequested)
                        DispatchUi(() => _progressLabel.Text = $"Done. {presets.Count} preset(s).");
                    return presets.Count;
                },
                ct);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && !Disposing)
                _progressLabel.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                _log.AppendText($"Benchmark failed: {ex.Message}{Environment.NewLine}");
                _progressLabel.Text = "Failed.";
            }
        }
        finally
        {
            _isRunningSelf = false;
            if (!IsDisposed && !Disposing)
            {
                _stop.Enabled = false;
                _run.Enabled = !MeasurementCoordinator.Shared.IsBusy;
            }
        }
    }

    private void DispatchUi(Action action)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && !Disposing)
                        action();
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        action();
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private void AddResultRow(BenchmarkResult r)
    {
        var (colour, verdict) = Benchmark.Verdict(r);
        var item = new ListViewItem(r.Preset.ToString());
        item.SubItems.Add(r.TotalStep.ToString());
        item.SubItems.Add(double.IsNaN(r.Rtf) ? "—" : r.Rtf.ToString("F2"));
        item.SubItems.Add(r.AverageCpuPct.ToString("F0"));
        item.SubItems.Add($"{r.PeakProcessRssMb:F0} MB");
        item.SubItems.Add(verdict);
        item.SubItems.Add(r.Error ?? $"start {r.StartupSeconds:F1}s · first audio {r.FirstByteMs:F0}ms · {r.AudioSeconds:F0}s audio");
        item.UseItemStyleForSubItems = false;
        item.SubItems[5].BackColor = ColorTranslator.FromHtml(colour);
        item.SubItems[5].ForeColor = Color.White;
        _results.Items.Add(item);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            MeasurementCoordinator.Shared.SnapshotChanged -= OnCoordinatorSnapshotChanged;
            try { _cts?.Cancel(); } catch { }
            _cts?.Dispose();
            _cts = null;
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }

    private const string DefaultSample =
        "The deep sea, sir, is unknown to us. What may exist in its abysmal depths? " +
        "What beings can or do live twelve or fifteen miles below the surface of the ocean? " +
        "Of what organisation are these animals? It is scarcely possible to conjecture. " +
        "However, the solution of this problem may be reserved for me. To you. Either I will know, " +
        "or I will not exist.  — adapted from Twenty Thousand Leagues Under the Sea, Jules Verne (Project Gutenberg).";
}
