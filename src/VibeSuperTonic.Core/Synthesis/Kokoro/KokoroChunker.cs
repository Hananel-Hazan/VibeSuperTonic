namespace VibeSuperTonic.Core.Synthesis.Kokoro;

/// <summary>
/// One source token aligned to its exact slice <c>[StartInputIndex, EndInputIndex)</c>
/// inside a sub-chunk's BOS/EOS-padded <c>input_ids</c> (and <c>durations</c>) tensor.
/// </summary>
public readonly record struct KokoroAlignedToken(
    int CharOffset,
    int CharLength,
    int StartInputIndex,
    int EndInputIndex,
    bool IsWord);

/// <summary>
/// One sub-chunk ready for a single Kokoro ONNX <c>Run</c> call: at most 510 non-pad
/// phoneme tokens wrapped in BOS=0 and EOS=0, plus per-word input-index spans for
/// dynamic duration alignment.
/// </summary>
public sealed record KokoroSubChunk(
    long[] PhonemeIds,
    long[] PaddedInputIds,
    IReadOnlyList<KokoroAlignedToken> Tokens);

/// <summary>
/// Splits a <see cref="KokoroPhonemization"/> into sub-chunks of at most
/// <see cref="KokoroVocab.MaxPhonemeTokens"/> (510) vocabulary tokens using
/// Kokoro's punctuation waterfall (<c>!.?…</c> -> <c>:;</c> -> <c>,—</c> -> word
/// boundary -> hard split) while keeping exact chunk-local UTF-16 word offsets.
/// </summary>
public static class KokoroChunker
{
    private static readonly string[] WaterfallSets = ["!.?…", ":;", ",—"];
    private static readonly char[] ClosingBumps = [')', '”', '"'];

    /// <summary>
    /// Split <paramref name="tokens"/> into ONNX-sized sub-chunks of at most
    /// <paramref name="maxPhonemeTokens"/> non-pad tokens each.
    /// </summary>
    public static List<KokoroSubChunk> Split(
        IReadOnlyList<KokoroPhonemeToken> tokens,
        int maxPhonemeTokens = KokoroVocab.MaxPhonemeTokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (maxPhonemeTokens < 1 || maxPhonemeTokens > KokoroVocab.MaxPhonemeTokens)
            throw new ArgumentOutOfRangeException(
                nameof(maxPhonemeTokens),
                $"maxPhonemeTokens must be in [1, {KokoroVocab.MaxPhonemeTokens}].");

        var subChunks = new List<KokoroSubChunk>();
        if (tokens.Count == 0) return subChunks;

        // Pre-encode each token into vocab ids, expanding any single pathological token
        // that alone exceeds maxPhonemeTokens into safe slices sharing its UTF-16 span.
        var encoded = new List<(KokoroPhonemeToken Token, long[] Ids)>(tokens.Count);
        foreach (var tok in tokens)
        {
            long[] ids = KokoroVocab.PhonemesToIds(tok.Phonemes);
            if (ids.Length == 0) continue;

            if (ids.Length <= maxPhonemeTokens)
            {
                encoded.Add((tok, ids));
            }
            else
            {
                for (int off = 0; off < ids.Length; off += maxPhonemeTokens)
                {
                    int take = Math.Min(maxPhonemeTokens, ids.Length - off);
                    bool lastPiece = off + take >= ids.Length;
                    // Only emit a WordTiming on the first piece so long hard-split tokens never duplicate highlights.
                    var pieceTok = tok with
                    {
                        HasTrailingSpace = lastPiece && tok.HasTrailingSpace,
                        IsWord = off == 0 && tok.IsWord,
                    };
                    encoded.Add((pieceTok, ids[off..(off + take)]));
                }
            }
        }

        if (encoded.Count == 0) return subChunks;

        int cursor = 0;
        while (cursor < encoded.Count)
        {
            int count = 0;
            int tokenLen = 0;

            while (cursor + count < encoded.Count)
            {
                var (tok, ids) = encoded[cursor + count];
                int spaceBefore = count > 0 && encoded[cursor + count - 1].Token.HasTrailingSpace ? 1 : 0;
                int needed = spaceBefore + ids.Length;
                if (count > 0 && tokenLen + needed > maxPhonemeTokens)
                    break;
                tokenLen += needed;
                count++;
            }

            // If more tokens remain, try to break cleanly on a punctuation boundary inside this window.
            if (cursor + count < encoded.Count && count > 1)
            {
                int preferred = FindWaterfallCut(encoded, cursor, count);
                if (preferred > 0 && preferred < count)
                    count = preferred;
            }

            subChunks.Add(BuildSubChunk(encoded, cursor, count));
            cursor += count;
        }

        return subChunks;
    }

