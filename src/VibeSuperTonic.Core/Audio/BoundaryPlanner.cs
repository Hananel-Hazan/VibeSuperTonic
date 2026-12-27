using System.Globalization;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Core.Audio;

/// <summary>
/// Turns a rendered chunk into the boundary events its audio should fire.
///
/// This is a port of the Windows engine's <c>EmitWordBoundaries</c> /
/// <c>EmitSentenceBoundary</c> into frames instead of stream bytes, and it is a
/// deliberate port rather than a reimplementation: the placement rule is
/// <em>proportional</em> — a word starting 40% of the way through a chunk's
/// characters is placed 40% of the way through that chunk's audio — which is
/// crude but is what five shipped releases of the Windows product do, and what
/// users have judged acceptable. Inventing a better rule for Linux would make
/// the two platforms disagree about the same text while giving no way to tell
/// which one was wrong. <c>BoundaryPlannerTests</c> pins this to a copy of the
/// engine's algorithm so the two cannot drift apart silently.
///
/// (The proportional rule's real weakness is that it assumes even speaking rate
/// within a chunk, so a chunk with a long pause in it drifts. Chunks are
/// sentence-sized, which bounds the error. Replacing it needs per-token
/// durations out of the model, which the vendored SDK does not surface — worth
/// revisiting only if a future SDK does.)
///
/// Nothing here knows about audio devices, so it runs and is tested on any
/// platform, including the Windows CI job that has no speakers.
/// </summary>
public static class BoundaryPlanner
{
    /// <summary>
    /// What counts as part of a word: letters, digits, combining non-spacing marks
    /// (Hebrew niqqud, Arabic harakat, combining diacritics), apostrophes, hyphens,
    /// Hebrew geresh (<c>\u05F3</c>) and gershayim (<c>\u05F4</c>).
    ///
    /// <para>The right single quotation mark U+2019 and the modifier letter
    /// apostrophe U+02BC count as apostrophes too: text from Word, browsers and
    /// PDFs writes "don’t", which otherwise highlights as two words.</para>
    /// </summary>
    public static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c)
        || c == '\''
        || c == '\u2019'
        || c == '\u02BC'
        || c == '-'
        || c == '\u05F3'
        || c == '\u05F4'
        || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

    /// <summary>
    /// Context-aware word-character test that additionally treats an intra-word
    /// ASCII double-quote (<c>"</c>) as part of a Hebrew acronym when flanked by
    /// Hebrew letters/niqqud (e.g. <c>צה"ל</c>, <c>ארה"ב</c>, <c>בַּ"כ</c>, <c>ד"ר</c>),
    /// without consuming ordinary opening/closing quotes around <c>"hello"</c> or
    /// Latin words like <c>foo-"bar"</c> / <c>don't"hi"</c>.
    /// </summary>
    public static bool IsWordCharAt(string text, int index)
    {
        if (string.IsNullOrEmpty(text) || (uint)index >= (uint)text.Length) return false;
        char c = text[index];
        if (IsWordChar(c)) return true;
        if (c == '"' && index > 0 && index + 1 < text.Length
            && IsHebrewLetterOrMark(text[index - 1])
            && IsHebrewLetter(text[index + 1]))
        {
            return true;
        }
        return false;
    }

    private static bool IsHebrewLetter(char c) =>
        (c is >= '\u05D0' and <= '\u05EA' or >= '\u05F0' and <= '\u05F2' or >= '\uFB1D' and <= '\uFB4F')
        && char.IsLetter(c);

    private static bool IsHebrewLetterOrMark(char c) =>
        IsHebrewLetter(c)
        || (c is >= '\u0591' and <= '\u05C7'
            && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark);

    /// <summary>
    /// Move <paramref name="offset"/> back to the first character of the word it
    /// falls in, so a click inside "kilograms" starts at the k rather than part
    /// way through it.
    /// </summary>
    /// <remarks>
    /// <para>Here, beside <see cref="IsWordChar"/>, because it must use the same
    /// definition of a word as the highlighter. If a click resolved words
    /// differently from the boundary events that drew them, the user would click
    /// the word they can see highlighted and hear a different one start —
    /// apostrophes and hyphens being exactly where the two would part company
    /// ("well-known" is one highlight, so it must also be one click target).</para>
    /// <para>In the daemon rather than in the UI for the reason the state machine
    /// is: behaviour that decides what the product does belongs where every
    /// client gets the same of it. An offset landing on a separator is left
    /// alone — it is already between words, and the renderer starts at the next
    /// one.</para>
    /// </remarks>
    public static int SnapToWordStart(string text, int offset)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (offset <= 0) return 0;
        if (offset >= text.Length) return text.Length;

        // Never start a render on the second half of a surrogate pair: the
        // fragment would begin with a lone low surrogate.
        if (char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1])) offset--;

        if (!IsWordCharAt(text, offset)) return offset;

        int start = offset;
        while (start > 0 && IsWordCharAt(text, start - 1)) start--;
        return start;
    }

    /// <summary>
    /// Append the events for one rendered chunk, in non-decreasing frame order.
    /// </summary>
    /// <param name="into">Collection to append to — typically fed straight to <see cref="BoundaryScheduler"/>.</param>
    /// <param name="chunkText">The chunk as it was handed to the synthesizer.</param>
    /// <param name="map">
    /// Maps an index in <paramref name="chunkText"/> back to the source text.
    /// Must be the composed map for this chunk (sanitizer ∘ pronunciation ∘
    /// chunker), which is what <c>SentenceChunker.ChunkWithOffsets</c> reports.
    /// </param>
    /// <param name="sourceBase">
    /// Where this chunk's source text begins within the whole selection. Added
    /// <em>after</em> the map, never before — adding it first is R-2.
    /// </param>
    /// <param name="chunkFrames">Frames of audio this chunk rendered to.</param>
    /// <param name="streamStartFrame">Frames already written for earlier chunks.</param>
    public static void PlanChunk(
        ICollection<BoundaryEvent> into,
        string chunkText,
        TextOffsetMap map,
        int sourceBase,
        int chunkFrames,
        long streamStartFrame) =>
        PlanChunk(into, chunkText, map, sourceBase, chunkFrames, streamStartFrame, wordTimings: null);

    /// <summary>
    /// Append the events for one rendered chunk in non-decreasing frame order,
    /// using exact model-reported <paramref name="wordTimings"/> (post-DSP
    /// chunk-local frames) when provided and falling back to proportional
    /// placement otherwise.
    /// </summary>
    public static void PlanChunk(
        ICollection<BoundaryEvent> into,
        string chunkText,
        TextOffsetMap map,
        int sourceBase,
        int chunkFrames,
        long streamStartFrame,
        IReadOnlyList<WordTiming>? wordTimings)
    {
        ArgumentNullException.ThrowIfNull(into);
        ArgumentNullException.ThrowIfNull(chunkText);
        ArgumentNullException.ThrowIfNull(map);
        if (sourceBase < 0) throw new ArgumentOutOfRangeException(nameof(sourceBase));
        if (chunkFrames < 0) throw new ArgumentOutOfRangeException(nameof(chunkFrames));
        if (streamStartFrame < 0) throw new ArgumentOutOfRangeException(nameof(streamStartFrame));

        int n = chunkText.Length;
        if (n == 0 || chunkFrames == 0) return;

        into.Add(new BoundaryEvent(
            streamStartFrame,
            sourceBase + map.ToSource(0),
            SourceLengthAt(map, 0, n),
            BoundaryKind.Sentence));

        if (wordTimings is { Count: > 0 })
        {
            long prevFrame = streamStartFrame;
            int emittedWords = 0;
            for (int i = 0; i < wordTimings.Count; i++)
            {
                var wt = wordTimings[i];
                if (wt.CharLength <= 0) continue;

                long rawStart = wt.CharOffset;
                long rawEnd = rawStart + wt.CharLength;
                int charOffset = (int)Math.Clamp(rawStart, 0, n);
                int charEnd = (int)Math.Clamp(rawEnd, charOffset, n);
                int charLen = charEnd - charOffset;
                if (charLen <= 0) continue;

                long frame = streamStartFrame + Math.Clamp(wt.StartFrame, 0, chunkFrames);
                if (frame < prevFrame) frame = prevFrame;
                prevFrame = frame;

                into.Add(new BoundaryEvent(
                    frame,
                    sourceBase + map.ToSource(charOffset),
                    SourceLengthAt(map, charOffset, charLen),
                    BoundaryKind.Word));
                emittedWords++;
            }
            if (emittedWords > 0) return;
        }

        int pos = 0;
        while (pos < n)
        {
            while (pos < n && !IsWordCharAt(chunkText, pos)) pos++;
            if (pos >= n) break;

            int start = pos;
            while (pos < n && IsWordCharAt(chunkText, pos)) pos++;
            int wordLen = pos - start;
            if (wordLen == 0) continue;

            // Integer arithmetic in this order on purpose: (frames × start) / n
            // keeps the rounding identical to the engine's byte-space version,
            // which computes (chunkAudioBytes × start) / n. Doing the division
            // first would round each word down independently and the two
            // platforms would place long chunks a frame or two apart.
            long frame = streamStartFrame + (long)chunkFrames * start / n;

            into.Add(new BoundaryEvent(
                frame,
                sourceBase + map.ToSource(start),
                SourceLengthAt(map, start, wordLen),
                BoundaryKind.Word));
        }
    }

    /// <summary>
    /// How many source characters a span of a chunk covers — the length a client
    /// should select.
    ///
    /// Mirrors <c>SapiEngine.SpeakChunkExec.SourceLengthAt</c>, including the
    /// fallback: a span sitting entirely inside one substitution covers no
    /// distinct source range of its own ("kg" → "kilo grams" is two spoken words
    /// over one source token), and reporting the honest zero gives clients a
    /// zero-width selection they render as nothing at all. One character at the
    /// right place is wrong by less.
    /// </summary>
    public static int SourceLengthAt(TextOffsetMap map, int indexInChunk, int lengthInChunk)
    {
        ArgumentNullException.ThrowIfNull(map);

        int length = map.SourceSpanLength(indexInChunk, lengthInChunk);
        if (length > 0 || lengthInChunk <= 0) return length;

        int start = map.ToSource(indexInChunk);
        return start < map.SourceLength ? 1 : 0;
    }
}

