using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Onnx.Shared.Phonon;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// <see cref="IEngineProvider"/> adapter for Phonon 31M Streaming English TTS.
/// </summary>
public sealed class PhononEngineProvider : IEngineProvider
{
    private readonly PhononVoiceStore _store;
    private readonly Func<PhononModelPaths, ISynthesizer> _buildPhonon;
    private readonly Func<PhononModelPaths, string, int, int, ISynthesizer>? _buildPhononForBenchmark;
    private readonly Func<string?, ExecutionDecision>? _resolveExecution;
    private readonly Func<int>? _resolveInterOp;

    public PhononEngineProvider(
        PhononVoiceStore store,
        Func<PhononModelPaths, ISynthesizer>? buildPhonon = null,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<PhononModelPaths, string, int, int, ISynthesizer>? buildPhononForBenchmark = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildPhonon = buildPhonon ?? (paths => new PhononSynthesizer(paths));
        _buildPhononForBenchmark = buildPhononForBenchmark;
        _resolveExecution = resolveExecution;
        _resolveInterOp = resolveInterOp;
    }

    public PhononVoiceStore Store => _store;
    public VoiceEngine Engine => VoiceEngine.Phonon;
    public EngineDescriptor Descriptor => EngineCapabilities.Phonon;
    public string Key => Descriptor.Key;
    public bool SupportsStreaming => true;
    public bool IsInstalled => _store.HasAnyModel && _store.Voices.Count > 0;

    public bool OwnsVoice(VoiceId voice) =>
        voice.Engine is VoiceEngine.Phonon or VoiceEngine.Unspecified
        && _store.HasVoice(voice.Bare);

    public string SlotKey(VoiceId voice, string? precision)
    {
        string resolved = ResolveEffectivePrecision(precision) ?? Descriptor.DefaultPrecision;
        return $"{Key}:{resolved}";
    }

    public int EstimatedRamMb(VoiceId voice, string? precision)
    {
        string resolved = ResolveEffectivePrecision(precision) ?? Descriptor.DefaultPrecision;
        return Descriptor.EstimatedRamMb(resolved);
    }

    public int KnownSampleRate(VoiceId voice) => PhononConstants.SampleRate;

    public string? ResolveEffectivePrecision(string? requestedPrecision) =>
        _store.ResolveEffectivePrecision(requestedPrecision)
        ?? Descriptor.ResolvePrecision(requestedPrecision);

    public string? ResolveRepresentativeVoice(string? preferredVoice = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredVoice))
        {
            string bare = VoiceId.Parse(preferredVoice).Bare;
            if (_store.HasVoice(bare)) return bare;
        }
        return _store.Voices.FirstOrDefault();
    }

    public SynthesisOptions? BuildSynthesisOptions(
        string bareVoice, string? language, float speedOrRate, int totalStep,
        float cfgScale, float silenceSeconds, string? precision) =>
        new PhononOptions(bareVoice, SilenceSeconds: silenceSeconds);

    public void WarmSlotAfterPreload(string? bareVoice, ISynthesizer innerSynth, CancellationToken token)
    {
        if (innerSynth is PhononSynthesizer phonon && !string.IsNullOrWhiteSpace(bareVoice))
        {
            token.ThrowIfCancellationRequested();
            try { phonon.WarmVoicePrefix(bareVoice, token); }
            catch (OperationCanceledException) { throw; }
            catch { /* non-fatal: first Synthesize falls back cleanly to full prefill */ }
        }
    }

    public ISynthesizer Create(VoiceId voice, string? precision)
    {
        if (!_store.HasVoice(voice.Bare))
            throw new InvalidOperationException($"Phonon voice '{voice.Bare}' is not installed.");

        var paths = _store.ResolveModelPaths(precision);
        if (paths is null)
            throw new InvalidOperationException(
                $"Phonon model assets are incomplete or missing under '{_store.Root}'.");

        return _buildPhonon(paths);
    }

    public void InvalidateStore() => _store.Invalidate();

    public void OnPostInstall(string voiceId, Action<string>? progress = null, Func<bool, IDisposable?>? pinExternal = null) =>
        _store.Invalidate();

    public void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth) =>
        _store.Invalidate();

    public ExecutionDecision? ResolveExecution(string? precision)
    {
        string resolved = ResolveEffectivePrecision(precision) ?? Descriptor.DefaultPrecision;
        return _resolveExecution?.Invoke(resolved);
    }

    public int ResolveInterOpThreads() => _resolveInterOp?.Invoke() ?? 0;

    public bool SupportsBenchmark => _buildPhononForBenchmark is not null;

    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        if (_buildPhononForBenchmark is null)
            throw new NotSupportedException("Phonon benchmark backend is not configured.");
        if (!_store.HasVoice(voice.Bare))
            throw new InvalidOperationException($"Phonon voice '{voice.Bare}' is not installed.");
        var paths = _store.ResolveModelPaths(precision);
        if (paths is null)
            throw new InvalidOperationException(
                $"Phonon model assets are incomplete or missing under '{_store.Root}'.");
        int interOp = _resolveInterOp?.Invoke() is > 0 and var v ? v : 1;
        return _buildPhononForBenchmark(paths, provider, intraOpThreads, interOp);
    }
}
