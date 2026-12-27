using System.Text;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Audio;

namespace VibeSuperTonic.Core.Synthesis.Kokoro;

/// <summary>
/// Pure-C# text normalization, espeak-ng IPA -> Kokoro v1.0 IPA conversion,
/// and phrase-to-word token alignment.
///
/// <para>Matches upstream <c>misaki/espeak.py</c> (<c>EspeakFallback</c> for English
/// and <c>EspeakG2P</c> for <c>es</c>, <c>fr-fr</c>, <c>hi</c>, <c>it</c>, <c>pt-br</c>)
/// and preserves exact chunk-local UTF-16 word spans for dynamic duration mapping.</para>
/// </summary>
public static class KokoroTextNormalizer
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Punctuation symbols kept as explicit boundary tokens around spoken phrases.</summary>
    public const string PunctuationChars = ";:,.!?¡¿—…\"«»“”()[]";

    // Order longest-first so multi-char replacements match before prefixes.
    // Supports BOTH tied espeak IPA (e.g. "a^ɪ" from phonemizer tie='^') and
    // untied espeak IPA (e.g. "aɪ" from EspeakPhonemizer mode 0x02).
    private static readonly (string Old, string New)[] EnglishEspeakMap =
    [
        ("ʔˌn\u0329", "ʔn"),
        ("ʔn\u0329", "ʔn"),
        ("a^ɪ", "I"),
        ("a^ʊ", "W"),
        ("d^ʒ", "ʤ"),
        ("e^ɪ", "A"),
        ("t^ʃ", "ʧ"),
        ("ɔ^ɪ", "Y"),
        ("ə^l", "ᵊl"),
        ("aɪ", "I"),
        ("aʊ", "W"),
        ("dʒ", "ʤ"),
        ("eɪ", "A"),
        ("tʃ", "ʧ"),
        ("ɔɪ", "Y"),
        ("ʲo", "jo"),
        ("ʲə", "jə"),
        ("ʲ", ""),
        ("ɚ", "əɹ"),
        ("r", "ɹ"),
        ("x", "k"),
        ("ç", "k"),
        ("ɐ", "ə"),
        ("ɬ", "l"),
        ("\u0303", ""),
    ];

    // Exact upstream misaki/espeak.py EspeakG2P e2m rules (both tied and untied).
    private static readonly (string Old, string New)[] MultilingualEspeakMap =
    [
        ("a^ɪ", "I"),
        ("a^ʊ", "W"),
        ("d^z", "ʣ"),
        ("d^ʒ", "ʤ"),
        ("e^ɪ", "A"),
        ("o^ʊ", "O"),
        ("ə^ʊ", "Q"),
        ("s^s", "S"),
        ("t^s", "ʦ"),
        ("t^ʃ", "ʧ"),
        ("ɔ^ɪ", "Y"),
        ("aɪ", "I"),
        ("aʊ", "W"),
        ("dz", "ʣ"),
        ("dʒ", "ʤ"),
        ("eɪ", "A"),
        ("oʊ", "O"),
        ("əʊ", "Q"),
        ("ss", "S"),
        ("ts", "ʦ"),
        ("tʃ", "ʧ"),
        ("ɔɪ", "Y"),
    ];

    private static readonly Regex SyllabicConsonantRx = new(
        @"(\S)\u0329", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex LanguageFlagRx = new(
        @"\([^)]+\)", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex MultiSpaceRx = new(
        @"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>
    /// Normalize Unicode forms coming out of <c>EspeakPhonemizer</c> (which applies NFD):
    /// recompose <c>c\u0327</c> back to Kokoro vocab symbol <c>'ç'</c> (id 78), while
    /// keeping nasal combining tilde <c>\u0303</c> (id 17) decomposed on vowels.
    /// </summary>
    public static string NormalizeIpaUnicode(string ipa)
    {
        if (string.IsNullOrEmpty(ipa)) return "";
        string s = ipa;
        if (s.Contains('\u0327'))
            s = s.Replace("c\u0327", "ç", StringComparison.Ordinal);
        // Ensure precomposed nasal vowels (if any arrive outside NFD) use vocab token '\u0303' (17).
        if (s.IndexOfAny(['ã', 'ẽ', 'ĩ', 'õ', 'ũ']) >= 0)
        {
            s = s.Replace("ã", "a\u0303", StringComparison.Ordinal)
                 .Replace("ẽ", "e\u0303", StringComparison.Ordinal)
                 .Replace("ĩ", "i\u0303", StringComparison.Ordinal)
                 .Replace("õ", "o\u0303", StringComparison.Ordinal)
                 .Replace("ũ", "u\u0303", StringComparison.Ordinal);
        }
        return s;
    }

    /// <summary>
    /// Convert raw <c>espeak-ng</c> IPA to Kokoro v1.0 IPA symbols for one of the
    /// 6 espeak-backed languages (<c>en-us</c>, <c>en-gb</c>, <c>es</c>, <c>fr-fr</c>,
    /// <c>hi</c>, <c>it</c>, <c>pt-br</c>).
    /// </summary>
    public static string ConvertEspeakIpa(
        string espeakIpa,
        string kokoroLanguage,
        bool preserveStress = true,
        bool applyDiphthongMap = true)
    {
        if (string.IsNullOrWhiteSpace(espeakIpa)) return "";

        string lang = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        string ps = NormalizeIpaUnicode(espeakIpa);
        if (ps.Contains('('))
            ps = LanguageFlagRx.Replace(ps, "");

        ps = ps.Trim();
        if (ps.Length == 0) return "";

        if (lang is "en-us" or "en-gb")
        {
            bool british = lang == "en-gb";
            if (applyDiphthongMap)
            {
                foreach (var (oldVal, newVal) in EnglishEspeakMap)
                    ps = ps.Replace(oldVal, newVal, StringComparison.Ordinal);
            }
            else
            {
                // Still clean espeak-only artifacts even if diphthong mapping is disabled (sabotage mode).
                ps = ps.Replace("r", "ɹ", StringComparison.Ordinal)
                       .Replace("\u0303", "", StringComparison.Ordinal);
            }

            // Standalone 'e' (after eɪ -> A) maps to 'A' in misaki EspeakFallback.
            if (applyDiphthongMap)
                ps = ps.Replace("e", "A", StringComparison.Ordinal);

            ps = SyllabicConsonantRx.Replace(ps, "ᵊ$1").Replace("\u0329", "", StringComparison.Ordinal);

            if (british)
            {
                if (applyDiphthongMap)
                {
                    ps = ps.Replace("e^ə", "ɛː", StringComparison.Ordinal)
                           .Replace("eə", "ɛː", StringComparison.Ordinal)
                           .Replace("iə", "ɪə", StringComparison.Ordinal)
                           .Replace("ə^ʊ", "Q", StringComparison.Ordinal)
                           .Replace("əʊ", "Q", StringComparison.Ordinal);
                }
            }
            else
            {
                if (applyDiphthongMap)
                {
                    ps = ps.Replace("o^ʊ", "O", StringComparison.Ordinal)
                           .Replace("oʊ", "O", StringComparison.Ordinal);
                }
                ps = ps.Replace("ɜːɹ", "ɜɹ", StringComparison.Ordinal)
                       .Replace("ɜː", "ɜɹ", StringComparison.Ordinal)
                       .Replace("ɪə", "iə", StringComparison.Ordinal)
                       .Replace("ː", "", StringComparison.Ordinal);
            }

            // For espeak < 1.52 compatibility (misaki/espeak.py line 56).
            ps = ps.Replace("o", "ɔ", StringComparison.Ordinal);
            ps = ps.Replace("ɾ", "T", StringComparison.Ordinal)
                   .Replace("ʔ", "t", StringComparison.Ordinal)
                   .Replace("^", "", StringComparison.Ordinal);
        }
        else
        {
            if (applyDiphthongMap)
            {
                foreach (var (oldVal, newVal) in MultilingualEspeakMap)
                    ps = ps.Replace(oldVal, newVal, StringComparison.Ordinal);
            }

            ps = ps.Replace("^", "", StringComparison.Ordinal)
                   .Replace("-", "", StringComparison.Ordinal);
            // Map plain 'g' (ASCII 0x67, not in Kokoro vocab!) to IPA 'ɡ' (U+0261, id 92).
            ps = ps.Replace('g', 'ɡ');
        }

        if (!preserveStress)
            ps = ps.Replace("ˈ", "", StringComparison.Ordinal).Replace("ˌ", "", StringComparison.Ordinal);

        // Collapse runs of whitespace to single ASCII spaces and filter to Kokoro's vocabulary.
        ps = MultiSpaceRx.Replace(ps, " ").Trim();
        return KokoroVocab.FilterToVocab(ps);
    }

    /// <summary>Map surface punctuation into Kokoro vocabulary punctuation symbols.</summary>
    public static string MapPunctuation(string punctuation)
    {
        if (string.IsNullOrEmpty(punctuation)) return "";
        var sb = new StringBuilder(punctuation.Length);
        foreach (char c in punctuation)
        {
            switch (c)
            {
                case '、':
                case '，':
                    sb.Append(',');
                    break;
                case '。':
                case '．':
                    sb.Append('.');
                    break;
                case '！':
                    sb.Append('!');
                    break;
                case '？':
                    sb.Append('?');
                    break;
                case '：':
                    sb.Append(':');
                    break;
                case '；':
                    sb.Append(';');
                    break;
                case '«':
                case '《':
                case '「':
                case '『':
                case '【':
                    sb.Append('“');
                    break;
                case '»':
                case '》':
                case '」':
                case '』':
                case '】':
                    sb.Append('”');
                    break;
                case '（':
                case '[':
                    sb.Append('(');
                    break;
                case '）':
                case ']':
                    sb.Append(')');
                    break;
                case '–':
                case '―':
                    sb.Append('—');
                    break;
                case '¡':
                case '¿':
                    // Not in Kokoro vocab; skip cleanly.
                    break;
                default:
                    if (KokoroVocab.IsPhonemeSymbol(c))
                        sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>One alternating slice of text: either a spoken phrase or punctuation/whitespace.</summary>
    public readonly record struct TextSegment(int Start, int Length, bool IsPunctuation);

    /// <summary>
    /// Split <paramref name="text"/> into alternating spoken phrase spans and punctuation
    /// spans while preserving exact UTF-16 character indices.
    /// </summary>
    public static List<TextSegment> SplitSegments(string text)
    {
        var result = new List<TextSegment>();
        if (string.IsNullOrEmpty(text)) return result;

        int i = 0;
        int n = text.Length;
        while (i < n)
        {
            if (IsBoundaryPunct(text, i))
            {
                int start = i;
                while (i < n && IsBoundaryPunct(text, i))
                    i++;
                result.Add(new TextSegment(start, i - start, IsPunctuation: true));
            }
            else if (char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            else
            {
                int start = i;
                while (i < n && !IsBoundaryPunct(text, i))
                    i++;
                int end = i;
                while (end > start && char.IsWhiteSpace(text[end - 1]))
                    end--;
                if (end > start)
                    result.Add(new TextSegment(start, end - start, IsPunctuation: false));
            }
        }

        return result;
    }

    private static bool IsBoundaryPunct(string text, int index)
    {
        char c = text[index];
        // Keep intra-word decimal points (3.14), times (14:30), thousands commas (1,000),
        // and apostrophes/hyphens inside the spoken phrase so numbers & contractions stay whole.
        if (c is '.' or ',' or ':')
        {
            if (index > 0 && index + 1 < text.Length
                && char.IsDigit(text[index - 1]) && char.IsDigit(text[index + 1]))
            {
                return false;
            }
        }

        return c is ';' or ':' or ',' or '.' or '!' or '?' or '¡' or '¿'
            or '—' or '–' or '…' or '"' or '«' or '»' or '“' or '”'
            or '(' or ')' or '[' or ']'
            or '、' or '，' or '。' or '．' or '！' or '？' or '：' or '；'
            or '（' or '）' or '「' or '」' or '『' or '』' or '《' or '》' or '【' or '】';
    }

    /// <summary>Extract UTF-16 word spans from a slice of <paramref name="text"/> using <see cref="BoundaryPlanner.IsWordCharAt"/>.</summary>
    public static List<(int Offset, int Length)> ExtractWordSpans(string text, int sliceStart, int sliceLength)
    {
        var spans = new List<(int Offset, int Length)>();
        int pos = sliceStart;
        int end = Math.Min(text.Length, sliceStart + sliceLength);
        while (pos < end)
        {
            while (pos < end && !BoundaryPlanner.IsWordCharAt(text, pos))
                pos++;
            if (pos >= end) break;
            int start = pos;
            while (pos < end && BoundaryPlanner.IsWordCharAt(text, pos))
                pos++;
            if (pos > start)
                spans.Add((start, pos - start));
        }
        return spans;
    }

    /// <summary>
    /// Align a phrase's space-separated Kokoro IPA words back onto its source UTF-16 word spans
    /// without altering the assembled phoneme string.
    /// </summary>
    public static void AlignPhrasePhonemesToWords(
        string chunkText,
        int phraseStart,
        int phraseLength,
        string kokoroIpa,
        bool trailingSpaceAfterPhrase,
        List<KokoroPhonemeToken> destination)
    {
        string trimmed = kokoroIpa.Trim();
        if (trimmed.Length == 0) return;

        var srcWords = ExtractWordSpans(chunkText, phraseStart, phraseLength);
        if (srcWords.Count == 0)
        {
            destination.Add(new KokoroPhonemeToken(
                chunkText.Substring(phraseStart, phraseLength),
                phraseStart,
                phraseLength,
                trimmed,
                trailingSpaceAfterPhrase,
                IsWord: false));
            return;
        }

        string[] ipaWords = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ipaWords.Length == 0) return;

        if (ipaWords.Length == srcWords.Count)
        {
            for (int i = 0; i < srcWords.Count; i++)
            {
                var (off, len) = srcWords[i];
                bool hasSpace = i + 1 < srcWords.Count || trailingSpaceAfterPhrase;
                destination.Add(new KokoroPhonemeToken(
                    chunkText.Substring(off, len), off, len, ipaWords[i], hasSpace, IsWord: true));
            }
            return;
        }

        if (ipaWords.Length > srcWords.Count)
        {
            // More IPA words than source words (e.g. number "42" -> "fˈɔɹti tˈu", hyphenated word).
            // Assign at least 1 IPA word to each source word, distributing extra IPA words
            // proportionally (weighted toward numeric/hyphenated tokens first).
            var weights = new double[srcWords.Count];
            double weightSum = 0;
            for (int i = 0; i < srcWords.Count; i++)
            {
                var (off, len) = srcWords[i];
                bool hasDigitOrHyphen = false;
                for (int k = off; k < off + len; k++)
                {
                    if (char.IsDigit(chunkText[k]) || chunkText[k] == '-')
                    {
                        hasDigitOrHyphen = true;
                        break;
                    }
                }
                weights[i] = Math.Max(1.0, len * (hasDigitOrHyphen ? 2.5 : 1.0));
                weightSum += weights[i];
            }

            int extra = ipaWords.Length - srcWords.Count;
            var counts = new int[srcWords.Count];
            Array.Fill(counts, 1);
            int assignedExtra = 0;
            for (int i = 0; i < srcWords.Count && assignedExtra < extra; i++)
            {
                int add = i == srcWords.Count - 1
                    ? extra - assignedExtra
                    : Math.Min(extra - assignedExtra, (int)Math.Round(extra * (weights[i] / weightSum)));
                counts[i] += add;
                assignedExtra += add;
            }
            if (assignedExtra < extra)
                counts[^1] += extra - assignedExtra;

            int ipaCursor = 0;
            for (int i = 0; i < srcWords.Count; i++)
            {
                int take = counts[i];
                string joined = take == 1
                    ? ipaWords[ipaCursor]
                    : string.Join(' ', ipaWords, ipaCursor, take);
                ipaCursor += take;

                var (off, len) = srcWords[i];
                bool hasSpace = i + 1 < srcWords.Count || trailingSpaceAfterPhrase;
                destination.Add(new KokoroPhonemeToken(
                    chunkText.Substring(off, len), off, len, joined, hasSpace, IsWord: true));
            }
            return;
        }

        // Fewer IPA words than source words (e.g. French liaison or silent/merged token).
        // Partition the flat IPA string proportionally across source words so the exact
        // assembled phoneme sequence is preserved and every source word gets a monotonic span.
        int totalSrcChars = 0;
        for (int i = 0; i < srcWords.Count; i++) totalSrcChars += srcWords[i].Length;
        totalSrcChars = Math.Max(1, totalSrcChars);

        int charAccum = 0;
        int prevIpaPos = 0;
        for (int i = 0; i < srcWords.Count; i++)
        {
            var (off, len) = srcWords[i];
            charAccum += len;
            int nextIpaPos = i == srcWords.Count - 1
                ? trimmed.Length
                : Math.Clamp((int)Math.Round(trimmed.Length * ((double)charAccum / totalSrcChars)), prevIpaPos, trimmed.Length);
            string piece = trimmed[prevIpaPos..nextIpaPos];
            prevIpaPos = nextIpaPos;
            bool hasSpace = i == srcWords.Count - 1 && trailingSpaceAfterPhrase;
            destination.Add(new KokoroPhonemeToken(
                chunkText.Substring(off, len), off, len, piece, hasSpace, IsWord: true));
        }
    }

    /// <summary>Assemble a clean Kokoro IPA string from aligned tokens.</summary>
    public static string AssemblePhonemes(IReadOnlyList<KokoroPhonemeToken> tokens)
    {
        if (tokens.Count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Phonemes.Length > 0)
                sb.Append(t.Phonemes);
            if (t.HasTrailingSpace && i + 1 < tokens.Count && sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
        }
        return sb.ToString().Trim();
    }
}
