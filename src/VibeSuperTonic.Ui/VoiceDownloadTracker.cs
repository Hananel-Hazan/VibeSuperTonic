using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui;

internal sealed class VoiceDownloadTracker
{
    public string? ActiveVoiceId { get; private set; }
    public bool IsActive => ActiveVoiceId is not null;
    public double ProgressFraction { get; private set; }
    public string StatusText { get; private set; } = "";

    public bool TryBegin(string voiceId)
    {
        if (IsActive || string.IsNullOrWhiteSpace(voiceId)) return false;
        ActiveVoiceId = voiceId;
        ProgressFraction = 0;
        StatusText = "";
        return true;
    }

    public bool IsDownloading(string voiceId) =>
        ActiveVoiceId is not null && Matches(ActiveVoiceId, voiceId);

    public void Update(VoiceProgress progress)
    {
        if (ActiveVoiceId is null) return;
        if (!string.IsNullOrEmpty(progress.VoiceId) && !Matches(ActiveVoiceId, progress.VoiceId)) return;

        if (progress.Message is { } message)
        {
            StatusText = message;
            return;
        }
        if (progress.BytesTotal <= 0) return;

        ProgressFraction = Math.Clamp((double)progress.BytesReceived / progress.BytesTotal, 0, 1);
        StatusText = progress.BytesTotal >= 1024 * 1024
            ? $"{progress.BytesReceived / (1024 * 1024)}/{progress.BytesTotal / (1024 * 1024)} MB"
            : $"{progress.BytesReceived / 1024}/{Math.Max(1, (progress.BytesTotal + 512) / 1024)} KB";
    }

    public void Complete()
    {
        ActiveVoiceId = null;
        ProgressFraction = 0;
        StatusText = "";
    }

    private static bool Matches(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return true;
        if (!VoiceId.TryParse(a, out var va) || !VoiceId.TryParse(b, out var vb))
            return false;
        if (va.Engine != VoiceEngine.Unspecified && vb.Engine != VoiceEngine.Unspecified && va.Engine != vb.Engine)
            return false;
        return string.Equals(va.Bare, vb.Bare, StringComparison.OrdinalIgnoreCase);
    }
}
