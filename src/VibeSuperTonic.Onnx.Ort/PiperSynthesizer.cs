using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Piper;
using VibeSuperTonic.Piper;

namespace VibeSuperTonic.Onnx.Ort;

/// <summary>
/// The second <see cref="ISynthesizer"/> — a Piper voice, on the ONNX Runtime
/// this repository already ships, with espeak-ng in front of it.
///
/// <para><b>What P0 and P1 bought.</b> The graph runs here byte-identically to
/// <c>python -m piper</c> (P0) and the ids we feed it are the ids piper feeds it
/// (P1, 327 sentences, 8 languages, 0 divergences). So this class is assembly
/// rather than invention, and the places it could still go wrong are the ones it
/// documents: the id interleave, the absent <c>sid</c> input on a single-speaker
/// voice, and the peak normalisation.</para>
///
/// <para><b>One render is one sentence.</b> espeak-ng returns clauses grouped
/// into sentences and a VITS graph is trained on one sentence at a time, so a
/// chunk containing three sentences is three <c>Run</c> calls with
/// <see cref="SynthesisOptions.SilenceSeconds"/> between them. This is the
/// counterpart of what the Supertonic SDK does internally by length, and it is
/// why <c>SilenceSeconds</c> is on the shared half of the options.</para>
///
/// <para><b>Cheap where Supertonic is expensive.</b> A render is one
/// <c>Run</c> of tens of milliseconds rather than a multi-second diffusion loop,
/// the session is ~140-190 MB rather than ~830 MB, and
/// <see cref="SampleRate"/> is answered from the voice's JSON without loading
/// the model at all. Measured in P2.</para>
///
/// <para><b>Where this file lives, and why.</b> Beside the Supertonic backend
/// because it needs ONNX Runtime and nothing else here does. Everything that
/// does NOT need ORT is deliberately elsewhere — the voice config and the id
/// assembly in Core, the phonemiser in VibeSuperTonic.Piper — so that a Windows
/// host can compile this one file against its own ORT flavour the way
/// <c>Onnx.Ort</c> compiles <c>SupertonicSdk.cs</c> today, rather than copying an
/// engine.</para>
/// </summary>
public sealed class PiperSynthesizer : ISynthesizer
{
    private readonly string _modelPath;
    private readonly PiperVoiceConfig _config;
    private readonly IPhonemizer _phonemizer;
    private readonly string _provider;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly string? _optCacheDir;
    private readonly string? _cacheOwnerTag;
    private readonly long _maxOptCacheBytes;
    private readonly int _emptySentenceIdCount;

    private readonly OrtDrainGate _lifecycle = new();
    private InferenceSession? _session;
    private string[]? _outputNames;

    internal TimeSpan DrainTimeout
    {
        get => _lifecycle.DrainTimeout;
        set => _lifecycle.DrainTimeout = value;
    }
    internal Action? BeforeCallForTest { get; set; }
    internal int NativeDisposals => _lifecycle.NativeDisposals;

    /// <param name="modelPath">The voice's <c>.onnx</c>. Its config is <c>.onnx.json</c> beside it.</param>
    /// <param name="phonemizer">
    /// Owned by the caller, not by this class. One espeak-ng is initialised per
    /// process and it survives an engine switch — see
    /// <c>EspeakPhonemizer.Dispose</c> — so a synthesizer that disposed it would
    /// break the next one built.
    /// </param>
    public PiperSynthesizer(
        string modelPath,
        IPhonemizer phonemizer,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        string? cacheOwnerTag = null,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes)
        : this(
            modelPath,
            _ => phonemizer ?? throw new ArgumentNullException(nameof(phonemizer)),
            provider,
            intraOpThreads,
            interOpThreads,
            optCacheDir,
            cacheOwnerTag,
            maxOptCacheBytes)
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
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentNullException.ThrowIfNull(phonemizerFactory);
        if (!ExecutionProviders.IsKnown(provider))
            throw new ArgumentException(
                $"unknown execution provider '{provider}'; expected " +
                $"'{ExecutionProviders.Cpu}', '{ExecutionProviders.Cuda}', '{ExecutionProviders.OpenVino}' or '{ExecutionProviders.WebGpu}'", nameof(provider));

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
        if (_config.IsPhonikud && resolvedPhonemizer is EspeakPhonemizer)
            throw new InvalidOperationException(
                $"Piper voice '{Path.GetFileNameWithoutExtension(modelPath)}' uses phoneme_type 'phonikud' " +
                "and must not be phonemized with espeak-ng.");
        if (!_config.IsPhonikud && resolvedPhonemizer is PhonikudPhonemizer)
            throw new InvalidOperationException(
                $"Piper voice '{Path.GetFileNameWithoutExtension(modelPath)}' uses phoneme_type '{_config.PhonemeType}' " +
                "and must not be phonemized with Phonikud.");

