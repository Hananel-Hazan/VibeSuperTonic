using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Onnx.Shared.Phonon;

/// <summary>
/// Resolved on-disk asset paths for constructing a <see cref="PhononSynthesizer"/>.
/// </summary>
public sealed record PhononModelPaths(
    string LmModelPath,
    string MimiDecoderPath,
    string TokenizerPath,
    string VoicesDirectory,
    string Precision = EngineCapabilities.PrecisionInt8,
    string? OptCacheDir = null);

/// <summary>
/// Streaming neural English TTS synthesizer for Phonon 31M
/// (<c>onnx-community/phonon-31m-en-ONNX</c>, Apache 2.0, 24 kHz).
///
/// <para><b>Shared across Linux and Windows:</b> lives in
/// <c>VibeSuperTonic.Onnx.Shared</c> so both Linux (<c>VibeSuperTonic.Onnx.Ort</c>)
/// and Windows (<c>VibeSuperTonic.Engine</c> under <c>#if ORT_DIRECTML</c>) compile
/// the exact same implementation with zero reference to <c>VibeSuperTonic.Piper</c>.</para>
///
/// <para><b>Three production optimizations:</b></para>
/// <list type="number">
///   <item><b>Pre-allocated ping-pong zero-copy <see cref="PhononKvSlab"/>:</b>
///   binds both <c>past_key_values</c> and <c>present</c> directly to pinned buffers via
///   <see cref="OrtValue.CreateTensorValueFromMemory{T}(OrtMemoryInfo, Memory{T}, long[])"/>,
///   eliminating per-step managed allocations with deterministic cleanup on cancel/error.</item>
///   <item><b>Cached 125-frame voice-prompt KV prefix (<see cref="PhononVoicePrefixCache"/>):</b>
///   reuses the invariant causal KV prefix of each voice across utterances with automatic
///   fallback to full prefill on any positional/shape/file mismatch.</item>
///   <item><b>2-stage overlapped Mimi decoding pipeline:</b>
///   decodes block <c>k</c> via <c>mimi_decoder.onnx</c> concurrently while the LM computes
///   block <c>k+1</c>, using a 32-frame causal sliding context window (&gt;98 dB SNR vs batch,
///   &lt;= 1 LSB seam continuity) and yielding ~640 ms 24 kHz blocks incrementally.</item>
/// </list>
/// </summary>
public sealed class PhononSynthesizer : IStreamingSynthesizer
{
    private readonly record struct MimiWorkItem(
        float[] WindowLatents,
        int WindowFrames,
        int EmitOffsetFrames,
        int EmitFrames,
        bool IsFinal);

    private readonly record struct CachedVoiceFile(
        string FullPath,
        long Length,
        long LastWriteTicks,
        PhononVoicePrompt Prompt);

    private const int MaxCachedVoices = 32;

    private sealed class LoadedSessions : IDisposable
    {
        public required InferenceSession LmSession { get; init; }
        public required InferenceSession MimiSession { get; init; }
        public required UnigramTokenizer Tokenizer { get; init; }
        public required string[] LmInputNames { get; init; }
        public required string[] LmOutputNames { get; init; }
        public required string[] MimiInputNames { get; init; }
        public required string[] MimiOutputNames { get; init; }
        public required int NumLayers { get; init; }
        public required int NumHeads { get; init; }
        public required int HeadDim { get; init; }
        public required int BlockFrames { get; init; }
        public required int LatentDim { get; init; }
        public required int VoiceDim { get; init; }
        public required string ModelFingerprint { get; init; }

        public void Dispose()
        {
            try { LmSession.Dispose(); } catch { }
            try { MimiSession.Dispose(); } catch { }
        }
    }

    private sealed class MimiDecodeScratch
    {
        public readonly long[] LatentsShape = [1L, 0L, 0L];
        public readonly long[] NumFramesBuf = new long[1];
        public readonly long[] NumFramesShape = [1L];
        public readonly OrtValue[] Inputs = new OrtValue[2];
    }

    private readonly PhononModelPaths _paths;
    private readonly string _provider;
    private readonly int _deviceId;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly long _maxOptCacheBytes;
    private readonly Func<string, string?> _voicePathResolver;
    private readonly bool _expandNumbers;
    private readonly int _mimiContextFrames;

    private readonly UnloadableOnnxSession<LoadedSessions> _session;
    private readonly PhononVoicePrefixCache _prefixCache;
    private readonly VoiceCache<CachedVoiceFile> _voiceCache =
        new(MaxCachedVoices, StringComparer.OrdinalIgnoreCase);

    private PhononKvSlab? _pooledSlab;
    private MimiDecodeScratch? _pooledMimiScratch;
    private int _activeMimiOrtValues;
    private int _overlapDecodesObserved;

    /// <summary>True when the Phonon LM + Mimi sessions are currently loaded.</summary>
    public bool IsLoaded => _session.IsLoaded;

    /// <summary>Toggle cached 125-frame voice-prompt KV prefix reuse (default true).</summary>
    public bool EnableVoicePrefixCache { get; set; } = true;

    /// <summary>Which execution provider this synthesizer runs on.</summary>
    public string Provider => _provider;

    /// <summary>Model precision (<c>"int8"</c> or <c>"fp32"</c>).</summary>
    public string Precision => _paths.Precision;

