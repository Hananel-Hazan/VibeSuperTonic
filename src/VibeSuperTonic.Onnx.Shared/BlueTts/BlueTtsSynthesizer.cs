using System.Buffers;
using System.Globalization;
using System.Numerics.Tensors;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Onnx.Shared.BlueTts;

/// <summary>
/// BlueTTS V3 (44.1 kHz, multilingual EN/HE/ES/IT/DE/RU + inline HE/EN code-switching)
/// neural synthesizer implementing <see cref="ISynthesizer"/>.
///
/// <para><b>Shared across Linux and Windows:</b> lives in <c>VibeSuperTonic.Onnx.Shared</c>
/// with zero reference to <c>VibeSuperTonic.Piper</c>, compiling cleanly into Linux
/// <c>VibeSuperTonic.Onnx.Ort</c> and Windows <c>VibeSuperTonic.Engine</c>
/// (<c>#if ORT_DIRECTML</c>).</para>
///
/// <para><b>Four ONNX graphs:</b> <c>duration_predictor_style.onnx</c>,
/// <c>text_encoder.onnx</c>, <c>vector_estimator.int8.onnx</c> (default, 12–16x RT) or
/// <c>vector_estimator.onnx</c> (optional FP32), and <c>vocoder.onnx</c> — all guarded
/// by <see cref="OrtDrainGate"/> + <see cref="RunOptions.Terminate"/> and bounded
/// <c>models/.optcache/</c>.</para>
///
/// <para><b>Zero eager Hebrew cost:</b> <see cref="IBlueTtsHebrewPhonemizer"/>
/// (<c>RenikudPlus</c>) is invoked ONLY when an utterance's language is Hebrew or
/// contains Hebrew letters, keeping English-only RAM at ~475 MB.</para>
/// </summary>
public sealed class BlueTtsSynthesizer : ISynthesizer
{
    private sealed class BlueTtsConfig
    {
        public int SampleRate { get; init; } = BlueTtsAssets.SampleRate;
        public int BaseChunkSize { get; init; } = BlueTtsAssets.BaseChunkSize;
        public int ChunkCompressFactor { get; init; } = BlueTtsAssets.ChunkCompressFactor;
        public int LatentDim { get; init; } = BlueTtsAssets.LatentDim;
        public string? ModelTag { get; init; }
        public int DefaultSteps { get; init; } = BlueTtsAssets.DefaultSteps;
        public float DefaultCfgScale { get; init; } = BlueTtsAssets.DefaultCfgScale;
        public float JoinSilenceSec { get; init; } = BlueTtsAssets.DefaultJoinSilenceSec;
        public bool TrimEdges { get; init; }
        public int MaxChunkTokens { get; init; } = BlueTtsAssets.DefaultMaxChunkTokens;
        public float PeakLimit { get; init; } = BlueTtsAssets.DefaultPeakLimit;

        public int FrameLen => BaseChunkSize * ChunkCompressFactor;
        public int LatentChannels => LatentDim * ChunkCompressFactor;
    }

    private sealed class BlueTtsVocab
    {
        public int PadId { get; init; }
        public Dictionary<string, int> CharToId { get; init; } = new(StringComparer.Ordinal);
        public string OpenTag { get; init; } = "<";
        public string CloseTag { get; init; } = ">";
        public string SlashTag { get; init; } = "/";
    }

    private sealed class BlueTtsVoiceStyle
    {
        public required float[] StyleTtl { get; init; }
        public required int[] StyleTtlDims { get; init; }
        public required float[] StyleDp { get; init; }
        public required int[] StyleDpDims { get; init; }
        public string? ModelTag { get; init; }
        public Dictionary<string, float>? SpeedScale { get; init; }

        public float SpeedScaleFor(string lang)
        {
            if (SpeedScale is null || SpeedScale.Count == 0) return 1.0f;
            if (SpeedScale.TryGetValue(lang, out float f) && float.IsFinite(f) && f > 0f)
                return Math.Clamp(f, MinSpeed, MaxSpeed);
            string norm = BlueTtsAssets.NormalizeModelLanguage(lang);
            if (SpeedScale.TryGetValue(norm, out float f2) && float.IsFinite(f2) && f2 > 0f)
                return Math.Clamp(f2, MinSpeed, MaxSpeed);
            return 1.0f;
        }
    }

    private sealed class GraphBundle : IDisposable
    {
        public required InferenceSession DurationPredictor { get; init; }
        public required InferenceSession TextEncoder { get; init; }
        public required InferenceSession VectorEstimator { get; init; }
        public required InferenceSession Vocoder { get; init; }
        public required string[] DpOutputs { get; init; }
        public required string[] EncOutputs { get; init; }
        public required string[] VfOutputs { get; init; }
        public required string[] VocOutputs { get; init; }
        public required bool VectorEstimatorAcceptsCfg { get; init; }

        public void Dispose()
        {
            DurationPredictor.Dispose();
            TextEncoder.Dispose();
            VectorEstimator.Dispose();
            Vocoder.Dispose();
        }
    }

    private readonly string _modelDir;
    private readonly string _voicesDir;
    private readonly IBlueTtsNonHebrewPhonemizer _nonHebrewPhonemizer;
    private readonly IBlueTtsHebrewPhonemizer? _hebrewPhonemizer;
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

    private const float MinSpeed = 0.25f;
    private const float MaxSpeed = 4.0f;
    private const float MaxJoinSilenceSec = 10.0f;
    private const float MaxChunkDurationSec = 120.0f;
    private const long MaxStyleTensorElements = 16L * 1024 * 1024;
    private const int MaxCachedVoices = 64;

    private readonly BlueTtsConfig _config;
    private readonly BlueTtsVocab _vocab;
    private readonly UnloadableOnnxSession<GraphBundle> _session;
    private readonly VoiceCache<BlueTtsVoiceStyle> _voiceCache =
        new(MaxCachedVoices, StringComparer.OrdinalIgnoreCase);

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

    public bool IsLoaded => _session.IsLoaded;

    public string Precision => _precision;
    public string Provider => _provider;
    public int SampleRate => _config.SampleRate;

