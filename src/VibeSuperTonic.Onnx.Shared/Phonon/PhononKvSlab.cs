using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Synthesis.Phonon;

namespace VibeSuperTonic.Onnx.Shared.Phonon;

/// <summary>
/// Pre-allocated fixed-capacity, ping-pong zero-copy <see cref="OrtValue"/> KV-cache slab
/// for <see cref="PhononSynthesizer"/>.
///
/// <para>Eliminates per-step managed array and <c>DenseTensor</c> allocations across
/// autoregressive decoding by keeping pinned buffers for all 6 transformer layers' K/V
/// caches (double-buffered so <c>past_key_values</c> reads from bank <c>A</c> while
/// <c>present</c> writes directly into bank <c>B</c> via
/// <see cref="OrtValue.CreateTensorValueFromMemory{T}(OrtMemoryInfo, Memory{T}, long[])"/>),
/// plus reusable pinned buffers for <c>past_key_values.audio_latents</c>,
/// <c>audio_latents</c>, <c>eos_logits</c>, <c>noise</c>, <c>position_ids</c>,
/// <c>attention_mask</c>, and <c>input_ids</c>.</para>
///
/// <para>Every step-scoped <see cref="OrtValue"/> is tracked via <see cref="ActiveOrtValueCount"/>
/// and deterministically disposed in <c>finally</c> blocks so mid-step cancellation or errors
/// never leak native ORT memory or GC pins.</para>
/// </summary>
public sealed class PhononKvSlab : IDisposable
{
    public const int DefaultInitialSeqCapacity = 384;
    public const int DefaultInitialFrameCapacity = 256;

    private readonly int _numLayers;
    private readonly int _numHeads;
    private readonly int _headDim;
    private readonly int _blockFrames;
    private readonly int _latentDim;
    private readonly int _voiceDim;

    private float[][] _kvBankA;
    private float[][] _kvBankB;
    private float[] _pastLatentsBankA;
    private float[] _pastLatentsBankB;
    private float[] _audioLatentsOut;
    private float[] _eosLogitsOut;
    private float[] _noiseBuf;
    private long[] _positionIdsBuf;
    private long[] _attentionMaskBuf;
    private long[] _inputIdsBuf;
    private float[] _emptyVoiceBuf;

    private OrtValue[] _stepInputs;
    private OrtValue[] _stepOutputs;
    private readonly long[] _inputIdsShape;
    private readonly long[] _voicePromptShape;
    private readonly long[] _attentionMaskShape;
    private readonly long[] _positionIdsShape;
    private readonly long[] _pastLatentsShape;
    private readonly long[] _noiseShape;
    private readonly long[] _pastKvShape;
    private readonly long[] _nextLatentsShape;
    private readonly long[] _eosLogitsShape;
    private readonly long[] _nextKvShape;

    private int _seqCapacity;
    private int _frameCapacity;
    private int _readBank; // 0 => read A / write B; 1 => read B / write A
    private int _activeOrtValues;
    private int _totalStepsExecuted;
    private bool _disposed;

    public int NumLayers => _numLayers;
    public int NumHeads => _numHeads;
    public int HeadDim => _headDim;
    public int BlockFrames => _blockFrames;
    public int LatentDim => _latentDim;
    public int SeqCapacity => _seqCapacity;
    public int FrameCapacity => _frameCapacity;

    /// <summary>Live <see cref="OrtValue"/> wrappers currently pinned by this slab (must be 0 between steps and after Dispose).</summary>
    public int ActiveOrtValueCount => Volatile.Read(ref _activeOrtValues);

    /// <summary>Total LM steps run on this slab (diagnostic metric).</summary>
    public int TotalStepsExecuted => Volatile.Read(ref _totalStepsExecuted);

    /// <summary>Current unnormalized <c>audio_latents</c> output buffer from the latest step (<c>[1, frames, 32]</c>).</summary>
    public ReadOnlySpan<float> CurrentAudioLatents(int frames) =>
        _audioLatentsOut.AsSpan(0, checked(frames * _latentDim));

