using System.Diagnostics;
using System.Windows.Forms;
using VibeSuperTonic.Launcher.Telemetry;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Launcher.Ui.Controls;
using VibeSuperTonic.Core.Telemetry;

namespace VibeSuperTonic.Launcher.Ui;

internal sealed class MonitorTab : UserControl
{
    private readonly GdiResourceTracker _gdi = new();
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Label _state;
    private readonly Label _voice;
    private readonly Label _resolved;
    private readonly Label _latency;
    private readonly Label _rtf;
    private readonly Label _pipeline;
    private readonly Label _gap;
    private readonly Label _cpu;
    private readonly Label _rss;
    private readonly Label _threads;
    private readonly Label _underruns;
    private readonly Label _holders;
    private readonly Label _device;
    private readonly TextBox _text;
    private readonly TextBox _error;
    private readonly DataGridView _sessionsGrid;
    private readonly Label _sessionsLabel;
    private readonly Button _resetSelectedBtn;
    private readonly Button _copyTextBtn;
    private readonly Button _copyErrorBtn;

    private readonly List<SessionSnapshot> _currentSessions = new();
    private readonly Font _cellTitleFont;
    private readonly Font _cellValueFont;
    private int _selectedPid = -1;
    private int _refreshInFlight;

    public MonitorTab()
    {
        _cellTitleFont = _gdi.CreateFont(SystemFonts.DefaultFont, FontStyle.Regular);
        _cellValueFont = _gdi.CreateFont(SystemFonts.DefaultFont.FontFamily, 11f, FontStyle.Bold);

        // Auto-scroll keeps the tab usable when the user resizes the window
        // smaller than our preferred content height (~720 px). Without it, the
        // bottom panes (Last error, Currently synthesizing) get clipped.
        AutoScroll = true;

        // ─── Sessions table (one row per live engine instance) ──────────────
        _sessionsGrid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.FixedSingle,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        };
        _sessionsGrid.Columns.Add(MakeColumn("Pid",      "PID",     60,  false));
        _sessionsGrid.Columns.Add(MakeColumn("Process",  "Process", 0,   true));
        _sessionsGrid.Columns.Add(MakeColumn("Voice",    "Voice",   190, false));
        _sessionsGrid.Columns.Add(MakeColumn("State",    "State",   80,  false));
        _sessionsGrid.Columns.Add(MakeColumn("Rtf",      "RTF",     60,  false));
        _sessionsGrid.Columns.Add(MakeColumn("Cpu",      "CPU",     60,  false));
        _sessionsGrid.Columns.Add(MakeColumn("Loss",     "GPU loss",80,  false));
        _sessionsGrid.Columns.Add(MakeColumn("Device",   "Backend", 80,  false));
        _sessionsGrid.SelectionChanged += (_, _) => OnSessionSelectionChanged();

