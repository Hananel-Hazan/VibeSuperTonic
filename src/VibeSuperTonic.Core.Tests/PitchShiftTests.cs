using VibeSuperTonic.Core.Audio;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Verification for <see cref="PitchShift"/>: duration preservation, combined
/// single-pass speed + pitch DSP, and 22.05 kHz / 44.1 kHz sample-rate parity.
/// </summary>
public sealed class PitchShiftTests
{
    private static short[] MakeHarmonicVoice(int sampleRate, double durationSec, double f0Hz = 160.0)
    {
        int n = (int)Math.Round(sampleRate * durationSec);
        var pcm = new short[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / sampleRate;
            // Rich harmonic series so AMDF pitch period detection locks cleanly onto F0
            // rather than a subharmonic or sinusoid symmetry.
            double s = 0.50 * Math.Sin(2 * Math.PI * f0Hz * t)
                     + 0.28 * Math.Sin(2 * Math.PI * 2 * f0Hz * t + 0.3)
                     + 0.14 * Math.Sin(2 * Math.PI * 3 * f0Hz * t + 0.7)
                     + 0.08 * Math.Sin(2 * Math.PI * 4 * f0Hz * t + 1.1);
            pcm[i] = (short)Math.Clamp((int)Math.Round(s * 18000), short.MinValue, short.MaxValue);
        }
        return pcm;
    }

    private static double EstimateFundamentalHz(short[] pcm, int sampleRate)
    {
        // Autocorrelation over steady middle half of buffer across [70 Hz .. 380 Hz].
        // A signal with fundamental period T0 is also periodic at 2*T0 and 3*T0 with
        // equal correlation, so pick the shortest local-maximum lag reaching >= 92%
        // of the global maximum correlation (fundamental rather than subharmonic).
        int start = pcm.Length / 4;
        int len = pcm.Length / 2;
        int minLag = Math.Max(2, sampleRate / 380);
        int maxLag = Math.Min(len / 2, sampleRate / 70);

        var corr = new double[maxLag + 1];
        double maxCorr = double.NegativeInfinity;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double sum = 0;
            int count = len - lag;
            for (int i = 0; i < count; i++)
                sum += (double)pcm[start + i] * pcm[start + i + lag];
            double norm = sum / count;
            corr[lag] = norm;
            if (norm > maxCorr) maxCorr = norm;
        }

        double threshold = maxCorr * 0.92;
        int bestLag = minLag;
        for (int lag = minLag + 1; lag < maxLag; lag++)
        {
            if (corr[lag] >= threshold && corr[lag] >= corr[lag - 1] && corr[lag] >= corr[lag + 1])
            {
                bestLag = lag;
                break;
            }
        }