    /// <summary>Backing pinned array for <see cref="CurrentAudioLatents"/> (zero-copy Mimi input).</summary>
    internal float[] CurrentAudioLatentsBuffer => _audioLatentsOut;

    /// <summary>Current step's <c>eos_logits</c> (<c>[1, blockFrames]</c>).</summary>
    public ReadOnlySpan<float> CurrentEosLogits =>
        _eosLogitsOut.AsSpan(0, _blockFrames);

    /// <summary>Mutable <c>noise</c> buffer (<c>blockFrames * latentDim</c>) filled before each step.</summary>
    public Span<float> NoiseSpan => _noiseBuf.AsSpan(0, _blockFrames * _latentDim);

    /// <summary>Current active KV read bank (after <see cref="SwapBanks"/>, holds the latest <c>present</c> KV tensors).</summary>
    internal float[][] ActiveKvBank => _readBank == 0 ? _kvBankA : _kvBankB;

    public PhononKvSlab(
        int numLayers = PhononConstants.NumLayers,
        int numHeads = PhononConstants.NumKvHeads,
        int headDim = PhononConstants.HeadDim,
        int blockFrames = PhononConstants.DefaultBlockFrames,
        int latentDim = PhononConstants.LatentDim,
        int voiceDim = PhononConstants.VoicePromptDim,
        int initialSeqCapacity = DefaultInitialSeqCapacity,
        int initialFrameCapacity = DefaultInitialFrameCapacity)
    {
        if (numLayers < 1) throw new ArgumentOutOfRangeException(nameof(numLayers));
        if (numHeads < 1) throw new ArgumentOutOfRangeException(nameof(numHeads));
        if (headDim < 1) throw new ArgumentOutOfRangeException(nameof(headDim));
        if (blockFrames < 1) throw new ArgumentOutOfRangeException(nameof(blockFrames));
        if (latentDim < 1) throw new ArgumentOutOfRangeException(nameof(latentDim));
        if (voiceDim < 1) throw new ArgumentOutOfRangeException(nameof(voiceDim));

        _numLayers = numLayers;
        _numHeads = numHeads;
        _headDim = headDim;
        _blockFrames = blockFrames;
        _latentDim = latentDim;
        _voiceDim = voiceDim;

        _seqCapacity = Math.Max(64, initialSeqCapacity);
        _frameCapacity = Math.Max(blockFrames * 2, initialFrameCapacity);

        (_kvBankA, _kvBankB) = AllocateKvBanks(_numLayers, _numHeads, _seqCapacity, _headDim);
        _pastLatentsBankA = GC.AllocateArray<float>(_frameCapacity * _latentDim, pinned: true);
        _pastLatentsBankB = GC.AllocateArray<float>(_frameCapacity * _latentDim, pinned: true);
        _audioLatentsOut = GC.AllocateArray<float>(_frameCapacity * _latentDim, pinned: true);
        _eosLogitsOut = GC.AllocateArray<float>(_blockFrames, pinned: true);
        _noiseBuf = GC.AllocateArray<float>(_blockFrames * _latentDim, pinned: true);
        _positionIdsBuf = GC.AllocateArray<long>(_seqCapacity, pinned: true);
        _attentionMaskBuf = GC.AllocateArray<long>(_seqCapacity, pinned: true);
        Array.Fill(_attentionMaskBuf, 1L);
        _inputIdsBuf = GC.AllocateArray<long>(_seqCapacity, pinned: true);
        // 1-element pinned backing array so zero-length [1,0,512] slices still pin a valid non-null address.
        _emptyVoiceBuf = GC.AllocateArray<float>(1, pinned: true);

        int kvTensorCount = _numLayers * 2;
        _stepInputs = new OrtValue[6 + kvTensorCount];
        _stepOutputs = new OrtValue[3 + kvTensorCount];
        _inputIdsShape = [1L, 0L];
        _voicePromptShape = [1L, 0L, _voiceDim];
        _attentionMaskShape = [1L, 0L];
        _positionIdsShape = [1L, 0L];
        _pastLatentsShape = [1L, 0L, _latentDim];
        _noiseShape = [1L, _blockFrames, _latentDim];
        _pastKvShape = [1L, _numHeads, 0L, _headDim];
        _nextLatentsShape = [1L, 0L, _latentDim];
        _eosLogitsShape = [1L, _blockFrames];
        _nextKvShape = [1L, _numHeads, 0L, _headDim];
    }

