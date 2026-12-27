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
public static class BlueTtsIpaText
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    // Affricate ligatures matching blue_onnx/ipa_text.py verbatim.
    private static readonly Regex AffricateTsRx = new(
        @"t\u0361s|ts(?=[^\w]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex AffricateTshRx = new(
        @"t\u0361\u0283|t\u0283", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex AffricateDzhRx = new(
        @"d\u0361\u0292|d\u0292", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex AffricateDzRx = new(
        @"d\u0361z|dz", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex SpecialStripRx = new(
        @"[♥☆♡©]", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex MultiSpaceRx = new(
        @"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex TerminalRx = new(
        @"[.!?;:,'""')\]}…。\\』】〉》›»]$", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex AnyTagRx = new(
        @"</?\w+>", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    // Linear-time (non-backtracking) matcher for explicit <lang>...</lang> spans:
    // restricting the inner content to `[^<]*` prevents O(N^2) backtracking on repeated
    // unclosed `<tag>` runs such as C# generics or HTML fragments.
    private static readonly Regex InlineSpanRx = new(
        @"<(he|en|es|it|de|ru|ge)>([^<]*)</\1>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex SpanOrTagRx = new(
        @"(<(he|en|es|it|de|ru|ge)>[^<]*</\2>|</?\w+>)",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex BracketTagRx = new(
        @"\s*\[[^\]]*\]\s*", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private const string LatinChars = @"A-Za-z\u00C0-\u00D6\u00D8-\u00F6\u00F8-\u024F";
    private const string LatinWord = $@"\d*[{LatinChars}][{LatinChars}\d]*(?:['’.\-][{LatinChars}\d]+)*";

    private static readonly Regex LatinRunRx = new(
        $@"{LatinWord}(?:\s+(?:{LatinWord}|\d+(?:[.,]\d+)*(?![{LatinChars}\d])))*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // "BlueTTS" -> "Blue TTS", "ChatGPT" -> "Chat GPT", "OpenAI" -> "Open AI"
    private static readonly Regex CapsTailRx = new(
        @"(?<=[a-z])(?=[A-Z]{2,}(?![A-Za-z]))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex EndsWordCharRx = new(
        @"\w$", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex StripQuotesRx = new(
        @"[""“”„]", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly string[] PunctNoLeadSpace = [",", ".", "!", "?", ";", ":", "'"];

    /// <summary>
    /// Normalize an IPA string to the exact form BlueTTS V3 was trained on
    /// (NFD, emoji strip, typographic replacements, affricate ligatures, Hebrew
    /// <c>r→ʁ / g→ɡ / ʦ→ts</c>, and optional terminal period).
    /// </summary>
    public static string NormalizeIpa(string text, string? lang = null, bool finalPeriod = true)
    {
        if (string.IsNullOrEmpty(text))
            return finalPeriod ? "." : string.Empty;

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
        s = SpecialStripRx.Replace(s, string.Empty);

        foreach (string p in PunctNoLeadSpace)
            s = s.Replace(" " + p, p, StringComparison.Ordinal);

        foreach (string q in new[] { "\"\"", "''", "``" })
        {
            string single = q[..1];
            while (s.Contains(q, StringComparison.Ordinal))
                s = s.Replace(q, single, StringComparison.Ordinal);
        }

        bool isHebrew = string.Equals(lang, "he", StringComparison.OrdinalIgnoreCase);
        if (isHebrew)
            s = s.Replace('r', 'ʁ').Replace('g', 'ɡ');

        s = AffricateTsRx.Replace(s, "ʦ");
        s = AffricateTshRx.Replace(s, "ʧ");
        s = AffricateDzhRx.Replace(s, "ʤ");
        s = AffricateDzRx.Replace(s, "ʣ");

        if (isHebrew)
            s = s.Replace("ʦ", "ts", StringComparison.Ordinal);

        s = MultiSpaceRx.Replace(s, " ").Trim();
        if (finalPeriod && (s.Length == 0 || !TerminalRx.IsMatch(s)))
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
        foreach (Match m in SpanOrTagRx.Matches(text))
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
        LatinRunRx.Replace(segment, m => $"<en>{PrepareEnglishRun(m.Value)}</en>");

    internal static string PrepareEnglishRun(string run)
    {
        string nfd = run.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(nfd.Length);
        foreach (char c in nfd)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return CapsTailRx.Replace(sb.ToString(), " ");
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
        foreach (Match m in InlineSpanRx.Matches(text))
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
        !string.IsNullOrEmpty(text) && InlineSpanRx.IsMatch(text);

    public static string StripLangTags(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : AnyTagRx.Replace(text, string.Empty);

    public static string StripBracketTags(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : BracketTagRx.Replace(text, " ").Trim();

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
                string punct = StripQuotesRx.Replace(src, string.Empty).Trim();
                if (punct.Length > 0) parts.Add(punct);
                continue;
            }

            string ipa = NormalizeIpa(StripLangTags(rawIpa), lg, finalPeriod: false);
            if (k < segments.Count - 1
                && ipa.EndsWith('.')
                && !ipa.EndsWith("..", StringComparison.Ordinal)
                && EndsWordCharRx.IsMatch(src))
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
        if (TaggedLength(cleaned, lang) <= maxTokens) return [cleaned];

        var result = new List<string>();
        foreach (string sent in SplitByTerminators(cleaned, ".!?;…\n"))
        {
            if (TaggedLength(sent, lang) <= maxTokens)
            {
                PackChunk(result, sent, lang, maxTokens);
                continue;
            }

            foreach (string clause in SplitByTerminators(sent, ",:–—-"))
            {
                if (TaggedLength(clause, lang) <= maxTokens)
                {
                    PackChunk(result, clause, lang, maxTokens);
                    continue;
                }

                foreach (string word in clause.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (TaggedLength(word, lang) <= maxTokens)
                    {
                        PackChunk(result, word, lang, maxTokens);
                    }
                    else
                    {
                        // Pathological single token exceeding maxTokens: cut safely on char budget.
                        int overhead = 2 * CanonicalTagCode(lang).Length + 6;
                        int sliceMax = Math.Max(16, maxTokens - overhead);
                        for (int i = 0; i < word.Length;)
                        {
                            int len = Math.Min(sliceMax, word.Length - i);
                            if (i + len < word.Length && char.IsHighSurrogate(word[i + len - 1]))
                                len = Math.Max(1, len - 1);
                            string piece = word.Substring(i, len);
                            result.Add(piece);
                            i += len;
                        }
                    }
                }
            }
        }
        return result;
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

    private static void PackChunk(List<string> chunks, string piece, string lang, int maxTokens)
    {
        piece = piece.Trim();
        if (piece.Length == 0) return;

        if (chunks.Count > 0)
        {
            string candidate = chunks[^1] + " " + piece;
            if (TaggedLength(candidate, lang) <= maxTokens)
            {
                chunks[^1] = candidate;
                return;
            }
        }
        chunks.Add(piece);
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
