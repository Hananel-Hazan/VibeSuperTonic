using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Onnx.Shared;

namespace VibeSuperTonic.Onnx.Shared.Piper;

/// <summary>
/// The second <see cref="ISynthesizer"/> — a Piper / Phonikud-Piper VITS voice on
/// ONNX Runtime, compiled into both Linux (<c>VibeSuperTonic.Onnx.Ort</c>) and
/// Windows (<c>VibeSuperTonic.Engine</c> under <c>#if ORT_DIRECTML</c>) with zero
/// reference to <c>VibeSuperTonic.Piper</c>.
///
/// <para><b>One render is one sentence.</b> Phonemizers return clauses grouped
/// into sentences and a VITS graph is trained on one sentence at a time, so a
/// chunk containing three sentences is three <c>Run</c> calls with
/// <see cref="SynthesisOptions.SilenceSeconds"/> between them.</para>
///
/// <para><b>Shared across platforms.</b> On Linux, this drives both espeak-ng
/// Piper voices and pure-C# Phonikud Hebrew voices. On Windows (100% MIT + Apache-2.0
/// ZIP with zero GPL/espeak-ng), it drives pure-C# Phonikud Hebrew voices with
/// DirectML / CPU support and bounded <c>models/.optcache/</c>.</para>
/// </summary>
public sealed class PiperSynthesizer : ISynthesizer
{
    private sealed class LoadedSession(InferenceSession session, string[] outputNames) : IDisposable
    {
        public InferenceSession Session { get; } = session;
        public string[] OutputNames { get; } = outputNames;
        public void Dispose() => Session.Dispose();
    }

    private readonly string _modelPath;
    private readonly PiperVoiceConfig _config;
    private readonly IPhonemizer _phonemizer;
    private readonly string _provider;
    private readonly int _deviceId;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly string? _optCacheDir;
    private readonly string? _cacheOwnerTag;
    private readonly long _maxOptCacheBytes;
    private readonly int _emptySentenceIdCount;

    private readonly UnloadableOnnxSession<LoadedSession> _session;

    public bool IsLoaded => _session.IsLoaded;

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

    /// <param name="modelPath">The voice's <c>.onnx</c>. Its config is <c>.onnx.json</c> beside it.</param>
    /// <param name="phonemizer">
    /// Owned by the caller, not by this class. One phonemizer is initialised per
    /// process and outlives an engine switch.
    /// </param>
    public PiperSynthesizer(
        string modelPath,
        IPhonemizer phonemizer,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        string? cacheOwnerTag = null,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        int deviceId = 0)
        : this(
            modelPath,
            _ => phonemizer ?? throw new ArgumentNullException(nameof(phonemizer)),
            provider,
            intraOpThreads,
            interOpThreads,
            optCacheDir,
            cacheOwnerTag,
            maxOptCacheBytes,
            deviceId)
    {
    }

    /// <summary>
    /// Config-driven overload that picks the phonemizer from the loaded
    /// <see cref="PiperVoiceConfig"/> (e.g. <see cref="PhonikudPhonemizer"/> for
    /// <c>phoneme_type: "phonikud"</c> without ever touching <c>espeak-ng</c>).
    /// </summary>
    public PiperSynthesizer(
        string modelPath,
        Func<PiperVoiceConfig, IPhonemizer> phonemizerFactory,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        string? cacheOwnerTag = null,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        int deviceId = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentNullException.ThrowIfNull(phonemizerFactory);
        if (!OrtProviders.IsSupported(provider))
            throw new ArgumentException(
                $"unknown or unsupported execution provider '{provider}'", nameof(provider));

        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"Piper voice model not found: {modelPath}", modelPath);

        _modelPath = modelPath;
        // Loaded eagerly, and it is the whole reason SampleRate is free: the
        // sink has to be re-tuned before the first render, so an engine that
        // could only answer its rate by loading 63 MB of weights would put a
        // model load inside the press-to-speech budget.
        _config = PiperVoiceConfig.Load(modelPath + ".json");
        _emptySentenceIdCount = PiperPhonemes.ToIds(Array.Empty<string>(), _config.PhonemeIdMap).Length;

