namespace VibeSuperTonic.Core.Audio;

public enum EarconKind
{
    Pause,
    Resume,
    Notice,
    RateUp,
    RateDown,
}

/// <summary>
/// Opt-in synthesized audio cues (earcons) generated on the fly with zero
/// dependencies and zero shipped asset bytes.
///
/// <para>Each tone is a 40 ms Hann-windowed sine wave (click-free smooth onset
/// and decay) scaled to a gentle listening amplitude so cues never startle or
/// clip.</para>
/// </summary>
public static class Earcons
{
    public const int ToneDurationMs = 40;
    public const int GapDurationMs = 18;
    public const float DefaultGain = 0.12f;

    /// <summary>
    /// Generate 16-bit mono PCM samples for <paramref name="kind"/> at
    /// <paramref name="sampleRate"/> Hz.
    /// </summary>
    public static short[] Generate(EarconKind kind, int sampleRate = 44100, float gain = DefaultGain)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        float clampedGain = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 0.9f) : DefaultGain;

        return kind switch
        {
            EarconKind.Pause => TwoTones(660.0, 440.0, sampleRate, clampedGain),
            EarconKind.Resume => TwoTones(440.0, 660.0, sampleRate, clampedGain),
            EarconKind.Notice => SingleTone(330.0, sampleRate, clampedGain),
            EarconKind.RateUp => SingleTone(880.0, sampleRate, clampedGain),
            EarconKind.RateDown => SingleTone(523.25, sampleRate, clampedGain),
            _ => SingleTone(440.0, sampleRate, clampedGain),
        };
    }

    private static short[] SingleTone(double freqHz, int sampleRate, float gain)
    {
        int n = (int)Math.Clamp((long)sampleRate * ToneDurationMs / 1000L, 1L, int.MaxValue / 4);
        var pcm = new short[n];
        FillHannSine(pcm, 0, n, freqHz, sampleRate, gain);
        return pcm;
    }

    private static short[] TwoTones(double freq1Hz, double freq2Hz, int sampleRate, float gain)
    {
        int toneSamples = (int)Math.Clamp((long)sampleRate * ToneDurationMs / 1000L, 1L, int.MaxValue / 4);
        int gapSamples = (int)Math.Clamp((long)sampleRate * GapDurationMs / 1000L, 0L, int.MaxValue / 4);
        var pcm = new short[toneSamples * 2 + gapSamples];
        FillHannSine(pcm, 0, toneSamples, freq1Hz, sampleRate, gain);
        FillHannSine(pcm, toneSamples + gapSamples, toneSamples, freq2Hz, sampleRate, gain);
        return pcm;
    }

    private static void FillHannSine(short[] dst, int offset, int count, double freqHz, int sampleRate, float gain)
    {
        double twoPi = 2.0 * Math.PI;
        double denom = Math.Max(1, count - 1);
        for (int i = 0; i < count; i++)
        {
            double window = 0.5 * (1.0 - Math.Cos(twoPi * i / denom));
            double wave = Math.Sin(twoPi * freqHz * i / sampleRate);
            double sample = wave * window * gain * 32767.0;
            dst[offset + i] = (short)Math.Clamp((int)Math.Round(sample), short.MinValue, short.MaxValue);
        }
    }
}
