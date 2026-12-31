using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// ViewModel for <see cref="TuneTab"/> managing <see cref="AsyncOperationGate"/>,
/// <see cref="DaemonStateStore"/>, engine capability notes, and test sample language resolution.
/// </summary>
public sealed class TuneViewModel : ViewModelBase, IDisposable
{
    public static readonly (string Key, string Label, string Hint)[] NumberSpecs =
    [
        ("TotalStep", "Model steps", "8 by default (Supertonic & BlueTTS). Fewer is faster and rougher."),
        ("CfgScale", "CFG scale", "4.0 by default, 0.5 to 8.0. Classifier-free guidance strength (BlueTTS only)."),
        ("EngineSpeed", "Engine speed", "1.05 by default. The model's own rate."),
        ("DspRate", "Playback rate", "1.0 by default. Time-stretch after synthesis, up to 2.0."),
        ("PitchSemitones", "Pitch (semitones)", "0 by default, -6 to +6. Shifts pitch without changing speaking speed."),
        ("RateClampCeiling", "Rate clamp ceiling",
            "1.05 by default, 1.05 to 1.50. The fastest the Supertonic model itself is asked to speak; "
            + "the rest of a fast rate is done by time-stretch instead. Above about 1.1 the model loses the "
            + "first and last words of very short sentences. Other engines do not use it."),
        ("VolumeTrimDb", "Volume trim (dB)", "0 by default."),
        ("MaxChunkChars", "Chunk maximum (characters)", "200 by default."),
        ("MinChunkChars", "Chunk minimum (characters)", "100 by default."),
        ("InterChunkSilenceMs", "Silence between chunks (ms)", "0 by default: the voice's own pause is kept at each sentence end. Anything here is added to it."),
        ("SynthesisSilenceSec", "Silence inside a chunk (s)",
            "0.3 by default, 0 to 1. Silence the engine puts between the pieces it splits one chunk into "
            + "(for Piper, between sentences) — not the gap between chunks, which is the setting above."),
        ("MaxCpuPercent", "CPU share (%)", "20 by default. Applies on the next start, not this one — and a benchmark beats it."),
        ("OnnxInterOpThreads", "ONNX inter-op threads",
            "1 by default, 1 to 16, for this machine whichever scope is showing. Threads ORT uses across "
            + "operators; one model runs at a time, so 1 is right for almost everyone and raising it only "
            + "adds scheduler overhead. Not the CPU share above, which sizes the threads inside an operator. "
            + "Supertonic rebuilds its session (about a second) before the next utterance; other loaded "
            + "engines pick up changes when next loaded."),
        ("MaxResidentModelMb", "Model RAM budget (MB)",
            "2560 by default (750 on 32-bit), 256 to 65536. Least-recently-used idle engine unloads when exceeded."),
        ("IdleUnloadSeconds", "Idle unload timeout (s)",
            "300 by default (0 disables). Automatically suppressed for 10 min after Speech Dispatcher activity."),
        ("MaxOptCacheMb", "Graph cache budget (MB)",
            "1536 by default (0 disables), up to 16384. Disk LRU cap for CPU-optimised graphs in models/.optcache/."),
    ];

    public TuneViewModel(DaemonClient client)
    {
        Client = client;
        Store = DaemonStateStore.For(client);
        Measurements = MeasurementCoordinator.For(client);
    }

    public DaemonClient Client { get; }
    public DaemonStateStore Store { get; }
    public MeasurementCoordinator Measurements { get; }
    public AsyncOperationGate Gate { get; } = new();

