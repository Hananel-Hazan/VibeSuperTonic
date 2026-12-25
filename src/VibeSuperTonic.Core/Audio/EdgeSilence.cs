using System.Numerics;

namespace VibeSuperTonic.Core.Audio;

/// <summary>
/// Cuts the silence a chunk starts and ends with down to a fixed amount.
///
/// <para>Supertonic renders every chunk with about 0.3 to 0.5 s of silence
/// before the speech and 0.3 to 0.8 s after it (measured 2026-11-30 on ten
/// paragraphs, voice F2). Inside a chunk the voice pauses about 0.4 s at a full
/// stop and 0.3 to 0.5 s at a comma; between two chunks the two edges add up to
/// 1.0 to 1.5 s. So a chunk boundary sounded like a long wait, at a full stop
/// and worse at a cut made mid-sentence. Trimmed to <see cref="SentenceKeepMs"/>
/// a side at a sentence end and <see cref="ClauseKeepMs"/> at a cut, the
/// boundaries measured 0.5 s and 0.3 s, which is the voice's own rhythm; the
/// user compared the three versions by ear and chose this one (item 84).</para>
/// </summary>
public static class EdgeSilence
{
    /// <summary>Silence kept on each side of a boundary that ends a sentence.</summary>
    public const int SentenceKeepMs = 250;

    /// <summary>Silence kept on each side of a boundary cut mid-sentence.</summary>
    public const int ClauseKeepMs = 150;

    /// <summary>
    /// Cushion kept before speech onset on chunk 0 when <c>TrimLeadingSilence</c>
    /// is enabled — removes Supertonic's 300–500 ms initial pause without clipping
    /// soft voiceless consonant onsets.
    /// </summary>
    public const int LeadKeepMs = 25;

    /// <summary>A 10 ms frame under this RMS (-40 dBFS) counts as silence.</summary>
    public const double SilenceRms = 0.01;

    /// <summary>
    /// Compute the zero-copy slice <c>(Start, Length)</c> inside <paramref name="pcm"/>
    /// that keeps at most <paramref name="keepLeadMs"/> of leading silence and at most
    /// <paramref name="keepTrailMs"/> of trailing silence. A negative value leaves that
    /// side alone. All silence returns <c>(0, pcm.Length)</c>.
    /// </summary>
    public static (int Start, int Length) FindBounds(
        ReadOnlySpan<short> pcm, int sampleRate, int keepLeadMs, int keepTrailMs)
    {
        if (pcm.Length == 0 || sampleRate <= 0 || (keepLeadMs < 0 && keepTrailMs < 0))
            return (0, pcm.Length);

        int frame = Math.Max(1, sampleRate / 100);
        int frames = pcm.Length / frame;
        int lo = 0, hi = frames;
        while (lo < frames && IsQuiet(pcm.Slice(lo * frame, frame))) lo++;
        if (lo == frames) return (0, pcm.Length);
        while (hi > lo && IsQuiet(pcm.Slice((hi - 1) * frame, frame))) hi--;

        // The tail past the last whole frame belongs to the trailing side.
        int speechStart = lo * frame;
        int speechEnd = hi == frames ? pcm.Length : hi * frame;

        long keepLeadSamples = keepLeadMs < 0 ? 0 : (long)sampleRate * keepLeadMs / 1000;
        long keepTrailSamples = keepTrailMs < 0 ? 0 : (long)sampleRate * keepTrailMs / 1000;
        int start = keepLeadMs < 0 ? 0 : (int)Math.Clamp((long)speechStart - keepLeadSamples, 0L, pcm.Length);
        int end = keepTrailMs < 0 ? pcm.Length : (int)Math.Clamp((long)speechEnd + keepTrailSamples, 0L, pcm.Length);
        return (start, Math.Max(0, end - start));
    }

    /// <summary>
    /// Trim leading and trailing silence and also report how many leading samples
    /// were removed (<c>TrimmedLeadSamples</c>) and the trimmed slice length
    /// (<c>TrimmedLength</c>) so downstream word timings can be remapped exactly.
    /// </summary>
    public static (short[] Pcm, int TrimmedLeadSamples, int TrimmedLength) TrimWithInfo(
        short[] pcm, int sampleRate, int keepLeadMs, int keepTrailMs)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        var (start, length) = FindBounds(pcm, sampleRate, keepLeadMs, keepTrailMs);
        if (start == 0 && length == pcm.Length)
            return (pcm, 0, pcm.Length);
        return (pcm[start..(start + length)], start, length);
    }

    /// <summary>
    /// <paramref name="pcm"/> with its leading silence cut to at most
    /// <paramref name="keepLeadMs"/> and its trailing silence to at most
    /// <paramref name="keepTrailMs"/>. A negative value leaves that side alone.
    /// Never cuts speech: only whole frames under <see cref="SilenceRms"/> at
    /// the very start or end are candidates. All silence comes back unchanged.
    /// </summary>
    public static short[] Trim(short[] pcm, int sampleRate, int keepLeadMs, int keepTrailMs) =>
        TrimWithInfo(pcm, sampleRate, keepLeadMs, keepTrailMs).Pcm;

    // Squared RMS threshold in raw int16^2 units: (SilenceRms * 32768)^2.
    private const double SilenceMeanSqThreshold = (SilenceRms * 32768.0) * (SilenceRms * 32768.0);

    /// <summary>
    /// True when the RMS of <paramref name="frame"/> is below <see cref="SilenceRms"/>.
    /// SIMD-vectorised with exact int64 accumulation (zero rounding drift and zero
    /// int32 overflow even at full-scale ±32768).
    /// </summary>
    public static bool IsQuiet(ReadOnlySpan<short> frame)
    {
        if (frame.IsEmpty) return true;

        long sum = 0;
        int i = 0;
        int sCount = Vector<short>.Count;
        if (Vector.IsHardwareAccelerated && frame.Length >= sCount)
        {
            var accum0 = Vector<long>.Zero;
            var accum1 = Vector<long>.Zero;
            int limit = frame.Length - sCount;
            for (; i <= limit; i += sCount)
            {
                var sv = new Vector<short>(frame.Slice(i, sCount));
                Vector.Widen(sv, out Vector<int> lo, out Vector<int> hi);
                // (-32768)^2 = 1,073,741,824 <= int.MaxValue (2,147,483,647), so int32 square never overflows.
                var sqLo = lo * lo;
                var sqHi = hi * hi;
                Vector.Widen(sqLo, out Vector<long> ll0, out Vector<long> ll1);
                Vector.Widen(sqHi, out Vector<long> hl0, out Vector<long> hl1);
                accum0 += ll0 + hl0;
                accum1 += ll1 + hl1;
            }
            var total = accum0 + accum1;
            for (int lane = 0; lane < Vector<long>.Count; lane++)
                sum += total[lane];
        }

        for (; i < frame.Length; i++)
        {
            long s = frame[i];
            sum += s * s;
        }
        return sum < frame.Length * SilenceMeanSqThreshold;
    }
}