    private static int FindWaterfallCut(
        List<(KokoroPhonemeToken Token, long[] Ids)> encoded,
        int start,
        int count)
    {
        foreach (string set in WaterfallSets)
        {
            for (int rel = count - 1; rel >= 0; rel--)
            {
                string ph = encoded[start + rel].Token.Phonemes;
                if (ph.Length > 0 && set.Contains(ph[^1]))
                {
                    int cut = rel + 1;
                    if (cut < count)
                    {
                        string nextPh = encoded[start + cut].Token.Phonemes;
                        if (nextPh.Length == 1 && Array.IndexOf(ClosingBumps, nextPh[0]) >= 0)
                            cut++;
                    }
                    // Only take the waterfall cut if it doesn't shrink the chunk to a tiny fragment (< 20%).
                    if (cut > 0 && cut < count && cut * 5 >= count)
                        return cut;
                }
            }
        }
        return count;
    }

    private static KokoroSubChunk BuildSubChunk(
        List<(KokoroPhonemeToken Token, long[] Ids)> encoded,
        int start,
        int count)
    {
        var ids = new List<long>(count * 6);
        var aligned = new List<KokoroAlignedToken>(count);

        for (int i = 0; i < count; i++)
        {
            var (tok, tokIds) = encoded[start + i];
            if (i > 0 && encoded[start + i - 1].Token.HasTrailingSpace
                && ids.Count > 0 && ids[^1] != KokoroVocab.SpaceTokenId)
            {
                ids.Add(KokoroVocab.SpaceTokenId);
            }

            // +1 accounts for BOS=0 at index 0 of PaddedInputIds.
            int startInputIdx = ids.Count + 1;
            ids.AddRange(tokIds);
            int endInputIdx = ids.Count + 1;

            aligned.Add(new KokoroAlignedToken(
                tok.CharOffset,
                tok.CharLength,
                startInputIdx,
                endInputIdx,
                tok.IsWord));
        }

        long[] phonemeIds = ids.ToArray();
        long[] padded = KokoroVocab.WrapWithPad(phonemeIds);
        return new KokoroSubChunk(phonemeIds, padded, aligned);
    }
}

