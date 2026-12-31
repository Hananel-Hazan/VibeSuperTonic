using System.ComponentModel;
using System.Windows.Forms;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Bench;

namespace VibeSuperTonic.Launcher.Ui.Controls;

/// <summary>
/// Live WinForms dashboard showing downloaded voices only, active measurement
/// step/voice/engine, measured results, pending queue, and Measure Pending /
/// Re-measure Downloaded / Cancel controls.
/// </summary>
internal sealed class MeasurementQueuePanel : UserControl
{
    private readonly MeasurementCoordinator _coordinator;
    private readonly bool _autoRefresh;
    private readonly GdiResourceTracker _gdi = new();
    private readonly Label _summaryLabel;
    private readonly Label _activeLabel;
    private readonly ProgressBar _progressBar;
    private readonly Button _measurePendingBtn;
    private readonly Button _remeasureAllBtn;
    private readonly Button _cancelBtn;
    private readonly ListView _voicesList;
    private readonly Label _noticeLabel;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _refreshSeq;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<(bool IncludeGpu, bool Force)>? OptionsProvider { get; set; }

    public MeasurementQueuePanel()
        : this(MeasurementCoordinator.Shared, autoRefresh: true)
    {
    }

    internal MeasurementQueuePanel(MeasurementCoordinator coordinator, bool autoRefresh = true)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _autoRefresh = autoRefresh;

        var boldFont = _gdi.CreateFont(SystemFonts.DefaultFont, FontStyle.Bold);

