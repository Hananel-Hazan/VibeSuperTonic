using System.Runtime.InteropServices;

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
public sealed class StreamingChunkPostProcessor
{
    private const double UnityTolerance = 0.001;

    private readonly int _sourceRate;
    private readonly int _targetRate;
    private readonly float _gain;
    private readonly int _frameSamples;

    // Stage 1: lead trim
    private readonly int _keepLeadSamples;
    private readonly int _maxUnresolvedLeadSamples;
    private readonly List<short>? _leadBuf;
    private bool _leadResolved;
    private int _leadScannedFrames;

    // Stage 2: trailing holdback
    private readonly int _keepTrailSamples;
    private readonly int _maxTrailHoldbackSamples;
    private readonly List<short>? _trailBuf;
    private bool _sawSpeech;

    // Stage 3: persistent Sonic
    private readonly bool _useSonic;
    private readonly double _sonicFactor;
    private readonly int _minGripSamples;
    private readonly Sonic? _sonic;
    private List<short>? _sonicGripBuf;
    private long _sonicInputTotal;
    private short[]? _sonicDrainScratch;

    // Stage 4: stateful 4-tap Catmull-Rom resampler
    private readonly bool _useResample;
    private readonly double _resampleFactor;
    private readonly List<short>? _resampleBuf;
    private long _resampleBaseIndex;
    private long _nextOutIndex;

