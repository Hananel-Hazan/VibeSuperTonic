using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VibeSuperTonic.Core.Synthesis.BlueTts;

/// <summary>
/// Pure-C# port of BlueTTS V3's <c>blue_onnx/ipa_text.py</c>: IPA normalization,
/// Latin-run inline code-switching detection inside Hebrew, <c>&lt;lang&gt;...&lt;/lang&gt;</c>
/// vocab encoding, and 300-token chunk packing.
///
/// <para>Keeping inline code-switching strictly inside the BlueTTS frontend ensures
/// <c>SentenceChunker</c>, <c>TextOffsetMap</c>, and <c>BoundaryPlanner</c> always see
/// clean plain text with accurate word offsets.</para>
/// </summary>
public static partial class BlueTtsIpaText
{
    private const int RegexTimeoutMs = 2000;

    // Affricate ligatures matching blue_onnx/ipa_text.py verbatim.
    [GeneratedRegex(@"t\u0361s|ts(?=[^\w]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AffricateTsRx();

    [GeneratedRegex(@"t\u0361\u0283|t\u0283", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AffricateTshRx();

    [GeneratedRegex(@"d\u0361\u0292|d\u0292", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AffricateDzhRx();

    [GeneratedRegex(@"d\u0361z|dz", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AffricateDzRx();

    [GeneratedRegex(@"[♥☆♡©]", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex SpecialStripRx();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MultiSpaceRx();

    [GeneratedRegex(@"[.!?;:,'""')\]}…。\\』】〉》›»]$", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TerminalRx();

    [GeneratedRegex(@"</?\w+>", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AnyTagRx();

    // Linear-time (non-backtracking) matcher for explicit <lang>...</lang> spans:
    // restricting the inner content to `[^<]*` prevents O(N^2) backtracking on repeated
    // unclosed `<tag>` runs such as C# generics or HTML fragments.
    [GeneratedRegex(@"<(he|en|es|it|de|ru|ge)>([^<]*)</\1>", RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex InlineSpanRx();

    [GeneratedRegex(@"(<(he|en|es|it|de|ru|ge)>[^<]*</\2>|</?\w+>)", RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex SpanOrTagRx();

    [GeneratedRegex(@"\s*\[[^\]]*\]\s*", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex BracketTagRx();

    private const string LatinChars = @"A-Za-z\u00C0-\u00D6\u00D8-\u00F6\u00F8-\u024F";
    private const string LatinWord = $@"\d*[{LatinChars}][{LatinChars}\d]*(?:['’.\-][{LatinChars}\d]+)*";

    [GeneratedRegex($@"{LatinWord}(?:\s+(?:{LatinWord}|\d+(?:[.,]\d+)*(?![{LatinChars}\d])))*", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex LatinRunRx();

    // "BlueTTS" -> "Blue TTS", "ChatGPT" -> "Chat GPT", "OpenAI" -> "Open AI"
    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z]{2,}(?![A-Za-z]))", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CapsTailRx();

    [GeneratedRegex(@"\w$", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex EndsWordCharRx();

    [GeneratedRegex(@"[""“”„]", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex StripQuotesRx();

    private static readonly string[] PunctNoLeadSpace = [",", ".", "!", "?", ";", ":", "'"];

    /// <summary>
    /// Normalize an IPA string to the exact form BlueTTS V3 was trained on
    /// (NFD, emoji strip, typographic replacements, affricate ligatures, Hebrew
    /// <c>r→ʁ / g→ɡ / ʦ→ts</c>, and optional terminal period).
    /// </summary>
    public static string NormalizeIpa(string text, string? lang = null, bool finalPeriod = true)
    {
        bool isHebrew = string.Equals(lang, "he", StringComparison.OrdinalIgnoreCase);
        return NormalizeIpaCore(text, isHebrew, finalPeriod, out _);
    }

    private static string NormalizeIpaCore(string text, bool isHebrew, bool finalPeriod, out bool endsWithTerminal)
    {
        if (string.IsNullOrEmpty(text))
        {
            endsWithTerminal = false;
            return finalPeriod ? "." : string.Empty;
        }

        string s = text.Trim().Normalize(NormalizationForm.FormD);
        s = StripEmoji(s);

        // Symbol & typographic quote/dash replacements matching ipa_text.py _REPLACE.
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            sb.Append(c switch
            {
                '“' or '”' => '"',
                '‘' or '’' or '´' or '`' => '\'',
                '–' or '‑' or '—' => '-',
                '_' or '[' or ']' or '|' or '^' or '$' => ' ',
                _ => c,
            });
        }
        s = sb.ToString();
        s = SpecialStripRx().Replace(s, string.Empty);

        foreach (string p in PunctNoLeadSpace)
            s = s.Replace(" " + p, p, StringComparison.Ordinal);

        foreach (string q in new[] { "\"\"", "''", "``" })
        {
            string single = q[..1];
            while (s.Contains(q, StringComparison.Ordinal))
                s = s.Replace(q, single, StringComparison.Ordinal);
        }

        if (isHebrew)
            s = s.Replace('r', 'ʁ').Replace('g', 'ɡ');

        s = AffricateTsRx().Replace(s, "ʦ");
        s = AffricateTshRx().Replace(s, "ʧ");
        s = AffricateDzhRx().Replace(s, "ʤ");
        s = AffricateDzRx().Replace(s, "ʣ");

        if (isHebrew)
            s = s.Replace("ʦ", "ts", StringComparison.Ordinal);

        s = MultiSpaceRx().Replace(s, " ").Trim();
        endsWithTerminal = s.Length > 0 && TerminalRx().IsMatch(s);
        if (finalPeriod && !endsWithTerminal)
            s += ".";

        return s;
    }

    /// <summary>Strip emoji codepoints matching <c>ipa_text.py</c> <c>_EMOJI</c>.</summary>
    public static string StripEmoji(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            if (IsEmojiCodePoint(cp))
                continue;
            sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    private static bool IsEmojiCodePoint(int cp) =>
        (cp >= 0x1F600 && cp <= 0x1F64F) ||
        (cp >= 0x1F300 && cp <= 0x1F5FF) ||
        (cp >= 0x1F680 && cp <= 0x1F6FF) ||
        (cp >= 0x1F700 && cp <= 0x1F77F) ||
        (cp >= 0x1F780 && cp <= 0x1F7FF) ||
        (cp >= 0x1F800 && cp <= 0x1F8FF) ||
        (cp >= 0x1F900 && cp <= 0x1F9FF) ||
        (cp >= 0x1FA00 && cp <= 0x1FA6F) ||
        (cp >= 0x1FA70 && cp <= 0x1FAFF) ||
        (cp >= 0x2600 && cp <= 0x26FF) ||
        (cp >= 0x2700 && cp <= 0x27BF) ||
        (cp >= 0x1F1E6 && cp <= 0x1F1FF);

    /// <summary>
    /// Wrap Latin-script runs inside Hebrew text in <c>&lt;en&gt;...&lt;/en&gt;</c> tags,
    /// stripping combining marks on Latin words and splitting camelCase+ALLCAPS tails
    /// (<c>BlueTTS</c> → <c>Blue TTS</c>). Non-Hebrew text is returned unchanged.
    /// </summary>
    public static string TagLatinRuns(string text, string lang)
    {
        if (string.IsNullOrEmpty(text) || !string.Equals(lang, "he", StringComparison.OrdinalIgnoreCase))
            return text ?? string.Empty;

        var sb = new StringBuilder(text.Length + 16);
        int last = 0;
        foreach (Match m in SpanOrTagRx().Matches(text))
        {
            if (m.Index > last)
                sb.Append(TagPlainSegment(text[last..m.Index]));
            sb.Append(m.Value);
            last = m.Index + m.Length;
        }
        if (last < text.Length)
            sb.Append(TagPlainSegment(text[last..]));
        return sb.ToString();
    }

    private static string TagPlainSegment(string segment) =>
        LatinRunRx().Replace(segment, m => $"<en>{PrepareEnglishRun(m.Value)}</en>");

    internal static string PrepareEnglishRun(string run)
    {
        string nfd = run.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(nfd.Length);
        foreach (char c in nfd)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return CapsTailRx().Replace(sb.ToString(), " ");
    }

    /// <summary>
    /// Split text containing inline <c>&lt;lang&gt;...&lt;/lang&gt;</c> spans into ordered
    /// <c>(Lang, Text)</c> segments, mirroring <c>TextProcessor._phonemize_mixed_release</c>.
    /// </summary>
    public static List<(string Lang, string Text)> SplitInlineSpans(string text, string primaryLang)
    {
        var result = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        int last = 0;
        foreach (Match m in InlineSpanRx().Matches(text))
        {
            if (m.Index > last)
            {
                string before = text[last..m.Index].Trim();
                if (before.Length > 0) result.Add((primaryLang, before));
            }
            string spanLang = BlueTtsAssets.NormalizeModelLanguage(m.Groups[1].Value);
            string inner = m.Groups[2].Value.Trim();
            if (inner.Length > 0) result.Add((spanLang, inner));
            last = m.Index + m.Length;
        }
        if (last < text.Length)
        {
            string tail = text[last..].Trim();
            if (tail.Length > 0) result.Add((primaryLang, tail));
        }
        return result;
    }

    public static bool HasInlineSpans(string text) =>
        !string.IsNullOrEmpty(text) && InlineSpanRx().IsMatch(text);

    public static string StripLangTags(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : AnyTagRx().Replace(text, string.Empty);

    public static string StripBracketTags(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : BracketTagRx().Replace(text, " ").Trim();

    /// <summary>
    /// Join mixed-language phonemized segments into one IPA string matching
    /// <c>TextProcessor._phonemize_mixed_release</c> (strips mid-sentence trailing periods
    /// added by a span's G2P when the source span did not end with punctuation).
    /// </summary>
    public static string JoinMixedSegments(IReadOnlyList<(string Lang, string Source, string RawIpa)> segments)
    {
        var parts = new List<string>(segments.Count);
        for (int k = 0; k < segments.Count; k++)
        {
            var (lg, src, rawIpa) = segments[k];
            if (!HasLetterOrDigit(src))
            {
                string punct = StripQuotesRx().Replace(src, string.Empty).Trim();
                if (punct.Length > 0) parts.Add(punct);
                continue;
            }

            string ipa = NormalizeIpa(StripLangTags(rawIpa), lg, finalPeriod: false);
            if (k < segments.Count - 1
                && ipa.EndsWith('.')
                && !ipa.EndsWith("..", StringComparison.Ordinal)
                && EndsWordCharRx().IsMatch(src))
            {
                ipa = ipa[..^1].TrimEnd();
            }

            if (!string.IsNullOrWhiteSpace(ipa))
                parts.Add(ipa);
        }

        return string.Join(' ', parts);
    }

    /// <summary>
    /// Encode normalized IPA wrapped in <c>&lt;lang&gt;...&lt;/lang&gt;</c> using
    /// <c>vocab.json</c> <c>char_to_id</c>. Unknown symbols map to <paramref name="padId"/>.
    /// </summary>
    public static long[] EncodeTagged(
        string ipa,
        string lang,
        IReadOnlyDictionary<string, int> charToId,
        int padId = 0,
        string openTag = "<",
        string closeTag = ">",
        string slashTag = "/")
    {
        string text = NormalizeIpa(StripLangTags(ipa), lang, finalPeriod: true);
        string code = CanonicalTagCode(lang);

        var ids = new List<long>(text.Length + 2 * code.Length + 5);
        int openId = charToId.TryGetValue(openTag, out int oId) ? oId : padId;
        int closeId = charToId.TryGetValue(closeTag, out int cId) ? cId : padId;
        int slashId = charToId.TryGetValue(slashTag, out int sId) ? sId : padId;

        ids.Add(openId);
        foreach (char c in code)
            ids.Add(charToId.TryGetValue(c.ToString(), out int cid) ? cid : padId);
        ids.Add(closeId);

        foreach (char ch in text)
            ids.Add(charToId.TryGetValue(ch.ToString(), out int id) ? id : padId);

        ids.Add(openId);
        ids.Add(slashId);
        foreach (char c in code)
            ids.Add(charToId.TryGetValue(c.ToString(), out int cid) ? cid : padId);
        ids.Add(closeId);

        return ids.ToArray();
    }

    /// <summary>Exact token length of <see cref="EncodeTagged"/> without needing a vocabulary.</summary>
    public static int TaggedLength(string ipa, string lang)
    {
        string code = CanonicalTagCode(lang);
        return NormalizeIpa(StripLangTags(ipa), lang, finalPeriod: true).Length + 2 * code.Length + 5;
    }

    /// <summary>
    /// Split an IPA string into chunks each fitting within <paramref name="maxTokens"/>
    /// (including <c>&lt;lang&gt;...&lt;/lang&gt;</c> tags), splitting on sentence marks,
    /// then clause marks, then spaces, then hard-cutting pathological spaceless runs.
    /// </summary>
    public static List<string> ChunkPhonemes(string ipa, string lang, int maxTokens = BlueTtsAssets.DefaultMaxChunkTokens)
    {
        string cleaned = StripLangTags(ipa).Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) return [];

        string code = CanonicalTagCode(lang);
        int tagOverhead = 2 * code.Length + 5;
        bool isHebrew = string.Equals(lang, "he", StringComparison.OrdinalIgnoreCase);

        if (NormalizeIpaCore(cleaned, isHebrew, finalPeriod: true, out _).Length + tagOverhead <= maxTokens)
            return [cleaned];

        var packer = new ChunkPacker(isHebrew, tagOverhead, maxTokens);
        foreach (string sent in SplitByTerminators(cleaned, ".!?;…\n"))
        {
            string sentNorm = NormalizeIpaCore(sent, isHebrew, finalPeriod: false, out bool sentEndsTerm);
            int sentLen = sentNorm.Length + (sentNorm.Length == 0 || !sentEndsTerm ? 1 : 0) + tagOverhead;
            if (sentLen <= maxTokens)
            {
                packer.Pack(sent, sentNorm, sentEndsTerm);
                continue;
            }

            foreach (string clause in SplitByTerminators(sent, ",:–—-"))
            {
                string clauseNorm = NormalizeIpaCore(clause, isHebrew, finalPeriod: false, out bool clauseEndsTerm);
                int clauseLen = clauseNorm.Length + (clauseNorm.Length == 0 || !clauseEndsTerm ? 1 : 0) + tagOverhead;
                if (clauseLen <= maxTokens)
                {
                    packer.Pack(clause, clauseNorm, clauseEndsTerm);
                    continue;
                }

                foreach (string word in clause.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    string wordNorm = NormalizeIpaCore(word, isHebrew, finalPeriod: false, out bool wordEndsTerm);
                    int wordLen = wordNorm.Length + (wordNorm.Length == 0 || !wordEndsTerm ? 1 : 0) + tagOverhead;
                    if (wordLen <= maxTokens)
                    {
                        packer.Pack(word, wordNorm, wordEndsTerm);
                    }
                    else
                    {
                        // Pathological single token exceeding maxTokens: cut safely on char budget.
                        int overhead = 2 * code.Length + 6;
                        int sliceMax = Math.Max(16, maxTokens - overhead);
                        for (int i = 0; i < word.Length;)
                        {
                            int len = Math.Min(sliceMax, word.Length - i);
                            if (i + len < word.Length && char.IsHighSurrogate(word[i + len - 1]))
                                len = Math.Max(1, len - 1);
                            string piece = word.Substring(i, len);
                            packer.AddDirectSlice(piece);
                            i += len;
                        }
                    }
                }
            }
        }
        return packer.Finish();
    }

    public static bool HasLetterOrDigit(string text)
    {
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c)) return true;
        }
        return false;
    }

    public static bool HasHebrewLetters(string text)
    {
        foreach (char c in text)
        {
            if (c is >= '\u0590' and <= '\u05FF') return true;
        }
        return false;
    }

    private static string CanonicalTagCode(string lang)
    {
        string primary = (lang ?? "en").Trim().ToLowerInvariant().Split('-', '_')[0];
        var sb = new StringBuilder(primary.Length);
        foreach (char c in primary)
        {
            if (c is >= 'a' and <= 'z') sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "en";
    }

    private static bool IsPunctNoLeadSpaceChar(char c) =>
        c is ',' or '.' or '!' or '?' or ';' or ':' or '\'';

    private ref struct ChunkPacker
    {
        private readonly bool _isHebrew;
        private readonly int _tagOverhead;
        private readonly int _maxTokens;
        private readonly List<string> _chunks;
        private readonly StringBuilder _cur;
        private int _curNormLen;
        private bool _curEndsTerm;
        private char _curLastChar;

        public ChunkPacker(bool isHebrew, int tagOverhead, int maxTokens)
        {
            _isHebrew = isHebrew;
            _tagOverhead = tagOverhead;
            _maxTokens = maxTokens;
            _chunks = new List<string>();
            _cur = new StringBuilder();
        }

        public void Pack(string piece, string pieceNorm, bool pieceEndsTerm)
        {
            piece = piece.Trim();
            if (piece.Length == 0) return;

            if (_cur.Length > 0)
            {
                if (pieceNorm.Length == 0)
                {
                    int candTaggedLen = _curNormLen + (_curNormLen == 0 || !_curEndsTerm ? 1 : 0) + _tagOverhead;
                    if (candTaggedLen <= _maxTokens)
                    {
                        _cur.Append(' ').Append(piece);
                        return;
                    }
                }
                else if (_curNormLen == 0)
                {
                    int candTaggedLen = pieceNorm.Length + (!pieceEndsTerm ? 1 : 0) + _tagOverhead;
                    if (candTaggedLen <= _maxTokens)
                    {
                        _cur.Append(' ').Append(piece);
                        _curNormLen = pieceNorm.Length;
                        _curEndsTerm = pieceEndsTerm;
                        _curLastChar = pieceNorm[^1];
                        return;
                    }
                }
                else if (!IsPunctNoLeadSpaceChar(pieceNorm[0]))
                {
                    int joinedNormLen = _curNormLen + 1 + pieceNorm.Length;
                    int candTaggedLen = joinedNormLen + (!pieceEndsTerm ? 1 : 0) + _tagOverhead;
                    if (candTaggedLen <= _maxTokens)
                    {
                        _cur.Append(' ').Append(piece);
                        _curNormLen = joinedNormLen;
                        _curEndsTerm = pieceEndsTerm;
                        _curLastChar = pieceNorm[^1];
                        return;
                    }
                }
                else if (!(pieceNorm[0] == '\'' && _curLastChar == '\''))
                {
                    int joinedNormLen = _curNormLen + pieceNorm.Length;
                    int candTaggedLen = joinedNormLen + (!pieceEndsTerm ? 1 : 0) + _tagOverhead;
                    if (candTaggedLen <= _maxTokens)
                    {
                        _cur.Append(' ').Append(piece);
                        _curNormLen = joinedNormLen;
                        _curEndsTerm = pieceEndsTerm;
                        _curLastChar = pieceNorm[^1];
                        return;
                    }
                }
                else
                {
                    string cand = _cur.ToString() + " " + piece;
                    string candNorm = NormalizeIpaCore(cand, _isHebrew, finalPeriod: false, out bool candEndsTerm);
                    int candTaggedLen = candNorm.Length + (candNorm.Length == 0 || !candEndsTerm ? 1 : 0) + _tagOverhead;
                    if (candTaggedLen <= _maxTokens)
                    {
                        _cur.Append(' ').Append(piece);
                        _curNormLen = candNorm.Length;
                        _curEndsTerm = candEndsTerm;
                        _curLastChar = candNorm.Length > 0 ? candNorm[^1] : '\0';
                        return;
                    }
                }

                _chunks.Add(_cur.ToString());
                _cur.Clear();
            }

            _cur.Append(piece);
            _curNormLen = pieceNorm.Length;
            _curEndsTerm = pieceEndsTerm;
            _curLastChar = pieceNorm.Length > 0 ? pieceNorm[^1] : '\0';
        }

        public void AddDirectSlice(string slice)
        {
            if (_cur.Length > 0)
            {
                _chunks.Add(_cur.ToString());
                _cur.Clear();
            }
            string sliceNorm = NormalizeIpaCore(slice, _isHebrew, finalPeriod: false, out bool sliceEndsTerm);
            _cur.Append(slice);
            _curNormLen = sliceNorm.Length;
            _curEndsTerm = sliceEndsTerm;
            _curLastChar = sliceNorm.Length > 0 ? sliceNorm[^1] : '\0';
        }

        public List<string> Finish()
        {
            if (_cur.Length > 0)
            {
                _chunks.Add(_cur.ToString());
                _cur.Clear();
            }
            return _chunks;
        }
    }

    private static List<string> SplitByTerminators(string text, string terminators)
    {
        var pieces = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (terminators.IndexOf(text[i]) >= 0)
            {
                int j = i + 1;
                while (j < text.Length && terminators.IndexOf(text[j]) >= 0) j++;
                string part = text[start..j].Trim();
                if (part.Length > 0) pieces.Add(part);
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                start = j;
                i = j - 1;
            }
        }
        if (start < text.Length)
        {
            string tail = text[start..].Trim();
            if (tail.Length > 0) pieces.Add(tail);
        }
        return pieces;
    }
}