    /// <summary>Reset ping-pong bank selection for a new utterance and ensure buffers hold the planned sequence &amp; frame counts.</summary>
    public void PrepareForUtterance(int requiredSeqLen, int requiredFrames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _readBank = 0;

        if (requiredSeqLen > _seqCapacity)
        {
            int nextSeq = Math.Max(requiredSeqLen, _seqCapacity * 2);
            (_kvBankA, _kvBankB) = AllocateKvBanks(_numLayers, _numHeads, nextSeq, _headDim);
            _positionIdsBuf = GC.AllocateArray<long>(nextSeq, pinned: true);
            _attentionMaskBuf = GC.AllocateArray<long>(nextSeq, pinned: true);
            Array.Fill(_attentionMaskBuf, 1L);
            _inputIdsBuf = GC.AllocateArray<long>(nextSeq, pinned: true);
            _seqCapacity = nextSeq;
        }

        if (requiredFrames > _frameCapacity)
        {
            int nextFrames = Math.Max(requiredFrames, _frameCapacity * 2);
            _pastLatentsBankA = GC.AllocateArray<float>(nextFrames * _latentDim, pinned: true);
            _pastLatentsBankB = GC.AllocateArray<float>(nextFrames * _latentDim, pinned: true);
            _audioLatentsOut = GC.AllocateArray<float>(nextFrames * _latentDim, pinned: true);
            _frameCapacity = nextFrames;
        }
    }

    /// <summary>Copy a cached voice-prompt KV prefix (<c>[1, numHeads, voiceFrames, headDim]</c>) into the current read bank.</summary>
    public void SeedCachedVoicePrefix(PhononVoicePrefixEntry prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ObjectDisposedException.ThrowIf(_disposed, this);

        int tensorCount = _numLayers * 2;
        if (prefix.KvTensors.Length != tensorCount)
            throw new InvalidOperationException("Cached voice prefix tensor count does not match slab.");

        float[][] readKv = _readBank == 0 ? _kvBankA : _kvBankB;
        int expectedFloats = checked(_numHeads * prefix.VoiceFrames * _headDim);
        for (int i = 0; i < tensorCount; i++)
        {
            float[] src = prefix.KvTensors[i];
            if (src.Length != expectedFloats)
                throw new InvalidOperationException("Cached voice prefix tensor length mismatch.");
            src.AsSpan().CopyTo(readKv[i].AsSpan(0, expectedFloats));
        }
    }

    /// <summary>
    /// Extract the first <paramref name="voiceFrames"/> causal KV positions from the current
    /// active KV bank (<c>[1, numHeads, totalSeqLen, headDim]</c>) into a compact
    /// <c>[1, numHeads, voiceFrames, headDim]</c> cached prefix array.
    /// </summary>
    public float[][] ExtractVoicePrefix(int totalSeqLen, int voiceFrames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (voiceFrames <= 0 || voiceFrames > totalSeqLen)
            throw new ArgumentOutOfRangeException(nameof(voiceFrames));

        int tensorCount = _numLayers * 2;
        float[][] srcBank = ActiveKvBank;
        var result = new float[tensorCount][];
        int srcHeadStride = checked(totalSeqLen * _headDim);
        int dstHeadStride = checked(voiceFrames * _headDim);
        int dstTotal = checked(_numHeads * dstHeadStride);

        for (int t = 0; t < tensorCount; t++)
        {
            var dst = new float[dstTotal];
            ReadOnlySpan<float> src = srcBank[t];
            for (int h = 0; h < _numHeads; h++)
            {
                src.Slice(h * srcHeadStride, dstHeadStride)
                   .CopyTo(dst.AsSpan(h * dstHeadStride, dstHeadStride));
            }
            result[t] = dst;
        }

        return result;
    }

