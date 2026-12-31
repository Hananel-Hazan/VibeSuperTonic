using System.Buffers;

namespace VibeSuperTonic.Core.Audio;

/// <summary>
/// Stateful streaming DSP chain for incremental block synthesis (e.g. Phonon 31M
/// ~640 ms blocks):
/// <list type="number">
///   <item><b>Lead-only-on-onset silence trim</b> — trims excess leading silence once
///   at speech onset and never touches mid-sentence pauses on subsequent blocks.</item>
///   <item><b>Trailing-quiet-only holdback until EOS</b> — emits every spoken frame
///   immediately with zero added latency, holds only trailing quiet frames across block
///   boundaries (re-emitting them seamlessly if speech resumes), and trims trailing
///   silence strictly on <see cref="Flush"/>.</item>
///   <item><b>Persistent <see cref="Sonic"/> time-stretcher</b> — preserves pitch-period
///   and overlap-add state continuously across block seams (zero 640 ms clicks).</item>
///   <item><b>Stateful 4-tap Catmull-Rom cubic resampler</b> — preserves 4-tap lookbehind
///   and global sample phase across blocks for bit-exact parity with batch
///   <see cref="PitchShift"/>.</item>
///   <item><b>Saturating gain</b> via <see cref="SpeechRate.ApplyGain(short[], float)"/>.</item>
/// </list>
/// </summary>
public sealed class StreamingChunkPostProcessor : IDisposable
{
    private const double UnityTolerance = 0.001;

    private readonly int _sourceRate;
    private readonly int _targetRate;
    private readonly float _gain;
    private readonly int _frameSamples;

    // Stage 1: lead trim
    private readonly int _keepLeadSamples;
    private readonly int _maxUnresolvedLeadSamples;
    private readonly PcmRingBuffer? _leadBuf;
    private bool _leadResolved;
    private int _leadScannedFrames;

    // Stage 2: trailing holdback
    private readonly int _keepTrailSamples;
    private readonly int _maxTrailHoldbackSamples;
    private readonly PcmRingBuffer? _trailBuf;
    private bool _sawSpeech;

    // Stage 3: persistent Sonic
    private readonly bool _useSonic;
    private readonly double _sonicFactor;
    private readonly int _minGripSamples;
    private Sonic? _sonic;
    private PcmRingBuffer? _sonicGripBuf;
    private long _sonicInputTotal;
    private short[]? _sonicDrainScratch;

    // Stage 4: stateful 4-tap Catmull-Rom resampler
    private readonly bool _useResample;
    private readonly double _resampleFactor;
    private readonly PcmRingBuffer? _resampleBuf;
    private long _resampleBaseIndex;
    private long _nextOutIndex;

    // Reusable pooled output accumulator
    private readonly PcmRingBuffer _outputBuf = new();

    private bool _flushed;
    private bool _sonicBypassedOnFlush;
    private bool _disposed;

    /// <summary>Leading silence samples trimmed at stream onset.</summary>
    public int TrimmedLeadSamples { get; private set; }

    /// <summary>Total raw input samples accepted via <see cref="ProcessBlock"/>.</summary>
    public long TotalInputSamples { get; private set; }

    /// <summary>Total post-processed output samples emitted across all calls.</summary>
    public long TotalOutputSamples { get; private set; }

    /// <summary>Target output sample rate in Hz.</summary>
    public int OutputSampleRate => _targetRate;

    /// <summary>
    /// Deterministic ratio of post-DSP output samples per post-lead-trim raw input
    /// sample (<c>targetRate / (sourceRate * stretchFactor)</c> when Sonic and
    /// resampling are active, accounting for unity tolerances and short-chunk grip bypass).
    /// </summary>
    public double EffectiveOutputScale =>
        (_useSonic && !_sonicBypassedOnFlush ? 1.0 / _sonicFactor : 1.0)
        * (_useResample ? 1.0 / _resampleFactor : 1.0);