        var sessionsBox = new GroupBox
        {
            Text = "Active connections",
            Dock = DockStyle.Top,
            Height = 200,
            Padding = new Padding(8, 18, 8, 8),
        };
        _resetSelectedBtn = new Button
        {
            Text = "Reset selected",
            Dock = DockStyle.Right,
            Width = 130,
            Enabled = false,
        };
        _resetSelectedBtn.Click += (_, _) => OnResetSelected();
        _sessionsLabel = new Label
        {
            Text = "No connections.",
            Dock = DockStyle.Bottom,
            Height = 22,
            ForeColor = Color.Gray,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        sessionsBox.Controls.Add(_sessionsGrid);
        sessionsBox.Controls.Add(_resetSelectedBtn);
        sessionsBox.Controls.Add(_sessionsLabel);

        // ─── Per-session metric grid ────────────────────────────────────────
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 4,
            RowCount = 4,
            Padding = new Padding(8, 4, 8, 8),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        for (int i = 0; i < 4; i++)
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));

        _state    = AddCell(grid, 0, 0, "State",          "Idle");
        _voice    = AddCell(grid, 0, 1, "Voice",          "—");
        _resolved = AddCell(grid, 0, 2, "Resolved knobs", "—");
        _latency  = AddCell(grid, 0, 3, "1st-byte latency", "—");
        _rtf      = AddCell(grid, 1, 0, "RTF (rolling)",  "—");
        _pipeline = AddCell(grid, 1, 1, "Pipeline depth", "—");
        _gap      = AddCell(grid, 1, 2, "Inter-chunk gap","—");
        _cpu      = AddCell(grid, 1, 3, "Engine CPU",     "—");
        _rss      = AddCell(grid, 2, 0, "Engine RAM",     "—");
        _threads  = AddCell(grid, 2, 1, "ONNX threads",   "—");
        _underruns= AddCell(grid, 2, 2, "Underruns",      "0");
        _device   = AddCell(grid, 2, 3, "Backend",        "—");
        _holders  = AddCell(grid, 3, 0, "DLL held by",    "—");

        // ─── Currently synthesizing — multi-line, scrollable, with Copy ─────
        var textBox = new GroupBox { Text = "Currently synthesizing", Dock = DockStyle.Top, Height = 160, Padding = new Padding(8, 18, 8, 8) };
        _text = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            Font = _gdi.CreateFont(FontFamily.GenericSerif, 9.5f),
        };
        _copyTextBtn = new Button { Text = "Copy", Dock = DockStyle.Right, Width = 80 };
        _copyTextBtn.Click += (_, _) => CopyToClipboard(_text.Text);
        textBox.Controls.Add(_text);
        textBox.Controls.Add(_copyTextBtn);

        // ─── Last error — taller, scrollable, with Copy ─────────────────────
        var errBox = new GroupBox { Text = "Last error", Dock = DockStyle.Top, Height = 240, Padding = new Padding(8, 18, 8, 8) };
        _error = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = _gdi.CreateFont(FontFamily.GenericMonospace, 8.5f),
            ForeColor = Color.Firebrick,
        };
        _copyErrorBtn = new Button { Text = "Copy", Dock = DockStyle.Right, Width = 80 };
        _copyErrorBtn.Click += (_, _) => CopyToClipboard(_error.Text);
        errBox.Controls.Add(_error);
        errBox.Controls.Add(_copyErrorBtn);

        // Order matters — controls dock from outside in, so add the largest /
        // last things first. Sessions go on top, then metric grid, then text +
        // error panes (which fill remaining space).
        Controls.Add(errBox);
        Controls.Add(textBox);
        Controls.Add(grid);
        Controls.Add(sessionsBox);

        _timer = new System.Windows.Forms.Timer { Interval = 200 };
        _timer.Tick += (_, _) =>
        {
            if (IsDisposed || Disposing || !Visible) return;
            RefreshTelemetryOffUi();
        };
        _timer.Start();

        // Pause timer entirely when this tab isn't the active one — RefreshTelemetry
        // runs on a background thread, and pausing when hidden avoids background polling.
        VisibleChanged += (_, _) =>
        {
            if (IsDisposed || Disposing) return;
            if (Visible) _timer.Start(); else _timer.Stop();
        };
        HandleDestroyed += (_, _) => _timer.Stop();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }

    // LockProbe walks Restart Manager to enumerate processes holding the engine
    // DLLs — that's a heavyweight kernel call. Throttle it to once per ~5 seconds
    // (the holders list rarely changes faster than that anyway).
    private DateTime _lastHoldersCheck = DateTime.MinValue;
    private static readonly TimeSpan HoldersInterval = TimeSpan.FromSeconds(5);

    private void RefreshTelemetryOffUi()
    {
        if (Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0)
            return;

        bool checkHolders = DateTime.UtcNow - _lastHoldersCheck >= HoldersInterval;
        if (checkHolders)
            _lastHoldersCheck = DateTime.UtcNow;

        _ = Task.Run(() =>
        {
            List<SessionSnapshot>? sessions = null;
            string? holdersText = null;
            string? error = null;
            try
            {
                sessions = TelemetryReader.ListLiveSessions();
                if (checkHolders)
                    holdersText = ProbeHoldersText();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _refreshInFlight, 0);
            }

            if (IsDisposed || Disposing || !IsHandleCreated)
                return;

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || Disposing) return;
                    if (error is not null)
                    {
                        _sessionsLabel.Text = "Refresh error: " + error;
                        return;
                    }
                    ApplyTelemetrySnapshot(sessions ?? new List<SessionSnapshot>(), checkHolders, holdersText);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        });
    }

    private void ApplyTelemetrySnapshot(List<SessionSnapshot> sessions, bool updateHolders, string? holdersText)
    {
        UpdateSessionsGrid(sessions);

        SessionSnapshot? snap = ResolveSelectedSnapshot(sessions);
        if (snap is null)
        {
            _state.Text = sessions.Count == 0
                ? "Engine not loaded — start a SAPI client (or run Benchmark) to wake it"
                : "Select a connection above to see its details";
            _voice.Text = _resolved.Text = _latency.Text = "—";
            _rtf.Text = _pipeline.Text = _gap.Text = _cpu.Text = "—";
            _rss.Text = _threads.Text = _device.Text = "—";
            _underruns.Text = "0";
            if (_text.Text.Length != 0) _text.Text = "";
            if (_error.Text.Length != 0) _error.Text = "";
            if (updateHolders && holdersText is not null) _holders.Text = holdersText;
            return;
        }

        _state.Text    = snap.IsActive ? "Speaking" : "Idle";
        _voice.Text    = string.IsNullOrEmpty(snap.VoiceId) ? "—" : snap.VoiceId;
        _resolved.Text = $"steps={snap.TotalStep}  speed={snap.EngineSpeed:F2}x  dsp={snap.DspRate:F2}x";
        _latency.Text  = $"{snap.FirstByteLatencyMs:F0} ms";
        _rtf.Text      = double.IsNaN(snap.RollingRtf) ? "—" : $"{snap.RollingRtf:F2}";
        _pipeline.Text = snap.PipelineDepth.ToString();
        _gap.Text      = $"{snap.InterChunkGapMs:F0} ms";
        _cpu.Text      = $"{snap.EngineCpuPct:F0} %";
        _rss.Text      = $"{snap.EngineRssMb:F0} MB";
        _threads.Text  = snap.OnnxThreads.ToString();
        _underruns.Text= snap.UnderrunCount.ToString();
        _device.Text   = DeviceLabel(snap);
        string nextText = snap.CurrentText ?? "";
        if (_text.Text != nextText) _text.Text = nextText;
        string nextErr = snap.LastError ?? "";
        if (_error.Text != nextErr) _error.Text = nextErr;
        if (updateHolders && holdersText is not null) _holders.Text = holdersText;
    }

    private static string ProbeHoldersText()
    {
        try
        {
            var s = Registration.Inspect();
            var paths = new[] { s.X64ComHostPath, s.X86ComHostPath }.Where(File.Exists).ToArray();
            if (paths.Length == 0) return "—";
            var holders = LockProbe.GetHolders(paths);
            return holders.Count == 0
                ? "(none)"
                : string.Join(", ", holders.Select(h => $"{h.FriendlyName} ({h.Pid})"));
        }
        catch { return "—"; }
    }

    private SessionSnapshot? ResolveSelectedSnapshot(List<SessionSnapshot> sessions)
    {
        if (sessions.Count == 0) { _selectedPid = -1; return null; }
        if (_selectedPid > 0)
        {
            var found = sessions.FirstOrDefault(s => s.Pid == _selectedPid);
            if (found is not null) return found;
        }
        // Auto-select: prefer the active session, else the most recent.
        return sessions[0];
    }

    private void UpdateSessionsGrid(List<SessionSnapshot> sessions)
    {
        // Detect changes by composing a simple signature; rebuild only when needed
        // so we don't flicker the selection at 5 Hz.
        bool changed = sessions.Count != _currentSessions.Count;
        if (!changed)
        {
            for (int i = 0; i < sessions.Count; i++)
                if (sessions[i].Pid != _currentSessions[i].Pid) { changed = true; break; }
        }

        if (changed)
        {
            _sessionsGrid.SuspendLayout();
            int prevSelectedPid = _selectedPid;
            _sessionsGrid.Rows.Clear();
            foreach (var s in sessions)
            {
                int rowIdx = _sessionsGrid.Rows.Add(
                    s.Pid,
                    LockProbe.FriendlyName((s.ProcessName ?? "").ToLowerInvariant() + ".exe"),
                    string.IsNullOrEmpty(s.VoiceId) ? "—" : s.VoiceId,
                    s.IsActive ? "Speaking" : "Idle",
                    double.IsNaN(s.RollingRtf) ? "—" : s.RollingRtf.ToString("F2"),
                    $"{s.EngineCpuPct:F0}%",
                    s.DeviceLossCount.ToString(),
                    DeviceLabel(s));
                if (s.Pid == prevSelectedPid)
                    _sessionsGrid.Rows[rowIdx].Selected = true;
            }
            _sessionsGrid.ResumeLayout();
        }
        else
        {
            // Same set of PIDs — just update changing cells in place.
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                var row = _sessionsGrid.Rows[i];
                row.Cells["State"].Value  = s.IsActive ? "Speaking" : "Idle";
                row.Cells["Rtf"].Value    = double.IsNaN(s.RollingRtf) ? "—" : s.RollingRtf.ToString("F2");
                row.Cells["Cpu"].Value    = $"{s.EngineCpuPct:F0}%";
                row.Cells["Loss"].Value   = s.DeviceLossCount.ToString();
                row.Cells["Device"].Value = DeviceLabel(s);
                row.Cells["Voice"].Value  = string.IsNullOrEmpty(s.VoiceId) ? "—" : s.VoiceId;
            }
        }

        _currentSessions.Clear();
        _currentSessions.AddRange(sessions);

        if (sessions.Count == 0)
        {
            _sessionsLabel.Text = "No active connections — open a SAPI client (Lingoes, Word, NVDA, …) or run Benchmark.";
            _resetSelectedBtn.Enabled = false;
            _selectedPid = -1;
            return;
        }
        _sessionsLabel.Text = sessions.Count == 1
            ? "1 active connection."
            : $"{sessions.Count} active connections.";
        _resetSelectedBtn.Enabled = _selectedPid > 0 || _sessionsGrid.SelectedRows.Count > 0;
    }

    private void OnSessionSelectionChanged()
    {
        if (_sessionsGrid.SelectedRows.Count == 0) return;
        var row = _sessionsGrid.SelectedRows[0];
        if (row.Cells["Pid"].Value is int pid) _selectedPid = pid;
        else if (int.TryParse(row.Cells["Pid"].Value?.ToString(), out int p)) _selectedPid = p;
        _resetSelectedBtn.Enabled = _selectedPid > 0;
    }

    private void OnResetSelected()
    {
        if (_selectedPid <= 0) return;
        var match = _currentSessions.FirstOrDefault(s => s.Pid == _selectedPid);
        string who = match is null
            ? $"PID {_selectedPid}"
            : $"{match.ProcessName} (PID {_selectedPid})";
        var confirm = MessageBox.Show(this,
            $"Drop the engine session inside {who}?\n\n" +
            "The next time the app speaks, the engine will rebuild its ONNX models " +
            "and (if previously latched off after repeated GPU resets) retry DirectML. " +
            "If a phrase is currently playing it will play to the end first. " +
            "The host application does NOT need to restart.",
            "Reset engine session", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button1);
        if (confirm != DialogResult.OK) return;

        TelemetryReader.RequestReset(_selectedPid);
        _sessionsLabel.Text = $"Reset requested for PID {_selectedPid} — takes effect on the next Speak.";
    }

    private static string DeviceLabel(SessionSnapshot s)
    {
        if (s.DmlLatchedOff) return "CPU (latch)";
        if (s.DeviceLossCount > 0) return $"GPU ({s.DeviceLossCount} loss)";
        if (!string.IsNullOrWhiteSpace(s.Provider))
            return string.Equals(s.Provider, "directml", StringComparison.OrdinalIgnoreCase)
                ? "DirectML"
                : s.Provider.ToUpperInvariant();
        return "—";
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            // Empty strings throw on SetText — guard so the Copy button degrades
            // to a no-op when there's nothing to copy.
            if (string.IsNullOrEmpty(text)) { Clipboard.Clear(); return; }
            Clipboard.SetText(text);
        }
        catch { /* clipboard contention is transient; ignore */ }
    }

    private static DataGridViewTextBoxColumn MakeColumn(string name, string header, int width, bool fill)
    {
        var col = new DataGridViewTextBoxColumn
        {
            Name = name,
            HeaderText = header,
            ReadOnly = true,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        };
        if (fill)
        {
            col.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            col.FillWeight = 100;
        }
        else
        {
            col.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            col.Width = width;
        }
        return col;
    }

    private Label AddCell(TableLayoutPanel grid, int row, int col, string title, string initial)
    {
        var cell = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6), Margin = new Padding(4), BorderStyle = BorderStyle.FixedSingle };
        var titleLbl = new Label { Text = title, AutoSize = true, ForeColor = Color.Gray, Font = _cellTitleFont };
        var value = new Label { Text = initial, AutoSize = true, Font = _cellValueFont, Top = 18 };
        cell.Controls.Add(value);
        cell.Controls.Add(titleLbl);
        grid.Controls.Add(cell, col, row);
        return value;
    }
}
