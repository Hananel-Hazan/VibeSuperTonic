using Microsoft.ML.OnnxRuntime;
using Supertonic;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared;

namespace VibeSuperTonic.Onnx.Ort;

/// <summary>
/// <see cref="ISynthesizer"/> over one ONNX Runtime execution provider, chosen
/// when the instance is built.
///
/// Deliberately a fraction of the size of the Windows adapter, and that is the
/// point. That class is ~600 lines, most of it DirectML device-loss recovery:
/// TDR detection, a process-local latch that disables the GPU after repeated
/// losses, a reset channel from the launcher, and a CPU-retry path. None of it
/// has any meaning here, and dragging it across was exactly what R-12 warned
/// about. What is left when you remove it is this: load a session, render,
/// cancel.
///
/// <para><b>One instance, one provider, for the life of the instance.</b> ORT
/// binds the provider when the session is created, so switching means building
/// another of these and dropping the first — a rebuild of about a second, which
/// is precisely why Phase 8b's battery rule switches BETWEEN utterances and
/// never inside one.</para>
///
/// <para>The session is shared across voices because it is the expensive part
/// (~380 MB, 0.43 s warm on the development box); only the small per-voice Style
/// differs.</para>
/// </summary>
public sealed class OrtSynthesizer : ISynthesizer
{
    private readonly string _onnxDir;
    private readonly string _voiceStylesDir;
    private readonly string _provider;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly string _optCacheDir;
    private readonly long _maxOptCacheBytes;

    private readonly OrtDrainGate _lifecycle = new();
    private readonly Dictionary<string, Style> _styles = new(StringComparer.OrdinalIgnoreCase);
    private TextToSpeech? _tts;
    private int _sampleRate;

    internal TimeSpan DrainTimeout
    {
        get => _lifecycle.DrainTimeout;
        set => _lifecycle.DrainTimeout = value;
    }
    internal Action? BeforeCallForTest { get; set; }
    internal int NativeDisposals => _lifecycle.NativeDisposals;

    /// <param name="modelsRoot">Directory containing <c>onnx/</c> and <c>voice_styles/</c>.</param>
    /// <param name="provider">
    /// <see cref="ExecutionProviders.Cpu"/> or <see cref="ExecutionProviders.Cuda"/>.
    /// Anything else is refused here rather than at session build, because "the
    /// provider name in settings.json was a typo" and "this machine has no GPU"
    /// deserve different sentences.
    /// </param>
    /// <param name="intraOpThreads">
    /// 0 means "let ORT decide". Phase 0 measured every manual setting on Linux at
    /// roughly 2x worse than auto — and then Phase 8a measured the curve properly
    /// and found 4 beating auto on the development box, which is why the daemon
    /// passes a benchmarked number rather than 0. Still applies on the CUDA path:
    /// ORT leaves shape-related and unassigned nodes on the CPU, and the spike
    /// counted 46 to 80 Memcpy nodes added per graph.
    /// </param>
    public OrtSynthesizer(
        string modelsRoot,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (!ExecutionProviders.IsKnown(provider))
            throw new ArgumentException(
                $"unknown execution provider '{provider}'; expected " +
                $"'{ExecutionProviders.Cpu}', '{ExecutionProviders.Cuda}', '{ExecutionProviders.OpenVino}' or '{ExecutionProviders.WebGpu}'", nameof(provider));

        _onnxDir = Path.Combine(modelsRoot, "onnx");
        _voiceStylesDir = Path.Combine(modelsRoot, "voice_styles");
        _provider = provider;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = string.IsNullOrWhiteSpace(optCacheDir)
            ? OptCacheManager.CacheDirectoryFor(modelsRoot)
            : optCacheDir;
        _maxOptCacheBytes = maxOptCacheBytes;
    }

    /// <summary>Which provider this instance renders on.</summary>
    public string Provider => _provider;

    /// <summary>
    /// Whether the CUDA provider can be initialised on this machine — null when
    /// it can, and the reason it cannot otherwise.
    ///
    /// <para><b>Asked by appending the provider to a throwaway
    /// <c>SessionOptions</c>, not by looking for files or running
    /// <c>nvidia-smi</c>.</b> Every failure mode this has to detect lives inside
    /// that call: the 330 MB provider library absent (the default install), its
    /// CUDA and cuDNN dependencies unreachable, a driver too old, no device.
    /// Checking for the file only answers the first, and answering three of four
    /// questions confidently is how a machine ends up reporting "GPU available"
    /// and then falling back on every utterance.</para>
    ///
    /// <para>Costs a library load — tens of milliseconds with the pack absent,
    /// under a second with it present — and no CUDA context, which is created
    /// with the session. Call it once at startup and remember the answer: a GPU
    /// does not appear halfway through a login session.</para>
    /// </summary>
    public static string? ProbeCuda() => OrtProviders.Probe(ExecutionProviders.Cuda);

    /// <summary>
    /// The same question for any GPU provider — see <see cref="OrtProviders.Probe"/>.
    /// </summary>
    public static string? ProbeGpu(string provider) => OrtProviders.Probe(provider);