    private bool _flushed;
    private bool _sonicBypassedOnFlush;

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
            _leadBuf = [];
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
            _trailBuf = [];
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
            _sonicGripBuf = new List<short>(_minGripSamples);
        }

        _resampleFactor = pitchFactor * rateFactor;
        _useResample = Math.Abs(_resampleFactor - 1.0) >= UnityTolerance;
        if (_useResample)
        {
            _resampleBuf = [];
        }
    }

    /// <summary>
    /// Feed the next block of raw source-rate PCM and return any post-processed
    /// target-rate PCM ready for immediate playback. May return an empty array
    /// while waiting for Sonic grip or speech onset.
    /// </summary>
    public short[] ProcessBlock(ReadOnlySpan<short> pcm)
    {
        if (_flushed)
            throw new InvalidOperationException("StreamingChunkPostProcessor has already been flushed.");
        if (pcm.IsEmpty) return [];

        TotalInputSamples += pcm.Length;

        var output = new List<short>();
        PushLead(pcm, output);
        return FinalizeBlock(output);
    }

    /// <summary>
    /// Signal end-of-stream: trim any held trailing silence to <c>keepTrailMs</c>,
    /// flush persistent Sonic and stateful Catmull-Rom resampler tails, and return
    /// the final post-processed samples. Idempotent on subsequent calls.
    /// </summary>
    public short[] Flush()
    {
        if (_flushed) return [];
        _flushed = true;

        var output = new List<short>();

        // 1. Flush unresolved leading buffer (all-silence stream).
        if (!_leadResolved && _leadBuf is { Count: > 0 })
        {
            PushTrail(CollectionsMarshal.AsSpan(_leadBuf), output);
            _leadBuf.Clear();
            _leadResolved = true;
        }

        // 2. Flush trailing holdback: trim trailing quiet frames down to keepTrailSamples
        //    if speech was seen and at least one whole trailing quiet frame sits in _trailBuf;
        //    otherwise preserve all-silence or a sub-frame (< 10 ms) tail right after loud speech
        //    unchanged (matching EdgeSilence.FindBounds hi == frames).
        if (_trailBuf is { Count: > 0 })
        {
            var trailSpan = CollectionsMarshal.AsSpan(_trailBuf);
            if (_sawSpeech && trailSpan.Length >= _frameSamples)
            {
                int keep = Math.Min(trailSpan.Length, _keepTrailSamples);
                if (keep > 0)
                    PushSonic(trailSpan[..keep], output);
            }
            else
            {
                PushSonic(trailSpan, output);
            }
            _trailBuf.Clear();
        }

        // 3. Flush persistent Sonic (or bypass short grip buffer if total < MinGripSamples).
        if (_useSonic)
        {
            if (_sonicGripBuf is not null)
            {
                _sonicBypassedOnFlush = true;
                if (_sonicGripBuf.Count > 0)
                    PushResample(CollectionsMarshal.AsSpan(_sonicGripBuf), output);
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
                    DrainSonic(toRead, output);
                }
            }
        }

        // 4. Flush stateful Catmull-Rom resampler.
        if (_useResample && _resampleBuf is not null)
        {
            FlushResampler(output);
        }

        return FinalizeBlock(output);
    }

    private short[] FinalizeBlock(List<short> output)
    {
        if (output.Count == 0) return [];
        var result = output.ToArray();
        SpeechRate.ApplyGain(result, _gain);
        TotalOutputSamples += result.Length;
        return result;
    }

    // --------------------------------------------------------- Stage 1: Lead trim

    private void PushLead(ReadOnlySpan<short> pcm, List<short> output)
    {
        if (_leadResolved)
        {
            PushTrail(pcm, output);
            return;
        }

        var buf = _leadBuf!;
        buf.AddRange(pcm);

        var span = CollectionsMarshal.AsSpan(buf);
        int totalFrames = span.Length / _frameSamples;
        int onsetFrame = -1;
        for (int f = _leadScannedFrames; f < totalFrames; f++)
        {
            if (!EdgeSilence.IsQuiet(span.Slice(f * _frameSamples, _frameSamples)))
            {
                onsetFrame = f;
                break;
            }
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
                PushSonic(span[drop..speechStart], output);
            PushTrail(span[speechStart..], output);
            buf.Clear();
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
                buf.RemoveRange(0, drop);
                TrimmedLeadSamples += drop;
                _leadScannedFrames = Math.Max(0, _leadScannedFrames - dropFrames);
            }
        }
    }

    // --------------------------------------------------- Stage 2: Trailing holdback

    private void PushTrail(ReadOnlySpan<short> pcm, List<short> output)
    {
        if (pcm.IsEmpty) return;
        if (_keepTrailSamples < 0)
        {
            PushSonic(pcm, output);
            return;
        }

        var buf = _trailBuf!;
        buf.AddRange(pcm);

        var span = CollectionsMarshal.AsSpan(buf);
        int totalFrames = span.Length / _frameSamples;
        int lastSpeechFrame = -1;
        for (int f = totalFrames - 1; f >= 0; f--)
        {
            if (!EdgeSilence.IsQuiet(span.Slice(f * _frameSamples, _frameSamples)))
            {
                lastSpeechFrame = f;
                break;
            }
        }

        if (lastSpeechFrame >= 0)
        {
            _sawSpeech = true;
            int emitCount = (lastSpeechFrame + 1) * _frameSamples;
            PushSonic(span[..emitCount], output);
            buf.RemoveRange(0, emitCount);
            return;
        }

        // Bound memory on long silence while keeping at least keepTrailSamples.
        if (buf.Count > _maxTrailHoldbackSamples)
        {
            int keep = Math.Max(_keepTrailSamples, _frameSamples);
            int emit = ((buf.Count - keep) / _frameSamples) * _frameSamples;
            if (emit > 0)
            {
                PushSonic(span[..emit], output);
                buf.RemoveRange(0, emit);
            }
        }
    }

    // --------------------------------------------------- Stage 3: Persistent Sonic

    private void PushSonic(ReadOnlySpan<short> pcm, List<short> output)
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
            _sonicGripBuf.AddRange(pcm);
            if (_sonicGripBuf.Count < _minGripSamples) return;

            _sonic!.WriteSamples(CollectionsMarshal.AsSpan(_sonicGripBuf));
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

    private void DrainSonic(int count, List<short> output)
    {
        if (_sonicDrainScratch is null || _sonicDrainScratch.Length < count)
            _sonicDrainScratch = new short[Math.Max(count, 1024)];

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

    private void PushResample(ReadOnlySpan<short> pcm, List<short> output)
    {
        if (pcm.IsEmpty) return;
        if (!_useResample)
        {
            output.AddRange(pcm);
            return;
        }

        var buf = _resampleBuf!;
        buf.AddRange(pcm);

        long availableEnd = _resampleBaseIndex + buf.Count;
        var span = CollectionsMarshal.AsSpan(buf);

        while (true)
        {
            double pos = _nextOutIndex * _resampleFactor;
            long j = (long)pos;
            if (j + 2 >= availableEnd) break;

            int i0 = (int)(Math.Max(0, j - 1) - _resampleBaseIndex);
            int i1 = (int)(j - _resampleBaseIndex);
            int i2 = (int)(j + 1 - _resampleBaseIndex);
            int i3 = (int)(j + 2 - _resampleBaseIndex);
            output.Add(PitchShift.CatmullRomSample(span[i0], span[i1], span[i2], span[i3], pos - j));
            _nextOutIndex++;
        }

        // Keep one lookbehind sample before the next integer position j.
        long nextJ = (long)(_nextOutIndex * _resampleFactor);
        long keepFrom = Math.Max(_resampleBaseIndex, nextJ - 1);
        int drop = (int)Math.Min(keepFrom - _resampleBaseIndex, buf.Count);
        if (drop > 0)
        {
            buf.RemoveRange(0, drop);
            _resampleBaseIndex += drop;
        }
    }

    private void FlushResampler(List<short> output)
    {
        var buf = _resampleBuf!;
        long totalIn = _resampleBaseIndex + buf.Count;
        if (totalIn == 0) return;

        var span = CollectionsMarshal.AsSpan(buf);

        // Match PitchShift.ResampleSpan: inputs too short to resample pass through verbatim.
        if (totalIn < 2 || (_nextOutIndex == 0 && totalIn / _resampleFactor < 2))
        {
            output.AddRange(span);
            buf.Clear();
            return;
        }

        double rawTotalOut = totalIn / _resampleFactor;
        long totalOut = rawTotalOut >= Array.MaxLength ? Array.MaxLength : (long)Math.Round(rawTotalOut);
        if (totalOut < 2 && _nextOutIndex == 0)
        {
            output.AddRange(span);
            buf.Clear();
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
            output.Add(PitchShift.CatmullRomSample(span[i0], span[i1], span[i2], span[i3], frac));
            _nextOutIndex++;
        }

        buf.Clear();
    }
}