        if (bestLag > minLag && bestLag < maxLag)
        {
            double yPrev = corr[bestLag - 1];
            double y0 = corr[bestLag];
            double yNext = corr[bestLag + 1];
            double denom = yPrev - 2 * y0 + yNext;
            if (Math.Abs(denom) > 1e-9)
            {
                double delta = 0.5 * (yPrev - yNext) / denom;
                if (Math.Abs(delta) <= 1.0)
                    return sampleRate / (bestLag + delta);
            }
        }
        return (double)sampleRate / bestLag;
    }

    [Fact]
    public void Identity_speed_and_pitch_returns_same_buffer_without_allocating()
    {
        short[] pcm = MakeHarmonicVoice(44100, 0.5);
        Assert.Same(pcm, PitchShift.Apply(pcm, 1.0, 1.0, 44100));
        Assert.Same(pcm, PitchShift.ShiftSemitones(pcm, 0.0, 44100));
    }

    [Theory]
    [InlineData(44100, -6.0)]
    [InlineData(44100, -3.0)]
    [InlineData(44100, +3.0)]
    [InlineData(44100, +6.0)]
    [InlineData(22050, -6.0)]
    [InlineData(22050, -3.0)]
    [InlineData(22050, +3.0)]
    [InlineData(22050, +6.0)]
    [InlineData(16000, -4.0)]
    [InlineData(16000, +4.0)]
    public void ShiftSemitones_preserves_duration_across_Supertonic_and_Piper_sample_rates(
        int sampleRate, double semitones)
    {
        short[] input = MakeHarmonicVoice(sampleRate, durationSec: 1.0, f0Hz: 150.0);
        short[] output = PitchShift.ShiftSemitones(input, semitones, sampleRate);

        // Duration must remain 1.0 s within <= 2 samples so BoundaryPlanner word
        // offsets never drift when PitchSemitones != 0.
        Assert.InRange(output.Length, input.Length - 2, input.Length + 2);
    }

    [Theory]
    [InlineData(44100, 1.4, +4.0)]
    [InlineData(44100, 1.4, -4.0)]
    [InlineData(44100, 0.8, +3.0)]
    [InlineData(22050, 1.4, +4.0)]
    [InlineData(22050, 1.4, -4.0)]
    [InlineData(22050, 0.8, +3.0)]
    public void Combined_speed_and_pitch_hits_expected_duration_and_shifts_F0_with_22k_44k_parity(
        int sampleRate, double speedFactor, double semitones)
    {
        const double baseF0 = 160.0;
        double pitchFactor = PitchShift.SemitonesToFactor(semitones);
        short[] input = MakeHarmonicVoice(sampleRate, durationSec: 1.2, f0Hz: baseF0);

        short[] output = PitchShift.Apply(input, speedFactor, pitchFactor, sampleRate);

        int expectedSamples = (int)Math.Round(input.Length / speedFactor);
        // Sonic's integer-period skip on speedup rounds remainingInputToCopy per period (~0.4%).
        int tolerance = Math.Max(4, (int)Math.Ceiling(expectedSamples * 0.01));
        Assert.InRange(output.Length, expectedSamples - tolerance, expectedSamples + tolerance);

        double measuredF0 = EstimateFundamentalHz(output, sampleRate);
        double targetF0 = baseF0 * pitchFactor;
        Assert.InRange(measuredF0, targetF0 * 0.97, targetF0 * 1.03);
    }

    [Fact]
    public void Parity_between_22050Hz_and_44100Hz_produces_identical_duration_seconds_and_F0()
    {
        double pitch = PitchShift.SemitonesToFactor(+3.5);
        short[] in22 = MakeHarmonicVoice(22050, durationSec: 1.0, f0Hz: 155.0);
        short[] in44 = MakeHarmonicVoice(44100, durationSec: 1.0, f0Hz: 155.0);

        short[] out22 = PitchShift.Apply(in22, speedFactor: 1.25, pitchFactor: pitch, sampleRate: 22050);
        short[] out44 = PitchShift.Apply(in44, speedFactor: 1.25, pitchFactor: pitch, sampleRate: 44100);

        double sec22 = (double)out22.Length / 22050.0;
        double sec44 = (double)out44.Length / 44100.0;
        Assert.InRange(Math.Abs(sec22 - sec44), 0.0, 0.005);

        double f0_22 = EstimateFundamentalHz(out22, 22050);
        double f0_44 = EstimateFundamentalHz(out44, 44100);
        Assert.InRange(Math.Abs(f0_22 - f0_44), 0.0, 3.0);
    }

    [Fact]
    public void Short_syllable_under_Sonic_floor_still_shifts_pitch_cleanly()
    {
        // 1000 samples at 44.1 kHz (~22.7 ms) is shorter than TimeStretch's 4096-sample floor.
        short[] tiny = MakeHarmonicVoice(44100, durationSec: 0.0227, f0Hz: 180.0);
        short[] shifted = PitchShift.Shift(tiny, 1.25, 44100);
        Assert.InRange(shifted.Length, 795, 805);
    }

    [Fact]
    public void Invalid_arguments_throw()
    {
        short[] pcm = new short[1000];
        Assert.Throws<ArgumentNullException>(() => PitchShift.Apply(null!, 1.0, 1.0, 44100));
        Assert.Throws<ArgumentOutOfRangeException>(() => PitchShift.Apply(pcm, 0.0, 1.0, 44100));
        Assert.Throws<ArgumentOutOfRangeException>(() => PitchShift.Apply(pcm, 1.0, -0.5, 44100));
        Assert.Throws<ArgumentOutOfRangeException>(() => PitchShift.Apply(pcm, double.NaN, 1.0, 44100));
        Assert.Throws<ArgumentOutOfRangeException>(() => PitchShift.Apply(pcm, 1.0, 1.0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => PitchShift.SemitonesToFactor(double.PositiveInfinity));
    }
}