    public int SampleRate
    {
        get
        {
            ObjectDisposedException.ThrowIf(_lifecycle.IsDisposed, this);

            // Fast path: once read from tts.json (or loaded into _tts), answer
            // without contending on _lifecycle.SyncRoot during multi-second PreloadAsync.
            int cached = Volatile.Read(ref _sampleRate);
            if (cached > 0) return cached;

            if (!Directory.Exists(_onnxDir))
                throw new DirectoryNotFoundException(
                    $"ONNX model directory not found: {_onnxDir}. Models download on first run.");

            int rate = Helper.LoadCfgs(_onnxDir).AE.SampleRate;
            Volatile.Write(ref _sampleRate, rate);
            return rate;
        }
    }

    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Require<SupertonicOptions>("Supertonic");
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) return [];

        var (tts, style) = _lifecycle.AcquireForCall(this, () =>
            (EnsureLoadedLocked(), EnsureStyleLoadedLocked(opts.VoiceId)));

        try
        {
            var (runOptions, registration) = OrtDrainGate.CreateRunOptions(cancellationToken);
            using var _1 = runOptions;
            using var _2 = registration;

            BeforeCallForTest?.Invoke();
            var (wav, _) = tts.Call(
                text, opts.Language, style,
                opts.TotalStep, opts.Speed, opts.SilenceSeconds,
                cancellationToken, runOptions);

            cancellationToken.ThrowIfCancellationRequested();
            return AudioBuffer.FloatToPcm16(wav);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Synthesis cancelled: ONNX Run terminated.", cancellationToken);
        }
        finally
        {
            _lifecycle.ReleaseAfterCall();
        }
    }

    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureLoaded();
        }, cancellationToken);

    private TextToSpeech EnsureLoaded()
    {
        lock (_lifecycle.SyncRoot)
        {
            ObjectDisposedException.ThrowIf(_lifecycle.IsDisposedLocked, this);
            return EnsureLoadedLocked();
        }
    }

    /// <summary>
    /// Caller holds <c>_gate</c>. Model load happens under the lock — it is
    /// seconds cold, but doing it outside would let two callers each build a
    /// ~380 MB session set, and it is exactly the window Dispose must not slip
    /// into.
    /// </summary>
    private TextToSpeech EnsureLoadedLocked()
    {
        if (_tts is not null) return _tts;

        if (!Directory.Exists(_onnxDir))
            throw new DirectoryNotFoundException(
                $"ONNX model directory not found: {_onnxDir}. Models download on first run.");

        // gpuActive is discarded: whether CUDA was actually appended is a
        // question the daemon answers with its own probe, and a failure here
        // throws rather than quietly landing on the CPU.
        //
        // useGpu is the SDK's one provider switch, and on this build it means
        // CUDA — see the #else branch in SupertonicSdk.LoadTextToSpeech. It also
        // bypasses the optimised-graph cache, which is correct and not incidental:
        // those graphs are optimised for the CPU provider and mean nothing to a
        // GPU one.
        //
        // A CUDA failure throws out of here rather than falling back silently. The
        // daemon catches it, rebuilds on the CPU provider and logs the reason,
        // because only the daemon has somewhere to say it.
        _tts = Helper.LoadTextToSpeech(
            _onnxDir, out _, useGpu: ExecutionProviders.IsGpu(_provider),
            intraOpThreads: _intraOpThreads, interOpThreads: _interOpThreads,
            appendGpuProvider: (options, device) => OrtProviders.Append(options, _provider, device),
            optCacheDir: _optCacheDir,
            loadCpuSession: (src, dir, stem, newOpts) =>
                OptCacheManager.Load(src, dir, stem, newOpts, out _, ownerTag: "supertonic", maxCacheBytes: _maxOptCacheBytes));
        Volatile.Write(ref _sampleRate, _tts.SampleRate);
        return _tts;
    }

    /// <summary>Evict one cached voice style so a removed or replaced style JSON is never reused from memory.</summary>
    public bool DropStyle(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        lock (_lifecycle.SyncRoot)
        {
            if (_lifecycle.IsDisposedLocked) return false;
            return _styles.Remove(voiceId.Trim());
        }
    }

    /// <summary>Caller holds <c>_gate</c>.</summary>
    private Style EnsureStyleLoadedLocked(string voiceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        if (_styles.TryGetValue(voiceId, out var cached)) return cached;

        string path = Path.Combine(_voiceStylesDir, voiceId + ".json");
        if (!File.Exists(path))
            throw new FileNotFoundException($"Voice style not found for '{voiceId}'", path);

        var style = Helper.LoadVoiceStyle([path]);
        _styles[voiceId] = style;
        return style;
    }

    /// <summary>
    /// Closes the door, then waits for renders already through it before
    /// releasing the native sessions.
    ///
    /// Disposing an <c>InferenceSession</c> that a <c>Run</c> is still executing
    /// on reclaims native handles underneath it, which surfaces as an access
    /// violation rather than an exception — unrecoverable, and it takes the
    /// daemon down with it. This is not hypothetical for Phase 3: releasing the
    /// session on an idle timeout is an open decision in the port plan, and stop
    /// is the most-travelled path in the product.
    ///
    /// Cancel your renders before disposing and this returns immediately. The
    /// wait is the backstop, not the mechanism.
    /// </summary>
    public void Dispose() =>
        _lifecycle.Dispose(drained =>
        {
            TextToSpeech? tts = _tts;
            _tts = null;
            if (drained) _styles.Clear();
            return tts is null ? null : tts.Dispose;
        });
}