/// <summary>
/// Progressive, strictly-monotonic boundary planner for streaming chunks whose
/// total audio length is not known until the final block arrives.
///
/// <para>Emits the chunk's <see cref="BoundaryKind.Sentence"/> event on the first
/// audio block and advances <see cref="BoundaryKind.Word"/> events incrementally as
/// blocks arrive, so <see cref="Session.SpeechSession.LastBoundary"/> tracks the
/// active word during playback (allowing mid-sentence hotkey/MPRIS2 rate changes
/// and seeks to resume at the current word rather than the start of the sentence).</para>
/// </summary>
public sealed class StreamingBoundaryPlanner
{
    private readonly string _chunkText;
    private readonly TextOffsetMap _map;
    private readonly int _sourceBase;
    private readonly long _chunkStartFrame;
    private readonly long _initialEstimatedFrames;
    private readonly List<(int Start, int Length)> _words = [];

    private bool _sentenceEmitted;
    private bool _emittedAnyAudio;
    private bool _usedModelTimings;
    private int _nextWordIndex;
    private int _emittedCharEnd;
    private long _lastFrame;

    public StreamingBoundaryPlanner(
        string chunkText,
        TextOffsetMap map,
        int sourceBase,
        long chunkStartFrame,
        int sampleRate,
        double effectiveSpeed = 1.0)
    {
        ArgumentNullException.ThrowIfNull(chunkText);
        ArgumentNullException.ThrowIfNull(map);
        if (sourceBase < 0) throw new ArgumentOutOfRangeException(nameof(sourceBase));
        if (chunkStartFrame < 0) throw new ArgumentOutOfRangeException(nameof(chunkStartFrame));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        _chunkText = chunkText;
        _map = map;
        _sourceBase = sourceBase;
        _chunkStartFrame = chunkStartFrame;
        _lastFrame = chunkStartFrame;

        double speed = double.IsFinite(effectiveSpeed) && effectiveSpeed > 0.1 ? effectiveSpeed : 1.0;
        _initialEstimatedFrames = Math.Max(
            sampleRate / 4,
            (long)Math.Round(chunkText.Length * sampleRate / (15.0 * speed)));

        int pos = 0;
        int n = chunkText.Length;
        while (pos < n)
        {
            while (pos < n && !BoundaryPlanner.IsWordCharAt(chunkText, pos)) pos++;
            if (pos >= n) break;

            int start = pos;
            while (pos < n && BoundaryPlanner.IsWordCharAt(chunkText, pos)) pos++;
            if (pos > start) _words.Add((start, pos - start));
        }
    }