    public BlueTtsSynthesizer(
        string modelDir,
        string voicesDir,
        IBlueTtsNonHebrewPhonemizer nonHebrewPhonemizer,
        IBlueTtsHebrewPhonemizer? hebrewPhonemizer = null,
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
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(voicesDir);
        ArgumentNullException.ThrowIfNull(nonHebrewPhonemizer);
        if (!OrtProviders.IsSupported(provider))
            throw new ArgumentException($"Unknown or unsupported execution provider '{provider}'.", nameof(provider));

        string ttsJsonPath = Path.Combine(modelDir, BlueTtsAssets.TtsConfigFileName);
        string vocabJsonPath = Path.Combine(modelDir, BlueTtsAssets.VocabFileName);
        if (!File.Exists(ttsJsonPath))
            throw new FileNotFoundException($"BlueTTS tts.json not found: {ttsJsonPath}", ttsJsonPath);
        if (!File.Exists(vocabJsonPath))
            throw new FileNotFoundException($"BlueTTS vocab.json not found: {vocabJsonPath}", vocabJsonPath);

        string resolvedPrecision = BlueTtsAssets.NormalizePrecision(precision);
        string vfPath = Path.Combine(modelDir, BlueTtsAssets.VectorEstimatorFileFor(resolvedPrecision));
        if (!File.Exists(vfPath))
        {
            // Fallback to the other precision if only one is on disk.
            string altPrecision = resolvedPrecision == BlueTtsAssets.PrecisionInt8
                ? BlueTtsAssets.PrecisionFp32
                : BlueTtsAssets.PrecisionInt8;
            string altPath = Path.Combine(modelDir, BlueTtsAssets.VectorEstimatorFileFor(altPrecision));
            if (File.Exists(altPath))
                resolvedPrecision = altPrecision;
            else
                throw new FileNotFoundException($"BlueTTS vector estimator not found: {vfPath}", vfPath);
        }

        foreach (string req in BlueTtsAssets.SharedCoreFiles)
        {
            string p = Path.Combine(modelDir, req);
            if (!File.Exists(p))
                throw new FileNotFoundException($"BlueTTS core file missing: {p}", p);
        }

        _modelDir = modelDir;
        _voicesDir = voicesDir;
        _nonHebrewPhonemizer = nonHebrewPhonemizer;
        _hebrewPhonemizer = hebrewPhonemizer;
        _precision = resolvedPrecision;
        _provider = provider;
        _deviceId = deviceId;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = optCacheDir;
        _cacheOwnerTag = string.IsNullOrWhiteSpace(cacheOwnerTag) ? $"bluetts-{_precision}" : cacheOwnerTag;
        _enableOptCache = enableOptCache;
        _maxOptCacheBytes = maxOptCacheBytes;
        _graphOptimizationLevel = graphOptimizationLevel;

        _config = LoadConfig(ttsJsonPath);
        _vocab = LoadVocab(vocabJsonPath);
        _session = new UnloadableOnnxSession<GraphBundle>(this, CreateGraphBundle);
    }

    public static BlueTtsSynthesizer FromModelsRoot(
        string modelsRoot,
        IBlueTtsNonHebrewPhonemizer nonHebrewPhonemizer,
        IBlueTtsHebrewPhonemizer? hebrewPhonemizer = null,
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
        string? resolved = BlueTtsAssets.ResolveInstalledPrecision(modelsRoot, precision)
            ?? throw new FileNotFoundException(
                $"No complete BlueTTS V3 model set found under '{BlueTtsAssets.DirectoryFor(modelsRoot)}'. " +
                "Download a BlueTTS voice from the Voices tab first.",
                Path.Combine(BlueTtsAssets.DirectoryFor(modelsRoot), BlueTtsAssets.VectorEstimatorInt8FileName));

        return new BlueTtsSynthesizer(
            modelDir: BlueTtsAssets.DirectoryFor(modelsRoot),
            voicesDir: BlueTtsAssets.VoicesDirectoryFor(modelsRoot),
            nonHebrewPhonemizer: nonHebrewPhonemizer,
            hebrewPhonemizer: hebrewPhonemizer,
            precision: resolved,
            provider: provider,
            deviceId: deviceId,
            intraOpThreads: intraOpThreads,
            interOpThreads: interOpThreads,
            optCacheDir: optCacheDir ?? OptCacheManager.CacheDirectoryFor(modelsRoot),
            cacheOwnerTag: $"bluetts-{resolved}",
            enableOptCache: enableOptCache,
            maxOptCacheBytes: maxOptCacheBytes,
            graphOptimizationLevel: graphOptimizationLevel);
    }

    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        _session.PreloadAsync(cancellationToken);

    public bool TryUnloadWhenIdle(Func<bool>? canUnload = null) =>
        _session.TryUnloadWhenIdle(canUnload);