        _phonemizer = resolvedPhonemizer;
        _provider = provider;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = optCacheDir;
        _cacheOwnerTag = cacheOwnerTag;
        _maxOptCacheBytes = maxOptCacheBytes;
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
        var sentences = _phonemizer is PhonikudPhonemizer phonikud
            ? phonikud.Phonemize(phonemizerVoice, text, cancellationToken)
            : _phonemizer.Phonemize(phonemizerVoice, text);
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

        var (session, outputNames) = _lifecycle.AcquireForCall(this, () =>
        {
            var s = EnsureLoadedLocked();
            return (s, _outputNames!);
        });

        try
        {
            var (runOptions, registration) = OrtDrainGate.CreateRunOptions(cancellationToken);
            using var _1 = runOptions;
            using var _2 = registration;

            BeforeCallForTest?.Invoke();

            // Common single-sentence fast path: normalize directly from the
            // ORT output tensor buffer without an intermediate List<float>.
            if (sentenceIds.Count == 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var results = RunOneRaw(session, outputNames, sentenceIds[0], opts, runOptions);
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
                using var results = RunOneRaw(session, outputNames, ids, opts, runOptions);
                AppendResult(audio, results);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Normalize(CollectionsMarshal.AsSpan(audio));
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            // Same translation OrtSynthesizer documents: ORT reports a terminated
            // Run as a generic failure, and letting that escape would make every
            // stop look like an engine fault in the daemon's log.
            throw new OperationCanceledException(
                "Synthesis cancelled: ONNX Run terminated.", cancellationToken);
        }
        finally
        {
            _lifecycle.ReleaseAfterCall();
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

    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lifecycle.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_lifecycle.IsDisposedLocked, this);
                EnsureLoadedLocked();
            }
        }, cancellationToken);

    /// <summary>Caller holds <c>_lifecycle.SyncRoot</c>.</summary>
    private InferenceSession EnsureLoadedLocked()
    {
        if (_session is not null) return _session;

        string cacheDir = !string.IsNullOrWhiteSpace(_optCacheDir)
            ? _optCacheDir
            : Path.GetDirectoryName(Path.GetFullPath(_modelPath))!;

        var sessionConfig = new OrtSessionConfig(
            Provider: _provider,
            DeviceId: 0,
            IntraOpThreads: _intraOpThreads,
            InterOpThreads: _interOpThreads,
            EnableOptCache: true,
            OptCacheDir: cacheDir,
            CacheOwnerTag: _cacheOwnerTag,
            MaxOptCacheBytes: _maxOptCacheBytes);

        _session = OrtSessionFactory.Create(_modelPath, sessionConfig, out _);
        _outputNames = _session.OutputMetadata.Keys.ToArray();
        return _session;
    }

    /// <summary>
    /// Closes the door, then waits for renders already through it — the same
    /// shape as <see cref="OrtSynthesizer.Dispose"/> and for the same reason:
    /// disposing a session a <c>Run</c> is still executing on reclaims native
    /// handles underneath it, which is an access violation rather than an
    /// exception and takes the daemon with it.
    /// </summary>
    public void Dispose() =>
        // The phonemiser is NOT disposed: it is the caller's, one per process,
        // and it outlives every engine switch.
        _lifecycle.Dispose(_ =>
        {
            InferenceSession? session = _session;
            _session = null;
            _outputNames = null;
            return session is null ? null : session.Dispose;
        });
}