    /// <inheritdoc/>
    public int SampleRate => PhononConstants.SampleRate;

    /// <summary>Number of hits on the cached 125-frame voice-prompt KV prefix.</summary>
    public int VoicePrefixCacheHits => _prefixCache.Hits;

    /// <summary>Number of automatic fallbacks to full prefill due to cached prefix mismatch.</summary>
    public int VoicePrefixCacheFallbacks => _prefixCache.Fallbacks;

    /// <summary>Count of live OrtValue wrappers across pooled slab and Mimi decoder (must be 0 when idle).</summary>
    public int ActiveOrtValueCount =>
        (_pooledSlab?.ActiveOrtValueCount ?? 0) + Volatile.Read(ref _activeMimiOrtValues);

    /// <summary>Total blocks decoded concurrently in the 2-stage overlapped pipeline.</summary>
    public int OverlapDecodesObserved => Volatile.Read(ref _overlapDecodesObserved);

    internal TimeSpan DrainTimeout
    {
        get => _session.DrainTimeout;
        set => _session.DrainTimeout = value;
    }

    internal int NativeDisposals => _session.NativeDisposals;

    internal bool HasPooledSlabForTest => Volatile.Read(ref _pooledSlab) is not null;
    internal bool HasPooledMimiScratchForTest => Volatile.Read(ref _pooledMimiScratch) is not null;

    /// <summary>Optional test hook invoked before each LM block step (stepIndex, cancellationToken).</summary>
    internal Action<int, CancellationToken>? BeforeLmStepForTest { get; set; }

    /// <summary>Optional test hook invoked before each Mimi decode call (blockIndex, cancellationToken).</summary>
    internal Action<int, CancellationToken>? BeforeMimiDecodeForTest { get; set; }

    /// <summary>Optional test hook to inject a corrupt/mismatched cached prefix to prove automatic fallback.</summary>
    internal void InjectVoicePrefixForTest(PhononVoicePrefixEntry entry) => _prefixCache.Put(entry);