    /// <summary>
    /// Execute one unrolled LM block step using pre-allocated zero-copy input AND output
    /// <see cref="OrtValue"/> wrappers over this slab's pinned buffers, advancing the ping-pong
    /// banks on success and guaranteeing deterministic disposal of every <see cref="OrtValue"/>
    /// on completion, cancellation, or error.
    /// </summary>
    public void RunLmStep(
        InferenceSession session,
        RunOptions runOptions,
        string[] inputNames,
        string[] outputNames,
        ReadOnlySpan<int> textIds,
        float[]? voicePromptData,
        int voiceFrames,
        int pastSeqLen,
        int pastAudioFrames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int textLen = textIds.Length;
        int stepSeqLen = checked(voiceFrames + textLen + _blockFrames);
        int nextSeqLen = checked(pastSeqLen + stepSeqLen);
        int nextAudioFrames = checked(pastAudioFrames + _blockFrames);

        if (nextSeqLen > _seqCapacity || nextAudioFrames > _frameCapacity)
            throw new InvalidOperationException(
                $"PhononKvSlab capacity exceeded (seq {nextSeqLen}/{_seqCapacity}, frames {nextAudioFrames}/{_frameCapacity}).");

        // Populate input_ids and position_ids in-place without allocating.
        for (int i = 0; i < textLen; i++)
            _inputIdsBuf[i] = textIds[i];

        for (int i = 0; i < stepSeqLen; i++)
            _positionIdsBuf[i] = pastSeqLen + i;

        float[][] readKv = _readBank == 0 ? _kvBankA : _kvBankB;
        float[][] writeKv = _readBank == 0 ? _kvBankB : _kvBankA;
        float[] readPastLat = _readBank == 0 ? _pastLatentsBankA : _pastLatentsBankB;
        float[] writePastLat = _readBank == 0 ? _pastLatentsBankB : _pastLatentsBankA;

        int kvTensorCount = _numLayers * 2;
        OrtValue[] inputs = _stepInputs;
        OrtValue[] outputs = _stepOutputs;

        try
        {
            // Inputs (ordered to match PhononLmInputNames):
            // 0: input_ids [1, textLen]
            _inputIdsShape[1] = textLen;
            inputs[0] = Track(CreateMemoryTensor(_inputIdsBuf, textLen, _inputIdsShape));

            // 1: audio_prompt_latents [1, voiceFrames, voiceDim]
            if (voiceFrames > 0 && voicePromptData is not null)
            {
                _voicePromptShape[1] = voiceFrames;
                inputs[1] = Track(CreateMemoryTensor(voicePromptData, checked(voiceFrames * _voiceDim), _voicePromptShape));
            }
            else
            {
                _voicePromptShape[1] = 0L;
                inputs[1] = Track(CreateMemoryTensor(_emptyVoiceBuf, 0, _voicePromptShape));
            }

            // 2: attention_mask [1, nextSeqLen]
            _attentionMaskShape[1] = nextSeqLen;
            inputs[2] = Track(CreateMemoryTensor(_attentionMaskBuf, nextSeqLen, _attentionMaskShape));

            // 3: position_ids [1, stepSeqLen]
            _positionIdsShape[1] = stepSeqLen;
            inputs[3] = Track(CreateMemoryTensor(_positionIdsBuf, stepSeqLen, _positionIdsShape));

            // 4: past_key_values.audio_latents [1, pastAudioFrames, latentDim]
            _pastLatentsShape[1] = pastAudioFrames;
            inputs[4] = Track(CreateMemoryTensor(readPastLat, checked(pastAudioFrames * _latentDim), _pastLatentsShape));

            // 5: noise [1, blockFrames, latentDim]
            inputs[5] = Track(CreateMemoryTensor(_noiseBuf, checked(_blockFrames * _latentDim), _noiseShape));

            // 6..: past_key_values.{l}.{key,value} [1, numHeads, pastSeqLen, headDim]
            int pastKvLen = checked(_numHeads * pastSeqLen * _headDim);
            _pastKvShape[2] = pastSeqLen;
            for (int t = 0; t < kvTensorCount; t++)
                inputs[6 + t] = Track(CreateMemoryTensor(readKv[t], pastKvLen, _pastKvShape));

            // Pre-allocated outputs (ordered to match PhononLmOutputNames):
            // 0: audio_latents [1, nextAudioFrames, latentDim]
            int nextLatLen = checked(nextAudioFrames * _latentDim);
            _nextLatentsShape[1] = nextAudioFrames;
            outputs[0] = Track(CreateMemoryTensor(_audioLatentsOut, nextLatLen, _nextLatentsShape));

            // 1: present.audio_latents [1, nextAudioFrames, latentDim]
            outputs[1] = Track(CreateMemoryTensor(writePastLat, nextLatLen, _nextLatentsShape));

            // 2: eos_logits [1, blockFrames]
            outputs[2] = Track(CreateMemoryTensor(_eosLogitsOut, _blockFrames, _eosLogitsShape));

            // 3..: present.{l}.{key,value} [1, numHeads, nextSeqLen, headDim]
            int nextKvLen = checked(_numHeads * nextSeqLen * _headDim);
            _nextKvShape[2] = nextSeqLen;
            for (int t = 0; t < kvTensorCount; t++)
                outputs[3 + t] = Track(CreateMemoryTensor(writeKv[t], nextKvLen, _nextKvShape));

            session.Run(runOptions, inputNames, inputs, outputNames, outputs);

            // Commit ping-pong bank swap only after ORT Run completes cleanly.
            _readBank = 1 - _readBank;
            Interlocked.Increment(ref _totalStepsExecuted);
        }
        finally
        {
            DisposeTracked(inputs);
            DisposeTracked(outputs);
        }
    }

