using System.Globalization;
using System.Text.RegularExpressions;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// One synthesis chunk and the span of input text it came from.
/// </summary>
/// <param name="Text">
/// What the model is given. Whitespace-normalised, so it is <em>not</em>
/// necessarily <c>source.Substring(Start, Length)</c>.
/// </param>
/// <param name="Start">Index in the text passed to the chunker.</param>
/// <param name="Length">
/// Characters of input this chunk covers — first through last non-whitespace
/// character inclusive, so adjacent chunks never overlap and the whitespace
/// between them belongs to neither.
/// </param>
/// <param name="Map">
/// Per-character map from an index in <paramref name="Text"/> back to an index
/// in the text passed to the chunker.
///
/// <paramref name="Start"/> is not enough on its own, which cost a release to
/// learn. The chunker collapses whitespace <em>inside</em> a chunk as well as
/// between chunks: "a.  b" becomes "a. b", so every character after the double
/// space sits one position earlier in the chunk than in the input. A caller that
/// adds an index-within-chunk to <paramref name="Start"/> is therefore correct
/// only while every separator happened to be exactly one character — which is
/// why single-space, newline and tab inputs looked fine and double spaces and
/// paragraph breaks drifted by one character per separator.
/// </param>
public readonly record struct TextChunk(string Text, int Start, int Length, TextOffsetMap Map);

/// <summary>
/// Splits text into synthesis-sized chunks.
///
/// Chunk size is a latency/quality trade, not an implementation detail: chunks
/// that are too large delay first audio, chunks that are too small waste model
/// warm-up and make prosody choppy at the seams, and chunks of *uneven* size
/// stall the render-ahead pipeline because one slow chunk starves playback.
/// Pass 3 exists entirely to keep sizes uniform.
///
/// Lifted out of <c>SupertonicAdapter</c>, which is otherwise DirectML
/// device-loss machinery with no meaning off Windows. The Linux daemon needs
/// chunking and must not drag that with it (R-12), so the chunker lives here and
/// the platform backends keep only what actually touches ONNX Runtime.
///
/// Pass 1 is a port of <c>Supertonic.Helper.ChunkText</c> from the vendored SDK
/// rather than a call into it: that file carries the ONNX Runtime types, and
/// Core deliberately has no ONNX reference at all. The port is pinned to the
/// original by a reference-oracle test — this had to reproduce the existing
/// output exactly, including its quirks, because chunk boundaries are audible.
/// </summary>
public static partial class SentenceChunker
{
    public const int MaxChunkChars = 200;
    public const int MinChunkChars = 100;

    /// <summary>
    /// Bounds for caller-supplied sizes. These match the launcher's Advanced-tab
    /// sliders, but the sliders are not the only way in: the settings-file
    /// import path parses the values with no range check, and
    /// <c>settings.json</c> is a plain file a user can edit. A max of 5 would
    /// turn one paragraph into hundreds of model invocations, which reads as a
    /// hang rather than as a bad setting, so the floor is enforced here — in the
    /// code whose behaviour actually degrades — rather than in each host's UI.
    /// </summary>
    public const int MinAllowedMaxChars = 80;
    public const int MaxAllowedMaxChars = 400;
    public const int MinAllowedMinChars = 0;
    public const int MaxAllowedMinChars = 200;

    /// <summary>Merging is allowed to overshoot the maximum by this much.</summary>
    private const int MergeHeadroom = 80;

    /// <summary>Pass 2 only fires above this, so near-max chunks are left alone.</summary>
    private const int SplitTolerance = 30;

    // Abbreviations that end in a period but do not end a sentence. Anchored as
    // lookbehinds so the split happens after real terminators only.
    //
    // Two kinds of terminator. The ASCII ones, the Devanagari danda (U+0964)
    // and the Arabic question mark (U+061F) end a sentence only when whitespace
    // follows, as the vendored original required. The ideographic full stop and
    // the fullwidth ! and ? (U+3002, U+FF01, U+FF1F) end one with or without it,
    // because Japanese and Chinese put no space between sentences: before this,
    // a 2,000-character paragraph of them was one chunk (review item 12). One
    // followed by a closing bracket or quote is not a break at all — 「…。」と
    // 言った goes on — and a run of them ("？！") is not split in the middle.
    private const string FullwidthTerminators = "\u3002\uFF01\uFF1F";
    private const string CjkClosers = "\u300D\u300F\uFF09\u3015\u3011\u300B\u3009\u201D\u2019\uFF3D\uFF5D";