    /// <summary>
    /// Map a chunk-relative raw source-rate input frame index into its expected
    /// chunk-relative post-DSP output frame index across leading-silence trim,
    /// Sonic time-stretch, pitch shift, and resampling.
    /// </summary>
    public long MapInputFrameToOutputFrame(long rawInputFrame)
    {
        long shifted = Math.Max(0L, rawInputFrame - TrimmedLeadSamples);
        return Math.Max(0L, (long)Math.Round(shifted * EffectiveOutputScale));
    }

    public StreamingChunkPostProcessor(
        int sourceRate,
        int targetRate,
        double stretchFactor = 1.0,
        double pitchSemitones = 0.0,
        float gain = 1.0f,
        int keepLeadMs = -1,
        int keepTrailMs = -1)
    {
        double clampedPitch = double.IsFinite(pitchSemitones)
            ? Math.Clamp(pitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones)
            : 0.0;
        double pitchFactor = PitchShift.SemitonesToFactor(clampedPitch);
        PitchShift.ValidateApplyArgs(stretchFactor, pitchFactor, sourceRate);

        _sourceRate = sourceRate;
        _targetRate = targetRate > 0 ? targetRate : sourceRate;
        _gain = gain;
        _frameSamples = Math.Max(1, sourceRate / 100);

        if (keepLeadMs >= 0)
        {
            _keepLeadSamples = (int)Math.Min((long)sourceRate * keepLeadMs / 1000, int.MaxValue);
            // Keep up to 2 s of pure-silence prefix before capping so short all-silence
            // chunks come back unchanged like EdgeSilence.Trim while pathological
            // unbounded silence stays memory-bounded.
            _maxUnresolvedLeadSamples = Math.Max(_keepLeadSamples + _frameSamples * 4, sourceRate * 2);
            _leadBuf = new PcmRingBuffer();
            _leadResolved = false;
        }
        else
        {
            _keepLeadSamples = -1;
            _leadResolved = true;
        }

        if (keepTrailMs >= 0)
        {
            _keepTrailSamples = (int)Math.Min((long)sourceRate * keepTrailMs / 1000, int.MaxValue);
            _maxTrailHoldbackSamples = Math.Max(_keepTrailSamples + _frameSamples * 4, sourceRate * 5);
            _trailBuf = new PcmRingBuffer();
        }
        else
        {
            _keepTrailSamples = -1;
        }

        double rateFactor = _sourceRate != _targetRate
            ? (double)_sourceRate / _targetRate
            : 1.0;

        bool noPitch = Math.Abs(pitchFactor - 1.0) < UnityTolerance;
        _sonicFactor = noPitch ? stretchFactor : stretchFactor / pitchFactor;
        _useSonic = Math.Abs(_sonicFactor - 1.0) >= UnityTolerance;
        _minGripSamples = Sonic.MinGripSamples(_sourceRate);
        if (_useSonic)
        {
            _sonic = new Sonic(_sourceRate, (float)_sonicFactor);
            _sonicGripBuf = new PcmRingBuffer();
        }

        _resampleFactor = pitchFactor * rateFactor;
        _useResample = Math.Abs(_resampleFactor - 1.0) >= UnityTolerance;
        if (_useResample)
        {
            _resampleBuf = new PcmRingBuffer();
        }
    }

