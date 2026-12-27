using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Audio;

/// <summary>
/// Post-processed audio together with model-reported word timings remapped into
/// the post-DSP sample-frame coordinate space.
/// </summary>
public readonly record struct ProcessedChunk(
    short[] Pcm,
    IReadOnlyList<WordTiming>? WordTimings);

/// <summary>
/// Shared per-chunk audio post-processing chain: zero-copy edge-silence slicing,
/// single-pass speed/pitch DSP fused with Catmull-Rom sample-rate conversion,
/// exact <see cref="WordTiming"/> coordinate remapping, and saturating gain.
///
/// <para>Shared by <see cref="Session.SpeechSession"/> (live playback) and
/// <c>DaemonServer.Render</c> (file export / Speech Dispatcher) so both paths
/// apply the identical DSP stages in the identical order.</para>
/// </summary>
public static class ChunkPostProcessor
{
    private const double UnityTolerance = 0.001;

    public static short[] Process(
        short[] pcm,
        int sourceRate,
        int targetRate,
        double stretchFactor,
        double pitchSemitones,
        float gain,
        int keepLeadMs,
        int keepTrailMs) =>
        Process(
            pcm,
            sourceRate,
            targetRate,
            stretchFactor,
            pitchSemitones,
            gain,
            keepLeadMs,
            keepTrailMs,
            wordTimings: null).Pcm;

    /// <summary>
    /// Run the full DSP chain and remap any model-reported <paramref name="wordTimings"/>
    /// across leading-silence trim, Sonic time-stretch, pitch shift, and resampling.
    /// </summary>
    public static ProcessedChunk Process(
        short[] pcm,
        int sourceRate,
        int targetRate,
        double stretchFactor,
        double pitchSemitones,
        float gain,
        int keepLeadMs,
        int keepTrailMs,
        IReadOnlyList<WordTiming>? wordTimings)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (pcm.Length == 0)
            return new ProcessedChunk(pcm, wordTimings is null ? null : TransformWordTimings(wordTimings, 0, 0, 0));

        double clampedPitch = double.IsFinite(pitchSemitones)
            ? Math.Clamp(pitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones)
            : 0.0;
        double pitchFactor = PitchShift.SemitonesToFactor(clampedPitch);
        PitchShift.ValidateApplyArgs(stretchFactor, pitchFactor, sourceRate);

        // Zero-copy edge-silence bounds: avoids allocating a trimmed copy before
        // Sonic or Catmull-Rom resampling runs.
        int trimStart = 0;
        int trimLen = pcm.Length;
        if (keepLeadMs >= 0 || keepTrailMs >= 0)
            (trimStart, trimLen) = EdgeSilence.FindBounds(pcm, sourceRate, keepLeadMs, keepTrailMs);

        if (trimLen == 0)
        {
            var mappedEmpty = wordTimings is null ? null : TransformWordTimings(wordTimings, trimStart, 0, 0);
            return new ProcessedChunk([], mappedEmpty);
        }

        double rateFactor = sourceRate != targetRate && targetRate > 0
            ? (double)sourceRate / targetRate
            : 1.0;

        bool noPitch = Math.Abs(pitchFactor - 1.0) < UnityTolerance;
        double sonicFactor = noPitch ? stretchFactor : stretchFactor / pitchFactor;
        double totalResampleFactor = pitchFactor * rateFactor;

        bool needSonic = Math.Abs(sonicFactor - 1.0) >= UnityTolerance
                         && trimLen >= Sonic.MinGripSamples(sourceRate);
        bool needResample = Math.Abs(totalResampleFactor - 1.0) >= UnityTolerance
                            && trimLen >= 2;

        short[] result;
        if (!needSonic && !needResample)
        {
            result = trimStart == 0 && trimLen == pcm.Length
                ? pcm
                : pcm[trimStart..(trimStart + trimLen)];
        }
        else if (needSonic && !needResample)
        {
            result = TimeStretch.Stretch(pcm.AsSpan(trimStart, trimLen), sonicFactor, sourceRate);
        }
        else if (!needSonic)
        {
            result = PitchShift.ResampleSpan(pcm.AsSpan(trimStart, trimLen), totalResampleFactor);
        }
        else
        {
            // Fuse pitch resampling and sample-rate conversion into a single
            // Catmull-Rom pass after Sonic — eliminates an intermediate LOH buffer
            // and halves interpolation error.
            short[] stretched = TimeStretch.Stretch(pcm.AsSpan(trimStart, trimLen), sonicFactor, sourceRate);
            result = PitchShift.ResampleSpan(stretched, totalResampleFactor);
        }

        SpeechRate.ApplyGain(result, gain);

        IReadOnlyList<WordTiming>? mapped = wordTimings is null
            ? null
            : TransformWordTimings(wordTimings, trimStart, trimLen, result.Length);
        return new ProcessedChunk(result, mapped);
    }

    /// <summary>
    /// Map raw model-space <see cref="WordTiming"/> frame indices into post-DSP
    /// coordinates across lead trim, Sonic stretch, and sample-rate conversion:
    /// <c>newFrame = clamp(round((raw - lead) * postLen / trimmedLen), 0, postLen)</c>.
    /// </summary>
    public static IReadOnlyList<WordTiming> TransformWordTimings(
        IReadOnlyList<WordTiming> timings,
        int trimmedLeadSamples,
        int trimmedLength,
        int postLength)
    {
        ArgumentNullException.ThrowIfNull(timings);
        if (timings.Count == 0) return timings;

        int clampedPost = Math.Max(0, postLength);
        if (trimmedLeadSamples == 0 && trimmedLength == clampedPost && clampedPost > 0)
        {
            bool alreadyValid = true;
            for (int i = 0; i < timings.Count; i++)
            {
                var t = timings[i];
                if (t.StartFrame < 0 || t.EndFrame < t.StartFrame || t.EndFrame > clampedPost)
                {
                    alreadyValid = false;
                    break;
                }
            }
            if (alreadyValid) return timings;
        }

        var mapped = new WordTiming[timings.Count];

        if (trimmedLength <= 0 || clampedPost == 0)
        {
            for (int i = 0; i < timings.Count; i++)
            {
                var t = timings[i];
                mapped[i] = new WordTiming(t.CharOffset, t.CharLength, 0, 0);
            }
            return mapped;
        }

        double scale = (double)clampedPost / trimmedLength;
        for (int i = 0; i < timings.Count; i++)
        {
            var t = timings[i];
            int start = Math.Clamp((int)Math.Round((t.StartFrame - trimmedLeadSamples) * scale), 0, clampedPost);
            int end = Math.Clamp((int)Math.Round((t.EndFrame - trimmedLeadSamples) * scale), start, clampedPost);
            mapped[i] = new WordTiming(t.CharOffset, t.CharLength, start, end);
        }
        return mapped;
    }
}
