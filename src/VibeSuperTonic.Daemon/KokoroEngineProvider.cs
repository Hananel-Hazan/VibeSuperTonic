using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// <see cref="IEngineProvider"/> for Kokoro 82M (timestamped, 24 kHz, Apache 2.0).
/// </summary>
public sealed class KokoroEngineProvider : IEngineProvider
{
    private readonly KokoroVoiceStore _store;
    private readonly Func<string, string, ISynthesizer> _buildKokoro;
    private readonly Func<string, string, string, int, int, ISynthesizer>? _buildKokoroForBenchmark;
    private readonly Func<string?, ExecutionDecision>? _resolveExecution;
    private readonly Func<int>? _resolveInterOp;
    private readonly IKokoroPhonemizer? _phonemizer;
    private readonly Action? _onSlotUnloaded;
    private int _activeSlots;

    public KokoroEngineProvider(
        KokoroVoiceStore store,
        Func<string, string, ISynthesizer> buildKokoro,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<string, string, string, int, int, ISynthesizer>? buildKokoroForBenchmark = null,
        IKokoroPhonemizer? phonemizer = null,
        Action? onSlotUnloaded = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildKokoro = buildKokoro ?? throw new ArgumentNullException(nameof(buildKokoro));
        _buildKokoroForBenchmark = buildKokoroForBenchmark;
        _resolveExecution = resolveExecution;
        _resolveInterOp = resolveInterOp;
        _phonemizer = phonemizer;
        _onSlotUnloaded = onSlotUnloaded;
    }

    public KokoroVoiceStore Store => _store;
    public VoiceEngine Engine => VoiceEngine.Kokoro;
    public EngineDescriptor Descriptor => EngineCapabilities.Kokoro;
    public string Key => Descriptor.Key;
    public bool IsInstalled => _store.HasAnyModel && _store.Voices.Count > 0;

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
        return Descriptor.EstimatedRamMb(resolved);
    }

    public int KnownSampleRate(VoiceId voice) => KokoroVocab.SampleRate;

    public string? ResolveEffectivePrecision(string? requestedPrecision) =>
        _store.ResolvePrecision(requestedPrecision);

    public string? ResolveRepresentativeVoice(string? preferredVoice = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredVoice))
        {
            string bare = VoiceId.Parse(preferredVoice).Bare;
            if (_store.VoicePath(bare) is not null) return bare;
        }
        return _store.Voices.FirstOrDefault();
    }

    public string? LanguageForVoice(string voiceId) =>
        KokoroVocab.LanguageFromVoiceId(VoiceId.Parse(voiceId).Bare);

    public SynthesisOptions? BuildSynthesisOptions(
        string bareVoice, string? language, float speedOrRate, int totalStep,
        float cfgScale, float silenceSeconds, string? precision) =>
        new KokoroOptions(
            bareVoice,
            string.IsNullOrWhiteSpace(language)
                ? (LanguageForVoice(bareVoice) ?? Descriptor.SupportedLanguages.FirstOrDefault() ?? "en-us")
                : language,
            speedOrRate,
            silenceSeconds);

    public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(WarmupContext context)
    {
        if (string.IsNullOrWhiteSpace(context.BareVoice)) return [];
        string lang = KokoroVocab.LanguageFromVoiceId(context.BareVoice);
        return
        [
            new PreloadWarmupStep(
                VoiceSampleText.WarmupWordForLanguage(lang),
                new KokoroOptions(context.BareVoice, lang, Speed: 1.0f, SilenceSeconds: 0f),
                GpuOnly: true),
        ];
    }

    public ISynthesizer Create(VoiceId voice, string? precision)
    {
        if (_store.VoicePath(voice.Bare) is null)
            throw new InvalidOperationException($"Kokoro voice '{voice.Bare}' is not installed.");

        var resolved = _store.ResolveModel(precision)
            ?? throw new InvalidOperationException(
                $"No Kokoro ONNX model is installed under '{_store.Root}'.");

        ISynthesizer built = _buildKokoro(resolved.ModelPath, resolved.Precision);
        if (_phonemizer is null && _onSlotUnloaded is null)
            return built;

        Interlocked.Increment(ref _activeSlots);
        return built is IExecutionDecisionSource execSrc
            ? new DecisionSlotLifecycleSynthesizer(built, execSrc, OnSlotDisposed)
            : new SlotLifecycleSynthesizer(built, OnSlotDisposed);
    }

    private void OnSlotDisposed()
    {
        if (Interlocked.Decrement(ref _activeSlots) <= 0)
        {
            _phonemizer?.Invalidate();
            _onSlotUnloaded?.Invoke();
        }
    }

    public void InvalidateStore()
    {
        _store.Invalidate();
        _phonemizer?.Invalidate();
    }

    public void OnPostInstall(string voiceId, Action<string>? progress = null, Func<bool, IDisposable?>? pinExternal = null) =>
        _store.Invalidate();

    public void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth)
    {
        _store.Invalidate();
        _phonemizer?.Invalidate();
    }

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

    private class SlotLifecycleSynthesizer : IStreamingSynthesizer
    {
        private readonly ISynthesizer _inner;
        private readonly Action _onDisposed;
        private int _disposed;

        public SlotLifecycleSynthesizer(ISynthesizer inner, Action onDisposed)
        {
            _inner = inner;
            _onDisposed = onDisposed;
        }

        public int SampleRate => _inner.SampleRate;

        public Task PreloadAsync(CancellationToken cancellationToken = default) =>
            _inner.PreloadAsync(cancellationToken);

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            _inner.Synthesize(text, options, cancellationToken);

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            _inner.SynthesizeDetailed(text, options, cancellationToken);

        public bool CanStream(SynthesisOptions options) =>
            _inner is IStreamingSynthesizer s && s.CanStream(options);

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_inner is IStreamingSynthesizer s && s.CanStream(options))
            {
                await foreach (var block in s.SynthesizeStreamAsync(text, options, cancellationToken)
                                   .WithCancellation(cancellationToken))
                {
                    yield return block;
                }
                yield break;
            }

            var result = _inner.SynthesizeDetailed(text, options, cancellationToken);
            yield return new StreamingAudioBlock(result.Pcm, result.SampleRate, IsFinal: true, result.WordTimings);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _inner.Dispose(); }
            finally { _onDisposed(); }
        }
    }

    private sealed class DecisionSlotLifecycleSynthesizer : SlotLifecycleSynthesizer, IExecutionDecisionSource
    {
        private readonly IExecutionDecisionSource _execSrc;

        public DecisionSlotLifecycleSynthesizer(
            ISynthesizer inner,
            IExecutionDecisionSource execSrc,
            Action onDisposed)
            : base(inner, onDisposed)
        {
            _execSrc = execSrc;
        }

        public ExecutionDecision CurrentDecision => _execSrc.CurrentDecision;
        public int InterOpThreads => _execSrc.InterOpThreads;
        public ISynthesizer InnerSynthesizer => _execSrc.InnerSynthesizer;
    }
}