    public short[] Synthesize(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    public SynthesisResult SynthesizeDetailed(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Require<BlueTtsOptions>("BlueTTS");
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(text))
            return new SynthesisResult([], _config.SampleRate, WordTimings: null);

        string voiceBare = VoiceId.Parse(opts.VoiceId).Bare;
        if (!StorePath.IsSafeVoiceId(voiceBare))
            throw new ArgumentException($"'{opts.VoiceId}' is not a safe BlueTTS voice id.", nameof(options));

        BlueTtsVoiceStyle style = LoadVoiceStyle(voiceBare);
        ValidateStyleCompatibility(style, voiceBare);

        string modelLang = BlueTtsAssets.NormalizeModelLanguage(opts.Language);
        string g2pLang = BlueTtsAssets.ResolvePolyg2pLanguage(opts.Language);

        // Phonemize BEFORE loading ONNX sessions so missing Hebrew pack or empty text fails fast.
        string ipa = PhonemizeText(text, modelLang, g2pLang, opts.AllowInlineCodeSwitch, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(ipa))
            return new SynthesisResult([], _config.SampleRate, WordTimings: null);

        int steps = Math.Clamp(opts.TotalStep > 0 ? opts.TotalStep : _config.DefaultSteps, 1, 50);
        float speed = opts.Speed > 0f && float.IsFinite(opts.Speed)
            ? Math.Clamp(opts.Speed, MinSpeed, MaxSpeed)
            : 1.0f;
        float effectiveSpeed = Math.Clamp(speed * style.SpeedScaleFor(modelLang), MinSpeed * MinSpeed, MaxSpeed * MaxSpeed);
        int maxChunkTokens = BlueTtsAssets.EffectiveMaxChunkTokens(_config.MaxChunkTokens, effectiveSpeed);

        List<string> chunks = BlueTtsIpaText.ChunkPhonemes(ipa, modelLang, maxChunkTokens);
        if (chunks.Count == 0)
            return new SynthesisResult([], _config.SampleRate, WordTimings: null);

        float cfgScale = opts.CfgScale > 0f && float.IsFinite(opts.CfgScale)
            ? Math.Clamp(opts.CfgScale, 0.5f, 8.0f)
            : _config.DefaultCfgScale;
        float joinSilence = opts.SilenceSeconds >= 0f && float.IsFinite(opts.SilenceSeconds)
            ? Math.Clamp(opts.SilenceSeconds, 0f, MaxJoinSilenceSec)
            : Math.Clamp(_config.JoinSilenceSec, 0f, MaxJoinSilenceSec);

        try
        {
            return _session.RunWithSession((bundle, runOptions) =>
            {
                if (chunks.Count == 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    short[] singlePcm = SynthesizeSingleChunkPcm(
                        bundle, chunks[0], modelLang, style, steps, speed, cfgScale, opts.Seed,
                        runOptions, cancellationToken);
                    return new SynthesisResult(singlePcm, _config.SampleRate, WordTimings: null);
                }

                var rendered = new List<float[]>(chunks.Count);

                for (int c = 0; c < chunks.Count; c++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    float[] wav = SynthesizeChunk(
                        bundle, chunks[c], modelLang, style, steps, speed, cfgScale, opts.Seed,
                        runOptions, cancellationToken);
                    if (wav.Length == 0) continue;
                    rendered.Add(wav);
                }

                if (rendered.Count == 0)
                    return new SynthesisResult([], _config.SampleRate, WordTimings: null);

                float[] combined = JoinRenderedChunks(rendered, _config.SampleRate, joinSilence);
                if (combined.Length == 0)
                    return new SynthesisResult([], _config.SampleRate, WordTimings: null);

                SoftLimitPeakInPlace(combined, _config.PeakLimit);
                short[] pcm = AudioBuffer.FloatToPcm16(combined);
                return new SynthesisResult(pcm, _config.SampleRate, WordTimings: null);
            }, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("BlueTTS inference cancelled: ONNX Run terminated.", cancellationToken);
        }
    }

    /// <summary>
    /// Public frontend entry point used by parity spikes and tests to inspect the exact
    /// IPA string produced for <paramref name="text"/> before ONNX synthesis.
    /// </summary>
    public string PhonemizeText(
        string text,
        string modelLang,
        string? g2pLang = null,
        bool allowInlineCodeSwitch = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string cleaned = BlueTtsIpaText.StripEmoji(text).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            return string.Empty;

        string resolvedG2pLang = string.IsNullOrWhiteSpace(g2pLang) ? modelLang : g2pLang;
        bool isHebrew = string.Equals(modelLang, "he", StringComparison.OrdinalIgnoreCase);

        if (isHebrew)
        {
            // Normalize Hebrew text (numbers, dates, currency, acronyms, ל-GPU -> אל GPU)
            // while protecting Latin runs when inline code-switching is enabled.
            string normalized = HebrewTextNormalizer.Normalize(cleaned, preserveLatinSpans: allowInlineCodeSwitch);
            string tagged = allowInlineCodeSwitch
                ? BlueTtsIpaText.TagLatinRuns(normalized, "he")
                : normalized;

            if (BlueTtsIpaText.HasInlineSpans(tagged))
            {
                List<(string Lang, string Text)> spans = BlueTtsIpaText.SplitInlineSpans(tagged, "he");
                var mixed = new List<(string Lang, string Source, string RawIpa)>(spans.Count);
                foreach (var (spanLang, spanText) in spans)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string rawIpa = PhonemizeSingleSpan(spanText, spanLang, spanLang, cancellationToken);
                    mixed.Add((spanLang, spanText, rawIpa));
                }
                return BlueTtsIpaText.JoinMixedSegments(mixed);
            }

            return PhonemizeSingleSpan(tagged, "he", "he", cancellationToken);
        }

        // Non-Hebrew utterance (never loads RenikudPlus unless explicit Hebrew letters appear).
        if (BlueTtsIpaText.HasInlineSpans(cleaned))
        {
            List<(string Lang, string Text)> spans = BlueTtsIpaText.SplitInlineSpans(cleaned, modelLang);
            var mixed = new List<(string Lang, string Source, string RawIpa)>(spans.Count);
            foreach (var (spanLang, spanText) in spans)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string gLang = spanLang == modelLang ? resolvedG2pLang : spanLang;
                string rawIpa = PhonemizeSingleSpan(spanText, spanLang, gLang, cancellationToken);
                mixed.Add((spanLang, spanText, rawIpa));
            }
            return BlueTtsIpaText.JoinMixedSegments(mixed);
        }

