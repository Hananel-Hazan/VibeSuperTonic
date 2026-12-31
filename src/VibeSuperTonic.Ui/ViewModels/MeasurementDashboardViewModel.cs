using System.Globalization;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// Presentation state for <see cref="Controls.MeasurementDashboardPanel"/> backed by
/// <see cref="MeasurementCoordinator"/>.
/// </summary>
public sealed class MeasurementDashboardViewModel : ViewModelBase
{
    public MeasurementCoordinator Coordinator { get; }

    public MeasurementDashboardViewModel(DaemonClient client)
    {
        Coordinator = MeasurementCoordinator.For(client);
    }

    public bool IsRunning => Coordinator.IsRunning;
    public bool IsStopping => Coordinator.IsStopping;
    public bool ShowForceOverride => Coordinator.ShowForceOverride;

    public IReadOnlyList<VoiceMeasurementRow> AllInstalled => Coordinator.AllInstalled;
    public IReadOnlyList<VoiceMeasurementRow> MeasuredVoices => Coordinator.MeasuredVoices;
    public IReadOnlyList<VoiceMeasurementRow> PendingVoices => Coordinator.PendingVoices;
    public IReadOnlyList<BenchmarkRow> ActiveRows => Coordinator.ActiveRows;

    public string ActiveHeadline
    {
        get
        {
            if (Coordinator.IsStopping)
                return "Stopping benchmark… waiting for daemon cleanup.";
            if (!Coordinator.IsRunning)
            {
                return string.IsNullOrWhiteSpace(Coordinator.StatusHeadline)
                    ? "Idle — ready to measure downloaded voices."
                    : Coordinator.StatusHeadline;
            }

            string voice = Coordinator.ActiveVoiceId ?? Coordinator.ActiveEngine ?? "active voice";
            string stage = FormatStage(Coordinator.ActiveStage);
            string label = Coordinator.ActiveStepLabel;
            string prov = string.IsNullOrWhiteSpace(Coordinator.ActiveProvider) ? "" : $" [{Coordinator.ActiveProvider}]";
            string step = Coordinator.ActiveStepTotal > 0
                ? $" ({Coordinator.ActiveStepIndex}/{Coordinator.ActiveStepTotal})"
                : "";
            return string.IsNullOrWhiteSpace(label)
                ? $"{voice} — {stage}{prov}{step}"
                : $"{voice} — {stage}: {label}{prov}{step}";
        }
    }

    public string MeasurePendingLabel
    {
        get
        {
            if (Coordinator.IsStopping) return "Stopping benchmark…";
            int n = PendingVoices.Count;
            return $"Measure Pending ({n})";
        }
    }

    public bool CanMeasurePending => !IsRunning && !IsStopping && PendingVoices.Count > 0;
    public bool CanRemeasureSelected(string? selectedVoiceId) =>
        !IsRunning && !IsStopping && !string.IsNullOrWhiteSpace(selectedVoiceId) && Coordinator.FindInstalled(selectedVoiceId) is not null;
    public bool CanRemeasureAll => !IsRunning && !IsStopping && AllInstalled.Count > 0;
    public bool CanCancel => IsRunning && !IsStopping;

    public bool IsIndeterminate =>
        IsRunning && (Coordinator.ActiveStepTotal <= 0 || Coordinator.ActiveStage is "calibrating" or "checking_load" or "warming_up" or "cancelling");

    public double ProgressFraction =>
        Coordinator.ActiveStepTotal > 0
            ? Math.Clamp((double)Coordinator.ActiveStepIndex / Coordinator.ActiveStepTotal, 0, 1)
            : 0;

    public static string FormatStage(string? stage) => stage switch
    {
        "calibrating" => "Waiting for Piper rate calibration",
        "checking_load" => "Checking machine CPU load",
        "warming_up" => "Warming up session",
        "measuring_row" => "Measuring",
        "completed" => "Completed",
        "cancelled" => "Cancelled",
        "cancelling" => "Cancelling",
        "failed" => "Failed",
        _ => string.IsNullOrWhiteSpace(stage) ? "Running" : stage,
    };

    public static string FormatMeasuredLine(VoiceMeasurementRow r)
    {
        string engine = EngineCapabilities.ForOrNull(r.Engine)?.DisplayName ?? r.Engine;
        string when = r.MeasuredUtc is { Length: >= 10 } ? $" · {r.MeasuredUtc[..10]}" : "";
        string details = !string.IsNullOrWhiteSpace(r.Summary) ? r.Summary : "measured";
        return $"{r.VoiceId} ({engine}) — {details}{when}";
    }

    public static string FormatPendingLine(VoiceMeasurementRow r)
    {
        string engine = EngineCapabilities.ForOrNull(r.Engine)?.DisplayName ?? r.Engine;
        string status = r.Status switch
        {
            MeasurementStatus.InProgress => "Measuring…",
            MeasurementStatus.Cancelled => "Cancelled (pending re-measure)",
            MeasurementStatus.Failed => string.IsNullOrWhiteSpace(r.LastError)
                ? "Failed (retryable)"
                : $"Failed: {r.LastError}",
            _ => "Needs measurement",
        };
        return $"{r.VoiceId} ({engine}) — {status}";
    }

    public static string FormatActiveRowLine(BenchmarkRow row) =>
        row.Failed
            ? $"{row.Label} — failed ({row.Error})"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{row.Label} — {row.MedianWallMs:F0} ms, RTF {row.Rtf:F3}, {row.AvgCores:F1} cores");
}
