using System.Windows.Forms;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Launcher.Ui.Controls;

namespace VibeSuperTonic.Launcher.Ui;

internal sealed class StatusTab : UserControl
{
    private readonly GdiResourceTracker _gdi = new();
    private readonly ListView _list;
    private readonly Button _refresh;
    private readonly Button _repairAll;
    private readonly TextBox _log;
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _refreshCts;
    private int _runSeq;
    private bool _wasCoordinatorBusy;
    private IReadOnlyList<CheckResult> _last = Array.Empty<CheckResult>();

    public StatusTab()
    {
        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            Padding = new Padding(4, 4, 4, 4),
        };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _refresh = new Button { Text = "Refresh", AutoSize = true };
        _refresh.Click += (_, _) => _ = RunAsync(clearLog: true);
        _repairAll = new Button { Text = "Repair all", AutoSize = true };
        _repairAll.Click += async (_, _) => await RepairAllAsync();

        top.Controls.Add(_refresh, 0, 0);
        top.Controls.Add(_repairAll, 1, 0);

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            ShowGroups = true,
        };
        _list.Columns.Add("", 28);
        _list.Columns.Add("Check", 240);
        _list.Columns.Add("Detail", 380);
        _list.MouseDoubleClick += async (_, _) => await RepairSelectedAsync();

        _log = new TextBox
        {
            Dock = DockStyle.Bottom,
            Multiline = true,
            Height = 150,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = _gdi.CreateFont(FontFamily.GenericMonospace, 8.25f),
        };

        Controls.Add(_list);
        Controls.Add(_log);
        Controls.Add(top);

        MeasurementCoordinator.Shared.SnapshotChanged += OnCoordinatorSnapshotChanged;

        _ = RunAsync(clearLog: true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_last.Count == 0 && !IsDisposed && !Disposing)
            _ = RunAsync(clearLog: true);
    }

    private void OnCoordinatorSnapshotChanged(MeasurementQueueSnapshot snap)
    {
        bool wasBusy = _wasCoordinatorBusy;
        _wasCoordinatorBusy = snap.IsBusy;
        if (wasBusy && !snap.IsBusy && !IsDisposed && !Disposing && IsHandleCreated)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && !Disposing && _repairAll.Enabled)
                        _ = RunAsync(clearLog: true);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    /// <param name="clearLog">
    /// False when re-running straight after a repair, so the repair transcript
    /// stays on screen and the remaining problems are appended below it rather
    /// than replacing it.
    /// </param>
    public void RefreshChecks() => _ = RunAsync(clearLog: true);

    public Task RefreshChecksAsync(bool clearLog = true) => RunAsync(clearLog);

    private async Task RunAsync(bool clearLog = true)
    {
        if (IsDisposed || Disposing) return;

        int seq = Interlocked.Increment(ref _runSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(
            ref _refreshCts,
            CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token));
        try { prev?.Cancel(); } catch { }
        prev?.Dispose();

        var ct = _refreshCts!.Token;

        IReadOnlyList<CheckResult> checks;
        InferenceReport? report = null;
        string? reportError = null;
        try
        {
            (checks, report, reportError) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var runChecks = Checks.RunAll();
                ct.ThrowIfCancellationRequested();
                InferenceReport? built = null;
                string? err = null;
                try { built = InferenceReport.Build(); }
                catch (Exception ex) { err = ex.Message; }
                return (runChecks, built, err);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (IsDisposed || Disposing || !IsHandleCreated || seq != Volatile.Read(ref _runSeq))
            return;

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || Disposing || seq != Volatile.Read(ref _runSeq)) return;
                    ApplyCheckResults(checks, report, reportError, clearLog);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }

        ApplyCheckResults(checks, report, reportError, clearLog);
    }

    private void ApplyCheckResults(
        IReadOnlyList<CheckResult> checks,
        InferenceReport? report,
        string? reportError,
        bool clearLog)
    {
        if (IsDisposed || Disposing) return;

        _last = checks;
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Groups.Clear();

        var groups = new Dictionary<string, ListViewGroup>(StringComparer.Ordinal);
        ListViewGroup GroupFor(string name)
        {
            if (!groups.TryGetValue(name, out var g))
            {
                g = new ListViewGroup(name) { HeaderAlignment = HorizontalAlignment.Left };
                groups[name] = g;
                _list.Groups.Add(g);
            }
            return g;
        }

        foreach (var r in _last.Where(r => r.Group == Checks.InstallGroup))
        {
            string mark = r.Ok ? "OK" : (r.Severity == CheckSeverity.Error ? "✗" : "!");
            var item = new ListViewItem(mark, GroupFor(Checks.InstallGroup))
            {
                ForeColor = r.Ok ? Color.ForestGreen : (r.Severity == CheckSeverity.Error ? Color.Firebrick : Color.DarkOrange),
            };
            item.SubItems.Add(r.Title);
            item.SubItems.Add(r.Detail);
            item.Tag = r;
            _list.Items.Add(item);
        }

        AddInferenceRows(GroupFor(Checks.InferenceGroup), report, reportError);

        // The benchmark check last within its own group, because it is the row
        // that carries the action: everything above it describes the state, and
        // this is the one a user double-clicks to change it.
        foreach (var r in _last.Where(r => r.Group == Checks.InferenceGroup))
        {
            string mark = r.Ok ? "OK" : (r.Severity == CheckSeverity.Error ? "✗" : "!");
            var item = new ListViewItem(mark, GroupFor(Checks.InferenceGroup))
            {
                ForeColor = r.Ok ? Color.ForestGreen : (r.Severity == CheckSeverity.Error ? Color.Firebrick : Color.DarkOrange),
            };
            item.SubItems.Add(r.Title);
            item.SubItems.Add(r.Detail);
            item.Tag = r;
            _list.Items.Add(item);
        }

        _list.EndUpdate();
        ShowFixHints(clearLog);
    }

    private void AddInferenceRows(ListViewGroup group, InferenceReport? report, string? reportError)
    {
        if (report is null)
        {
            var failed = new ListViewItem("!", group) { ForeColor = Color.DarkOrange };
            failed.SubItems.Add("Inference");
            failed.SubItems.Add($"could not be determined ({reportError ?? "unknown error"})");
            _list.Items.Add(failed);
            return;
        }

        foreach (var f in report.Configured)
        {
            var item = new ListViewItem("", group);
            item.SubItems.Add(f.Label);
            item.SubItems.Add(f.Value);
            _list.Items.Add(item);
        }

        foreach (var f in report.Live)
        {
            var item = new ListViewItem("", group) { ForeColor = Color.DimGray };
            item.SubItems.Add($"Live: {f.Label}");
            item.SubItems.Add(f.Value);
            _list.Items.Add(item);
        }
    }

    private void ShowFixHints(bool clear)
    {
        var failures = _last.Where(r => !r.Ok).ToArray();
        if (clear) _log.Clear();
        else _log.AppendText(Environment.NewLine);

        if (failures.Length == 0)
        {
            _log.AppendText("All checks passed." + Environment.NewLine);
            return;
        }

        _log.AppendText($"{failures.Length} problem(s) found:{Environment.NewLine}");
        foreach (var r in failures)
        {
            _log.AppendText($"{Environment.NewLine}[{(r.Severity == CheckSeverity.Error ? "ERROR" : "WARN")}] {r.Title}{Environment.NewLine}");
            _log.AppendText($"  {r.Detail}{Environment.NewLine}");
            if (!string.IsNullOrWhiteSpace(r.FixHint))
                _log.AppendText($"  Fix: {r.FixHint}{Environment.NewLine}");
            else if (r.Repair is not null)
                _log.AppendText("  Fix: press \"Repair all\", or double-click this row." + Environment.NewLine);
        }
        _log.SelectionStart = 0;
        _log.SelectionLength = 0;
        _log.ScrollToCaret();
    }

    private bool ConfirmConsent(CheckResult r) =>
        MessageBox.Show(
            this,
            !string.IsNullOrWhiteSpace(r.ConsentPrompt)
                ? r.ConsentPrompt
                : $"{r.Title}: {r.Detail}\n\n" +
                  "VibeSuperTonic can install this for you using winget. It will ask for " +
                  "administrator rights, and it installs the runtime machine-wide — not " +
                  "just for this program.\n\n" +
                  $"{r.FixHint}\n\n" +
                  "Install it now?",
            $"Install {r.Title}?",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question) == DialogResult.Yes;

    private async Task RepairAllAsync()
    {
        _log.Clear();
        var progress = new Progress<string>(msg =>
        {
            if (!IsDisposed && !Disposing)
                _log.AppendText(msg + Environment.NewLine);
        });
        _repairAll.Enabled = false;
        _refresh.Enabled = false;
        try
        {
            var initial = _last.Count > 0 ? _last : await Task.Run(() => Checks.RunAll(), _disposeCts.Token);
            await RepairPlanner.ExecuteAllAsync(
                initialChecks: initial,
                refreshChecks: () => Checks.RunAll(),
                confirmConsent: ConfirmConsent,
                log: msg =>
                {
                    if (!IsDisposed && !Disposing)
                        _log.AppendText(msg + Environment.NewLine);
                },
                progress: progress,
                ct: _disposeCts.Token);
            await RunAsync(clearLog: false);   // keep the repair transcript above the new hints
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!IsDisposed && !Disposing)
            {
                _repairAll.Enabled = true;
                _refresh.Enabled = true;
            }
        }
    }

    private async Task RepairSelectedAsync()
    {
        if (!_repairAll.Enabled) return; // a repair is already running
        if (_list.SelectedItems.Count == 0) return;
        if (_list.SelectedItems[0].Tag is not CheckResult r || r.Repair is null) return;
        if (r.NeedsConsent && !ConfirmConsent(r)) return;
        _log.Clear();
        _log.AppendText($"--- Repair: {r.Title} ---{Environment.NewLine}");
        var progress = new Progress<string>(msg =>
        {
            if (!IsDisposed && !Disposing)
                _log.AppendText(msg + Environment.NewLine);
        });
        _repairAll.Enabled = false;
        _refresh.Enabled = false;
        _list.Enabled = false;
        try
        {
            try { await r.Repair(progress, _disposeCts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing)
                    _log.AppendText($"  exception: {ex.Message}{Environment.NewLine}");
            }
            await RunAsync(clearLog: false);   // keep the repair transcript above the new hints
        }
        finally
        {
            if (!IsDisposed && !Disposing)
            {
                _repairAll.Enabled = true;
                _refresh.Enabled = true;
                _list.Enabled = true;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            MeasurementCoordinator.Shared.SnapshotChanged -= OnCoordinatorSnapshotChanged;
            try { _disposeCts.Cancel(); } catch { }
            _disposeCts.Dispose();
            var prev = Interlocked.Exchange(ref _refreshCts, null);
            try { prev?.Cancel(); } catch { }
            prev?.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }
}