    /// <summary>
    /// Create a zero-copy <see cref="OrtValue"/> over a prefix slice of a pinned managed array.
    /// Exposed internally for zero-copy Mimi decode inputs and unit tests.
    /// </summary>
    internal static OrtValue CreateMemoryTensor<T>(T[] buffer, int count, long[] shape) where T : unmanaged =>
        OrtValue.CreateTensorValueFromMemory(
            OrtMemoryInfo.DefaultInstance,
            new Memory<T>(buffer, 0, count),
            shape);

    private OrtValue Track(OrtValue value)
    {
        Interlocked.Increment(ref _activeOrtValues);
        return value;
    }

    private void DisposeTracked(OrtValue[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            OrtValue? v = values[i];
            if (v is null) continue;
            values[i] = null!;
            try { v.Dispose(); }
            finally { Interlocked.Decrement(ref _activeOrtValues); }
        }
    }

    private static (float[][] A, float[][] B) AllocateKvBanks(int numLayers, int numHeads, int seqCapacity, int headDim)
    {
        int count = numLayers * 2;
        int elems = checked(numHeads * seqCapacity * headDim);
        var a = new float[count][];
        var b = new float[count][];
        for (int i = 0; i < count; i++)
        {
            a[i] = GC.AllocateArray<float>(elems, pinned: true);
            b[i] = GC.AllocateArray<float>(elems, pinned: true);
        }
        return (a, b);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _kvBankA = [];
        _kvBankB = [];
        _pastLatentsBankA = [];
        _pastLatentsBankB = [];
        _audioLatentsOut = [];
        _eosLogitsOut = [];
        _noiseBuf = [];
        _positionIdsBuf = [];
        _attentionMaskBuf = [];
        _inputIdsBuf = [];
        _emptyVoiceBuf = [];
        _stepInputs = [];
        _stepOutputs = [];
    }
}