    /// <summary>
    /// Plan boundary events for one post-processed streaming block occupying
    /// <c>[blockStartFrame, blockStartFrame + blockFrames)</c>. All emitted events
    /// are guaranteed to have non-decreasing frame numbers.
    /// </summary>
    public void PlanBlock(
        ICollection<BoundaryEvent> into,
        long blockStartFrame,
        int blockFrames,
        bool isFinal,
        IReadOnlyList<WordTiming>? wordTimings = null,
        bool suppressProportional = false)
    {
        ArgumentNullException.ThrowIfNull(into);
        if (blockStartFrame < 0) throw new ArgumentOutOfRangeException(nameof(blockStartFrame));
        if (blockFrames < 0) throw new ArgumentOutOfRangeException(nameof(blockFrames));

        int n = _chunkText.Length;
        if (n == 0) return;

        if (blockFrames > 0) _emittedAnyAudio = true;
        if (!_emittedAnyAudio) return;

        long blockEndFrame = blockStartFrame + blockFrames;
        long floorFrame = Math.Max(_lastFrame, blockStartFrame);

        if (!_sentenceEmitted)
        {
            _sentenceEmitted = true;
            _lastFrame = floorFrame;
            into.Add(new BoundaryEvent(
                floorFrame,
                _sourceBase + _map.ToSource(0),
                BoundaryPlanner.SourceLengthAt(_map, 0, n),
                BoundaryKind.Sentence));
        }

        if (suppressProportional)
            _usedModelTimings = true;

        if (wordTimings is { Count: > 0 })
        {
            int emitted = 0;
            int validTimings = 0;
            for (int i = 0; i < wordTimings.Count; i++)
            {
                var wt = wordTimings[i];
                if (wt.CharLength <= 0) continue;

                long rawStart = wt.CharOffset;
                long rawEnd = rawStart + wt.CharLength;
                int charOffset = (int)Math.Clamp(rawStart, 0, n);
                int charEnd = (int)Math.Clamp(rawEnd, charOffset, n);
                int charLen = charEnd - charOffset;
                if (charLen <= 0) continue;
                validTimings++;

                // Never emit a duplicate or backward word when late model timings arrive
                // after an earlier untimed block already emitted word(s) proportionally.
                if (charOffset < _emittedCharEnd)
                {
                    while (_nextWordIndex < _words.Count && _words[_nextWordIndex].Start < charEnd)
                        _nextWordIndex++;
                    continue;
                }

                long frame = Math.Clamp(blockStartFrame + wt.StartFrame, floorFrame, blockEndFrame);
                if (frame < _lastFrame) frame = _lastFrame;
                _lastFrame = frame;
                _emittedCharEnd = Math.Max(_emittedCharEnd, charEnd);

                into.Add(new BoundaryEvent(
                    frame,
                    _sourceBase + _map.ToSource(charOffset),
                    BoundaryPlanner.SourceLengthAt(_map, charOffset, charLen),
                    BoundaryKind.Word));
                emitted++;

                while (_nextWordIndex < _words.Count && _words[_nextWordIndex].Start < charEnd)
                    _nextWordIndex++;
            }

            if (emitted > 0 || validTimings > 0 || suppressProportional)
            {
                _usedModelTimings = true;
                return;
            }
        }

        if (_usedModelTimings || _nextWordIndex >= _words.Count) return;

        long elapsedChunkFrames = Math.Max(1, blockEndFrame - _chunkStartFrame);

        if (isFinal)
        {
            while (_nextWordIndex < _words.Count)
            {
                var (start, length) = _words[_nextWordIndex++];
                long prop = _chunkStartFrame + elapsedChunkFrames * start / n;
                long frame = Math.Clamp(prop, Math.Max(_lastFrame, blockStartFrame), blockEndFrame);
                _lastFrame = frame;
                _emittedCharEnd = Math.Max(_emittedCharEnd, start + length);

                into.Add(new BoundaryEvent(
                    frame,
                    _sourceBase + _map.ToSource(start),
                    BoundaryPlanner.SourceLengthAt(_map, start, length),
                    BoundaryKind.Word));
            }
            return;
        }

        if (blockFrames == 0) return;

        // Expand total estimate smoothly when audio runs longer than initial prose guess
        // so remaining words stay monotonically spaced across future blocks.
        long estTotal = Math.Max(_initialEstimatedFrames, elapsedChunkFrames + Math.Max(1, elapsedChunkFrames / 6));
        long maxFrameInBlock = Math.Max(floorFrame, blockEndFrame - 1);

        while (_nextWordIndex < _words.Count)
        {
            var (start, length) = _words[_nextWordIndex];
            long targetFrame = _chunkStartFrame + estTotal * start / n;
            if (targetFrame >= blockEndFrame) break;

            long frame = Math.Clamp(targetFrame, Math.Max(_lastFrame, blockStartFrame), maxFrameInBlock);
            _lastFrame = frame;
            _emittedCharEnd = Math.Max(_emittedCharEnd, start + length);
            _nextWordIndex++;

            into.Add(new BoundaryEvent(
                frame,
                _sourceBase + _map.ToSource(start),
                BoundaryPlanner.SourceLengthAt(_map, start, length),
                BoundaryKind.Word));
        }
    }
}
