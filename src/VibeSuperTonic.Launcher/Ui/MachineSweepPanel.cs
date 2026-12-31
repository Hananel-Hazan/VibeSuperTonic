using System.Windows.Forms;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Ui.Controls;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher.Ui;

/// <summary>
/// "Measure this machine" — the thread and provider sweep, downloaded-only
/// multi-voice measurement queue, and what was decided.
/// </summary>
internal sealed class MachineSweepPanel : UserControl
{
    private readonly GdiResourceTracker _gdi = new();
    private readonly MeasurementQueuePanel _queuePanel;
    private readonly ComboBox _voicePicker;
    private readonly CheckBox _includeGpu;
    private readonly CheckBox _force;
    private readonly Button _run;
    private readonly Button _stop;
    private readonly Label _progress;
    private readonly Label _current;
    private readonly ListView _results;
    private readonly TextBox _notes;
    private readonly TextBox _log;
    private IReadOnlyList<Voice> _voices = Array.Empty<Voice>();
    private CancellationTokenSource? _cts;
    private bool _isRunningSelf;
    private string? _lastSeenQueueVoice;

    public MachineSweepPanel()
    {
        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 5,
            RowCount = 2,
            Padding = new Padding(0, 0, 0, 4),
        };
        for (int i = 0; i < 4; i++) top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        top.Controls.Add(new Label { Text = "Voice:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 10, 4, 0) }, 0, 0);
        _voicePicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, Margin = new Padding(0, 6, 8, 0) };
        _voicePicker.SelectedIndexChanged += (_, _) => ShowStoredProfile();
        top.Controls.Add(_voicePicker, 1, 0);

        _includeGpu = new CheckBox
        {
            Text = "Include DirectML",
            Checked = true,
            AutoSize = true,
            Margin = new Padding(8, 8, 8, 0),
        };
        var tip = _gdi.CreateToolTip();
        tip.SetToolTip(_includeGpu,
            "Adds one GPU row. The engine ships with DirectML on by default and nothing has ever\n" +
            "compared it against the CPU on real hardware — this is the measurement that would.\n" +
            "If DirectML cannot initialise here, the row is recorded as failed rather than quietly\n" +
            "falling back to the CPU and being labelled as GPU.");
        top.Controls.Add(_includeGpu, 2, 0);

        _run = new Button { Text = "Measure selected voice", AutoSize = true, Margin = new Padding(8, 4, 4, 0) };
        _run.Click += async (_, _) => await RunAsync();
        top.Controls.Add(_run, 3, 0);

        _stop = new Button { Text = "Stop", AutoSize = true, Enabled = false, Margin = new Padding(4, 4, 0, 0) };
        _stop.Click += (_, _) =>
        {
            _cts?.Cancel();
            MeasurementCoordinator.Shared.RequestCancel();
            _stop.Enabled = false;
            _log?.AppendText("--- cancel requested ---" + Environment.NewLine);
        };
        top.Controls.Add(_stop, 4, 0);

        _force = new CheckBox
        {
            Text = "Measure anyway if the machine is busy",
            AutoSize = true,
            Margin = new Padding(8, 4, 0, 0),
        };
        tip.SetToolTip(_force,
            "A sweep run while something else is working measures that instead, and the result is\n" +
            "saved with a timestamp as if it were sound. Leave this off unless you have a reason.");
        top.Controls.Add(_force, 1, 1);
        top.SetColumnSpan(_force, 4);

        _current = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            MaximumSize = new Size(1000, 0),
            Padding = new Padding(8, 4, 8, 4),
            BackColor = Color.FromArgb(245, 248, 252),
        };