    /// <summary>
    /// Feed the next block of raw source-rate PCM and return any post-processed
    /// target-rate PCM ready for immediate playback. May return an empty array
    /// while waiting for Sonic grip or speech onset.
    /// </summary>
    public short[] ProcessBlock(ReadOnlySpan<short> pcm)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_flushed)
            throw new InvalidOperationException("StreamingChunkPostProcessor has already been flushed.");
        if (pcm.IsEmpty) return [];

        TotalInputSamples += pcm.Length;

        _outputBuf.Clear();
        PushLead(pcm, _outputBuf);
        return FinalizeBlock(_outputBuf);
    }

    /// <summary>
    /// Signal end-of-stream: trim any held trailing silence to <c>keepTrailMs</c>,
    /// flush persistent Sonic and stateful Catmull-Rom resampler tails, and return
    /// the final post-processed samples. Idempotent on subsequent calls.
    /// </summary>
    public short[] Flush()
    {
        if (_flushed || _disposed) return [];
        _flushed = true;

        _outputBuf.Clear();

        try
        {
            // 1. Flush unresolved leading buffer (all-silence stream).
            if (!_leadResolved && _leadBuf is { Count: > 0 })
            {
                ForwardBufferSlice(_leadBuf, 0, _leadBuf.Count, _outputBuf, PushTrail);
                _leadBuf.Dispose();
                _leadResolved = true;
            }

            // 2. Flush trailing holdback: trim trailing quiet frames down to keepTrailSamples
            //    if speech was seen and at least one whole trailing quiet frame sits in _trailBuf;
            //    otherwise preserve all-silence or a sub-frame (< 10 ms) tail right after loud speech
            //    unchanged (matching EdgeSilence.FindBounds hi == frames).
            if (_trailBuf is { Count: > 0 })
            {
                int keepCount = _sawSpeech && _trailBuf.Count >= _frameSamples
                    ? Math.Min(_trailBuf.Count, _keepTrailSamples)
                    : _trailBuf.Count;
                if (keepCount > 0)
                    ForwardBufferSlice(_trailBuf, 0, keepCount, _outputBuf, PushSonic);
                _trailBuf.Dispose();
            }

            // 3. Flush persistent Sonic (or bypass short grip buffer if total < MinGripSamples).
            if (_useSonic)
            {
                if (_sonicGripBuf is not null)
                {
                    _sonicBypassedOnFlush = true;
                    if (_sonicGripBuf.Count > 0)
                        ForwardBufferSlice(_sonicGripBuf, 0, _sonicGripBuf.Count, _outputBuf, PushResample);
                    _sonicGripBuf.Dispose();
                    _sonicGripBuf = null;
                }
                else if (_sonicInputTotal > 0)
                {
                    // Compute flush tail strictly from the real samples currently buffered inside
                    // Sonic (NumInputSamples), NOT cumulative (inputTotal/factor - emitted), so
                    // tiny integer-truncation drift over long utterances can neither truncate the
                    // final syllable on slowdown nor leak silence padding on speedup.
                    int pendingInput = _sonic!.NumInputSamples;
                    int beforeFlushOut = _sonic.NumOutputSamples;
                    _sonic.Flush();
                    int producedByFlush = _sonic.NumOutputSamples - beforeFlushOut;
                    double rawExpectedTail = pendingInput / _sonicFactor;
                    int expectedTail = rawExpectedTail >= int.MaxValue ? int.MaxValue : (int)Math.Round(rawExpectedTail);
                    int toRead = beforeFlushOut + Math.Min(producedByFlush, expectedTail);
                    if (toRead > 0)
                    {
                        DrainSonic(toRead, _outputBuf);
                    }
                }
            }

            // 4. Flush stateful Catmull-Rom resampler.
            if (_useResample && _resampleBuf is not null)
            {
                FlushResampler(_outputBuf);
            }

            return FinalizeBlock(_outputBuf);
        }
        finally
        {
            ReleasePooledBuffers();
        }
    }

    /// <summary>
    /// Reset state and return all pooled scratch buffers so this instance can be reused.
    /// </summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReleasePooledBuffers();

        TrimmedLeadSamples = 0;
        TotalInputSamples = 0;
        TotalOutputSamples = 0;
        _flushed = false;
        _sonicBypassedOnFlush = false;
        _leadResolved = _keepLeadSamples < 0;
        _leadScannedFrames = 0;
        _sawSpeech = false;
        _sonicInputTotal = 0;
        _resampleBaseIndex = 0;
        _nextOutIndex = 0;

        if (_useSonic)
        {
            _sonic = new Sonic(_sourceRate, (float)_sonicFactor);
            _sonicGripBuf ??= new PcmRingBuffer();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleasePooledBuffers();
    }

    private void ReleasePooledBuffers()
    {
        _leadBuf?.Dispose();
        _trailBuf?.Dispose();
        _sonicGripBuf?.Dispose();
        _resampleBuf?.Dispose();
        _outputBuf.Dispose();

        short[]? drain = _sonicDrainScratch;
        if (drain is not null)
        {
            _sonicDrainScratch = null;
            ArrayPool<short>.Shared.Return(drain);
        }
    }

    private short[] FinalizeBlock(PcmRingBuffer output)
    {
        if (output.Count == 0) return [];
        var result = new short[output.Count];
        output.CopyTo(0, result.Length, result);
        output.Clear();
        SpeechRate.ApplyGain(result, _gain);
        TotalOutputSamples += result.Length;
        return result;
    }

    private static void ForwardBufferSlice(
        PcmRingBuffer buf,
        int offset,
        int count,
        PcmRingBuffer output,
        Action<ReadOnlySpan<short>, PcmRingBuffer> target)
    {
        if (count <= 0) return;
        buf.GetSegments(offset, count, out var first, out var second);
        if (second.IsEmpty)
        {
            target(first, output);
            return;
        }

        short[] scratch = ArrayPool<short>.Shared.Rent(count);
        try
        {
            first.CopyTo(scratch);
            second.CopyTo(scratch.AsSpan(first.Length));
            target(scratch.AsSpan(0, count), output);
        }
        finally
        {
            ArrayPool<short>.Shared.Return(scratch);
        }
    }

    // --------------------------------------------------------- Stage 1: Lead trim

    private void PushLead(ReadOnlySpan<short> pcm, PcmRingBuffer output)
    {
        if (_leadResolved)
        {
            PushTrail(pcm, output);
            return;
        }

        var buf = _leadBuf!;
        buf.Write(pcm);

        int totalFrames = buf.Count / _frameSamples;
        int onsetFrame = -1;
        short[]? rentedFrame = _frameSamples > 1024 ? ArrayPool<short>.Shared.Rent(_frameSamples) : null;
        Span<short> frameScratch = rentedFrame is not null
            ? rentedFrame.AsSpan(0, _frameSamples)
            : stackalloc short[_frameSamples];

        try
        {
            for (int f = _leadScannedFrames; f < totalFrames; f++)
            {
                if (!EdgeSilence.IsQuiet(buf.ReadSlice(f * _frameSamples, _frameSamples, frameScratch)))
                {
                    onsetFrame = f;
                    break;
                }
            }
        }
        finally
        {
            if (rentedFrame is not null)
                ArrayPool<short>.Shared.Return(rentedFrame);
        }

        if (onsetFrame >= 0)
        {
            int speechStart = onsetFrame * _frameSamples;
            int drop = Math.Max(0, speechStart - _keepLeadSamples);
            TrimmedLeadSamples += drop;
            _leadResolved = true;
            _sawSpeech = true;

            // The kept leading cushion precedes confirmed speech, so it can never be
            // trailing silence. Emit it directly to Sonic and forward speechStart.. to
            // PushTrail so PushTrail stays 100% aligned with the 10 ms frame grid.
            if (speechStart > drop)
                ForwardBufferSlice(buf, drop, speechStart - drop, output, PushSonic);
            if (buf.Count > speechStart)
                ForwardBufferSlice(buf, speechStart, buf.Count - speechStart, output, PushTrail);
            buf.Dispose();
            return;
        }

        _leadScannedFrames = totalFrames;

        // Bound memory if a stream produces extended silence before any speech.
        if (buf.Count > _maxUnresolvedLeadSamples)
        {
            int excess = buf.Count - _keepLeadSamples;
            int dropFrames = excess / _frameSamples;
            int drop = dropFrames * _frameSamples;
            if (drop > 0)
            {
                buf.Discard(drop);
                TrimmedLeadSamples += drop;
                _leadScannedFrames = Math.Max(0, _leadScannedFrames - dropFrames);
            }
        }
    }

    // --------------------------------------------------- Stage 2: Trailing holdback

    private void PushTrail(ReadOnlySpan<short> pcm, PcmRingBuffer output)
    {
        if (pcm.IsEmpty) return;
        if (_keepTrailSamples < 0)
        {
            PushSonic(pcm, output);
            return;
        }

        var buf = _trailBuf!;
        buf.Write(pcm);

        int totalFrames = buf.Count / _frameSamples;
        int lastSpeechFrame = -1;
        short[]? rentedFrame = _frameSamples > 1024 ? ArrayPool<short>.Shared.Rent(_frameSamples) : null;
        Span<short> frameScratch = rentedFrame is not null
            ? rentedFrame.AsSpan(0, _frameSamples)
            : stackalloc short[_frameSamples];

        try
        {
            for (int f = totalFrames - 1; f >= 0; f--)
            {
                if (!EdgeSilence.IsQuiet(buf.ReadSlice(f * _frameSamples, _frameSamples, frameScratch)))
                {
                    lastSpeechFrame = f;
                    break;
                }
            }
        }
        finally
        {
            if (rentedFrame is not null)
                ArrayPool<short>.Shared.Return(rentedFrame);
        }

        if (lastSpeechFrame >= 0)
        {
            _sawSpeech = true;
            int emitCount = (lastSpeechFrame + 1) * _frameSamples;
            ForwardBufferSlice(buf, 0, emitCount, output, PushSonic);
            buf.Discard(emitCount);
            return;
        }

        // Bound memory on long silence while keeping at least keepTrailSamples.
        if (buf.Count > _maxTrailHoldbackSamples)
        {
            int keep = Math.Max(_keepTrailSamples, _frameSamples);
            int emit = ((buf.Count - keep) / _frameSamples) * _frameSamples;
            if (emit > 0)
            {
                ForwardBufferSlice(buf, 0, emit, output, PushSonic);
                buf.Discard(emit);
            }
        }
    }

    // --------------------------------------------------- Stage 3: Persistent Sonic

    private void PushSonic(ReadOnlySpan<short> pcm, PcmRingBuffer output)
    {
        if (pcm.IsEmpty) return;
        if (!_useSonic)
        {
            PushResample(pcm, output);
            return;
        }

        _sonicInputTotal += pcm.Length;

        if (_sonicGripBuf is not null)
        {
            _sonicGripBuf.Write(pcm);
            if (_sonicGripBuf.Count < _minGripSamples) return;

            _sonicGripBuf.GetSegments(0, _sonicGripBuf.Count, out var g1, out var g2);
            if (g2.IsEmpty)
            {
                _sonic!.WriteSamples(g1);
            }
            else
            {
                short[] tmp = ArrayPool<short>.Shared.Rent(_sonicGripBuf.Count);
                try
                {
                    g1.CopyTo(tmp);
                    g2.CopyTo(tmp.AsSpan(g1.Length));
                    _sonic!.WriteSamples(tmp.AsSpan(0, _sonicGripBuf.Count));
                }
                finally
                {
                    ArrayPool<short>.Shared.Return(tmp);
                }
            }
            _sonicGripBuf.Dispose();
            _sonicGripBuf = null;
        }
        else
        {
            _sonic!.WriteSamples(pcm);
        }

        int avail = _sonic.NumOutputSamples;
        if (avail > 0)
        {
            DrainSonic(avail, output);
        }
    }

    private void DrainSonic(int count, PcmRingBuffer output)
    {
        if (_sonicDrainScratch is null || _sonicDrainScratch.Length < count)
        {
            if (_sonicDrainScratch is not null)
                ArrayPool<short>.Shared.Return(_sonicDrainScratch);
            _sonicDrainScratch = ArrayPool<short>.Shared.Rent(Math.Max(count, 1024));
        }

        int written = 0;
        while (written < count)
        {
            int read = _sonic!.ReadSamples(_sonicDrainScratch, written, count - written);
            if (read <= 0) break;
            written += read;
        }

        if (written > 0)
        {
            PushResample(_sonicDrainScratch.AsSpan(0, written), output);
        }
    }

    // ----------------------------------------- Stage 4: Stateful Catmull-Rom resample

    private void PushResample(ReadOnlySpan<short> pcm, PcmRingBuffer output)
    {
        if (pcm.IsEmpty) return;
        if (!_useResample)
        {
            output.Write(pcm);
            return;
        }

        var buf = _resampleBuf!;
        buf.Write(pcm);

        long availableEnd = _resampleBaseIndex + buf.Count;

        while (true)
        {
            double pos = _nextOutIndex * _resampleFactor;
            long j = (long)pos;
            if (j + 2 >= availableEnd) break;

            int i0 = (int)(Math.Max(0, j - 1) - _resampleBaseIndex);
            int i1 = (int)(j - _resampleBaseIndex);
            int i2 = (int)(j + 1 - _resampleBaseIndex);
            int i3 = (int)(j + 2 - _resampleBaseIndex);
            output.WriteSample(PitchShift.CatmullRomSample(buf[i0], buf[i1], buf[i2], buf[i3], pos - j));
            _nextOutIndex++;
        }

        // Keep one lookbehind sample before the next integer position j.
        long nextJ = (long)(_nextOutIndex * _resampleFactor);
        long keepFrom = Math.Max(_resampleBaseIndex, nextJ - 1);
        int drop = (int)Math.Min(keepFrom - _resampleBaseIndex, buf.Count);
        if (drop > 0)
        {
            buf.Discard(drop);
            _resampleBaseIndex += drop;
        }
    }

    private void FlushResampler(PcmRingBuffer output)
    {
        var buf = _resampleBuf!;
        long totalIn = _resampleBaseIndex + buf.Count;
        if (totalIn == 0) return;

        // Match PitchShift.ResampleSpan: inputs too short to resample pass through verbatim.
        if (totalIn < 2 || (_nextOutIndex == 0 && totalIn / _resampleFactor < 2))
        {
            buf.GetSegments(0, buf.Count, out var s1, out var s2);
            output.Write(s1);
            output.Write(s2);
            buf.Dispose();
            return;
        }

        double rawTotalOut = totalIn / _resampleFactor;
        long totalOut = rawTotalOut >= Array.MaxLength ? Array.MaxLength : (long)Math.Round(rawTotalOut);
        if (totalOut < 2 && _nextOutIndex == 0)
        {
            buf.GetSegments(0, buf.Count, out var s1, out var s2);
            output.Write(s1);
            output.Write(s2);
            buf.Dispose();
            return;
        }

        long last = totalIn - 1;
        while (_nextOutIndex < totalOut)
        {
            double pos = _nextOutIndex * _resampleFactor;
            long j = pos >= last ? last : (long)pos;
            double frac = pos >= last ? 0.0 : pos - j;

            int i0 = (int)(Math.Max(_resampleBaseIndex, Math.Max(0, j - 1)) - _resampleBaseIndex);
            int i1 = (int)(j - _resampleBaseIndex);
            int i2 = (int)(Math.Min(j + 1, last) - _resampleBaseIndex);
            int i3 = (int)(Math.Min(j + 2, last) - _resampleBaseIndex);
            output.WriteSample(PitchShift.CatmullRomSample(buf[i0], buf[i1], buf[i2], buf[i3], frac));
            _nextOutIndex++;
        }

        buf.Dispose();
    }

    /// <summary>
    /// <see cref="ArrayPool{T}"/>-backed circular PCM sample ring buffer eliminating O(N)
    /// <c>List.RemoveRange(0, ...)</c> shifts across streaming DSP stages.
    /// </summary>
    private sealed class PcmRingBuffer : IDisposable
    {
        private short[]? _buf;
        private int _head;
        private int _count;

        public int Count => _count;

        public short this[int index]
        {
            get
            {
                int idx = _head + index;
                int cap = _buf!.Length;
                if (idx >= cap) idx -= cap;
                return _buf[idx];
            }
        }

        public void WriteSample(short sample)
        {
            EnsureCapacity(_count + 1);
            int cap = _buf!.Length;
            int tail = _head + _count;
            if (tail >= cap) tail -= cap;
            _buf[tail] = sample;
            _count++;
        }

        public void Write(ReadOnlySpan<short> src)
        {
            if (src.IsEmpty) return;
            EnsureCapacity(_count + src.Length);
            int cap = _buf!.Length;
            int tail = _head + _count;
            if (tail >= cap) tail -= cap;

            int firstSpace = cap - tail;
            if (src.Length <= firstSpace)
            {
                src.CopyTo(_buf.AsSpan(tail));
            }
            else
            {
                src[..firstSpace].CopyTo(_buf.AsSpan(tail));
                src[firstSpace..].CopyTo(_buf.AsSpan(0));
            }
            _count += src.Length;
        }

        public void Discard(int count)
        {
            if (count <= 0) return;
            if (count >= _count)
            {
                _head = 0;
                _count = 0;
                return;
            }
            _head += count;
            if (_head >= _buf!.Length) _head -= _buf.Length;
            _count -= count;
        }

        public void Clear()
        {
            _head = 0;
            _count = 0;
        }

        public void GetSegments(int offset, int count, out ReadOnlySpan<short> first, out ReadOnlySpan<short> second)
        {
            if (count <= 0 || _buf is null)
            {
                first = ReadOnlySpan<short>.Empty;
                second = ReadOnlySpan<short>.Empty;
                return;
            }
            int cap = _buf.Length;
            int start = _head + offset;
            if (start >= cap) start -= cap;
            int firstLen = Math.Min(count, cap - start);
            first = _buf.AsSpan(start, firstLen);
            int rem = count - firstLen;
            second = rem > 0 ? _buf.AsSpan(0, rem) : ReadOnlySpan<short>.Empty;
        }

        public ReadOnlySpan<short> ReadSlice(int offset, int count, Span<short> scratch)
        {
            GetSegments(offset, count, out var first, out var second);
            if (second.IsEmpty) return first;
            first.CopyTo(scratch);
            second.CopyTo(scratch[first.Length..]);
            return scratch[..count];
        }

        public void CopyTo(int offset, int count, Span<short> dest)
        {
            GetSegments(offset, count, out var first, out var second);
            first.CopyTo(dest);
            if (!second.IsEmpty)
                second.CopyTo(dest[first.Length..]);
        }

        public void Dispose()
        {
            short[]? buf = _buf;
            _buf = null;
            _head = 0;
            _count = 0;
            if (buf is not null)
                ArrayPool<short>.Shared.Return(buf);
        }

        private void EnsureCapacity(int needed)
        {
            if (_buf is not null && needed <= _buf.Length) return;

            int minSize = Math.Max(1024, _buf is not null ? _buf.Length * 2 : 0);
            int target = Math.Max(minSize, needed);
            short[] next = ArrayPool<short>.Shared.Rent(target);
            if (_count > 0 && _buf is not null)
                CopyTo(0, _count, next);
            if (_buf is not null)
                ArrayPool<short>.Shared.Return(_buf);
            _buf = next;
            _head = 0;
        }
    }
}