    public PhononSynthesizer(
        PhononModelPaths paths,
        string provider = ExecutionProviders.Cpu,
        int deviceId = 0,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        bool enableVoicePrefixCache = true,
        bool expandNumbers = true,
        int mimiContextFrames = PhononConstants.DefaultMimiContextFrames,
        int maxCachedVoicePrefixes = PhononVoicePrefixCache.DefaultMaxEntries,
        Func<string, string?>? voicePathResolver = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(paths.LmModelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(paths.MimiDecoderPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(paths.TokenizerPath);

        if (!OrtProviders.IsSupported(provider))
            throw new ArgumentException($"Unknown execution provider '{provider}'.", nameof(provider));
        if (mimiContextFrames < 0)
            throw new ArgumentOutOfRangeException(nameof(mimiContextFrames), mimiContextFrames, "mimiContextFrames must be >= 0.");

        _paths = paths;
        _provider = provider;
        _deviceId = deviceId;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _maxOptCacheBytes = maxOptCacheBytes;
        EnableVoicePrefixCache = enableVoicePrefixCache;
        _expandNumbers = expandNumbers;
        _mimiContextFrames = mimiContextFrames;
        _prefixCache = new PhononVoicePrefixCache(maxCachedVoicePrefixes);
        _voicePathResolver = voicePathResolver ?? DefaultResolveVoicePath;
        _session = new UnloadableOnnxSession<LoadedSessions>(this, CreateSessions, OnSessionsUnloaded);
    }

    /// <inheritdoc/>
    public bool CanStream(SynthesisOptions options) => options is PhononOptions;

    /// <inheritdoc/>
    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        _session.PreloadAsync(cancellationToken);

    public bool TryUnloadWhenIdle(Func<bool>? canUnload = null) =>
        _session.TryUnloadWhenIdle(canUnload);

    /// <summary>
    /// Pre-warm and cache the 125-frame voice-prompt KV prefix for <paramref name="voiceId"/>
    /// via a standalone voice-only prefill pass.
    /// </summary>
    public void WarmVoicePrefix(string voiceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        cancellationToken.ThrowIfCancellationRequested();

        _session.RunWithSession((loaded, runOptions) =>
        {
            var voice = LoadVoiceFile(voiceId);
            var slab = RentSlab(loaded);
            try
            {
                int totalSeq = checked(voice.Prompt.Frames + loaded.BlockFrames);
                slab.PrepareForUtterance(totalSeq, loaded.BlockFrames);
                slab.NoiseSpan.Clear();

                try
                {
                    slab.RunLmStep(
                        loaded.LmSession,
                        runOptions,
                        loaded.LmInputNames,
                        loaded.LmOutputNames,
                        textIds: ReadOnlySpan<int>.Empty,
                        voicePromptData: voice.Prompt.Data,
                        voiceFrames: voice.Prompt.Frames,
                        pastSeqLen: 0,
                        pastAudioFrames: 0);
                }
                catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Phonon voice prefix warm-up cancelled.", cancellationToken);
                }

                float[][] kv = slab.ExtractVoicePrefix(totalSeq, voice.Prompt.Frames);
                _prefixCache.Put(new PhononVoicePrefixEntry(
                    VoiceKey: voice.FullPath,
                    FileLength: voice.Length,
                    FileLastWriteTicks: voice.LastWriteTicks,
                    ModelFingerprint: loaded.ModelFingerprint,
                    VoiceFrames: voice.Prompt.Frames,
                    VoiceDim: voice.Prompt.Dim,
                    NumLayers: loaded.NumLayers,
                    NumHeads: loaded.NumHeads,
                    HeadDim: loaded.HeadDim,
                    KvTensors: kv));
            }
            finally
            {
                ReturnSlab(slab);
            }
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    /// <inheritdoc/>
    public SynthesisResult SynthesizeDetailed(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Require<PhononOptions>("Phonon");
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
            return new SynthesisResult([], SampleRate, WordTimings: null);

        using var lease = _session.AcquireLease(cancellationToken);
        var loaded = lease.Session;

        var subChunks = PhononTextPreprocessor.SplitSubChunks(
            text, loaded.Tokenizer, PhononConstants.MaxTokensPerSubChunk, _expandNumbers);
        if (subChunks.Count == 0)
            return new SynthesisResult([], SampleRate, WordTimings: null);

        var voice = LoadVoiceFile(opts.VoiceId);
        Random rng = PhononSampler.CreateRng(opts.Seed);
        int silenceSamples = opts.SilenceSeconds > 0f && float.IsFinite(opts.SilenceSeconds)
            ? (int)Math.Round(opts.SilenceSeconds * SampleRate)
            : 0;

        var pieces = new List<short[]>(subChunks.Count * 2);
        int totalSamples = 0;

        for (int c = 0; c < subChunks.Count; c++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (c > 0 && silenceSamples > 0)
            {
                var gap = new short[silenceSamples];
                pieces.Add(gap);
                totalSamples += gap.Length;
            }

            short[] chunkPcm = SynthesizeSubChunkBatch(loaded, voice, subChunks[c], opts, rng, cancellationToken);
            if (chunkPcm.Length > 0)
            {
                pieces.Add(chunkPcm);
                totalSamples += chunkPcm.Length;
            }
        }

        if (pieces.Count == 0)
            return new SynthesisResult([], SampleRate, WordTimings: null);
        if (pieces.Count == 1)
            return new SynthesisResult(pieces[0], SampleRate, WordTimings: null);

        var combined = new short[totalSamples];
        int offset = 0;
        foreach (var p in pieces)
        {
            p.CopyTo(combined, offset);
            offset += p.Length;
        }
        return new SynthesisResult(combined, SampleRate, WordTimings: null);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text,
        SynthesisOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Require<PhononOptions>("Phonon");
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
            yield break;

        using var lease = _session.AcquireLease(cancellationToken);
        var loaded = lease.Session;

        var subChunks = PhononTextPreprocessor.SplitSubChunks(
            text, loaded.Tokenizer, PhononConstants.MaxTokensPerSubChunk, _expandNumbers);
        if (subChunks.Count == 0)
            yield break;

        var voice = LoadVoiceFile(opts.VoiceId);
        Random rng = PhononSampler.CreateRng(opts.Seed);
        int silenceSamples = opts.SilenceSeconds > 0f && float.IsFinite(opts.SilenceSeconds)
            ? (int)Math.Round(opts.SilenceSeconds * SampleRate)
            : 0;

        for (int c = 0; c < subChunks.Count; c++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool isLastSubChunk = c == subChunks.Count - 1;

            if (c > 0 && silenceSamples > 0)
            {
                yield return new StreamingAudioBlock(new short[silenceSamples], SampleRate, IsFinal: false);
            }

            await foreach (var block in StreamSubChunkOverlappedAsync(
                loaded, voice, subChunks[c], opts, rng, isLastSubChunk, cancellationToken).ConfigureAwait(false))
            {
                yield return block;
            }
        }
    }

    private short[] SynthesizeSubChunkBatch(
        LoadedSessions loaded,
        CachedVoiceFile voice,
        string normalizedChunk,
        PhononOptions opts,
        Random rng,
        CancellationToken cancellationToken)
    {
        int[] textIds = loaded.Tokenizer.Encode(normalizedChunk, addBos: false, addEos: false);
        if (textIds.Length == 0)
            return [];

        int maxFrames = PhononTextPreprocessor.ComputeFrameBudget(textIds.Length, opts.MaxFrames);
        int framesAfterEos = PhononTextPreprocessor.ComputeFramesAfterEos(normalizedChunk);
        var eosTracker = new PhononEosTracker(
            eosThreshold: float.IsFinite(opts.EosThreshold) ? opts.EosThreshold : PhononConstants.DefaultEosThreshold,
            framesAfterEos: framesAfterEos,
            maxFrames: maxFrames);

        var slab = RentSlab(loaded);
        try
        {
            int maxBlocks = (maxFrames + loaded.BlockFrames - 1) / loaded.BlockFrames;
            int requiredFrames = checked(maxBlocks * loaded.BlockFrames);
            int requiredSeq = checked(voice.Prompt.Frames + textIds.Length + requiredFrames);
            slab.PrepareForUtterance(requiredSeq, requiredFrames);

            bool usedCachedPrefix = TrySeedVoicePrefix(loaded, voice, slab);
            int pastSeqLen = usedCachedPrefix ? voice.Prompt.Frames : 0;
            int pastAudioFrames = 0;
            int stepIndex = 0;

            var (runOptions, reg) = OrtDrainGate.CreateRunOptions(cancellationToken);
            using var _1 = runOptions;
            using var _2 = reg;

            while (!eosTracker.IsComplete)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BeforeLmStepForTest?.Invoke(stepIndex, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                bool isPrefill = stepIndex == 0;
                ReadOnlySpan<int> stepText = isPrefill ? textIds : ReadOnlySpan<int>.Empty;
                float[]? stepVoiceData = isPrefill && !usedCachedPrefix ? voice.Prompt.Data : null;
                int stepVoiceFrames = isPrefill && !usedCachedPrefix ? voice.Prompt.Frames : 0;

                PhononSampler.FillFlowNoise(slab.NoiseSpan, opts.Temperature, rng);

                try
                {
                    slab.RunLmStep(
                        loaded.LmSession,
                        runOptions,
                        loaded.LmInputNames,
                        loaded.LmOutputNames,
                        stepText,
                        stepVoiceData,
                        stepVoiceFrames,
                        pastSeqLen,
                        pastAudioFrames);
                }
                catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Phonon LM inference cancelled.", cancellationToken);
                }

                int stepSeqLen = stepVoiceFrames + stepText.Length + loaded.BlockFrames;
                pastSeqLen += stepSeqLen;
                pastAudioFrames += loaded.BlockFrames;

                if (isPrefill && !usedCachedPrefix && EnableVoicePrefixCache && voice.Prompt.Frames > 0)
                {
                    CacheVoicePrefixFromSlab(loaded, voice, slab, pastSeqLen);
                }

                eosTracker.ObserveBlock(slab.CurrentEosLogits);
                stepIndex++;
            }

            int finalFrames = eosTracker.FinalFrameCount;
            if (finalFrames <= 0)
                return [];

            cancellationToken.ThrowIfCancellationRequested();
            BeforeMimiDecodeForTest?.Invoke(0, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            return DecodeMimiSlice(
                loaded,
                slab.CurrentAudioLatentsBuffer,
                finalFrames,
                emitOffsetFrames: 0,
                emitFrames: finalFrames,
                runOptions,
                cancellationToken);
        }
        finally
        {
            ReturnSlab(slab);
        }
    }

    private async IAsyncEnumerable<StreamingAudioBlock> StreamSubChunkOverlappedAsync(
        LoadedSessions loaded,
        CachedVoiceFile voice,
        string normalizedChunk,
        PhononOptions opts,
        Random rng,
        bool isLastSubChunk,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int[] textIds = loaded.Tokenizer.Encode(normalizedChunk, addBos: false, addEos: false);
        if (textIds.Length == 0)
            yield break;

        int maxFrames = PhononTextPreprocessor.ComputeFrameBudget(textIds.Length, opts.MaxFrames);
        int framesAfterEos = PhononTextPreprocessor.ComputeFramesAfterEos(normalizedChunk);
        var eosTracker = new PhononEosTracker(
            eosThreshold: float.IsFinite(opts.EosThreshold) ? opts.EosThreshold : PhononConstants.DefaultEosThreshold,
            framesAfterEos: framesAfterEos,
            maxFrames: maxFrames);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken linkedCt = linkedCts.Token;

        // Bounded 1-slot handoff from Stage 1 (LM) -> Stage 2 (Mimi):
        // Stage 1 immediately starts block k+1 while Stage 2 decodes block k concurrently!
        var mimiChannel = Channel.CreateBounded<MimiWorkItem>(new BoundedChannelOptions(1)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        var outputChannel = Channel.CreateBounded<StreamingAudioBlock>(new BoundedChannelOptions(2)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        int mimiBusyFlag = 0;
        Exception? stageFault = null;

        // Stage 1: Autoregressive LM block producer.
        Task lmTask = Task.Run(async () =>
        {
            var slab = RentSlab(loaded);
            try
            {
                int maxBlocks = (maxFrames + loaded.BlockFrames - 1) / loaded.BlockFrames;
                int requiredFrames = checked(maxBlocks * loaded.BlockFrames);
                int requiredSeq = checked(voice.Prompt.Frames + textIds.Length + requiredFrames);
                slab.PrepareForUtterance(requiredSeq, requiredFrames);

                bool usedCachedPrefix = TrySeedVoicePrefix(loaded, voice, slab);
                int pastSeqLen = usedCachedPrefix ? voice.Prompt.Frames : 0;
                int pastAudioFrames = 0;
                int stepIndex = 0;

                var (runOptions, reg) = OrtDrainGate.CreateRunOptions(linkedCt);
                using var _1 = runOptions;
                using var _2 = reg;

                while (!eosTracker.IsComplete)
                {
                    linkedCt.ThrowIfCancellationRequested();
                    BeforeLmStepForTest?.Invoke(stepIndex, linkedCt);
                    linkedCt.ThrowIfCancellationRequested();

                    bool isPrefill = stepIndex == 0;
                    ReadOnlySpan<int> stepText = isPrefill ? textIds : ReadOnlySpan<int>.Empty;
                    float[]? stepVoiceData = isPrefill && !usedCachedPrefix ? voice.Prompt.Data : null;
                    int stepVoiceFrames = isPrefill && !usedCachedPrefix ? voice.Prompt.Frames : 0;

                    PhononSampler.FillFlowNoise(slab.NoiseSpan, opts.Temperature, rng);

                    if (Volatile.Read(ref mimiBusyFlag) != 0)
                        Interlocked.Increment(ref _overlapDecodesObserved);

                    try
                    {
                        slab.RunLmStep(
                            loaded.LmSession,
                            runOptions,
                            loaded.LmInputNames,
                            loaded.LmOutputNames,
                            stepText,
                            stepVoiceData,
                            stepVoiceFrames,
                            pastSeqLen,
                            pastAudioFrames);
                    }
                    catch (OnnxRuntimeException) when (linkedCt.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("Phonon streaming LM step cancelled.", linkedCt);
                    }

                    int stepSeqLen = stepVoiceFrames + stepText.Length + loaded.BlockFrames;
                    int blockStart = pastAudioFrames;
                    pastSeqLen += stepSeqLen;
                    pastAudioFrames += loaded.BlockFrames;

                    if (isPrefill && !usedCachedPrefix && EnableVoicePrefixCache && voice.Prompt.Frames > 0)
                    {
                        CacheVoicePrefixFromSlab(loaded, voice, slab, pastSeqLen);
                    }

                    var (validFrames, isChunkFinal) = eosTracker.ObserveBlock(slab.CurrentEosLogits);
                    if (validFrames > 0)
                    {
                        int winStart = Math.Max(0, blockStart - _mimiContextFrames);
                        int winEnd = blockStart + validFrames;
                        int winFrames = winEnd - winStart;
                        int emitOffset = blockStart - winStart;

                        int windowFloats = checked(winFrames * loaded.LatentDim);
                        float[] windowCopy = ArrayPool<float>.Shared.Rent(windowFloats);
                        slab.CurrentAudioLatents(winEnd)
                            .Slice(checked(winStart * loaded.LatentDim), windowFloats)
                            .CopyTo(windowCopy.AsSpan(0, windowFloats));

                        var item = new MimiWorkItem(
                            WindowLatents: windowCopy,
                            WindowFrames: winFrames,
                            EmitOffsetFrames: emitOffset,
                            EmitFrames: validFrames,
                            IsFinal: isChunkFinal && isLastSubChunk);

                        try
                        {
                            await mimiChannel.Writer.WriteAsync(item, linkedCt).ConfigureAwait(false);
                        }
                        catch
                        {
                            ArrayPool<float>.Shared.Return(windowCopy);
                            throw;
                        }
                    }

                    stepIndex++;
                }

                mimiChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    Interlocked.CompareExchange(ref stageFault, ex, null);
                mimiChannel.Writer.TryComplete(ex);
                linkedCts.Cancel();
                throw;
            }
            finally
            {
                ReturnSlab(slab);
            }
        }, CancellationToken.None);

        // Stage 2: Concurrent Mimi decoder consumer -> StreamingAudioBlock emitter.
        Task mimiTask = Task.Run(async () =>
        {
            int blockIdx = 0;
            try
            {
                var (mimiRunOptions, mimiReg) = OrtDrainGate.CreateRunOptions(linkedCt);
                using var _1 = mimiRunOptions;
                using var _2 = mimiReg;

                await foreach (var work in mimiChannel.Reader.ReadAllAsync(linkedCt).ConfigureAwait(false))
                {
                    short[] pcm;
                    try
                    {
                        linkedCt.ThrowIfCancellationRequested();
                        BeforeMimiDecodeForTest?.Invoke(blockIdx, linkedCt);
                        linkedCt.ThrowIfCancellationRequested();

                        Interlocked.Exchange(ref mimiBusyFlag, 1);
                        try
                        {
                            pcm = DecodeMimiSlice(
                                loaded,
                                work.WindowLatents,
                                work.WindowFrames,
                                work.EmitOffsetFrames,
                                work.EmitFrames,
                                mimiRunOptions,
                                linkedCt);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref mimiBusyFlag, 0);
                        }
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(work.WindowLatents);
                    }

                    await outputChannel.Writer.WriteAsync(
                        new StreamingAudioBlock(pcm, SampleRate, IsFinal: work.IsFinal),
                        linkedCt).ConfigureAwait(false);
                    blockIdx++;
                }

                outputChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    Interlocked.CompareExchange(ref stageFault, ex, null);
                Exception reported = Volatile.Read(ref stageFault) ?? ex;
                outputChannel.Writer.TryComplete(reported);
                linkedCts.Cancel();
                throw;
            }
        }, CancellationToken.None);

        try
        {
            while (true)
            {
                bool hasMore;
                try
                {
                    hasMore = await outputChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref stageFault) is { } fault)
                {
                    ExceptionDispatchInfo.Capture(fault).Throw();
                    throw; // unreachable
                }

                if (!hasMore)
                    break;

                while (outputChannel.Reader.TryRead(out var block))
                {
                    yield return block;
                }
            }

            // Propagate any fault from Stage 1 or Stage 2 cleanly.
            try
            {
                await Task.WhenAll(lmTask, mimiTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref stageFault) is { } fault)
            {
                ExceptionDispatchInfo.Capture(fault).Throw();
            }
        }
        finally
        {
            // Guarantee both background tasks finish BEFORE releasing OrtDrainGate lease!
            linkedCts.Cancel();
            mimiChannel.Writer.TryComplete();
            outputChannel.Writer.TryComplete();
            try { await Task.WhenAll(lmTask, mimiTask).ConfigureAwait(false); }
            catch { /* errors were already surfaced to the consumer or stem from cancellation */ }
            while (mimiChannel.Reader.TryRead(out var leftover))
                ArrayPool<float>.Shared.Return(leftover.WindowLatents);
        }
    }

    private short[] DecodeMimiSlice(
        LoadedSessions loaded,
        float[] windowLatents,
        int windowFrames,
        int emitOffsetFrames,
        int emitFrames,
        RunOptions runOptions,
        CancellationToken cancellationToken)
    {
        if (emitFrames <= 0 || windowFrames <= 0)
            return [];

        var scratch = RentMimiScratch();
        scratch.LatentsShape[1] = windowFrames;
        scratch.LatentsShape[2] = loaded.LatentDim;
        scratch.NumFramesBuf[0] = windowFrames;

        OrtValue? latVal = null;
        OrtValue? numVal = null;
        try
        {
            latVal = TrackMimi(PhononKvSlab.CreateMemoryTensor(
                windowLatents,
                checked(windowFrames * loaded.LatentDim),
                scratch.LatentsShape));
            numVal = TrackMimi(PhononKvSlab.CreateMemoryTensor(
                scratch.NumFramesBuf,
                1,
                scratch.NumFramesShape));

            scratch.Inputs[0] = latVal;
            scratch.Inputs[1] = numVal;
            using var results = loaded.MimiSession.Run(runOptions, loaded.MimiInputNames, scratch.Inputs, loaded.MimiOutputNames);

            ReadOnlySpan<float> fullAudio = results[0].GetTensorDataAsSpan<float>();
            int totalSamples = fullAudio.Length;
            if (results.Count > 1)
            {
                ReadOnlySpan<long> lengths = results[1].GetTensorDataAsSpan<long>();
                if (!lengths.IsEmpty && lengths[0] >= 0 && lengths[0] < totalSamples)
                    totalSamples = (int)lengths[0];
            }

            int startSample = checked(emitOffsetFrames * PhononConstants.SamplesPerFrame);
            int wantSamples = checked(emitFrames * PhononConstants.SamplesPerFrame);
            if (startSample >= totalSamples)
                return [];

            int clampedCount = Math.Min(wantSamples, totalSamples - startSample);
            return AudioBuffer.FloatToPcm16(fullAudio.Slice(startSample, clampedCount));
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Phonon Mimi decode cancelled.", cancellationToken);
        }
        finally
        {
            scratch.Inputs[0] = null!;
            scratch.Inputs[1] = null!;
            DisposeMimi(ref latVal);
            DisposeMimi(ref numVal);
            ReturnMimiScratch(scratch);
        }
    }

    private MimiDecodeScratch RentMimiScratch() =>
        Interlocked.Exchange(ref _pooledMimiScratch, null) ?? new MimiDecodeScratch();

    private void ReturnMimiScratch(MimiDecodeScratch scratch)
    {
        if (!_session.IsDisposed)
            Interlocked.CompareExchange(ref _pooledMimiScratch, scratch, null);
    }

    private OrtValue TrackMimi(OrtValue value)
    {
        Interlocked.Increment(ref _activeMimiOrtValues);
        return value;
    }

    private void DisposeMimi(ref OrtValue? value)
    {
        if (value is null) return;
        OrtValue v = value;
        value = null;
        try { v.Dispose(); }
        finally { Interlocked.Decrement(ref _activeMimiOrtValues); }
    }

    private bool TrySeedVoicePrefix(LoadedSessions loaded, CachedVoiceFile voice, PhononKvSlab slab)
    {
        if (!EnableVoicePrefixCache || voice.Prompt.Frames <= 0)
            return false;

        if (!_prefixCache.TryGetValid(
                voice.FullPath,
                voice.Length,
                voice.LastWriteTicks,
                loaded.ModelFingerprint,
                voice.Prompt.Frames,
                voice.Prompt.Dim,
                loaded.NumLayers,
                loaded.NumHeads,
                loaded.HeadDim,
                out var entry)
            || entry is null)
        {
            return false;
        }

        try
        {
            slab.SeedCachedVoicePrefix(entry);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void CacheVoicePrefixFromSlab(
        LoadedSessions loaded,
        CachedVoiceFile voice,
        PhononKvSlab slab,
        int totalSeqLen)
    {
        if (voice.Prompt.Frames <= 0 || voice.Prompt.Frames > totalSeqLen)
            return;

        float[][] kv = slab.ExtractVoicePrefix(totalSeqLen, voice.Prompt.Frames);
        _prefixCache.Put(new PhononVoicePrefixEntry(
            VoiceKey: voice.FullPath,
            FileLength: voice.Length,
            FileLastWriteTicks: voice.LastWriteTicks,
            ModelFingerprint: loaded.ModelFingerprint,
            VoiceFrames: voice.Prompt.Frames,
            VoiceDim: voice.Prompt.Dim,
            NumLayers: loaded.NumLayers,
            NumHeads: loaded.NumHeads,
            HeadDim: loaded.HeadDim,
            KvTensors: kv));
    }

    private PhononKvSlab RentSlab(LoadedSessions loaded)
    {
        var pooled = Interlocked.Exchange(ref _pooledSlab, null);
        if (pooled is not null
            && pooled.NumLayers == loaded.NumLayers
            && pooled.NumHeads == loaded.NumHeads
            && pooled.HeadDim == loaded.HeadDim
            && pooled.BlockFrames == loaded.BlockFrames
            && pooled.LatentDim == loaded.LatentDim)
        {
            return pooled;
        }

        pooled?.Dispose();
        return new PhononKvSlab(
            loaded.NumLayers,
            loaded.NumHeads,
            loaded.HeadDim,
            loaded.BlockFrames,
            loaded.LatentDim,
            loaded.VoiceDim);
    }

    private void ReturnSlab(PhononKvSlab slab)
    {
        if (_session.IsDisposed
            || Interlocked.CompareExchange(ref _pooledSlab, slab, null) is not null)
        {
            slab.Dispose();
        }
    }

    private string? DefaultResolveVoicePath(string voiceId)
    {
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare))
            return null;
        return StorePath.Under(_paths.VoicesDirectory, bare + ".bin");
    }

    private CachedVoiceFile LoadVoiceFile(string voiceId)
    {
        string? voicePath = _voicePathResolver(voiceId);
        if (string.IsNullOrWhiteSpace(voicePath) || !File.Exists(voicePath))
            throw new FileNotFoundException(
                $"Phonon voice prompt '{voiceId}' not found under '{_paths.VoicesDirectory}'.",
                voicePath ?? voiceId);

        string fullPath = Path.GetFullPath(voicePath);
        var fi = new FileInfo(fullPath);
        long len = fi.Length;
        long ticks = fi.LastWriteTimeUtc.Ticks;

        return _voiceCache.GetOrAdd(
            fullPath,
            ticks,
            len,
            () =>
            {
                var prompt = PhononVoiceLoader.LoadFromFile(fullPath, PhononConstants.VoicePromptDim);
                return new CachedVoiceFile(fullPath, len, ticks, prompt);
            });
    }

    private LoadedSessions CreateSessions(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(_paths.LmModelPath))
            throw new FileNotFoundException($"Phonon LM model not found: '{_paths.LmModelPath}'.", _paths.LmModelPath);
        if (!File.Exists(_paths.MimiDecoderPath))
            throw new FileNotFoundException($"Phonon Mimi decoder model not found: '{_paths.MimiDecoderPath}'.", _paths.MimiDecoderPath);
        if (!File.Exists(_paths.TokenizerPath))
            throw new FileNotFoundException($"Phonon tokenizer not found: '{_paths.TokenizerPath}'.", _paths.TokenizerPath);

        var tokenizer = UnigramTokenizer.LoadTokenizerJson(_paths.TokenizerPath);

        string cacheOwnerTag = PhononCatalog.DependencyIdForPrecision(_paths.Precision);

        var lmConfig = new OrtSessionConfig(
            Provider: _provider,
            DeviceId: _deviceId,
            IntraOpThreads: _intraOpThreads,
            InterOpThreads: _interOpThreads,
            EnableOptCache: _maxOptCacheBytes > 0 && !string.IsNullOrWhiteSpace(_paths.OptCacheDir),
            OptCacheDir: _paths.OptCacheDir,
            CacheOwnerTag: cacheOwnerTag,
            MaxOptCacheBytes: _maxOptCacheBytes);

        var mimiConfig = new OrtSessionConfig(
            Provider: _provider,
            DeviceId: _deviceId,
            IntraOpThreads: _intraOpThreads,
            InterOpThreads: _interOpThreads,
            EnableOptCache: _maxOptCacheBytes > 0 && !string.IsNullOrWhiteSpace(_paths.OptCacheDir),
            OptCacheDir: _paths.OptCacheDir,
            CacheOwnerTag: cacheOwnerTag,
            MaxOptCacheBytes: _maxOptCacheBytes);

        var sessions = new InferenceSession?[2];
        var hits = new bool[2];
        OrtSessionFactory.CreateParallel(
            [_paths.LmModelPath, _paths.MimiDecoderPath],
            [lmConfig, mimiConfig],
            sessions,
            hits,
            cancellationToken);

        InferenceSession lm = sessions[0]!;
        InferenceSession mimi = sessions[1]!;
        try
        {
            var meta = InspectGraphContract(lm, mimi, _paths.LmModelPath);
            return new LoadedSessions
            {
                LmSession = lm,
                MimiSession = mimi,
                Tokenizer = tokenizer,
                LmInputNames = meta.LmInputNames,
                LmOutputNames = meta.LmOutputNames,
                MimiInputNames = meta.MimiInputNames,
                MimiOutputNames = meta.MimiOutputNames,
                NumLayers = meta.NumLayers,
                NumHeads = meta.NumHeads,
                HeadDim = meta.HeadDim,
                BlockFrames = meta.BlockFrames,
                LatentDim = meta.LatentDim,
                VoiceDim = meta.VoiceDim,
                ModelFingerprint = meta.ModelFingerprint,
            };
        }
        catch
        {
            lm.Dispose();
            mimi.Dispose();
            throw;
        }
    }

    private void OnSessionsUnloaded(LoadedSessions _)
    {
        Interlocked.Exchange(ref _pooledSlab, null)?.Dispose();
        Interlocked.Exchange(ref _pooledMimiScratch, null);
        _prefixCache.Clear();
    }

    private static (
        string[] LmInputNames,
        string[] LmOutputNames,
        string[] MimiInputNames,
        string[] MimiOutputNames,
        int NumLayers,
        int NumHeads,
        int HeadDim,
        int BlockFrames,
        int LatentDim,
        int VoiceDim,
        string ModelFingerprint)
        InspectGraphContract(InferenceSession lm, InferenceSession mimi, string lmModelPath)
    {
        var inMeta = lm.InputMetadata;
        var outMeta = lm.OutputMetadata;

        if (!inMeta.TryGetValue("noise", out var noiseMeta) || noiseMeta.Dimensions.Length < 3)
            throw new InvalidDataException("Phonon LM ONNX model is missing 3D 'noise' input.");
        if (!inMeta.TryGetValue("audio_prompt_latents", out var voiceMeta) || voiceMeta.Dimensions.Length < 3)
            throw new InvalidDataException("Phonon LM ONNX model is missing 3D 'audio_prompt_latents' input.");

        int blockFrames = noiseMeta.Dimensions[1] > 0 ? noiseMeta.Dimensions[1] : PhononConstants.DefaultBlockFrames;
        int latentDim = noiseMeta.Dimensions[2] > 0 ? noiseMeta.Dimensions[2] : PhononConstants.LatentDim;
        int voiceDim = voiceMeta.Dimensions[2] > 0 ? voiceMeta.Dimensions[2] : PhononConstants.VoicePromptDim;

        int numLayers = 0;
        while (inMeta.ContainsKey($"past_key_values.{numLayers}.key")
               && inMeta.ContainsKey($"past_key_values.{numLayers}.value")
               && outMeta.ContainsKey($"present.{numLayers}.key")
               && outMeta.ContainsKey($"present.{numLayers}.value"))
        {
            numLayers++;
        }

        if (numLayers <= 0)
            throw new InvalidDataException("Phonon LM ONNX model has no past_key_values.{i}.{key,value} pairs.");

        var kv0 = inMeta["past_key_values.0.key"];
        int numHeads = kv0.Dimensions.Length >= 4 && kv0.Dimensions[1] > 0 ? kv0.Dimensions[1] : PhononConstants.NumKvHeads;
        int headDim = kv0.Dimensions.Length >= 4 && kv0.Dimensions[3] > 0 ? kv0.Dimensions[3] : PhononConstants.HeadDim;

        var lmInputs = new List<string>(6 + numLayers * 2)
        {
            "input_ids",
            "audio_prompt_latents",
            "attention_mask",
            "position_ids",
            "past_key_values.audio_latents",
            "noise",
        };
        var lmOutputs = new List<string>(3 + numLayers * 2)
        {
            "audio_latents",
            "present.audio_latents",
            "eos_logits",
        };

        for (int l = 0; l < numLayers; l++)
        {
            lmInputs.Add($"past_key_values.{l}.key");
            lmInputs.Add($"past_key_values.{l}.value");
            lmOutputs.Add($"present.{l}.key");
            lmOutputs.Add($"present.{l}.value");
        }

        foreach (string reqIn in lmInputs)
        {
            if (!inMeta.ContainsKey(reqIn))
                throw new InvalidDataException($"Phonon LM ONNX model is missing required input '{reqIn}'.");
        }
        foreach (string reqOut in lmOutputs)
        {
            if (!outMeta.ContainsKey(reqOut))
                throw new InvalidDataException($"Phonon LM ONNX model is missing required output '{reqOut}'.");
        }

        if (!mimi.InputMetadata.ContainsKey("audio_latents") || !mimi.InputMetadata.ContainsKey("num_frames"))
            throw new InvalidDataException("Phonon Mimi decoder ONNX model is missing 'audio_latents' or 'num_frames' inputs.");
        if (!mimi.OutputMetadata.ContainsKey("audio_values"))
            throw new InvalidDataException("Phonon Mimi decoder ONNX model is missing 'audio_values' output.");

        string[] mimiInputs = ["audio_latents", "num_frames"];
        string[] mimiOutputs = mimi.OutputMetadata.ContainsKey("audio_lengths")
            ? ["audio_values", "audio_lengths"]
            : ["audio_values"];

        var fi = new FileInfo(lmModelPath);
        string fp = $"{fi.Name}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";

        return (
            lmInputs.ToArray(),
            lmOutputs.ToArray(),
            mimiInputs,
            mimiOutputs,
            numLayers,
            numHeads,
            headDim,
            blockFrames,
            latentDim,
            voiceDim,
            fp);
    }

    public void Dispose()
    {
        _session.Dispose();
        Interlocked.Exchange(ref _pooledSlab, null)?.Dispose();
        Interlocked.Exchange(ref _pooledMimiScratch, null);
        _prefixCache.Clear();
        _voiceCache.Clear();
    }
}
