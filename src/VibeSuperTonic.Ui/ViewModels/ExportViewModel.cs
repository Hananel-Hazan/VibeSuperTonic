using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// ViewModel for <see cref="ExportTab"/> managing installed voice filtering,
/// ffmpeg detection state, and fallback sample-rate resolution.
/// </summary>
public sealed class ExportViewModel : ViewModelBase, IDisposable
{
    public const string DefaultVoiceLabel = "Default voice (from Tune)";

    private readonly DaemonClient _client;
    private readonly DaemonStateStore _store;
    private readonly AsyncOperationGate _gate = new();

    public ExportViewModel(DaemonClient client)
    {
        _client = client;
        _store = DaemonStateStore.For(client);
    }

    public AsyncOperationGate Gate => _gate;

    public static int EngineOrder(string engineKey)
    {
        for (int i = 0; i < EngineCapabilities.All.Count; i++)
            if (string.Equals(EngineCapabilities.All[i].Key, engineKey, StringComparison.OrdinalIgnoreCase))
                return i;
        return EngineCapabilities.All.Count;
    }

    public static List<string> BuildEngineFilters(IReadOnlyList<VoiceEntry> voices)
    {
        var engines = voices
            .Select(v => v.Engine)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(EngineOrder)
            .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
            .ToList();
        engines.Insert(0, "all engines");
        return engines;
    }

    public static List<string> BuildVoiceIds(IReadOnlyList<VoiceEntry> voices, string engineFilter)
    {
        var orderedIds = voices
            .Where(v => engineFilter == "all engines"
                        || string.Equals(v.Engine, engineFilter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(v => EngineOrder(v.Engine))
            .ThenBy(v => v.Id, StringComparer.OrdinalIgnoreCase)
            .Select(v => v.Id)
            .ToList();
        return [DefaultVoiceLabel, .. orderedIds];
    }

    public static string FormatVoiceLabel(IReadOnlyList<VoiceEntry> voices, string? id)
    {
        if (string.IsNullOrEmpty(id) || id == DefaultVoiceLabel)
            return DefaultVoiceLabel;
        var entry = voices.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return id;
        string eng = EngineCapabilities.ForOrNull(entry.Engine)?.DisplayName ?? entry.Engine ?? "unknown";
        string rate = entry.SampleRate is > 0 ? $" ({entry.SampleRate.Value / 1000} kHz)" : "";
        return $"[{eng}] {entry.Id}{rate}";
    }

    public static int ResolveFallbackSampleRate(VoiceEntry? targetEntry, string? voice = null)
    {
        if (targetEntry?.SampleRate is { } rate and > 0)
            return rate;
        if (targetEntry is not null && EngineCapabilities.TryGet(targetEntry.Engine, out var entryDesc))
            return entryDesc.DefaultSampleRate;
        if (!string.IsNullOrWhiteSpace(voice)
            && VoiceId.TryParse(voice, out var parsed)
            && EngineCapabilities.ForOrNull(parsed.Engine) is { } voiceDesc)
            return voiceDesc.DefaultSampleRate;
        return TimeStretch.SupertonicSampleRate;
    }

    public async Task<List<VoiceEntry>?> FetchVoicesAsync(long seq, CancellationToken token)
    {
        var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Voices }, token);
        if (!_gate.IsCurrent(seq)) return null;
        var list = reply?.Voices?.Installed.ToList() ?? [];
        if (reply?.Voices is { } v) _store.UpdateVoices(v);
        return list;
    }

    public void Dispose() => _gate.Dispose();
}