    public static EngineDescriptor? ResolveEngineDescriptor(IReadOnlyList<VoiceEntry> installedVoices, string? voiceId)
    {
        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            var exact = installedVoices.FirstOrDefault(v =>
                string.Equals(v.Id, voiceId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null && EngineCapabilities.TryGet(exact.Engine, out var exactDesc))
                return exactDesc;

            if (VoiceId.TryParse(voiceId, out var parsed))
            {
                string noSpeaker = parsed.WithSpeaker(null).ToString();
                var byVoice = installedVoices.FirstOrDefault(v =>
                {
                    var vd = EngineCapabilities.ForOrNull(v.Engine);
                    if (vd is null) return false;
                    if (vd.ExpandsStylesAsVoices
                        && (v.SpeakerNames ?? []).Any(s => string.Equals(s, parsed.Bare, StringComparison.OrdinalIgnoreCase)))
                        return true;
                    if (parsed.Engine != VoiceEngine.Unspecified)
                        return string.Equals(VoiceId.Parse(v.Id).WithSpeaker(null).ToString(), noSpeaker, StringComparison.OrdinalIgnoreCase);
                    return string.Equals(VoiceId.Parse(v.Id).Bare, parsed.Bare, StringComparison.OrdinalIgnoreCase);
                });
                if (byVoice is not null && EngineCapabilities.TryGet(byVoice.Engine, out var byVoiceDesc))
                    return byVoiceDesc;

                if (parsed.Engine != VoiceEngine.Unspecified)
                    return EngineCapabilities.ForOrNull(parsed.Engine);
            }
        }
        return null;
    }

    public static string ResolveTestLanguage(
        IReadOnlyList<VoiceEntry> installedVoices,
        string? chosenVoice,
        string typedLanguage,
        string? watermarkLanguage)
    {
        if (!string.IsNullOrWhiteSpace(chosenVoice))
        {
            var parsed = VoiceId.Parse(chosenVoice);
            var desc = EngineCapabilities.ForOrNull(parsed.Engine);

            if (desc?.SupportsPerUtteranceLanguage == true && !string.IsNullOrWhiteSpace(typedLanguage))
                return typedLanguage.Trim();

            var entry = installedVoices.FirstOrDefault(v =>
                string.Equals(v.Id, chosenVoice, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    VoiceId.Parse(v.Id).WithSpeaker(null).ToString(),
                    parsed.WithSpeaker(null).ToString(),
                    StringComparison.OrdinalIgnoreCase));
            if (entry?.LanguageCode is { Length: > 0 } code) return code;

            if (parsed.Engine == VoiceEngine.Piper)
            {
                int dash = parsed.Bare.IndexOf('-');
                if (dash > 0) return parsed.Bare[..dash];
            }
            if (parsed.Engine == VoiceEngine.Kokoro && parsed.Bare.Length > 0)
            {
                return char.ToLowerInvariant(parsed.Bare[0]) switch
                {
                    'a' => "en-US",
                    'b' => "en-GB",
                    'e' => "es",
                    'f' => "fr",
                    'h' => "hi",
                    'i' => "it",
                    'j' => "ja",
                    'p' => "pt",
                    'z' => "zh",
                    _ => "en-US",
                };
            }
            if (parsed.Engine == VoiceEngine.Phonon) return "en";
            if (parsed.Engine == VoiceEngine.BlueTts) return "he";
        }

        string trimmed = typedLanguage.Trim();
        return trimmed.Length > 0 ? trimmed : (watermarkLanguage ?? "en");
    }

    public static string FormatEngineNote(EngineDescriptor desc, VoiceEntry? entry)
    {
        if (desc.Engine == VoiceEngine.Piper)
        {
            return "Language, Model steps and Rate clamp ceiling do not apply to a Piper voice: it is "
                 + "trained for one language, which is baked into its own config, it has no diffusion "
                 + "steps, and it takes its whole rate through length_scale rather than a clamped model speed."
                 + (entry?.Calibrated == false
                     ? "  This voice has not been calibrated yet, so a requested rate is approximate "
                       + "until the daemon finishes measuring it."
                     : "");
        }

        var notes = new List<string>();
        if (!desc.SupportsPerUtteranceLanguage)
            notes.Add($"Language is fixed by the {desc.DisplayName} voice.");
        if (!desc.SupportsDiffusionSteps)
            notes.Add($"{desc.DisplayName} has no diffusion steps.");
        if (desc.SpeedMode == EngineSpeedMode.DspOnly)
            notes.Add($"{desc.DisplayName} adjusts speaking speed via pitch-preserving DSP time-stretch.");
        if (desc.SupportsStreaming)
            notes.Add($"{desc.DisplayName} streams audio blocks incrementally for low latency.");
        if (desc.SupportsInlineCodeSwitch)
            notes.Add($"{desc.DisplayName} natively handles inline Hebrew + English code-switching.");
        return string.Join("  ", notes);
    }

    public void Dispose() => Gate.Dispose();
}