        _progress = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(8, 4, 8, 4),
            Text = "Idle.",
            Font = _gdi.CreateFont(SystemFonts.DefaultFont, FontStyle.Bold),
        };

        _queuePanel = new MeasurementQueuePanel(MeasurementCoordinator.Shared, autoRefresh: true)
        {
            Dock = DockStyle.Fill,
            OptionsProvider = () => (_includeGpu.Checked, _force.Checked),
        };

        _results = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        _results.Columns.Add("Configuration", 130);
        _results.Columns.Add("Provider", 80);
        _results.Columns.Add("Cost (ms)", 90);
        _results.Columns.Add("RTF", 70);
        _results.Columns.Add("Cores", 70);
        _results.Columns.Add("Core-s", 70);
        _results.Columns.Add("Spread", 70);
        _results.Columns.Add("Note", 420);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterDistance = 210,
            Panel1MinSize = 140,
            Panel2MinSize = 100,
        };
        split.Panel1.Controls.Add(_queuePanel);
        split.Panel2.Controls.Add(_results);

        _notes = new TextBox
        {
            Dock = DockStyle.Bottom,
            Multiline = true,
            Height = 82,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(252, 252, 248),
        };

        _log = new TextBox
        {
            Dock = DockStyle.Bottom,
            Multiline = true,
            Height = 76,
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
            Text =
                "How to read this:  Cost is the engine's own synthesis time for a fixed sample — lower is faster.  "
              + "Cores is how much of the machine that row occupied.  Spread is how far the three runs of that row "
              + "varied, and it is the number that says whether a difference is real.\r\n"
              + "Only downloaded voices are queued or measured. Newly downloaded voices appear as Needs measurement above.",
        };

        Controls.Add(split);
        Controls.Add(help);
        Controls.Add(_notes);
        Controls.Add(_log);
        Controls.Add(_progress);
        Controls.Add(_current);
        Controls.Add(top);

        SizeChanged += (_, _) =>
        {
            if (Width > 32)
            {
                int maxW = Math.Max(320, Width - 20);
                _current.MaximumSize = new Size(maxW, 0);
                help.MaximumSize = new Size(maxW, 0);
            }
        };

        MeasurementCoordinator.Shared.SnapshotChanged += OnCoordinatorSnapshotChanged;
        MeasurementCoordinator.Shared.LogMessage += OnCoordinatorLogMessage;
        MeasurementCoordinator.Shared.RowMeasured += OnCoordinatorRowMeasured;

        RefreshVoices();
        ShowStoredProfile();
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
        if (IsDisposed || Disposing) return;

        if (!_isRunningSelf)
        {
            _run.Enabled = !snap.IsBusy;
            _stop.Enabled = snap.IsBusy && !snap.IsCancelling;

            if (snap.IsBusy)
            {
                if (!string.Equals(_lastSeenQueueVoice, snap.ActiveVoiceId, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(snap.ActiveVoiceId))
                {
                    _lastSeenQueueVoice = snap.ActiveVoiceId;
                    _results.Items.Clear();
                }

                string voicePart = string.IsNullOrWhiteSpace(snap.ActiveVoiceId) ? "" : $" ({snap.ActiveVoiceId})";
                string stepPart = string.IsNullOrWhiteSpace(snap.ActiveStep) ? "" : $" — {snap.ActiveStep}";
                _progress.Text = $"{snap.ActiveOperation ?? "Measuring"}{voicePart}{stepPart}";
            }
            else
            {
                _lastSeenQueueVoice = null;
                if (!string.IsNullOrWhiteSpace(snap.LastNotice))
                    _progress.Text = snap.LastNotice;
                ShowStoredProfile();
            }
        }
    }

    private void OnCoordinatorLogMessage(string msg)
    {
        if (_isRunningSelf || IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action<string>(m =>
                {
                    if (!IsDisposed && !Disposing)
                        _log.AppendText(m + Environment.NewLine);
                }), msg);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        _log.AppendText(msg + Environment.NewLine);
    }

    private void OnCoordinatorRowMeasured(BenchmarkProgress p)
    {
        if (_isRunningSelf || IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action<BenchmarkProgress>(bp =>
                {
                    if (!IsDisposed && !Disposing)
                    {
                        AddRow(bp.Row);
                        _progress.Text = $"Measured {bp.Index} of {bp.Total}…";
                    }
                }), p);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        AddRow(p.Row);
        _progress.Text = $"Measured {p.Index} of {p.Total}…";
    }

    /// <summary>
    /// What is in force right now and where it came from — shown before anything
    /// is measured, because "never measured on this machine" is an answer the user
    /// needs as much as a table is.
    /// </summary>
    private void ShowStoredProfile()
    {
        try
        {
            var settings = EngineSettingsRegistry.Load();

            if (settings.OnnxThreads != CpuBudget.Auto)
            {
                _current.Text =
                    $"In force: {settings.OnnxThreads} threads, set by hand on the Advanced tab. "
                  + "A measurement will be recorded but will NOT be applied while that box is non-zero — "
                  + "set it back to 0 to let the benchmark decide.";
                return;
            }

            string? voiceId = VoiceId();
            if (voiceId is null)
            {
                var rawStored = BenchmarkStore.Load(DataPaths.BenchmarkFilePath);
                if (rawStored is null)
                {
                    _current.Text =
                        "Never measured on this machine. The engine is using ONNX Runtime's own thread pick, "
                      + "which measured as the worst configuration on the machine that motivated this feature.";
                    return;
                }

                string storedMeasured = rawStored.MeasuredUtc.Length >= 10 ? rawStored.MeasuredUtc[..10] : rawStored.MeasuredUtc;
                string storedPick = rawStored.Threads == CpuBudget.Auto ? "auto threads" : $"{rawStored.Threads} threads";
                _current.Text =
                    $"Stored profile: {rawStored.Provider.ToUpperInvariant()}, {storedPick} (benchmark {storedMeasured}). "
                  + "No voices installed yet — install a voice from the Voices tab before measuring.";
                return;
            }

            var activeEngine = WindowsSapiVoices.ResolveVoiceEngine(voiceId, DataPaths.BaseDir);
            var desc = EngineCapabilities.For(activeEngine);
            var effective = settings.ResolveFor(voiceId);
            string precision = WindowsSapiVoices.ResolveInstalledPrecision(
                activeEngine, MachineFacts.ModelsRoot, effective.Precision);
            var now = MachineFacts.Current(
                MachineFacts.ModelsRoot, settings.TotalStep, voiceId, settings.Language, desc.Key, precision);

            var stored = BenchmarkStore.LoadFor(DataPaths.BenchmarkFilePath, now);
            if (stored is null)
            {
                _current.Text =
                    "Never measured on this machine. The engine is using ONNX Runtime's own thread pick, "
                  + "which measured as the worst configuration on the machine that motivated this feature.";
                return;
            }

            var stale = stored.StalenessAgainst(now);

            string measured = stored.MeasuredUtc.Length >= 10 ? stored.MeasuredUtc[..10] : stored.MeasuredUtc;
            string pick = stored.Threads == CpuBudget.Auto ? "auto threads" : $"{stored.Threads} threads";

            _current.Text = stale.Count == 0
                ? $"In force: {stored.Provider.ToUpperInvariant()}, {pick} (benchmark {measured})."
                : $"Stored profile ({stored.Provider.ToUpperInvariant()}, {pick}, {measured}) does NOT apply here — "
                  + string.Join("; ", stale) + ". The engine is using ONNX Runtime's own pick instead.";
        }
        catch (Exception ex)
        {
            _current.Text = $"Could not read the current profile: {ex.Message}";
        }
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
        if (!string.IsNullOrWhiteSpace(prev))
        {
            for (int i = 0; i < _voices.Count; i++)
            {
                if (_voices[i].QualifiedId.Equals(prev, StringComparison.OrdinalIgnoreCase))
                { idx = i; break; }
            }
        }
        if (_voicePicker.Items.Count > 0) _voicePicker.SelectedIndex = idx;
        ShowStoredProfile();
        _queuePanel.RefreshState();
    }

    private string? VoiceId() =>
        _voices.Count > 0 && _voicePicker.SelectedIndex >= 0 && _voicePicker.SelectedIndex < _voices.Count
            ? _voices[_voicePicker.SelectedIndex].QualifiedId
            : null;

    private async Task RunAsync()
    {
        string? voiceId = VoiceId();
        if (voiceId is null)
        {
            _results.Items.Clear();
            _log.Clear();
            _progress.Text = "No voices installed.";
            _notes.Text = "No voices are installed yet. Install a voice on the Voices tab before measuring this machine.";
            return;
        }

        if (MeasurementCoordinator.Shared.IsBusy)
        {
            _progress.Text = "Another measurement is already running — wait or cancel it first.";
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _isRunningSelf = true;
        _results.Items.Clear();
        _log.Clear();
        _notes.Clear();
        _run.Enabled = false;
        _stop.Enabled = true;
        _progress.Text = "Checking how busy this machine is…";

        var log = new Progress<string>(msg =>
        {
            if (!IsDisposed && !Disposing) _log.AppendText(msg + Environment.NewLine);
        });
        int total = 0;
        var onRow = new Progress<BenchmarkProgress>(p =>
        {
            if (IsDisposed || Disposing) return;
            total = p.Total;
            AddRow(p.Row);
            _progress.Text = $"Measured {p.Index} of {p.Total}…";
        });

        var started = DateTime.UtcNow;

        try
        {
            var batch = await MeasurementCoordinator.Shared.MeasureSingleVoiceAsync(
                voiceId, _includeGpu.Checked, _force.Checked, log, onRow, ct);
            if (IsDisposed || Disposing) return;

            var elapsed = DateTime.UtcNow - started;

            if (batch.Cancelled)
            {
                _progress.Text = "Cancelled.";
                _notes.Text = "Cancelled — partial completed voice results (if any) were kept, and your settings have been put back.";
                return;
            }

            if (batch.Refusal is not null)
            {
                _progress.Text = "Refused.";
                _notes.Text = batch.Refusal;
                return;
            }

            if (batch.MeasuredCount > 0)
            {
                string canonical = MeasurementStateStore.NormalizeVoiceId(voiceId);
                var rec = MeasurementCoordinator.Shared.CurrentSnapshot.Voices
                    .FirstOrDefault(v => string.Equals(v.VoiceId, canonical, StringComparison.OrdinalIgnoreCase));
                _progress.Text = $"Done — {total} configurations in {elapsed.TotalSeconds:F0} s.";
                _notes.Text = rec?.Summary is { Length: > 0 } s
                    ? $"Picked: {s}"
                    : "Measurement saved.";
            }
            else
            {
                _progress.Text = "Nothing was measured.";
                _notes.Text = "No configuration succeeded for this voice. Check the log above.";
            }
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && !Disposing)
            {
                _progress.Text = "Cancelled.";
                _notes.Text = "Cancelled — nothing was saved for this voice, and your settings have been put back.";
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                _progress.Text = "Failed.";
                _notes.Text = $"The sweep failed: {ex.Message}";
                _log.AppendText($"Sweep failed: {ex}{Environment.NewLine}");
            }
        }
        finally
        {
            _isRunningSelf = false;
            if (!IsDisposed && !Disposing)
            {
                _run.Enabled = !MeasurementCoordinator.Shared.IsBusy;
                _stop.Enabled = false;
                RefreshVoices();
            }
        }
    }

    private void AddRow(BenchmarkRow row)
    {
        var item = new ListViewItem(row.Label);
        item.SubItems.Add(row.Provider);
        item.SubItems.Add(row.Failed ? "—" : row.MedianWallMs.ToString("F0"));
        item.SubItems.Add(row.Failed ? "—" : row.Rtf.ToString("F3"));
        item.SubItems.Add(row.Failed ? "—" : row.AvgCores.ToString("F1"));
        item.SubItems.Add(row.Failed ? "—" : row.CoreSeconds.ToString("F1"));
        item.SubItems.Add(row.Failed ? "—" : row.Spread.ToString("P0"));
        item.SubItems.Add(row.Error ?? "");
        item.UseItemStyleForSubItems = false;
        if (row.Failed) item.SubItems[7].ForeColor = Color.FromArgb(176, 0, 0);
        _results.Items.Add(item);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            MeasurementCoordinator.Shared.SnapshotChanged -= OnCoordinatorSnapshotChanged;
            MeasurementCoordinator.Shared.LogMessage -= OnCoordinatorLogMessage;
            MeasurementCoordinator.Shared.RowMeasured -= OnCoordinatorRowMeasured;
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
}
