using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Supertonic;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;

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
        int interOpThreads = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentNullException.ThrowIfNull(phonemizer);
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
        _phonemizer = phonemizer;
        _provider = provider;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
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
        var sentences = _phonemizer.Phonemize(_config.EspeakVoice, text);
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

        var (runOptions, registration) = OrtDrainGate.CreateRunOptions(cancellationToken);
        using var _1 = runOptions;
        using var _2 = registration;

        try
        {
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
    /// Peak-normalise, then clip — what upstream does, reproduced rather than
    /// improved on.
    ///
    /// <para><b>Over the whole call, not per sentence.</b> Upstream normalises
    /// each sentence independently, which is audible as level pumping when a
    /// paragraph is read; our chunker usually hands over one sentence at a time,
    /// so for the common case this IS upstream's behaviour, and for the case
    /// where it is not, one gain across the chunk is the better of the two. The
    /// product's own volume trim is applied after this, in
    /// <c>SpeechSession</c>.</para>
    /// </summary>
    private static short[] Normalize(ReadOnlySpan<float> audio)
    {
        if (audio.IsEmpty) return [];

        float peak = 0f;
        for (int i = 0; i < audio.Length; i++)
        {
            float s = audio[i];
            if (!float.IsFinite(s)) continue;
            float abs = Math.Abs(s);
            if (abs > peak) peak = abs;
        }
        float gain = peak < 1e-8f ? 0f : 1f / peak;

        var pcm = new short[audio.Length];
        for (int i = 0; i < pcm.Length; i++)
        {
            float s = audio[i];
            pcm[i] = float.IsFinite(s)
                ? (short)Math.Clamp(s * gain * 32767f, -32767f, 32767f)
                : (short)0;
        }
        return pcm;
    }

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

        SessionOptions NewOptions() => new()
        {
            IntraOpNumThreads = _intraOpThreads,
            InterOpNumThreads = _interOpThreads,
        };

        // CPU: the optimised graph is saved beside the voice's calibration.json
        // and reused while the .onnx is the same file (review item 82). The level
        // was already ORT_ENABLE_ALL (the managed default, read from a fresh
        // SessionOptions), so the saving is the optimisation pass itself.
        // Measured 2026-11-20 on en_US-ryan-medium, 20 threads, 5 to 6 fresh
        // processes each: 502-528 ms before; 554-605 ms on the run that writes
        // the 63 MB graph; 398-419 ms on every run after. Same samples out.
        // A GPU provider keeps the old path: its graph is provider-specific and
        // none of the GPU packs has been measured with a saved one.
        if (!ExecutionProviders.IsGpu(_provider))
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(_modelPath))!;
            _session = OptimizedGraphCache.Load(
                _modelPath, dir, Path.GetFileNameWithoutExtension(_modelPath), NewOptions, out _);
            _outputNames = _session.OutputMetadata.Keys.ToArray();
            return _session;
        }

        using var sessionOptions = NewOptions();
        OrtProviders.Append(sessionOptions, _provider, 0);
        _session = new InferenceSession(_modelPath, sessionOptions);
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
