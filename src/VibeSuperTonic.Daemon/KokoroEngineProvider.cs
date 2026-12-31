using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// <see cref="IEngineProvider"/> for Kokoro 82M (timestamped, 24 kHz, Apache 2.0).
///
/// <para>Uses precision-keyed resident slots (<c>"kokoro:fp32"</c>, <c>"kokoro:int8"</c>)
/// so all 54 Kokoro voices share a single loaded ONNX session per precision while
/// allowing FP32 (64-bit default, ~710 MB RAM) and INT8 (32-bit/low-RAM, ~220 MB RAM)
/// to coexist cleanly under <see cref="EngineRegistry"/>'s LRU budget and idle-unload
/// lifecycle.</para>
/// </summary>
public sealed class KokoroEngineProvider : IEngineProvider
{
    private readonly KokoroVoiceStore _store;
    private readonly Func<string, string, ISynthesizer> _buildKokoro;
    private readonly Func<string, string, string, int, int, ISynthesizer>? _buildKokoroForBenchmark;
    private readonly Func<string?, ExecutionDecision>? _resolveExecution;
    private readonly Func<int>? _resolveInterOp;

    /// <param name="store">Mtime-cached Kokoro model and voice store.</param>
    /// <param name="buildKokoro">
    /// Factory receiving <c>(modelPath, resolvedPrecision)</c> and returning a new
    /// <see cref="ISynthesizer"/> (typically <c>KokoroSynthesizer</c>).
    /// </param>
    public KokoroEngineProvider(
        KokoroVoiceStore store,
        Func<string, string, ISynthesizer> buildKokoro,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<string, string, string, int, int, ISynthesizer>? buildKokoroForBenchmark = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildKokoro = buildKokoro ?? throw new ArgumentNullException(nameof(buildKokoro));
        _buildKokoroForBenchmark = buildKokoroForBenchmark;
        _resolveExecution = resolveExecution;
        _resolveInterOp = resolveInterOp;
    }

    public KokoroVoiceStore Store => _store;
    public VoiceEngine Engine => VoiceEngine.Kokoro;
    public string Key => EngineCapabilities.Kokoro.Key;

    public bool OwnsVoice(VoiceId voice) =>
        voice.Engine is VoiceEngine.Kokoro or VoiceEngine.Unspecified
        && _store.VoicePath(voice.Bare) is not null;

    public string SlotKey(VoiceId voice, string? precision)
    {
        string resolved = _store.ResolvePrecision(precision);
        return $"{Key}:{resolved}";
    }

    public int EstimatedRamMb(VoiceId voice, string? precision)
    {
        string resolved = _store.ResolvePrecision(precision);
        return EngineCapabilities.Kokoro.EstimatedRamMb(resolved);
    }

    public int KnownSampleRate(VoiceId voice) => KokoroVocab.SampleRate;

    public ISynthesizer Create(VoiceId voice, string? precision)
    {
        if (_store.VoicePath(voice.Bare) is null)
            throw new InvalidOperationException($"Kokoro voice '{voice.Bare}' is not installed.");

        var resolved = _store.ResolveModel(precision)
            ?? throw new InvalidOperationException(
                $"No Kokoro ONNX model is installed under '{_store.Root}'.");

        return _buildKokoro(resolved.ModelPath, resolved.Precision);
    }

    public void InvalidateStore() => _store.Invalidate();

    public ExecutionDecision? ResolveExecution(string? precision) =>
        _resolveExecution?.Invoke(_store.ResolvePrecision(precision));

    public int ResolveInterOpThreads() => _resolveInterOp?.Invoke() ?? 0;

    public bool SupportsBenchmark => _buildKokoroForBenchmark is not null;

    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        if (_buildKokoroForBenchmark is null)
            throw new NotSupportedException("Kokoro benchmark backend is not configured.");
        if (_store.VoicePath(voice.Bare) is null)
            throw new InvalidOperationException($"Kokoro voice '{voice.Bare}' is not installed.");
        var resolved = _store.ResolveModel(precision)
            ?? throw new InvalidOperationException(
                $"No Kokoro ONNX model is installed under '{_store.Root}'.");
        int interOp = _resolveInterOp?.Invoke() is > 0 and var v ? v : 1;
        return _buildKokoroForBenchmark(resolved.ModelPath, resolved.Precision, provider, intraOpThreads, interOp);
    }
}
