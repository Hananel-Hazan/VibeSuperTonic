using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Onnx.Shared.Phonon;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// <see cref="IEngineProvider"/> adapter for Phonon 31M Streaming English TTS.
///
/// <para>Maps all 165+ Phonon voices onto one shared resident slot per precision
/// (<c>"phonon:int8"</c> default or optional <c>"phonon:fp32"</c>), so switching voices
/// swaps only the 256 KB voice prompt / 3 MB cached KV prefix without reloading ONNX weights.</para>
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
    public string Key => EngineCapabilities.Phonon.Key;
    public bool SupportsStreaming => true;

    /// <inheritdoc/>
    public bool OwnsVoice(VoiceId voice) =>
        voice.Engine is VoiceEngine.Phonon or VoiceEngine.Unspecified
        && _store.HasVoice(voice.Bare);

    /// <inheritdoc/>
    public string SlotKey(VoiceId voice, string? precision)
    {
        string resolved = _store.ResolveEffectivePrecision(precision)
            ?? EngineCapabilities.Phonon.ResolvePrecision(precision);
        return $"{Key}:{resolved}";
    }

    /// <inheritdoc/>
    public int EstimatedRamMb(VoiceId voice, string? precision)
    {
        string resolved = _store.ResolveEffectivePrecision(precision)
            ?? EngineCapabilities.Phonon.ResolvePrecision(precision);
        return EngineCapabilities.Phonon.EstimatedRamMb(resolved);
    }

    /// <inheritdoc/>
    public int KnownSampleRate(VoiceId voice) => PhononConstants.SampleRate;

    /// <inheritdoc/>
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

    /// <inheritdoc/>
    public void InvalidateStore() => _store.Invalidate();

    public ExecutionDecision? ResolveExecution(string? precision)
    {
        string resolved = _store.ResolveEffectivePrecision(precision)
            ?? EngineCapabilities.Phonon.ResolvePrecision(precision);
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
