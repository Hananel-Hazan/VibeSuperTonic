using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;

namespace VibeSuperTonic.Onnx.Shared.Kokoro;

/// <summary>
/// Kokoro 82M (timestamped, 24 kHz, Apache 2.0) neural synthesizer implementing
/// <see cref="ISynthesizer"/> including exact model-reported <see cref="WordTiming"/>s
/// from the dynamic <c>durations</c> output tensor.
///
/// <para><b>Shared across Linux and Windows:</b> lives in
/// <c>VibeSuperTonic.Onnx.Shared</c> with zero reference to <c>VibeSuperTonic.Piper</c>,
/// compiling identically into Linux <c>VibeSuperTonic.Onnx.Ort</c> and Windows
/// <c>VibeSuperTonic.Engine</c> (<c>#if ORT_DIRECTML</c>).</para>
///
/// <para><b>Lifecycle &amp; cancellation safety:</b> uses <see cref="OrtSessionFactory"/>
/// (bounded <c>models/.optcache/</c>), <see cref="OrtDrainGate"/> (no native
/// use-after-free on concurrent dispose), and <see cref="OrtDrainGate.CreateRunOptions"/>
/// (<c>RunOptions.Terminate</c>) so mid-inference cancellation unwinds cleanly.</para>
/// </summary>
public sealed class KokoroSynthesizer : ISynthesizer
{
    private const int MaxCachedVoices = 64;

    private sealed class LoadedSession(
        InferenceSession session,
        string[] outputNames,
        int waveformOutputIndex,
        int durationsOutputIndex) : IDisposable
    {
        public InferenceSession Session { get; } = session;
        public string[] OutputNames { get; } = outputNames;
        public int WaveformOutputIndex { get; } = waveformOutputIndex;
        public int DurationsOutputIndex { get; } = durationsOutputIndex;
        public void Dispose() => Session.Dispose();
    }

    private readonly string _modelPath;
    private readonly string _voicesDir;
    private readonly IKokoroPhonemizer _phonemizer;
    private readonly string _precision;
    private readonly string _provider;
    private readonly int _deviceId;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly string? _optCacheDir;
    private readonly string _cacheOwnerTag;
    private readonly bool _enableOptCache;
    private readonly long _maxOptCacheBytes;
    private readonly GraphOptimizationLevel _graphOptimizationLevel;

    private readonly UnloadableOnnxSession<LoadedSession> _session;
    private readonly VoiceCache<float[]> _voiceCache = new(MaxCachedVoices, StringComparer.OrdinalIgnoreCase);
    private bool _cacheHit;

    internal TimeSpan DrainTimeout
    {
        get => _session.DrainTimeout;
        set => _session.DrainTimeout = value;
    }

    internal Action? BeforeCallForTest
    {
        get => _session.BeforeCallForTest;
        set => _session.BeforeCallForTest = value;
    }
    internal int NativeDisposals => _session.NativeDisposals;
    internal bool CacheHit => Volatile.Read(ref _cacheHit);

    /// <summary>True when the ONNX <see cref="InferenceSession"/> is currently loaded.</summary>
    public bool IsLoaded => _session.IsLoaded;

    /// <summary>Concrete precision (<c>"fp32"</c> or <c>"int8"</c>) served by this instance.</summary>
    public string Precision => _precision;

    /// <summary>Execution provider name this instance runs on.</summary>
    public string Provider => _provider;

    /// <inheritdoc/>
    public int SampleRate => KokoroVocab.SampleRate;

    /// <summary>
    /// Create a Kokoro synthesizer pointing at <paramref name="modelPath"/> (FP32 or INT8
    /// timestamped ONNX) and <paramref name="voicesDir"/> (<c>models/kokoro/voices</c>).
    /// </summary>
    public KokoroSynthesizer(
        string modelPath,
        string voicesDir,
        IKokoroPhonemizer phonemizer,
        string? precision = null,
        string provider = ExecutionProviders.Cpu,
        int deviceId = 0,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        string? cacheOwnerTag = null,
        bool enableOptCache = true,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        GraphOptimizationLevel graphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(voicesDir);
        ArgumentNullException.ThrowIfNull(phonemizer);
        if (!OrtProviders.IsSupported(provider))
            throw new ArgumentException($"Unknown or unsupported execution provider '{provider}'.", nameof(provider));
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"Kokoro ONNX model not found: {modelPath}", modelPath);