        var resolvedPhonemizer = phonemizerFactory(_config)
            ?? throw new InvalidOperationException($"Phonemizer factory returned null for Piper voice '{modelPath}'.");
        if (!string.Equals(resolvedPhonemizer.PhonemeType, _config.PhonemeType, StringComparison.OrdinalIgnoreCase))
        {
            if (_config.IsPhonikud)
                throw new InvalidOperationException(
                    $"Piper voice '{Path.GetFileNameWithoutExtension(modelPath)}' uses phoneme_type 'phonikud' " +
                    "and must not be phonemized with espeak-ng.");
            throw new InvalidOperationException(
                $"Piper voice '{Path.GetFileNameWithoutExtension(modelPath)}' uses phoneme_type '{_config.PhonemeType}' " +
                $"and must not be phonemized with '{resolvedPhonemizer.PhonemeType}'.");
        }

        _phonemizer = resolvedPhonemizer;
        _provider = provider;
        _deviceId = deviceId;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = optCacheDir;
        _cacheOwnerTag = cacheOwnerTag;
        _maxOptCacheBytes = maxOptCacheBytes;
        _session = new UnloadableOnnxSession<LoadedSession>(this, CreateSession);
    }

    /// <summary>Which provider this instance renders on.</summary>
    public string Provider => _provider;

    /// <summary>The voice, for anything that wants its defaults or its tier.</summary>
    public PiperVoiceConfig Voice => _config;

    /// <inheritdoc/>
    /// <remarks>From the voice's JSON — 22050 or 16000, and never resampled.</remarks>
    public int SampleRate => _config.SampleRate;

    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Require<PiperOptions>("Piper");
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) return [];

        // Phonemised before the session is touched: it is the cheap half, it can
        // legitimately produce nothing (punctuation-only text), and there is no
        // reason to build a 140 MB session to render silence.
        string phonemizerVoice = _config.IsPhonikud
            ? (string.IsNullOrWhiteSpace(_config.LanguageCode) ? "he" : _config.LanguageCode)
            : _config.EspeakVoice;
        var sentences = _phonemizer.Phonemize(phonemizerVoice, text, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (sentences.Count == 0) return [];

        // Convert to phoneme IDs before acquiring the session so clauses that
        // map only to BOS+PAD+EOS (pure whitespace or unmapped symbols) never
        // load a 140 MB model just to return empty audio.
        var sentenceIds = new List<long[]>(sentences.Count);
        foreach (var sentence in sentences)
        {
            long[] ids = PiperPhonemes.ToIds(sentence, _config.PhonemeIdMap);
            if (ids.Length > _emptySentenceIdCount)
                sentenceIds.Add(ids);
        }
        if (sentenceIds.Count == 0) return [];

        try
        {
            return _session.RunWithSession((loaded, runOptions) =>
            {
                // Common single-sentence fast path: normalize directly from the
                // ORT output tensor buffer without an intermediate List<float>.
                if (sentenceIds.Count == 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var results = RunOneRaw(loaded.Session, loaded.OutputNames, sentenceIds[0], opts, runOptions);
                    cancellationToken.ThrowIfCancellationRequested();
                    return NormalizeResult(results);
                }

                int silenceSamples = (int)Math.Clamp(opts.SilenceSeconds * _config.SampleRate, 0, int.MaxValue);
                float[]? silence = silenceSamples > 0 ? new float[silenceSamples] : null;
                var audio = new List<float>();

                foreach (var ids in sentenceIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (audio.Count > 0 && silence is not null) audio.AddRange(silence);
                    using var results = RunOneRaw(loaded.Session, loaded.OutputNames, ids, opts, runOptions);
                    AppendResult(audio, results);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return Normalize(CollectionsMarshal.AsSpan(audio));
            }, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            // Same translation SupertonicSynthesizer documents: ORT reports a terminated
            // Run as a generic failure, and letting that escape would make every
            // stop look like an engine fault in the daemon's log.
            throw new OperationCanceledException(
                "Synthesis cancelled: ONNX Run terminated.", cancellationToken);
        }
    }

    private IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunOneRaw(
        InferenceSession session, string[] outputNames, long[] ids, PiperOptions opts, RunOptions runOptions)
    {
        var inputs = new List<NamedOnnxValue>(_config.NumSpeakers > 1 ? 4 : 3)
        {
            NamedOnnxValue.CreateFromTensor("input",
                new DenseTensor<long>(ids, [1, ids.Length])),
            NamedOnnxValue.CreateFromTensor("input_lengths",
                new DenseTensor<long>(new long[] { ids.Length }, [1])),
            // ORDER IS THE CONTRACT: noise, length, noise_w. The graph takes one
            // unnamed float[3] and mixing them up produces speech that is merely
            // wrong rather than a failure.
            NamedOnnxValue.CreateFromTensor("scales",
                new DenseTensor<float>(new[] { opts.NoiseScale, opts.LengthScale, opts.NoiseW }, [3])),
        };

        // The fourth input exists only on a multi-speaker voice. Sending it to a
        // single-speaker graph is an error, not a no-op.
        if (_config.NumSpeakers > 1)
            inputs.Add(NamedOnnxValue.CreateFromTensor("sid",
                new DenseTensor<long>(new long[] { Math.Clamp(opts.SpeakerId, 0, _config.NumSpeakers - 1) }, [1])));

        return session.Run(inputs, outputNames, runOptions);
    }

    private static short[] NormalizeResult(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
    {
        var first = results.First();
        if (first.AsTensor<float>() is DenseTensor<float> dense)
            return Normalize(dense.Buffer.Span);
        return Normalize(first.AsEnumerable<float>().ToArray());
    }

    private static void AppendResult(List<float> destination, IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
    {
        var first = results.First();
        if (first.AsTensor<float>() is DenseTensor<float> dense)
            destination.AddRange(dense.Buffer.Span);
        else
            destination.AddRange(first.AsEnumerable<float>());
    }

    /// <summary>
    /// Peak-normalise, then clip — SIMD-vectorised via <see cref="AudioBuffer.NormalizeFloatToPcm16"/>.
    /// </summary>
    internal static short[] Normalize(ReadOnlySpan<float> audio) =>
        AudioBuffer.NormalizeFloatToPcm16(audio);

    public Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = OrtEnv.Instance();
        return Task.WhenAll(
            _session.PreloadAsync(cancellationToken),
            _phonemizer.PreloadAsync(cancellationToken));
    }

    public bool TryUnloadWhenIdle(Func<bool>? canUnload = null) =>
        _session.TryUnloadWhenIdle(canUnload);

    private LoadedSession CreateSession(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string cacheDir = !string.IsNullOrWhiteSpace(_optCacheDir)
            ? _optCacheDir
            : Path.GetDirectoryName(Path.GetFullPath(_modelPath))!;

        var sessionConfig = new OrtSessionConfig(
            Provider: _provider,
            DeviceId: _deviceId,
            IntraOpThreads: _intraOpThreads,
            InterOpThreads: _interOpThreads,
            EnableOptCache: true,
            OptCacheDir: cacheDir,
            CacheOwnerTag: _cacheOwnerTag,
            MaxOptCacheBytes: _maxOptCacheBytes);

        var session = OrtSessionFactory.Create(_modelPath, sessionConfig, out _);
        return new LoadedSession(session, session.OutputMetadata.Keys.ToArray());
    }

    /// <summary>
    /// Closes the door, then waits for renders already through it — reclaiming
    /// native handles while a <c>Run</c> is executing would be an access violation.
    /// </summary>
    public void Dispose() =>
        // The phonemiser is NOT disposed: it is the caller's, one per process,
        // and it outlives every engine switch.
        _session.Dispose();
}