        var headerPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(6, 4, 6, 4),
        };
        headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _summaryLabel = new Label
        {
            AutoSize = true,
            Font = boldFont,
            Text = "Downloaded voices: loading...",
            Margin = new Padding(0, 0, 0, 2),
        };
        _activeLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(30, 68, 100),
            Text = "Idle.",
            Margin = new Padding(0, 0, 0, 4),
        };
        _progressBar = new ProgressBar
        {
            Dock = DockStyle.Top,
            Height = 14,
            Style = ProgressBarStyle.Continuous,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Margin = new Padding(0, 0, 0, 4),
        };

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 2, 0, 2),
        };
        _measurePendingBtn = new Button
        {
            Text = "Measure Pending (0)",
            AutoSize = true,
            Enabled = false,
            Margin = new Padding(0, 0, 6, 0),
        };
        _measurePendingBtn.Click += async (_, _) => await StartPendingAsync();

        _remeasureAllBtn = new Button
        {
            Text = "Re-measure Downloaded",
            AutoSize = true,
            Enabled = false,
            Margin = new Padding(0, 0, 6, 0),
        };
        _remeasureAllBtn.Click += async (_, _) => await StartRemeasureAllAsync();

        _cancelBtn = new Button
        {
            Text = "Cancel",
            AutoSize = true,
            Enabled = false,
            Margin = new Padding(0, 0, 6, 0),
        };
        _cancelBtn.Click += (_, _) =>
        {
            _cancelBtn.Enabled = false;
            _coordinator.RequestCancel();
        };

        buttons.Controls.Add(_measurePendingBtn);
        buttons.Controls.Add(_remeasureAllBtn);
        buttons.Controls.Add(_cancelBtn);

        _noticeLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.DimGray,
            Text = "",
            Visible = false,
            Margin = new Padding(0, 2, 0, 0),
        };

        headerPanel.Controls.Add(_summaryLabel);
        headerPanel.Controls.Add(_activeLabel);
        headerPanel.Controls.Add(_progressBar);
        headerPanel.Controls.Add(buttons);
        headerPanel.Controls.Add(_noticeLabel);

        _voicesList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HideSelection = false,
        };
        _voicesList.Columns.Add("Voice", 190);
        _voicesList.Columns.Add("Engine", 95);
        _voicesList.Columns.Add("Measurement", 135);
        _voicesList.Columns.Add("Result / Detail", 290);
        _voicesList.Columns.Add("Updated", 125);

        Controls.Add(_voicesList);
        Controls.Add(headerPanel);

        _coordinator.SnapshotChanged += OnCoordinatorSnapshotChanged;

        if (autoRefresh)
        {
            ApplySnapshot(_coordinator.CurrentSnapshot);
            _ = RefreshStateAsync();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_autoRefresh && !IsDisposed && !Disposing)
        {
            ApplySnapshot(_coordinator.CurrentSnapshot);
            _ = RefreshStateAsync();
        }
    }

    public int PendingCount => _coordinator.CurrentSnapshot.Pending.Count;
    public int DownloadedCount => _coordinator.CurrentSnapshot.Voices.Count;

    public void RefreshState() => _ = RefreshStateAsync();

    public async Task RefreshStateAsync()
    {
        int seq = Interlocked.Increment(ref _refreshSeq);
        try
        {
            var snap = await _coordinator.RefreshAsync(_disposeCts.Token).ConfigureAwait(false);
            if (IsDisposed || Disposing || seq != Volatile.Read(ref _refreshSeq)) return;
            DispatchSnapshot(snap);
        }
        catch (OperationCanceledException) { }
        catch { /* best effort UI refresh */ }
    }

    private void OnCoordinatorSnapshotChanged(MeasurementQueueSnapshot snap)
    {
        DispatchSnapshot(snap);
    }

    private void DispatchSnapshot(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<MeasurementQueueSnapshot>(ApplySnapshot), snap); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        ApplySnapshot(snap);
    }

    internal void ApplySnapshot(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing) return;

        int total = snap.Voices.Count;
        int measured = snap.Measured.Count;
        int pending = snap.Pending.Count;

        if (total == 0)
        {
            _summaryLabel.Text = "No downloaded voices — install a voice on the Voices tab before measuring.";
        }
        else if (pending == 0)
        {
            _summaryLabel.Text = $"All {total} downloaded voice(s) measured.";
        }
        else
        {
            _summaryLabel.Text = $"Downloaded voices: {measured} measured, {pending} pending measurement.";
        }

        if (snap.IsBusy)
        {
            string queuePart = snap.QueueTotal > 0 ? $" ({snap.QueueIndex}/{snap.QueueTotal})" : "";
            string voicePart = string.IsNullOrWhiteSpace(snap.ActiveVoiceId)
                ? ""
                : $"{snap.ActiveVoiceId} [{snap.ActiveEngine ?? "engine"}]";
            string stepPart = string.IsNullOrWhiteSpace(snap.ActiveStep) ? "" : $" — {snap.ActiveStep}";
            string op = string.IsNullOrWhiteSpace(snap.ActiveOperation) ? "Measuring" : snap.ActiveOperation;
            _activeLabel.Text = string.IsNullOrEmpty(voicePart)
                ? $"{op}{stepPart}"
                : $"{op}{queuePart}: {voicePart}{stepPart}";

            if (snap.StepTotal > 0)
            {
                _progressBar.Style = ProgressBarStyle.Continuous;
                int pct = (int)Math.Clamp(snap.StepIndex * 100.0 / snap.StepTotal, 0, 100);
                _progressBar.Value = pct;
            }
            else
            {
                _progressBar.Style = ProgressBarStyle.Marquee;
            }
        }
        else
        {
            _activeLabel.Text = snap.LastNotice ?? "Idle.";
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = 0;
        }

        if (!string.IsNullOrWhiteSpace(snap.LastRefusal))
        {
            _noticeLabel.Text = snap.LastRefusal;
            _noticeLabel.ForeColor = Color.DarkOrange;
            _noticeLabel.Visible = true;
        }
        else
        {
            _noticeLabel.Text = "";
            _noticeLabel.Visible = false;
        }

        _measurePendingBtn.Text = $"Measure Pending ({pending})";
        _measurePendingBtn.Enabled = !snap.IsBusy && pending > 0;
        _remeasureAllBtn.Enabled = !snap.IsBusy && total > 0;
        _cancelBtn.Enabled = snap.IsBusy && !snap.IsCancelling;

        _voicesList.BeginUpdate();
        _voicesList.Items.Clear();
        foreach (var rec in snap.Voices)
        {
            string statusText = FormatStatus(rec.Status);
            string detail = rec.Status switch
            {
                MeasurementStatus.Measured => rec.Summary ?? "Measured",
                MeasurementStatus.Failed => rec.LastError ?? "Measurement failed",
                MeasurementStatus.Cancelled => "Cancelled — click Measure Pending to finish",
                MeasurementStatus.InProgress => snap.ActiveStep ?? "Measuring...",
                _ => string.IsNullOrWhiteSpace(rec.LastReason) ? "Pending measurement" : rec.LastReason,
            };
            string updated = rec.MeasuredUtc ?? rec.UpdatedUtc ?? "";
            if (updated.Length >= 16) updated = updated[..16].Replace('T', ' ');

            var item = new ListViewItem(rec.VoiceId);
            item.SubItems.Add(rec.Engine ?? "");
            item.SubItems.Add(statusText);
            item.SubItems.Add(detail);
            item.SubItems.Add(updated);
            item.UseItemStyleForSubItems = false;
            item.SubItems[2].ForeColor = ColorForStatus(rec.Status);
            _voicesList.Items.Add(item);
        }
        _voicesList.EndUpdate();
    }

    internal static string FormatStatus(MeasurementStatus status) => status switch
    {
        MeasurementStatus.Measured => "Measured",
        MeasurementStatus.InProgress => "Measuring...",
        MeasurementStatus.Cancelled => "Cancelled",
        MeasurementStatus.Failed => "Failed",
        _ => "Needs measurement",
    };

    private static Color ColorForStatus(MeasurementStatus status) => status switch
    {
        MeasurementStatus.Measured => Color.ForestGreen,
        MeasurementStatus.InProgress => Color.RoyalBlue,
        MeasurementStatus.Cancelled => Color.DarkGoldenrod,
        MeasurementStatus.Failed => Color.Firebrick,
        _ => Color.DarkOrange,
    };

    private async Task StartPendingAsync()
    {
        var (includeGpu, force) = OptionsProvider?.Invoke() ?? (true, false);
        try
        {
            await _coordinator.MeasurePendingAsync(includeGpu, force, ct: _disposeCts.Token);
        }
        catch (OperationCanceledException) { }
    }

    private async Task StartRemeasureAllAsync()
    {
        var (includeGpu, force) = OptionsProvider?.Invoke() ?? (true, false);
        try
        {
            await _coordinator.MeasureAllDownloadedAsync(includeGpu, force, ct: _disposeCts.Token);
        }
        catch (OperationCanceledException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _coordinator.SnapshotChanged -= OnCoordinatorSnapshotChanged;
            try { _disposeCts.Cancel(); } catch { }
            _disposeCts.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }
}