/// <summary>
/// Maps Kokoro's dynamic <c>durations</c> ONNX output tensor (<c>[1, sequence_length]</c>)
/// to exact chunk-local <see cref="WordTiming"/> sample-frame intervals.
/// </summary>
public static class KokoroTimingMapper
{
    /// <summary>
    /// Map one sub-chunk's <paramref name="durations"/> tensor into <see cref="WordTiming"/>s
    /// offset by <paramref name="sampleOffset"/> (cumulative PCM samples from earlier sub-chunks
    /// plus <see cref="KokoroOptions.SilenceSeconds"/> gaps).
    /// </summary>
    public static void AppendSubChunkTimings(
        KokoroSubChunk subChunk,
        ReadOnlySpan<float> durations,
        int waveformLength,
        int sampleOffset,
        List<WordTiming> destination)
    {
        ArgumentNullException.ThrowIfNull(subChunk);
        ArgumentNullException.ThrowIfNull(destination);

        if (waveformLength <= 0 || subChunk.Tokens.Count == 0)
            return;

        int seqLen = subChunk.PaddedInputIds.Length;
        if (durations.Length < seqLen || seqLen < 3)
        {
            AppendProportionalFallback(subChunk, waveformLength, sampleOffset, destination);
            return;
        }

        // Prefix sums of predicted integer duration frames:
        // Verified exact (+0 sample diff) on both FP32 and INT8 Kokoro 82M timestamped ONNX:
        //   pred_dur[k] = max(1, round_to_even(durations[k]))
        //   waveform_samples = sum(pred_dur) * 600
        var prefixFrames = new long[seqLen + 1];
        for (int k = 0; k < seqLen; k++)
        {
            float raw = durations[k];
            long d = float.IsFinite(raw)
                ? Math.Max(1L, (long)Math.Round(raw, MidpointRounding.ToEven))
                : 1L;
            prefixFrames[k + 1] = prefixFrames[k] + d;
        }

        long totalPredFrames = prefixFrames[seqLen];
        if (totalPredFrames <= 0)
        {
            AppendProportionalFallback(subChunk, waveformLength, sampleOffset, destination);
            return;
        }

        long expectedSamples = totalPredFrames * KokoroVocab.SamplesPerDurationFrame;
        bool exactHop = expectedSamples == waveformLength;
        double scale = exactHop
            ? KokoroVocab.SamplesPerDurationFrame
            : (double)waveformLength / totalPredFrames;

        int prevStart = destination.Count > 0 ? destination[^1].StartFrame : sampleOffset;
        int maxSample = sampleOffset + waveformLength;

        for (int i = 0; i < subChunk.Tokens.Count; i++)
        {
            var tok = subChunk.Tokens[i];
            if (!tok.IsWord || tok.CharLength <= 0)
                continue;

            int sIdx = Math.Clamp(tok.StartInputIndex, 0, seqLen);
            int eIdx = Math.Clamp(tok.EndInputIndex, sIdx, seqLen);

            int localStart = exactHop
                ? (int)Math.Clamp(prefixFrames[sIdx] * KokoroVocab.SamplesPerDurationFrame, 0, waveformLength)
                : (int)Math.Clamp(Math.Round(prefixFrames[sIdx] * scale), 0, waveformLength);
            int localEnd = exactHop
                ? (int)Math.Clamp(prefixFrames[eIdx] * KokoroVocab.SamplesPerDurationFrame, localStart, waveformLength)
                : (int)Math.Clamp(Math.Round(prefixFrames[eIdx] * scale), localStart, waveformLength);

            int startFrame = Math.Clamp(sampleOffset + localStart, prevStart, maxSample);
            int endFrame = Math.Clamp(sampleOffset + localEnd, startFrame, maxSample);
            prevStart = startFrame;

            destination.Add(new WordTiming(tok.CharOffset, tok.CharLength, startFrame, endFrame));
        }
    }

    private static void AppendProportionalFallback(
        KokoroSubChunk subChunk,
        int waveformLength,
        int sampleOffset,
        List<WordTiming> destination)
    {
        int totalPhonemes = Math.Max(1, subChunk.PhonemeIds.Length);
        int prevStart = destination.Count > 0 ? destination[^1].StartFrame : sampleOffset;
        int maxSample = sampleOffset + waveformLength;

        for (int i = 0; i < subChunk.Tokens.Count; i++)
        {
            var tok = subChunk.Tokens[i];
            if (!tok.IsWord || tok.CharLength <= 0)
                continue;

            int relStart = Math.Clamp(tok.StartInputIndex - 1, 0, totalPhonemes);
            int relEnd = Math.Clamp(tok.EndInputIndex - 1, relStart, totalPhonemes);

            int localStart = (int)Math.Clamp((long)waveformLength * relStart / totalPhonemes, 0, waveformLength);
            int localEnd = (int)Math.Clamp((long)waveformLength * relEnd / totalPhonemes, localStart, waveformLength);

            int startFrame = Math.Clamp(sampleOffset + localStart, prevStart, maxSample);
            int endFrame = Math.Clamp(sampleOffset + localEnd, startFrame, maxSample);
            prevStart = startFrame;

            destination.Add(new WordTiming(tok.CharOffset, tok.CharLength, startFrame, endFrame));
        }
    }
}