        return PhonemizeSingleSpan(cleaned, modelLang, resolvedG2pLang, cancellationToken);
    }

    /// <summary>
    /// Attenuation-only peak limiter matching <c>blue_onnx.limit_peak(audio, 0.95)</c>.
    /// Uses <see cref="MathF.Abs"/> because <see cref="TensorPrimitives.MaxMagnitude{T}"/>
    /// returns the signed element with greatest magnitude (which is negative when the
    /// tallest excursion is negative).
    /// </summary>
    public static void LimitPeakInPlace(Span<float> wav, float ceiling = BlueTtsAssets.DefaultPeakLimit)
    {
        if (wav.IsEmpty || ceiling <= 0f || !float.IsFinite(ceiling)) return;
        float peak = MathF.Abs(TensorPrimitives.MaxMagnitude(wav));
        if (!float.IsFinite(peak) || peak <= ceiling || peak <= 0f)
            return;
        float scale = ceiling / peak;
        TensorPrimitives.Multiply(wav, scale, wav);
    }

    /// <summary>
    /// Transparent C1-smooth soft-knee peak limiter used on synthesized BlueTTS output.
    /// Passes all samples within <c>[-0.84 * ceiling, +0.84 * ceiling]</c> bit-exact (1:1)
    /// and smoothly saturates brief transient overshoots into <c>[-ceiling, +ceiling]</c>
    /// via <c>tanh</c> instead of scaling an entire multi-sentence chunk down by 4–7 dB
    /// whenever a 0.1 ms vocoder transient spikes to ±1.6–2.1.
    /// </summary>
    public static void SoftLimitPeakInPlace(Span<float> wav, float ceiling = BlueTtsAssets.DefaultPeakLimit)
    {
        if (wav.IsEmpty || ceiling <= 0f || !float.IsFinite(ceiling)) return;
        float knee = ceiling * 0.84f;
        float headroom = ceiling - knee;
        if (headroom <= 0f)
        {
            LimitPeakInPlace(wav, ceiling);
            return;
        }
        float invHeadroom = 1f / headroom;
        for (int i = 0; i < wav.Length; i++)
        {
            float x = wav[i];
            if (!float.IsFinite(x))
            {
                wav[i] = 0f;
                continue;
            }
            float a = MathF.Abs(x);
            if (a > knee)
                wav[i] = MathF.CopySign(knee + headroom * MathF.Tanh((a - knee) * invHeadroom), x);
        }
    }

    private const int InnerSeamKeepMs = 100;
    private const int InnerSeamFadeMs = 3;
    private const double InnerSilenceMeanSq = EdgeSilence.SilenceRms * EdgeSilence.SilenceRms;

    /// <summary>
    /// Replace ASCII pause colons (<c>':'</c>, U+003A) in already-phonemized IPA with
    /// commas (<c>','</c>) immediately before vocabulary encoding, leaving IPA vowel-length
    /// marks (<c>'ː'</c>, U+02D0) completely untouched. BlueTTS V3's flow-matching
    /// cross-attention assigns an oversized ambiguous pause to rare ASCII colons, which
    /// intermittently swallows short 1-syllable words right after a colon (for example
    /// <c>"My recommendation: yes, always"</c> dropping <c>"yes"</c> ~17% of the time vs
    /// 0% with a comma). Clock times and ratios are already spoken out into words by
    /// <c>polyg2p</c> / <c>HebrewTextNormalizer</c> before this point.
    /// </summary>
    internal static string NormalizePauseColonsForInference(string ipaChunk)
    {
        if (string.IsNullOrEmpty(ipaChunk) || ipaChunk.IndexOf(':') < 0)
            return ipaChunk;
        return ipaChunk.Replace(':', ',');
    }

    /// <summary>
    /// Suppress BlueTTS V3's signature 10–40 ms high-frequency scratch/click burst pinned
    /// immediately against the vocoder's 512-sample <c>SIL_PAD</c> exact-zero tail wall,
    /// and apply short cosine tapers on non-zero <c>SIL_PAD</c> boundaries so 512-sample
    /// AE transitions never produce hard sample steps.
    ///
    /// <para>Requires at least 50 ms of trailing digital silence (<c>|wav[i]| &lt;= 1e-4</c>)
    /// and a 20 ms low-derivative valley (<c>maxDiff &lt; 0.025</c>) immediately before the
    /// burst so real trailing sibilants/affricates (<c>s</c>, <c>sh</c>, <c>ts</c>, <c>ch</c>,
    /// Hebrew <c>ש/ץ/ז</c>) are never touched (verified 0/66 false positives, 100% true
    /// positive suppression).</para>
    /// </summary>
    internal static bool DeclickSilPadTail(Span<float> wav, int sampleRate)
    {
        if (sampleRate < 8000 || wav.Length < sampleRate / 4)
            return false;

        const float zeroEps = 1e-4f;
        int endNZ = wav.Length - 1;
        while (endNZ > 0 && MathF.Abs(wav[endNZ]) <= zeroEps) endNZ--;

        int trailingZeros = wav.Length - 1 - endNZ;
        if (trailingZeros < sampleRate / 20)
            return false;

        int f10 = Math.Max(1, sampleRate / 100);

        // Smooth any hard leading step right after leading SIL_PAD (3 ms cosine fade-in).
        int startNZ = 0;
        while (startNZ < endNZ && MathF.Abs(wav[startNZ]) <= zeroEps) startNZ++;
        if (startNZ > 0 && MathF.Abs(wav[startNZ]) > 1e-3f)
        {
            int leadFade = Math.Min(Math.Max(1, sampleRate * 3 / 1000), endNZ - startNZ + 1);
            for (int k = 0; k < leadFade; k++)
            {
                float gain = 0.5f * (1f - MathF.Cos(MathF.PI * k / leadFade));
                wav[startNZ + k] *= gain;
            }
        }

        int endF = endNZ / f10;
        bool suppressedBurst = false;
        if (endF >= 6)
        {
            int winStartF = Math.Max(0, endF - 10);
            int winCount = endF - winStartF + 1;
            Span<float> fMaxD = stackalloc float[winCount];
            Span<float> fPeak = stackalloc float[winCount];
            Span<int> fZcr = stackalloc int[winCount];

            for (int k = 0; k < winCount; k++)
            {
                int off = (winStartF + k) * f10;
                int e = Math.Min(endNZ + 1, off + f10);
                float pk = 0f, md = 0f;
                int z = 0;
                for (int j = off; j < e; j++)
                {
                    float v = wav[j];
                    float a = MathF.Abs(v);
                    if (a > pk) pk = a;
                    if (j > off)
                    {
                        float prev = wav[j - 1];
                        float d = MathF.Abs(v - prev);
                        if (d > md) md = d;
                        if ((v >= 0f) != (prev >= 0f)) z++;
                    }
                }
                fPeak[k] = pk;
                fMaxD[k] = md;
                fZcr[k] = z;
            }

            // 10 ms frame ZCR >= 50 (~2.5 kHz+ centroid) isolates high-frequency vocoder
            // scratch bursts (typically 100–190/10ms) from natural stop releases (~10–35/10ms).
            int zcrPeakThresh = 50;
            int zcrWalkThresh = 45;
            int last = winCount - 1;
            int spikeIdx = -1;
            for (int k = Math.Max(3, last - 3); k <= last; k++)
            {
                if (fMaxD[k] >= 0.035f && fPeak[k] >= 0.05f && fZcr[k] >= zcrPeakThresh)
                {
                    spikeIdx = k;
                    break;
                }
            }

            if (spikeIdx >= 0)
            {
                int burstStart = spikeIdx;
                while (burstStart > Math.Max(2, last - 4)
                    && fMaxD[burstStart - 1] >= 0.025f
                    && fZcr[burstStart - 1] >= zcrWalkThresh)
                {
                    burstStart--;
                }

                // Require a 20 ms low-derivative valley before the burst so real continuous
                // trailing sibilants/fricatives are never misclassified as a SIL_PAD click.
                if (burstStart >= 2
                    && fMaxD[burstStart - 1] < 0.025f
                    && fMaxD[burstStart - 2] < 0.025f)
                {
                    int cutSample = (winStartF + burstStart) * f10;
                    wav.Slice(cutSample, endNZ - cutSample + 1).Clear();

                    int fadeLen = Math.Min(Math.Max(1, sampleRate * 10 / 1000), cutSample);
                    int fadeBase = cutSample - fadeLen;
                    for (int k = 0; k < fadeLen; k++)
                    {
                        float gain = 0.5f * (1f + MathF.Cos(MathF.PI * (k + 1) / fadeLen));
                        wav[fadeBase + k] *= gain;
                    }
                    suppressedBurst = true;
                }
            }
        }

        if (!suppressedBurst)
        {
            // Clean tail: 5 ms cosine fade-out right before endNZ eliminates the hard
            // single-sample step (e.g. 131 -> 0) at BlueTTS's 512-sample SIL_PAD wall.
            int fadeLen = Math.Min(Math.Max(1, sampleRate * 5 / 1000), endNZ + 1);
            int fadeBase = endNZ + 1 - fadeLen;
            for (int k = 0; k < fadeLen; k++)
            {
                float gain = 0.5f * (1f + MathF.Cos(MathF.PI * (k + 1) / fadeLen));
                wav[fadeBase + k] *= gain;
            }
        }

        return suppressedBurst;
    }

    /// <summary>
    /// Concatenate rendered BlueTTS sub-chunks with <paramref name="joinSilenceSec"/> of
    /// silence between them. Single-chunk utterances return unchanged. Multi-chunk
    /// utterances trim excessive model-generated silence ONLY on internal seams (down to
    /// <see cref="InnerSeamKeepMs"/> per side) with a 3 ms cosine edge taper on trimmed
    /// edges so internal splits never sound like an unnatural ~1 s stall or step-click.
    /// Outer leading and trailing silence stay untouched for downstream <see cref="EdgeSilence"/>.
    /// </summary>
    internal static float[] JoinRenderedChunks(
        IReadOnlyList<float[]> rendered,
        int sampleRate,
        float joinSilenceSec)
    {
        if (rendered.Count == 0) return [];
        if (rendered.Count == 1) return rendered[0];

        int gapSamples = sampleRate > 0 && float.IsFinite(joinSilenceSec) && joinSilenceSec > 0f
            ? checked((int)(Math.Clamp(joinSilenceSec, 0f, MaxJoinSilenceSec) * sampleRate))
            : 0;
        int fadeSamples = sampleRate > 0 ? Math.Max(1, sampleRate * InnerSeamFadeMs / 1000) : 0;

        var slices = new (float[] Data, int Start, int Length, bool FadeStart, bool FadeEnd)[rendered.Count];
        int totalSamples = 0;
        for (int i = 0; i < rendered.Count; i++)
        {
            float[] wav = rendered[i];
            int keepLead = i == 0 ? -1 : InnerSeamKeepMs;
            int keepTrail = i == rendered.Count - 1 ? -1 : InnerSeamKeepMs;
            var (start, length) = FindFloatSilenceBounds(wav, sampleRate, keepLead, keepTrail);
            bool fadeStart = i > 0 && start > 0 && fadeSamples > 0;
            bool fadeEnd = i < rendered.Count - 1 && (start + length) < wav.Length && fadeSamples > 0;
            slices[i] = (wav, start, length, fadeStart, fadeEnd);
            if (i > 0 && gapSamples > 0)
                totalSamples = checked(totalSamples + gapSamples);
            totalSamples = checked(totalSamples + length);
        }

        if (totalSamples == 0) return [];
        var combined = new float[totalSamples];
        int dst = 0;
        for (int i = 0; i < slices.Length; i++)
        {
            if (i > 0 && gapSamples > 0) dst += gapSamples;
            var (data, start, length, fadeStart, fadeEnd) = slices[i];
            if (length > 0)
            {
                Array.Copy(data, start, combined, dst, length);
                int fLen = Math.Min(fadeSamples, length / 2);
                if (fadeStart && fLen > 0)
                {
                    for (int k = 0; k < fLen; k++)
                    {
                        float gain = 0.5f * (1f - MathF.Cos(MathF.PI * k / fLen));
                        combined[dst + k] *= gain;
                    }
                }
                if (fadeEnd && fLen > 0)
                {
                    int endBase = dst + length - fLen;
                    for (int k = 0; k < fLen; k++)
                    {
                        float gain = 0.5f * (1f + MathF.Cos(MathF.PI * (k + 1) / fLen));
                        combined[endBase + k] *= gain;
                    }
                }
                dst += length;
            }
        }
        return combined;
    }

    private static (int Start, int Length) FindFloatSilenceBounds(
        ReadOnlySpan<float> wav,
        int sampleRate,
        int keepLeadMs,
        int keepTrailMs)
    {
        if (wav.IsEmpty || sampleRate <= 0 || (keepLeadMs < 0 && keepTrailMs < 0))
            return (0, wav.Length);

        int frame = Math.Max(1, sampleRate / 100);
        int frames = wav.Length / frame;
        int lo = 0, hi = frames;
        while (lo < frames && IsQuietFloat(wav.Slice(lo * frame, frame))) lo++;
        if (lo == frames) return (0, wav.Length);
        while (hi > lo && IsQuietFloat(wav.Slice((hi - 1) * frame, frame))) hi--;

        int speechStart = lo * frame;
        int speechEnd = hi == frames ? wav.Length : hi * frame;

        long keepLeadSamples = keepLeadMs < 0 ? 0 : (long)sampleRate * keepLeadMs / 1000;
        long keepTrailSamples = keepTrailMs < 0 ? 0 : (long)sampleRate * keepTrailMs / 1000;
        int start = keepLeadMs < 0 ? 0 : (int)Math.Clamp((long)speechStart - keepLeadSamples, 0L, wav.Length);
        int end = keepTrailMs < 0 ? wav.Length : (int)Math.Clamp((long)speechEnd + keepTrailSamples, 0L, wav.Length);
        return (start, Math.Max(0, end - start));
    }

    private static bool IsQuietFloat(ReadOnlySpan<float> frame)
    {
        if (frame.IsEmpty) return true;
        double sumSq = 0;
        for (int i = 0; i < frame.Length; i++)
        {
            double v = frame[i];
            sumSq += v * v;
        }
        return (sumSq / frame.Length) < InnerSilenceMeanSq;
    }

    /// <summary>Latent frame count for <paramref name="seconds"/> matching <c>blue_onnx.latent_frames_for_duration</c>.</summary>
    public static int LatentFramesForDuration(
        float seconds,
        int sampleRate = BlueTtsAssets.SampleRate,
        int baseChunkSize = BlueTtsAssets.BaseChunkSize,
        int chunkCompressFactor = BlueTtsAssets.ChunkCompressFactor)
    {
        if (!float.IsFinite(seconds) || seconds <= 0f) return 0;
        int frameLen = baseChunkSize * chunkCompressFactor;
        long samples = (long)(seconds * sampleRate);
        return (int)Math.Max(0L, (samples + frameLen - 1) / frameLen);
    }

    public void Dispose()
    {
        _session.Dispose();
        _voiceCache.Clear();
    }

    // -------------------------------------------------------- internal pipeline

    private string PhonemizeSingleSpan(string spanText, string modelLang, string g2pLang, CancellationToken ct)
    {
        string content = BlueTtsIpaText.StripLangTags(spanText).Trim();
        content = BlueTtsIpaText.StripEmoji(content).Trim();
        if (content.Length == 0) return string.Empty;

        bool hasHebrew = BlueTtsIpaText.HasHebrewLetters(content);
        if (hasHebrew || string.Equals(modelLang, "he", StringComparison.OrdinalIgnoreCase))
        {
            if (!hasHebrew) return content;
            if (_hebrewPhonemizer is null)
                throw new InvalidOperationException(
                    "Hebrew BlueTTS requires the optional RenikudPlus Hebrew pack (notmax123/RenikudPlus). " +
                    "Install the BlueTTS Hebrew pack from the Voices tab first.");
            return _hebrewPhonemizer.Phonemize(content, ct);
        }

        string stripped = BlueTtsIpaText.StripBracketTags(content);
        if (!BlueTtsIpaText.HasLetterOrDigit(stripped))
            return stripped;

        return _nonHebrewPhonemizer.Phonemize(stripped, g2pLang);
    }

    private short[] SynthesizeSingleChunkPcm(
        GraphBundle bundle,
        string ipaChunk,
        string modelLang,
        BlueTtsVoiceStyle style,
        int totalStep,
        float speed,
        float cfgScale,
        int? seed,
        RunOptions runOptions,
        CancellationToken cancellationToken)
    {
        using var vocRes = SynthesizeChunkVocoder(
            bundle, ipaChunk, modelLang, style, totalStep, speed, cfgScale, seed,
            runOptions, cancellationToken);
        if (vocRes is null)
            return [];

        var vocTensor = vocRes[0].AsTensor<float>();
        float[]? rented = null;
        try
        {
            ReadOnlySpan<float> src;
            float[]? fallback = null;
            if (vocTensor is DenseTensor<float> denseVoc)
            {
                src = denseVoc.Buffer.Span;
            }
            else
            {
                fallback = vocTensor.ToArray();
                src = fallback;
            }

            int frameLen = _config.FrameLen;
            if (_config.TrimEdges && src.Length > 2 * frameLen)
                src = src.Slice(frameLen, src.Length - 2 * frameLen);

            if (src.IsEmpty)
                return [];

            rented = ArrayPool<float>.Shared.Rent(src.Length);
            Span<float> work = rented.AsSpan(0, src.Length);
            src.CopyTo(work);

            DeclickSilPadTail(work, _config.SampleRate);
            SoftLimitPeakInPlace(work, _config.PeakLimit);
            return AudioBuffer.FloatToPcm16(work);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<float>.Shared.Return(rented);
        }
    }

    private float[] SynthesizeChunk(
        GraphBundle bundle,
        string ipaChunk,
        string modelLang,
        BlueTtsVoiceStyle style,
        int totalStep,
        float speed,
        float cfgScale,
        int? seed,
        RunOptions runOptions,
        CancellationToken cancellationToken)
    {
        using var vocRes = SynthesizeChunkVocoder(
            bundle, ipaChunk, modelLang, style, totalStep, speed, cfgScale, seed,
            runOptions, cancellationToken);
        if (vocRes is null)
            return [];

        var vocTensor = vocRes[0].AsTensor<float>();
        float[] wav;
        int frameLen = _config.FrameLen;
        if (vocTensor is DenseTensor<float> denseVoc)
        {
            ReadOnlySpan<float> span = denseVoc.Buffer.Span;
            if (_config.TrimEdges && span.Length > 2 * frameLen)
                span = span.Slice(frameLen, span.Length - 2 * frameLen);
            wav = span.ToArray();
        }
        else
        {
            wav = vocTensor.ToArray();
            if (_config.TrimEdges && wav.Length > 2 * frameLen)
                wav = wav.AsSpan(frameLen, wav.Length - 2 * frameLen).ToArray();
        }

        DeclickSilPadTail(wav, _config.SampleRate);
        return wav;
    }

    private IDisposableReadOnlyCollection<DisposableNamedOnnxValue>? SynthesizeChunkVocoder(
        GraphBundle bundle,
        string ipaChunk,
        string modelLang,
        BlueTtsVoiceStyle style,
        int totalStep,
        float speed,
        float cfgScale,
        int? seed,
        RunOptions runOptions,
        CancellationToken cancellationToken)
    {
        long[] ids = BlueTtsIpaText.EncodeTagged(
            NormalizePauseColonsForInference(ipaChunk), modelLang, _vocab.CharToId, _vocab.PadId,
            _vocab.OpenTag, _vocab.CloseTag, _vocab.SlashTag);
        if (ids.Length == 0) return null;

        int textLen = ids.Length;
        var textIdsTensor = new DenseTensor<long>(ids, [1, textLen]);
        var textMaskArr = new float[textLen];
        Array.Fill(textMaskArr, 1.0f);
        var textMaskTensor = new DenseTensor<float>(textMaskArr, [1, 1, textLen]);
        var styleDpTensor = new DenseTensor<float>(style.StyleDp, style.StyleDpDims);
        var styleTtlTensor = new DenseTensor<float>(style.StyleTtl, style.StyleTtlDims);

        var textIdsVal = NamedOnnxValue.CreateFromTensor("text_ids", textIdsTensor);
        var textMaskVal = NamedOnnxValue.CreateFromTensor("text_mask", textMaskTensor);
        var styleTtlVal = NamedOnnxValue.CreateFromTensor("style_ttl", styleTtlTensor);

        // 1. Duration predictor
        float rawDuration;
        var dpInputs = new[]
        {
            textIdsVal,
            NamedOnnxValue.CreateFromTensor("style_dp", styleDpTensor),
            textMaskVal,
        };
        using (var dpRes = bundle.DurationPredictor.Run(dpInputs, bundle.DpOutputs, runOptions))
        {
            rawDuration = dpRes[0].AsTensor<float>().GetValue(0);
        }

        float effectiveDivisor = Math.Clamp(speed * style.SpeedScaleFor(modelLang), MinSpeed * MinSpeed, MaxSpeed * MaxSpeed);
        float rawClamped = float.IsFinite(rawDuration) && rawDuration > 0f ? rawDuration : 0f;
        float duration = Math.Min(rawClamped / effectiveDivisor, MaxChunkDurationSec);
        int maxLatentLen = Math.Max(1, LatentFramesForDuration(
            MaxChunkDurationSec, _config.SampleRate, _config.BaseChunkSize, _config.ChunkCompressFactor));
        int latentLen = Math.Clamp(
            LatentFramesForDuration(duration, _config.SampleRate, _config.BaseChunkSize, _config.ChunkCompressFactor),
            1, maxLatentLen);

        cancellationToken.ThrowIfCancellationRequested();

        // 2. Text encoder
        float[] textEmbData;
        int[] textEmbDims;
        var encInputs = new[]
        {
            textIdsVal,
            styleTtlVal,
            textMaskVal,
        };
        using (var encRes = bundle.TextEncoder.Run(encInputs, bundle.EncOutputs, runOptions))
        {
            var t = encRes[0].AsTensor<float>();
            textEmbDims = t.Dimensions.ToArray();
            textEmbData = t is DenseTensor<float> dense ? dense.Buffer.ToArray() : t.ToArray();
        }

        var textEmbTensor = new DenseTensor<float>(textEmbData, textEmbDims);

        // 3. Initial Gaussian noise [1, 144, T] and latent_mask [1, 1, T]
        int latentChannels = _config.LatentChannels;
        float[] xt = SampleStandardNormal(checked(latentChannels * latentLen), seed);
        var latentMaskArr = new float[latentLen];
        Array.Fill(latentMaskArr, 1.0f);
        var latentMaskTensor = new DenseTensor<float>(latentMaskArr, [1, 1, latentLen]);
        var totalStepTensor = new DenseTensor<float>(new float[] { totalStep }, [1]);
        var currentStepBuf = new float[1];
        var currentStepTensor = new DenseTensor<float>(currentStepBuf, [1]);
        var xtTensor = new DenseTensor<float>(xt, [1, latentChannels, latentLen]);

        var vfInputs = bundle.VectorEstimatorAcceptsCfg
            ? new NamedOnnxValue[8]
            : new NamedOnnxValue[7];
        vfInputs[0] = NamedOnnxValue.CreateFromTensor("noisy_latent", xtTensor);
        vfInputs[1] = NamedOnnxValue.CreateFromTensor("text_emb", textEmbTensor);
        vfInputs[2] = styleTtlVal;
        vfInputs[3] = textMaskVal;
        vfInputs[4] = NamedOnnxValue.CreateFromTensor("latent_mask", latentMaskTensor);
        vfInputs[5] = NamedOnnxValue.CreateFromTensor("current_step", currentStepTensor);
        vfInputs[6] = NamedOnnxValue.CreateFromTensor("total_step", totalStepTensor);
        if (bundle.VectorEstimatorAcceptsCfg)
            vfInputs[7] = NamedOnnxValue.CreateFromTensor("cfg_scale", new DenseTensor<float>(new float[] { cfgScale }, [1]));

        // 4. Flow-matching Euler steps (zero managed allocations per step)
        for (int step = 0; step < totalStep; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            currentStepBuf[0] = step;

            using var vfRes = bundle.VectorEstimator.Run(vfInputs, bundle.VfOutputs, runOptions);
            var outTensor = vfRes[0].AsTensor<float>();
            if (outTensor is DenseTensor<float> denseOut)
            {
                denseOut.Buffer.Span.CopyTo(xt);
            }
            else
            {
                var arr = outTensor.ToArray();
                arr.CopyTo(xt, 0);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 5. Vocoder (BlueV3 release vocoder takes normalized [1, 144, T] directly)
        var vocInputs = new[] { NamedOnnxValue.CreateFromTensor("latent", xtTensor) };
        return bundle.Vocoder.Run(vocInputs, bundle.VocOutputs, runOptions);
    }

    private GraphBundle CreateGraphBundle(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_session.IsDisposed)
            throw new ObjectDisposedException(nameof(BlueTtsSynthesizer));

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

        string[] paths =
        [
            Path.Combine(_modelDir, BlueTtsAssets.DurationPredictorFileName),
            Path.Combine(_modelDir, BlueTtsAssets.TextEncoderFileName),
            Path.Combine(_modelDir, BlueTtsAssets.VectorEstimatorFileFor(_precision)),
            Path.Combine(_modelDir, BlueTtsAssets.VocoderFileName),
        ];
        OrtSessionConfig[] configs = [sessionConfig, sessionConfig, sessionConfig, sessionConfig];
        var sessions = new InferenceSession?[4];
        var hits = new bool[4];

        OrtSessionFactory.CreateParallel(paths, configs, sessions, hits, cancellationToken);

        InferenceSession dp = sessions[0]!;
        InferenceSession enc = sessions[1]!;
        InferenceSession vf = sessions[2]!;
        InferenceSession voc = sessions[3]!;
        try
        {
            if (_session.IsDisposed)
                throw new ObjectDisposedException(nameof(BlueTtsSynthesizer));

            var bundle = new GraphBundle
            {
                DurationPredictor = dp,
                TextEncoder = enc,
                VectorEstimator = vf,
                Vocoder = voc,
                DpOutputs = dp.OutputMetadata.Keys.ToArray(),
                EncOutputs = enc.OutputMetadata.Keys.ToArray(),
                VfOutputs = vf.OutputMetadata.Keys.ToArray(),
                VocOutputs = voc.OutputMetadata.Keys.ToArray(),
                VectorEstimatorAcceptsCfg = vf.InputMetadata.ContainsKey("cfg_scale"),
            };
            Volatile.Write(ref _cacheHit, hits[0] && hits[1] && hits[2] && hits[3]);
            return bundle;
        }
        catch
        {
            dp.Dispose();
            enc.Dispose();
            vf.Dispose();
            voc.Dispose();
            throw;
        }
    }

    private BlueTtsVoiceStyle LoadVoiceStyle(string voiceBare)
    {
        string path = StorePath.Under(_voicesDir, voiceBare + ".json")
            ?? throw new ArgumentException($"BlueTTS voice id '{voiceBare}' resolves outside voices directory.");
        var fi = new FileInfo(path);
        if (!fi.Exists)
            throw new FileNotFoundException($"BlueTTS voice style not found: '{voiceBare}' ({path}).", path);

        return _voiceCache.GetOrAdd(
            voiceBare,
            fi.LastWriteTimeUtc.Ticks,
            fi.Length,
            () => LoadVoiceStyleFromDisk(path, voiceBare));
    }

    private static BlueTtsVoiceStyle LoadVoiceStyleFromDisk(string path, string voiceBare)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = doc.RootElement;

        var (ttlData, ttlDims) = ParseStyleTensor(root.GetProperty("style_ttl"), "style_ttl", voiceBare);
        var (dpData, dpDims) = ParseStyleTensor(root.GetProperty("style_dp"), "style_dp", voiceBare);

        string? modelTag = root.TryGetProperty("model", out var mProp) && mProp.ValueKind == JsonValueKind.String
            ? mProp.GetString()
            : null;

        Dictionary<string, float>? speedScale = null;
        if (root.TryGetProperty("speed_scale", out var ssProp) && ssProp.ValueKind == JsonValueKind.Object)
        {
            speedScale = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in ssProp.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetSingle(out float v)
                    && float.IsFinite(v) && v > 0f)
                {
                    speedScale[prop.Name] = v;
                }
            }
        }

        return new BlueTtsVoiceStyle
        {
            StyleTtl = ttlData,
            StyleTtlDims = ttlDims,
            StyleDp = dpData,
            StyleDpDims = dpDims,
            ModelTag = modelTag,
            SpeedScale = speedScale,
        };
    }

    private void ValidateStyleCompatibility(BlueTtsVoiceStyle style, string voiceBare)
    {
        if (!string.IsNullOrWhiteSpace(style.ModelTag) && !string.IsNullOrWhiteSpace(_config.ModelTag)
            && !string.Equals(style.ModelTag, _config.ModelTag, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"BlueTTS voice '{voiceBare}' was exported for model '{style.ModelTag}', " +
                $"but the loaded bundle is '{_config.ModelTag}'.");
        }
    }

    private static (float[] Data, int[] Dims) ParseStyleTensor(JsonElement node, string name, string voice)
    {
        var dimsElem = node.GetProperty("dims");
        var dims = new int[dimsElem.GetArrayLength()];
        long expected = 1;
        for (int i = 0; i < dims.Length; i++)
        {
            dims[i] = dimsElem[i].GetInt32();
            if (dims[i] <= 0)
                throw new InvalidDataException($"BlueTTS voice '{voice}' {name} has non-positive dim {dims[i]}.");
            try
            {
                expected = checked(expected * dims[i]);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"BlueTTS voice '{voice}' {name} dims overflowed.", ex);
            }
            if (expected > MaxStyleTensorElements)
                throw new InvalidDataException($"BlueTTS voice '{voice}' {name} exceeds {MaxStyleTensorElements} float element limit.");
        }

        var data = new List<float>((int)Math.Min(expected, 65536));
        FlattenJsonFloats(node.GetProperty("data"), data);
        if (data.Count != expected)
            throw new InvalidDataException(
                $"BlueTTS voice '{voice}' {name} has {data.Count} floats but dims [{string.Join(", ", dims)}] require {expected}.");

        foreach (float f in data)
            if (!float.IsFinite(f))
                throw new InvalidDataException($"BlueTTS voice '{voice}' {name} contains non-finite values.");

        return (data.ToArray(), dims);
    }

    private static void FlattenJsonFloats(JsonElement elem, List<float> dest)
    {
        if (elem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in elem.EnumerateArray())
                FlattenJsonFloats(item, dest);
        }
        else if (elem.ValueKind == JsonValueKind.Number)
        {
            dest.Add(elem.GetSingle());
        }
        else
        {
            throw new InvalidDataException($"Unexpected JSON token {elem.ValueKind} in BlueTTS style tensor.");
        }
    }

    private static BlueTtsConfig LoadConfig(string ttsJsonPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ttsJsonPath));
        JsonElement root = doc.RootElement;

        int sampleRate = BlueTtsAssets.SampleRate;
        int baseChunk = BlueTtsAssets.BaseChunkSize;
        int compress = BlueTtsAssets.ChunkCompressFactor;
        int ldim = BlueTtsAssets.LatentDim;

        if (root.TryGetProperty("ae", out var ae))
        {
            if (ae.TryGetProperty("sample_rate", out var sr)) sampleRate = sr.GetInt32();
            if (ae.TryGetProperty("base_chunk_size", out var bc)) baseChunk = bc.GetInt32();
        }
        if (root.TryGetProperty("ttl", out var ttl))
        {
            if (ttl.TryGetProperty("chunk_compress_factor", out var cf)) compress = cf.GetInt32();
            if (ttl.TryGetProperty("latent_dim", out var ld)) ldim = ld.GetInt32();
        }

        if (sampleRate < 8000 || sampleRate > 192000 || baseChunk <= 0 || compress <= 0 || ldim <= 0)
            throw new InvalidDataException(
                $"BlueTTS tts.json has invalid model dimensions (sampleRate={sampleRate}, baseChunk={baseChunk}, compress={compress}, latentDim={ldim}).");

        string? modelTag = null;
        int steps = BlueTtsAssets.DefaultSteps;
        float cfg = BlueTtsAssets.DefaultCfgScale;
        float joinSilence = BlueTtsAssets.DefaultJoinSilenceSec;
        bool trimEdges = false;
        int maxTokens = BlueTtsAssets.DefaultMaxChunkTokens;
        float peakLimit = BlueTtsAssets.DefaultPeakLimit;

        if (root.TryGetProperty("blue_release", out var rel) && rel.ValueKind == JsonValueKind.Object)
        {
            if (rel.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                modelTag = m.GetString();
            if (rel.TryGetProperty("inference", out var inf) && inf.ValueKind == JsonValueKind.Object)
            {
                if (inf.TryGetProperty("steps", out var st)) steps = st.GetInt32();
                if (inf.TryGetProperty("cfg_scale", out var cs)) cfg = cs.GetSingle();
                if (inf.TryGetProperty("join_silence_s", out var js)) joinSilence = js.GetSingle();
                if (inf.TryGetProperty("trim_edges", out var te)) trimEdges = te.GetBoolean();
                if (inf.TryGetProperty("max_chunk_tokens", out var mt)) maxTokens = mt.GetInt32();
                if (inf.TryGetProperty("peak_limit", out var pl)) peakLimit = pl.GetSingle();
            }
        }

        return new BlueTtsConfig
        {
            SampleRate = sampleRate,
            BaseChunkSize = baseChunk,
            ChunkCompressFactor = compress,
            LatentDim = ldim,
            ModelTag = modelTag,
            DefaultSteps = steps,
            DefaultCfgScale = cfg,
            JoinSilenceSec = joinSilence,
            TrimEdges = trimEdges,
            MaxChunkTokens = maxTokens,
            PeakLimit = peakLimit,
        };
    }

    private static BlueTtsVocab LoadVocab(string vocabJsonPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(vocabJsonPath));
        JsonElement root = doc.RootElement;

        int padId = root.TryGetProperty("pad_id", out var p) ? p.GetInt32() : 0;
        var charToId = new Dictionary<string, int>(StringComparer.Ordinal);
        if (root.TryGetProperty("char_to_id", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in map.EnumerateObject())
                charToId[prop.Name] = prop.Value.GetInt32();
        }
        else
        {
            throw new InvalidDataException($"BlueTTS vocab.json at '{vocabJsonPath}' has no char_to_id map.");
        }

        string openTag = "<", closeTag = ">", slashTag = "/";
        if (root.TryGetProperty("lang_tag", out var lt) && lt.ValueKind == JsonValueKind.Object)
        {
            if (lt.TryGetProperty("open", out var o) && o.GetString() is string os) openTag = os;
            if (lt.TryGetProperty("close", out var c) && c.GetString() is string cs) closeTag = cs;
            if (lt.TryGetProperty("slash", out var s) && s.GetString() is string ss) slashTag = ss;
        }

        return new BlueTtsVocab
        {
            PadId = padId,
            CharToId = charToId,
            OpenTag = openTag,
            CloseTag = closeTag,
            SlashTag = slashTag,
        };
    }

    private static float[] SampleStandardNormal(int count, int? seed)
    {
        Random rng = seed.HasValue ? new Random(seed.Value) : Random.Shared;
        var arr = new float[count];
        for (int i = 0; i < count; i += 2)
        {
            double u1 = Math.Max(1e-12, 1.0 - rng.NextDouble());
            double u2 = rng.NextDouble();
            double mag = Math.Sqrt(-2.0 * Math.Log(u1));
            double theta = 2.0 * Math.PI * u2;
            arr[i] = (float)(mag * Math.Cos(theta));
            if (i + 1 < count)
                arr[i + 1] = (float)(mag * Math.Sin(theta));
        }
        return arr;
    }
}