    [GeneratedRegex(@"\n\s*\n+", RegexOptions.CultureInvariant)]
    private static partial Regex ParagraphBreakRx();

    [GeneratedRegex(
        @"(?<!Mr\.|Mrs\.|Ms\.|Dr\.|Prof\.|Sr\.|Jr\.|Ph\.D\.|etc\.|e\.g\.|i\.e\.|vs\.|Inc\.|Ltd\.|Co\.|Corp\.|St\.|Ave\.|Blvd\.)(?<!\b[A-Z]\.)" +
        @"(?:(?<=[.!?\u0964\u061F])\s+" +
        $@"|(?<=[{FullwidthTerminators}])\s*(?![{FullwidthTerminators}{CjkClosers}]))",
        RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBreakRx();

    /// <summary>
    /// What goes between two pieces the chunker glues back together: a space,
    /// unless the left one ends in a script written without spaces (a sentence
    /// after "。", a clause after "、"), where a space would be one the text
    /// never had.
    /// </summary>
    private static string Joiner(string left) =>
        left.Length > 0 && IsUnspacedAt(left, left.Length - 1) ? "" : " ";

    /// <summary>
    /// Three passes:
    /// 1. Split at paragraph then sentence boundaries, packing sentences up to <see cref="MaxChunkChars"/>.
    /// 2. Break any chunk still oversize at internal punctuation or a word boundary.
    /// 3. Merge undersize chunks into neighbours so synthesis cost per chunk is even.
    /// </summary>
    /// <param name="maxChars">
    /// Upper target for a chunk, clamped to
    /// [<see cref="MinAllowedMaxChars"/>, <see cref="MaxAllowedMaxChars"/>].
    /// </param>
    /// <param name="minChars">
    /// Below this a chunk is merged into a neighbour, clamped to
    /// [<see cref="MinAllowedMinChars"/>, <see cref="MaxAllowedMinChars"/>] and
    /// then to no more than <paramref name="maxChars"/> — the two sliders have
    /// overlapping ranges, so a user can ask for a minimum above the maximum.
    /// Rather than reject that, take it as "merge whenever you can", which is the
    /// nearest sensible reading and keeps synthesis working.
    /// </param>
    /// <param name="leadChars">
    /// Cap on the <em>first</em> chunk only, or 0 to leave it alone.
    ///
    /// <para>This exists because chunk size is also the product's
    /// press-to-speech latency, which is not obvious from anywhere else. The
    /// merge pass exists to keep chunks evenly sized, and it does that by gluing
    /// short sentences to their neighbours — so a passage beginning "The sea is
    /// everything." produces a first chunk of three sentences, and nothing is
    /// heard until all three have rendered. Measured on the Mint box: 1.45 s of
    /// silence after the key press, against a 150 ms budget.</para>
    ///
    /// <para>Splitting the first chunk back at a <em>sentence</em> boundary costs
    /// nothing audible — it is a break the text already had — and cuts the wait
    /// to the render time of one short sentence. Later chunks keep their full
    /// size, so prosody and per-chunk overhead are unaffected. Off by default:
    /// the Windows engine hands SAPI a whole stream and has no press to answer.
    /// </para>
    /// </param>
    /// <param name="cutSecondAtClause">
    /// With a lead, also cut a long <em>second</em> chunk after a comma,
    /// semicolon, colon or dash (see <see cref="CutSecondAtClause"/>). Off by
    /// default; the hotkey session turns it on.
    /// </param>
    public static List<string> Chunk(string text, int maxChars = MaxChunkChars,
        int minChars = MinChunkChars, int leadChars = 0, bool cutSecondAtClause = false)
    {
        maxChars = Math.Clamp(maxChars, MinAllowedMaxChars, MaxAllowedMaxChars);
        minChars = Math.Clamp(minChars, MinAllowedMinChars, MaxAllowedMinChars);
        if (minChars > maxChars) minChars = maxChars;
        int mergeCeiling = maxChars + MergeHeadroom;

        var sentenceChunks = SplitSentences(text, maxChars);

        var split = new List<string>();
        foreach (var chunk in sentenceChunks)
        {
            if (chunk.Length <= maxChars + SplitTolerance) split.Add(chunk);
            else split.AddRange(SplitLongChunk(chunk, maxChars));
        }

        var merged = new List<string>();
        foreach (var chunk in split)
        {
            if (merged.Count > 0)
            {
                int combinedLength = merged[^1].Length + 1 + chunk.Length;
                bool eitherIsTiny = merged[^1].Length < minChars || chunk.Length < minChars;
                if (eitherIsTiny && combinedLength <= mergeCeiling)
                {
                    merged[^1] = merged[^1] + Joiner(merged[^1]) + chunk;
                    continue;
                }
            }
            merged.Add(chunk);
        }

        // Undo the merge for the first chunk only, at a boundary the text
        // already had. SplitSentences packs rather than cuts, so if the opening
        // sentence is on its own longer than leadChars it comes back whole —
        // a long wait is better than a chunk that ends mid-clause, which is
        // audible where the wait is merely slow.
        if (leadChars > 0 && merged.Count > 0 && merged[0].Length > leadChars)
        {
            var lead = SplitSentences(merged[0], leadChars);
            if (lead.Count > 1)
            {
                merged[0] = lead.Skip(2).Aggregate(lead[1], (acc, s) => acc + Joiner(acc) + s);
                merged.Insert(0, lead[0]);
            }
        }

        if (cutSecondAtClause && leadChars > 0)
            CutSecondAtClause(merged, minChars, mergeCeiling);

        return merged;
    }

    /// <summary>The second chunk may be at most this many times the lead's length (and never under <see cref="MinAllowedMaxChars"/>).</summary>
    public const int SecondChunkLeadMultiple = 3;

    /// <summary>
    /// The second chunk renders while the lead plays, and a short lead before a
    /// long sentence leaves a silence: measured 2026-11-30 (item 84) on 40
    /// paragraphs, 2 to 5 gaps in 79 transitions per run, up to 2.9 s, every one
    /// between the lead and the second chunk. Splitting the second chunk at a
    /// sentence boundary does not help (those chunks are one long sentence), and
    /// cutting at any space sounds wrong, so this cuts only after a comma,
    /// semicolon, colon or dash, at the last one that leaves a first piece
    /// between the lead's length and the limit. No such mark: left whole, and
    /// the wait stays. What follows the cut is merged into the next chunk under
    /// the usual rule. The session trims the edge silence at the cut so it
    /// sounds like the comma it is (see <see cref="EndsSentence"/>).
    /// </summary>
    private static void CutSecondAtClause(List<string> merged, int minChars, int mergeCeiling)
    {
        if (merged.Count < 2) return;
        int limit = Math.Max(SecondChunkLeadMultiple * merged[0].Length, MinAllowedMaxChars);
        string second = merged[1];
        if (second.Length <= limit) return;

        var sentences = SplitSentences(second, 1);
        if (sentences.Count > 1 && sentences[0].Length <= limit)
        {
            string packed = sentences[0];
            int used = 1;
            while (used < sentences.Count)
            {
                string j = Joiner(packed);
                if (packed.Length + j.Length + sentences[used].Length > limit) break;
                packed += j + sentences[used];
                used++;
            }
            string tail = "";
            for (int k = used; k < sentences.Count; k++)
                tail = tail.Length == 0 ? sentences[k] : tail + Joiner(tail) + sentences[k];
            merged[1] = packed;
            AppendSecondTail(merged, tail, minChars, mergeCeiling);
            return;
        }

        int lo = Math.Max(merged[0].Length, 20), cutAt = -1;
        for (int i = Math.Min(limit - 1, second.Length - 2); i >= lo && cutAt < 0; i--)
        {
            char c = second[i];
            char nextChar = second[i + 1];
            bool next = char.IsWhiteSpace(nextChar);
            if (next && (c is ',' or ';' or ':' or '\u2014' or '\u2013'
                         || ((c is '"' or '\u201D') && second[i - 1] == ',')))
                cutAt = i + 1;
            else if ((c is '\u2014' or '\u2013') && char.IsWhiteSpace(second[i - 1]))
                cutAt = i + 1;
            else if (c is '\u3001' or '\uFF0C' or '\uFF1B' or '\uFF1A'
                     && !CjkClosers.Contains(nextChar) && nextChar is not ('"' or '\''))
                cutAt = i + 1;
            else if (CjkClosers.Contains(c)
                     && second[i - 1] is '\u3001' or '\uFF0C' or '\uFF1B' or '\uFF1A'
                     && !CjkClosers.Contains(nextChar) && nextChar is not ('"' or '\''))
                cutAt = i + 1;
        }
        if (cutAt < 0) return;

        string first = second[..cutAt].Trim(), rest = second[cutAt..].Trim();
        merged[1] = first;
        AppendSecondTail(merged, rest, minChars, mergeCeiling);
    }

    private static void AppendSecondTail(List<string> merged, string rest, int minChars, int mergeCeiling)
    {
        if (rest.Length == 0) return;
        if (merged.Count > 2 && (rest.Length < minChars || merged[2].Length < minChars)
            && rest.Length + Joiner(rest).Length + merged[2].Length <= mergeCeiling)
            merged[2] = rest + Joiner(rest) + merged[2];
        else
            merged.Insert(2, rest);
    }

    /// <summary>
    /// Whether a chunk ends where its sentence does: its last character, past
    /// closing quotes and brackets, is a sentence terminator. False for a chunk
    /// cut mid-sentence, by <see cref="CutSecondAtClause"/> or by the
    /// long-sentence splitter.
    /// </summary>
    public static bool EndsSentence(string chunk)
    {
        int i = chunk.Length - 1;
        while (i >= 0 && (char.IsWhiteSpace(chunk[i]) || chunk[i] is '"' or '\'' or ')' or ']' or '\u201D' or '\u2019' or '\u00BB' or '\u203A'
                          || CjkClosers.Contains(chunk[i])))
            i--;
        return i >= 0 && (chunk[i] is '.' or '!' or '?' or '\u2026' or '\u0964' or '\u061F' || FullwidthTerminators.Contains(chunk[i]));
    }

    /// <summary>
    /// Same chunks as <see cref="Chunk"/>, plus each one's span in the input text.
    ///
    /// Callers need this because they report positions back to something that
    /// still holds the original string — SAPI word-boundary events, the Reader
    /// tab's highlight. Recovering the span with <c>IndexOf(chunkText)</c> does
    /// not work: the chunker normalises whitespace (it splits on <c>\s+</c>,
    /// rejoins with a single space, and trims), so a chunk built from
    /// "First one.\nSecond one." is not a substring of it. Measured on the real
    /// caller, every chunk of newline-, tab-, or double-space-separated text
    /// missed, and the fallback then accumulated in rewritten coordinates and
    /// drifted against the source. Same family of defect as R-2, one layer up.
    /// </summary>
    /// <param name="leadChars">See <see cref="Chunk"/>. 0 leaves the first chunk alone.</param>
    public static List<TextChunk> ChunkWithOffsets(
        string text, int maxChars = MaxChunkChars, int minChars = MinChunkChars, int leadChars = 0,
        bool cutSecondAtClause = false)
    {
        var chunks = Chunk(text, maxChars, minChars, leadChars, cutSecondAtClause);
        var result = new List<TextChunk>(chunks.Count);
        if (string.IsNullOrEmpty(text))
        {
            foreach (var c in chunks) result.Add(new TextChunk(c, 0, 0, TextOffsetMap.Identity(0)));
            return result;
        }

        int cursor = 0;
        foreach (var chunk in chunks)
        {
            result.Add(Align(text, chunk, ref cursor));
        }
        return result;
    }

    /// <summary>
    /// Locate <paramref name="chunk"/> in <paramref name="text"/> at or after
    /// <paramref name="cursor"/>, tolerating the whitespace the chunker
    /// rewrote.
    ///
    /// Relies on one invariant of the three passes: they only ever drop or
    /// substitute <em>whitespace</em>, so the non-whitespace characters of the
    /// chunks, concatenated, are exactly the non-whitespace characters of the
    /// input. Walking both strings while skipping whitespace therefore recovers
    /// the true span. <c>ChunkWithOffsets_spans_are_exact</c> pins the invariant
    /// so a future chunker change that breaks it fails loudly here rather than
    /// silently mis-highlighting.
    /// </summary>
    private static TextChunk Align(string text, string chunk, ref int cursor)
    {
        int p = cursor;
        int start = -1, end = -1;
        var origins = new int[chunk.Length];

        for (int c = 0; c < chunk.Length; c++)
        {
            char ch = chunk[c];
            if (char.IsWhiteSpace(ch))
            {
                // A space in the chunk may stand for a newline, a tab, or a run
                // of several characters in the input. Anchor it at the first of
                // them — the position just past the previous real character.
                origins[c] = Math.Min(p, text.Length);
                continue;
            }

            // Skip only whitespace. Skipping a mismatching non-whitespace
            // character would resynchronise on the wrong occurrence and hide the
            // broken invariant behind a plausible-looking offset.
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;

            if (p >= text.Length || text[p] != ch)
            {
                // Invariant broken. Fill the rest of the map with the last known
                // position and degrade to the span found so far, rather than
                // throwing: a slightly wrong highlight beats a failed Speak.
                int fallback = Math.Min(p, text.Length);
                for (int k = c; k < origins.Length; k++) origins[k] = fallback;
                if (start < 0) { start = cursor; end = cursor; }
                cursor = end;
                return new TextChunk(chunk, start, end - start,
                    TextOffsetMap.FromOrigins(origins, text.Length, end));
            }

            if (start < 0) start = p;
            origins[c] = p;
            end = ++p;
        }

        if (start < 0) { start = cursor; end = cursor; }  // all-whitespace chunk
        cursor = end;
        // The map's end is the chunk's end, not the text's: a span that ends at
        // the chunk's last character is measured to one past it, and resolving
        // that to text.Length made the last word of every chunk run on to the
        // end of the utterance. See TextOffsetMap._end.
        return new TextChunk(chunk, start, end - start,
            TextOffsetMap.FromOrigins(origins, text.Length, end));
    }

    /// <summary>
    /// Pass 1. Port of the vendored <c>Helper.ChunkText</c>; see the type remarks
    /// for why it is a port rather than a call.
    /// </summary>
    public static List<string> SplitSentences(string text, int maxLength = 300)
    {
        var chunks = new List<string>();
        if (text is null) return chunks;

        var paragraphs = ParagraphBreakRx().Split(text.Trim())
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        foreach (var paragraph in paragraphs)
        {
            var sentences = SentenceBreakRx().Split(paragraph);
            string current = "";

            foreach (var sentence in sentences)
            {
                if (string.IsNullOrEmpty(sentence)) continue;

                if (current.Length + sentence.Length + 1 <= maxLength)
                {
                    if (!string.IsNullOrEmpty(current)) current += Joiner(current);
                    current += sentence;
                }
                else
                {
                    if (!string.IsNullOrEmpty(current)) chunks.Add(current.Trim());
                    current = sentence;
                }
            }

            if (!string.IsNullOrEmpty(current)) chunks.Add(current.Trim());
        }

        if (chunks.Count == 0) chunks.Add(text.Trim());
        return chunks;
    }

    private static IEnumerable<string> SplitLongChunk(string text, int maxLength)
    {
        int pos = 0;
        while (pos < text.Length)
        {
            if (text.Length - pos <= maxLength)
            {
                yield return text.Substring(pos).Trim();
                yield break;
            }

            int boundary = FindSoftBoundary(text, pos, pos + maxLength);
            yield return text.Substring(pos, boundary - pos).Trim();
            pos = boundary;
            while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
        }
    }

    /// <summary>
    /// Best break point at or before <paramref name="end"/>, in descending order of
    /// preference: punctuation in the latter half of the window, then any
    /// whitespace in the window, then the next whitespace after it.
    ///
    /// The whitespace fallback deliberately searches the whole window rather than
    /// just the latter half: restricting it risks a hard cut mid-word whenever the
    /// latter half happens to contain no spaces. The final fallback overshoots
    /// <paramref name="end"/> for the same reason — an oversize chunk is a
    /// pacing problem, a severed word is an audible one.
    ///
    /// <para>Except where no word can be severed: Japanese and Chinese have no
    /// spaces, so a run of them with no punctuation used to come back whole,
    /// however long. Between two ideographs or kana a cut is as clean as a
    /// space, so before overshooting take the latest such cut in the window —
    /// never between the halves of a surrogate pair, and never before a
    /// combining mark. The ideographic and fullwidth comma, semicolon and colon
    /// are soft boundaries beside the ASCII ones.</para>
    /// </summary>
    private static int FindSoftBoundary(string text, int start, int end)
    {
        int half = start + (end - start) / 2;
        for (int i = end - 1; i > half; i--)
        {
            char c = text[i];
            if (c is '—' or '\u3001' or '\uFF0C' or '\uFF1B' or '\uFF1A')
                return i + 1;
            if (c is ',' or ';' or ':' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))
                return i + 1;
        }

        for (int i = end - 1; i > start; i--)
        {
            if (char.IsWhiteSpace(text[i])) return i + 1;
        }

        for (int i = end; i > half; i--)
        {
            if (IsCleanUnspacedCut(text, i)) return i;
        }

        for (int i = end; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i])) return i + 1;
        }

        return text.Length;
    }

    /// <summary>
    /// True when cutting <paramref name="text"/> before index <paramref name="i"/>
    /// severs no word: one side is in a script written without spaces, and the
    /// cut splits neither a surrogate pair nor a base from its combining mark.
    /// </summary>
    private static bool IsCleanUnspacedCut(string text, int i)
    {
        if (i <= 0 || i >= text.Length) return false;
        char after = text[i];
        if (char.IsLowSurrogate(after)) return false;
        var category = CharUnicodeInfo.GetUnicodeCategory(after);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark) return false;
        return IsUnspacedAt(text, i - 1) || IsUnspacedAt(text, i);
    }

    /// <summary>
    /// CJK radicals through unified ideographs (kana, CJK punctuation and
    /// bopomofo included), compatibility ideographs, fullwidth forms, and the
    /// supplementary ideograph planes (Extension B onward, U+20000 to U+3FFFF).
    /// A surrogate is judged by the code point its pair makes, not by being a
    /// surrogate: an emoji is not CJK, and treating it as CJK glued
    /// "Thanks 🙏" to the next sentence with no space (Fable review of batch 3).
    /// A lone surrogate is not. Thai, Lao, Khmer and Myanmar also go without
    /// spaces but are left out: their clusters carry combining vowels, and they
    /// have spaces between phrases in practice, which the whitespace fallback
    /// takes.
    /// </summary>
    private static bool IsUnspacedAt(string s, int i)
    {
        char c = s[i];
        if (char.IsHighSurrogate(c))
            return i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])
                && IsUnspacedCodePoint(char.ConvertToUtf32(c, s[i + 1]));
        if (char.IsLowSurrogate(c))
            return i > 0 && char.IsHighSurrogate(s[i - 1])
                && IsUnspacedCodePoint(char.ConvertToUtf32(s[i - 1], c));
        return IsUnspacedCodePoint(c);
    }

    private static bool IsUnspacedCodePoint(int cp) =>
        cp is >= 0x2E80 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF
            or >= 0x20000 and <= 0x3FFFF;
}