        _modelPath = modelPath;
        _voicesDir = voicesDir;
        _phonemizer = phonemizer;
        _precision = ResolvePrecisionLabel(modelPath, precision);
        _provider = provider;
        _deviceId = deviceId;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = optCacheDir;
        _cacheOwnerTag = string.IsNullOrWhiteSpace(cacheOwnerTag) ? $"kokoro-{_precision}" : cacheOwnerTag;
        _enableOptCache = enableOptCache;
        _maxOptCacheBytes = maxOptCacheBytes;
        _graphOptimizationLevel = graphOptimizationLevel;
        _session = new UnloadableOnnxSession<LoadedSession>(this, CreateSession);
    }

    /// <summary>
    /// Build a <see cref="KokoroSynthesizer"/> from a standard VibeSuperTonic <c>models/</c> root,
    /// selecting FP32 on 64-bit and INT8 on 32-bit by default unless overridden by <paramref name="precision"/>.
    /// </summary>
    public static KokoroSynthesizer FromModelsRoot(
        string modelsRoot,
        IKokoroPhonemizer phonemizer,
        string? precision = null,
        string provider = ExecutionProviders.Cpu,
        int deviceId = 0,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        bool enableOptCache = true,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        GraphOptimizationLevel graphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        var resolved = KokoroAssets.ResolveInstalledModel(modelsRoot, precision)
            ?? throw new FileNotFoundException(
                $"No Kokoro ONNX model found under '{KokoroAssets.DirectoryFor(modelsRoot)}'. " +
                "Download a Kokoro voice from the Voices tab first.",
                KokoroAssets.ModelPathFor(modelsRoot, precision));

        return new KokoroSynthesizer(
            modelPath: resolved.Path,
            voicesDir: KokoroAssets.VoicesDirectoryFor(modelsRoot),
            phonemizer: phonemizer,
            precision: resolved.Precision,
            provider: provider,
            deviceId: deviceId,
            intraOpThreads: intraOpThreads,
            interOpThreads: interOpThreads,
            optCacheDir: optCacheDir ?? OptCacheManager.CacheDirectoryFor(modelsRoot),
            cacheOwnerTag: $"kokoro-{resolved.Precision}",
            enableOptCache: enableOptCache,
            maxOptCacheBytes: maxOptCacheBytes,
            graphOptimizationLevel: graphOptimizationLevel);
    }

    /// <inheritdoc/>
    public short[] Synthesize(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    /// <inheritdoc/>
    public SynthesisResult SynthesizeDetailed(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Require<KokoroOptions>("Kokoro");
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(text))
            return new SynthesisResult([], KokoroVocab.SampleRate, WordTimings: null);

        string voiceBare = VoiceId.Parse(opts.VoiceId).Bare;
        if (!StorePath.IsSafeVoiceId(voiceBare))
            throw new ArgumentException($"'{opts.VoiceId}' is not a safe Kokoro voice id.", nameof(options));

        // Phonemize and sub-chunk BEFORE loading the 88–311 MB ONNX model so empty/punctuation-only
        // inputs or missing CJK lexicons fail fast with zero model-load overhead.
        string lang = KokoroVocab.NormalizeLanguage(opts.Language, voiceBare);
        KokoroPhonemization phon = _phonemizer.Phonemize(text, lang, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (phon.Tokens.Count == 0 && string.IsNullOrWhiteSpace(phon.Phonemes))
            return new SynthesisResult([], KokoroVocab.SampleRate, WordTimings: null);

        List<KokoroSubChunk> subChunks = phon.Tokens.Count > 0
            ? KokoroChunker.Split(phon.Tokens)
            : KokoroChunker.Split([new KokoroPhonemeToken(text, 0, text.Length, phon.Phonemes, false, IsWord: true)]);

        if (subChunks.Count == 0)
            return new SynthesisResult([], KokoroVocab.SampleRate, WordTimings: null);

        float[] voicePack = LoadVoicePackCached(voiceBare);
        float speed = float.IsFinite(opts.Speed) ? Math.Clamp(opts.Speed, 0.25f, 4.0f) : 1.0f;
        int silenceSamples = (int)Math.Clamp(
            (double)(float.IsFinite(opts.SilenceSeconds) ? opts.SilenceSeconds : 0f) * KokoroVocab.SampleRate,
            0,
            KokoroVocab.SampleRate * 10);

        try
        {
            return _session.RunWithSession((loaded, runOptions) =>
            {
                // Fast path: single sub-chunk avoids intermediate list copying.
                if (subChunks.Count == 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sub = subChunks[0];
                    using var results = RunSubChunk(loaded.Session, loaded.OutputNames, sub, voicePack, speed, runOptions);
                    cancellationToken.ThrowIfCancellationRequested();

                    ReadOnlySpan<float> wf = GetFloatTensorSpan(results[loaded.WaveformOutputIndex]);
                    short[] pcm = AudioBuffer.FloatToPcm16(wf);
                    var timings = new List<WordTiming>(sub.Tokens.Count);
                    ReadOnlySpan<float> dur = loaded.DurationsOutputIndex >= 0
                        ? GetFloatTensorSpan(results[loaded.DurationsOutputIndex])
                        : default;
                    KokoroTimingMapper.AppendSubChunkTimings(sub, dur, pcm.Length, sampleOffset: 0, timings);

                    return new SynthesisResult(pcm, KokoroVocab.SampleRate, timings.Count > 0 ? timings : null);
                }

                // Multi-sub-chunk (>510 phoneme tokens): stitch PCM with SilenceSeconds gaps and
                // offset-map dynamic durations cleanly across every sub-chunk.
                var subBuffers = new List<short[]>(subChunks.Count);
                var allTimings = new List<WordTiming>(phon.Tokens.Count);
                int totalSamples = 0;

                for (int i = 0; i < subChunks.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sub = subChunks[i];

                    if (i > 0 && silenceSamples > 0)
                        totalSamples += silenceSamples;

                    using var results = RunSubChunk(loaded.Session, loaded.OutputNames, sub, voicePack, speed, runOptions);
                    cancellationToken.ThrowIfCancellationRequested();

                    ReadOnlySpan<float> wf = GetFloatTensorSpan(results[loaded.WaveformOutputIndex]);
                    short[] subPcm = AudioBuffer.FloatToPcm16(wf);
                    ReadOnlySpan<float> dur = loaded.DurationsOutputIndex >= 0
                        ? GetFloatTensorSpan(results[loaded.DurationsOutputIndex])
                        : default;
                    KokoroTimingMapper.AppendSubChunkTimings(sub, dur, subPcm.Length, sampleOffset: totalSamples, allTimings);

                    subBuffers.Add(subPcm);
                    totalSamples += subPcm.Length;
                }

                var combined = new short[totalSamples];
                int dstOffset = 0;
                for (int i = 0; i < subBuffers.Count; i++)
                {
                    if (i > 0 && silenceSamples > 0)
                        dstOffset += silenceSamples; // zero-initialized silence
                    short[] piece = subBuffers[i];
                    piece.CopyTo(combined.AsSpan(dstOffset));
                    dstOffset += piece.Length;
                }

                return new SynthesisResult(
                    combined,
                    KokoroVocab.SampleRate,
                    allTimings.Count > 0 ? allTimings : null);
            }, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Kokoro synthesis cancelled: ONNX Run terminated.", cancellationToken);
        }
    }

    private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunSubChunk(
        InferenceSession session,
        string[] outputNames,
        KokoroSubChunk subChunk,
        float[] voicePack,
        float speed,
        RunOptions runOptions)
    {
        var styleSlice = KokoroVocab.SelectStyleVector(voicePack, subChunk.PhonemeIds.Length);
        var styleBuf = new float[KokoroVocab.StyleDim];
        styleSlice.CopyTo(styleBuf);

        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor(
                "input_ids",
                new DenseTensor<long>(subChunk.PaddedInputIds, [1, subChunk.PaddedInputIds.Length])),
            NamedOnnxValue.CreateFromTensor(
                "style",
                new DenseTensor<float>(styleBuf, [1, KokoroVocab.StyleDim])),
            NamedOnnxValue.CreateFromTensor(
                "speed",
                new DenseTensor<float>(new[] { speed }, [1])),
        };

        return session.Run(inputs, outputNames, runOptions);
    }

    /// <inheritdoc/>
    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        _session.PreloadAsync(cancellationToken);

    public bool TryUnloadWhenIdle(Func<bool>? canUnload = null) =>
        _session.TryUnloadWhenIdle(canUnload);

    private LoadedSession CreateSession(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sessionConfig = new OrtSessionConfig(
            Provider: _provider,
            DeviceId: _deviceId,
            IntraOpThreads: _intraOpThreads,
            InterOpThreads: _interOpThreads,
            EnableOptCache: _enableOptCache,
            OptCacheDir: _optCacheDir,
            CacheOwnerTag: _cacheOwnerTag,
            MaxOptCacheBytes: _maxOptCacheBytes,
            GraphOptimizationLevel: _graphOptimizationLevel);

        var created = OrtSessionFactory.Create(_modelPath, sessionConfig, out bool hit);
        try
        {
            string[] names = created.OutputMetadata.Keys.ToArray();
            int wfIdx = Array.FindIndex(names, n =>
                string.Equals(n, "waveform", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "audio", StringComparison.OrdinalIgnoreCase));
            if (wfIdx < 0)
            {
                if (names.Length == 0)
                    throw new InvalidDataException($"Kokoro ONNX model '{_modelPath}' declares no outputs.");
                wfIdx = 0;
            }

            int durIdx = Array.FindIndex(names, n =>
                string.Equals(n, "durations", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "duration", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "pred_dur", StringComparison.OrdinalIgnoreCase));

            Volatile.Write(ref _cacheHit, hit);
            return new LoadedSession(created, names, wfIdx, durIdx);
        }
        catch
        {
            created.Dispose();
            throw;
        }
    }

    private float[] LoadVoicePackCached(string voiceBare)
    {
        string? binPath = StorePath.Under(_voicesDir, voiceBare + ".bin");
        var fi = binPath is null ? null : new FileInfo(binPath);
        if (fi is null || !fi.Exists)
            throw new FileNotFoundException(
                $"Kokoro voice style '{voiceBare}.bin' not found under '{_voicesDir}'.",
                binPath ?? Path.Combine(_voicesDir, voiceBare + ".bin"));

        return _voiceCache.GetOrAdd(
            voiceBare,
            fi.LastWriteTimeUtc.Ticks,
            fi.Length,
            () => KokoroVocab.LoadVoiceStyle(fi.FullName));
    }

    private static ReadOnlySpan<float> GetFloatTensorSpan(DisposableNamedOnnxValue value)
    {
        if (value.AsTensor<float>() is DenseTensor<float> dense)
            return dense.Buffer.Span;
        return value.AsEnumerable<float>().ToArray();
    }

    private static string ResolvePrecisionLabel(string modelPath, string? precision)
    {
        if (!string.IsNullOrWhiteSpace(precision)
            && !string.Equals(precision.Trim(), EngineCapabilities.PrecisionAuto, StringComparison.OrdinalIgnoreCase))
        {
            return EngineCapabilities.Kokoro.ResolvePrecision(precision);
        }

        string fileName = Path.GetFileName(modelPath);
        return fileName.Contains("quant", StringComparison.OrdinalIgnoreCase)
               || fileName.Contains("int8", StringComparison.OrdinalIgnoreCase)
            ? EngineCapabilities.PrecisionInt8
            : EngineCapabilities.PrecisionFp32;
    }

    /// <summary>
    /// Drain all in-flight inference calls before disposing the native
    /// <see cref="InferenceSession"/>. The caller-owned phonemizer is not disposed.
    /// </summary>
    public void Dispose()
    {
        _session.Dispose();
        _voiceCache.Clear();
    }
}
