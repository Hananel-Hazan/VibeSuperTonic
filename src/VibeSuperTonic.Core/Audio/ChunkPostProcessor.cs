namespace VibeSuperTonic.Core.Audio;

/// <summary>
/// Shared per-chunk audio post-processing chain: edge-silence trimming,
/// single-pass speed/pitch DSP, optional sample-rate conversion to match the
/// target stream, and saturating gain.
///
/// <para>Shared by <see cref="Session.SpeechSession"/> (live playback) and
/// <c>DaemonServer.Render</c> (file export / Speech Dispatcher) so both paths
/// apply the identical DSP stages in the identical order.</para>
/// </summary>
public static class ChunkPostProcessor
{
    public static short[] Process(
        short[] pcm,
        int sourceRate,
        int targetRate,
        double stretchFactor,
        double pitchSemitones,
        float gain,
        int keepLeadMs,
        int keepTrailMs)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (pcm.Length == 0) return pcm;

        if (keepLeadMs >= 0 || keepTrailMs >= 0)
            pcm = EdgeSilence.Trim(pcm, sourceRate, keepLeadMs, keepTrailMs);

        double clampedPitch = double.IsFinite(pitchSemitones)
            ? Math.Clamp(pitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones)
            : 0.0;
        double pitchFactor = PitchShift.SemitonesToFactor(clampedPitch);
        pcm = PitchShift.Apply(pcm, stretchFactor, pitchFactor, sourceRate);

        if (sourceRate != targetRate && targetRate > 0)
            pcm = PitchShift.ResampleToRate(pcm, sourceRate, targetRate);

        SpeechRate.ApplyGain(pcm, gain);
        return pcm;
    }
}
