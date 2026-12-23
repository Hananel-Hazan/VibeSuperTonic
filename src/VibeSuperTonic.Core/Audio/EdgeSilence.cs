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
    /// <paramref name="pcm"/> with its leading silence cut to at most
    /// <paramref name="keepLeadMs"/> and its trailing silence to at most
    /// <paramref name="keepTrailMs"/>. A negative value leaves that side alone.
    /// Never cuts speech: only whole frames under <see cref="SilenceRms"/> at
    /// the very start or end are candidates. All silence comes back unchanged.
    /// </summary>
    public static short[] Trim(short[] pcm, int sampleRate, int keepLeadMs, int keepTrailMs)
    {
        if (pcm.Length == 0 || sampleRate <= 0 || (keepLeadMs < 0 && keepTrailMs < 0)) return pcm;

        int frame = Math.Max(1, sampleRate / 100);
        int frames = pcm.Length / frame;
        int lo = 0, hi = frames;
        while (lo < frames && Quiet(pcm, lo * frame, frame)) lo++;
        if (lo == frames) return pcm;
        while (hi > lo && Quiet(pcm, (hi - 1) * frame, frame)) hi--;

        // The tail past the last whole frame belongs to the trailing side.
        int speechStart = lo * frame;
        int speechEnd = hi == frames ? pcm.Length : hi * frame;

        long keepLeadSamples = keepLeadMs < 0 ? 0 : (long)sampleRate * keepLeadMs / 1000;
        long keepTrailSamples = keepTrailMs < 0 ? 0 : (long)sampleRate * keepTrailMs / 1000;
        int start = keepLeadMs < 0 ? 0 : (int)Math.Clamp((long)speechStart - keepLeadSamples, 0L, pcm.Length);
        int end = keepTrailMs < 0 ? pcm.Length : (int)Math.Clamp((long)speechEnd + keepTrailSamples, 0L, pcm.Length);
        return start == 0 && end == pcm.Length ? pcm : pcm[start..end];
    }

    // Squared RMS threshold in raw int16^2 units: (SilenceRms * 32768)^2.
    private const double SilenceMeanSqThreshold = (SilenceRms * 32768.0) * (SilenceRms * 32768.0);

    private static bool Quiet(short[] pcm, int offset, int count)
    {
        long sum = 0;
        int end = offset + count;
        for (int i = offset; i < end; i++)
        {
            long s = pcm[i];
            sum += s * s;
        }
        return sum < count * SilenceMeanSqThreshold;
    }
}
