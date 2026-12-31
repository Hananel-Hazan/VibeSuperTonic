using System.Text.Json;
using System.Text.Json.Serialization;

namespace VibeSuperTonic.Core.Synthesis;

/// <summary>
/// Per-voice measurement lifecycle state persisted in <c>data/measurement-state.json</c>.
/// </summary>
[JsonConverter(typeof(MeasurementStatusJsonConverter))]
public enum MeasurementStatus
{
    NeedsMeasurement,
    InProgress,
    Measured,
    Cancelled,
    Failed,
}

/// <summary>Canonical lowercase wire/disk string conversions for <see cref="MeasurementStatus"/>.</summary>
public static class MeasurementStatusExtensions
{
    public const string NeedsMeasurementString = "needs_measurement";
    public const string InProgressString = "in_progress";
    public const string MeasuredString = "measured";
    public const string CancelledString = "cancelled";
    public const string FailedString = "failed";

    public static string ToWireString(this MeasurementStatus status) => status switch
    {
        MeasurementStatus.NeedsMeasurement => NeedsMeasurementString,
        MeasurementStatus.InProgress => InProgressString,
        MeasurementStatus.Measured => MeasuredString,
        MeasurementStatus.Cancelled => CancelledString,
        MeasurementStatus.Failed => FailedString,
        _ => NeedsMeasurementString,
    };

    public static bool TryParse(string? value, out MeasurementStatus status)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            status = default;
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case NeedsMeasurementString:
            case "needsmeasurement":
                status = MeasurementStatus.NeedsMeasurement;
                return true;
            case InProgressString:
            case "inprogress":
                status = MeasurementStatus.InProgress;
                return true;
            case MeasuredString:
                status = MeasurementStatus.Measured;
                return true;
            case CancelledString:
            case "canceled":
                status = MeasurementStatus.Cancelled;
                return true;
            case FailedString:
                status = MeasurementStatus.Failed;
                return true;
            default:
                status = default;
                return false;
        }
    }
}

/// <summary>Zero-reflection NativeAOT JSON converter for <see cref="MeasurementStatus"/>.</summary>
public sealed class MeasurementStatusJsonConverter : JsonConverter<MeasurementStatus>
{
    public override MeasurementStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected string for {nameof(MeasurementStatus)}, got {reader.TokenType}.");

        string? raw = reader.GetString();
        if (MeasurementStatusExtensions.TryParse(raw, out var status))
            return status;

        throw new JsonException($"Unknown {nameof(MeasurementStatus)} value '{raw}'.");
    }

    public override void Write(Utf8JsonWriter writer, MeasurementStatus value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToWireString());
}

/// <summary>
/// Persisted measurement status and metadata for one canonical qualified voice ID.
/// </summary>
public sealed record VoiceMeasurementRecord(
    string VoiceId,
    MeasurementStatus Status,
    string? MeasuredUtc = null,
    string? MachineId = null,
    string? Engine = null,
    string? Precision = null,
    string? ModelFingerprint = null,
    int? TotalStep = null,
    int? LogicalProcessors = null,
    string? Provider = null,
    int? Threads = null,
    double? WinnerRtf = null,
    double? WinnerWallMs = null,
    string? Summary = null,
    string? LastReason = null,
    string? LastError = null,
    string? UpdatedUtc = null);

/// <summary>
/// Root schema for <c>data/measurement-state.json</c>.
/// </summary>
public sealed record MeasurementStateDocument
{
    public int SchemaVersion { get; init; } = 1;
    public Dictionary<string, VoiceMeasurementRecord> Voices { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Source-generated JSON serialization context for <c>data/measurement-state.json</c>
/// (zero reflection, NativeAOT-clean).
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MeasurementStateDocument))]
[JsonSerializable(typeof(VoiceMeasurementRecord))]
[JsonSerializable(typeof(Dictionary<string, VoiceMeasurementRecord>))]
[JsonSerializable(typeof(MeasurementStatus))]
public partial class MeasurementStateJsonContext : JsonSerializerContext
{
}
