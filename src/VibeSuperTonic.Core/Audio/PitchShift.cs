namespace VibeSuperTonic.Core.Audio;

/// <summary>
/// Duration-preserving pitch shifting and combined single-pass speed + pitch DSP
/// for mono 16-bit PCM speech, hoisted from <c>SapiEngine.ShiftPitch</c> so
/// Windows SAPI, the Linux daemon, Export, and Speech Dispatcher share one
/// sample-rate-explicit implementation.
///
/// <para><b>Single-pass Sonic + resample.</b> Resampling by <c>pitchFactor</c>
/// multiplies both pitch and playback speed by <c>pitchFactor</c>. Pre-stretching
/// the input once via <see cref="TimeStretch.Stretch"/> at
/// <c>speedFactor / pitchFactor</c> lets <see cref="Sonic"/>'s AMDF period
/// detector lock onto the natural unshifted voice inside its 65–400 Hz band and
/// avoids running two back-to-back PSOLA overlap-add passes when both speed and
/// pitch differ from <c>1.0</c>. Output length lands at
/// <c>pcm.Length / speedFactor</c>, keeping downstream word-boundary frame
/// planning exact.</para>
/// </summary>
public static class PitchShift
{
    /// <summary>Minimum user-configurable pitch offset in semitones.</summary>
    public const double MinSemitones = -6.0;

    /// <summary>Maximum user-configurable pitch offset in semitones.</summary>
    public const double MaxSemitones = 6.0;

    private const double UnityTolerance = 0.001;

    /// <summary>
    /// Convert a pitch offset in semitones (<c>0</c> = unchanged, <c>+12</c> =
    /// one octave up, <c>-12</c> = one octave down) to a linear frequency ratio.
    /// </summary>
    public static double SemitonesToFactor(double semitones)
    {
        if (!double.IsFinite(semitones))
            throw new ArgumentOutOfRangeException(nameof(semitones), semitones, "semitones must be finite");
        if (Math.Abs(semitones) < 1e-6) return 1.0;
        return Math.Pow(2.0, semitones / 12.0);
    }

    /// <summary>
    /// Shift the pitch of <paramref name="pcm"/> by <paramref name="pitchFactor"/>
    /// (<c>&gt; 1.0</c> higher, <c>&lt; 1.0</c> lower) while preserving duration.
    /// </summary>
    public static short[] Shift(short[] pcm, double pitchFactor, int sampleRate) =>
        Apply(pcm, speedFactor: 1.0, pitchFactor, sampleRate);

    /// <summary>
    /// Shift the pitch of <paramref name="pcm"/> by <paramref name="semitones"/>
    /// while preserving duration.
    /// </summary>
    public static short[] ShiftSemitones(short[] pcm, double semitones, int sampleRate) =>
        Apply(pcm, speedFactor: 1.0, SemitonesToFactor(semitones), sampleRate);

    /// <summary>
    /// Apply playback <paramref name="speedFactor"/> and <paramref name="pitchFactor"/>
    /// in a single <see cref="Sonic"/> pass plus linear resample.
    /// </summary>
    /// <param name="pcm">Input mono int16 samples.</param>
    /// <param name="speedFactor">Playback speed multiplier (&gt; 1.0 plays faster / shorter output).</param>
    /// <param name="pitchFactor">Frequency multiplier (&gt; 1.0 raises pitch, &lt; 1.0 lowers pitch).</param>
    /// <param name="sampleRate">Sample rate of <paramref name="pcm"/> (e.g. 44100 for Supertonic, 22050/16000 for Piper).</param>
    public static short[] Apply(short[] pcm, double speedFactor, double pitchFactor, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, Sonic.MinSampleRate);
        if (!double.IsFinite(speedFactor) || speedFactor <= 0)
            throw new ArgumentOutOfRangeException(nameof(speedFactor), speedFactor, "speed factor must be finite and positive");
        if (!double.IsFinite(pitchFactor) || pitchFactor <= 0)
            throw new ArgumentOutOfRangeException(nameof(pitchFactor), pitchFactor, "pitch factor must be finite and positive");

        if (pcm.Length == 0) return pcm;

        bool noPitch = Math.Abs(pitchFactor - 1.0) < UnityTolerance;
        bool noSpeed = Math.Abs(speedFactor - 1.0) < UnityTolerance;
        if (noPitch && noSpeed) return pcm;

        if (noPitch)
            return TimeStretch.Stretch(pcm, speedFactor, sampleRate);

        double sonicFactor = speedFactor / pitchFactor;
        short[] stretched = Math.Abs(sonicFactor - 1.0) < UnityTolerance
            ? pcm
            : TimeStretch.Stretch(pcm, sonicFactor, sampleRate);

        // TimeStretch leaves audio shorter than ~93 ms untouched; resampling
        // still applies the requested pitch shift on such a syllable.
        return Resample(stretched, pitchFactor);
    }

    /// <summary>
    /// Linearly resample <paramref name="pcm"/> from <paramref name="fromRate"/> Hz
    /// to <paramref name="toRate"/> Hz so a multi-voice utterance mixing sample
    /// rates (e.g. 44.1 kHz Supertonic and 22.05 kHz Piper) can write to a single
    /// audio stream without altering speed or pitch. Returns <paramref name="pcm"/>
    /// untouched when the rates already match.
    /// </summary>
    public static short[] ResampleToRate(short[] pcm, int fromRate, int toRate)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (pcm.Length < 2 || fromRate <= 0 || toRate <= 0 || fromRate == toRate)
            return pcm;

        return Resample(pcm, (double)fromRate / toRate);
    }

    private static short[] Resample(short[] src, double factor)
    {
        if (src.Length < 2 || Math.Abs(factor - 1.0) < UnityTolerance) return src;

        double rawLen = src.Length / factor;
        if (rawLen < 2) return src;

        int n = rawLen >= Array.MaxLength ? Array.MaxLength : (int)Math.Round(rawLen);
        if (n < 2) return src;

        var dst = new short[n];
        int last = src.Length - 1;
        for (int i = 0; i < n; i++)
        {
            double pos = i * factor;
            int j = pos >= last ? last : (int)pos;
            double frac = pos >= last ? 0.0 : pos - j;
            int a = src[j];
            int b = src[Math.Min(j + 1, last)];
            dst[i] = (short)Math.Clamp((int)Math.Round(a + (b - a) * frac), short.MinValue, short.MaxValue);
        }
        return dst;
    }
}
