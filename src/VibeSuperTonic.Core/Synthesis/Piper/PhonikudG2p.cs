using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Core.Synthesis.Piper;

/// <summary>
/// Pure-C# port of the Phonikud rule-based Hebrew grapheme-to-phoneme (G2P)
/// converter, expander, syllabifier, and finite-state transducer (FST).
///
/// <para><b>Attribution:</b> Adapted and ported to C# from Phonikud by thewh1teagle
/// (<see href="https://github.com/thewh1teagle/phonikud"/>), licensed under
/// Creative Commons Attribution 4.0 International (CC BY 4.0,
/// <see href="https://creativecommons.org/licenses/by/4.0/"/>).
/// Hebrew cardinal and decimal number expansion is a clean-room MIT implementation
/// derived from standard Modern Hebrew grammar rules.</para>
///
/// <para>Given vocalized Hebrew text with Phonikud phonetic marks (hat'ama
/// <c>\u05AB</c>, vocal shva meteg <c>\u05BD</c>, prefix bar <c>|</c>),
/// <see cref="Phonemize"/> produces IPA phoneme strings matching Python
/// <c>phonikud.phonemize()</c> character-for-character.</para>
/// </summary>
public static partial class PhonikudG2p
{
    // --------------------------------------------------------- non-standard marks
    public const char VocalShvaDiacritic = '\u05BD'; // Meteg
    public const char HatamaDiacritic = '\u05AB';    // Ole (stress)
    public const char PrefixDiacritic = '|';         // Prefix boundary
    public const char NikudHaserDiacritic = '\u05AF'; // Masora
    public const char EnGeresh = '\'';
    public const char StressPhoneme = 'ˈ';           // U+02C8

    // --------------------------------------------------------- standard nikud
    private const char Dagesh = '\u05BC';
    private const char Shva = '\u05B0';
    private const char Holam = '\u05B9';
    private const char Hirik = '\u05B4';
    private const char Kamatz = '\u05B8';
    private const char Patah = '\u05B7';
    private const char Tsere = '\u05B5';
    private const char Segol = '\u05B6';
    private const char Kubuts = '\u05BB';
    private const char Sin = '\u05C2';
    private const char HatafKamatz = '\u05B3';

    private const int RegexTimeoutMs = 2000;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    [GeneratedRegex(@"(\p{L})(\p{M}+)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex SortDiacriticsRx();

    [GeneratedRegex(@"(\p{L})([\p{M}'|]*)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex LettersRx();

    [GeneratedRegex("[\u05b0-\u05ea\u05bd\u05ab|\u05af'\"]+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HePatternRx();

    [GeneratedRegex("[\u05b0-\u05c7\u05bd\u05ab|\u05af']", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HeNikudPatternRx();

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex NonWhitespaceRx();

    // NonBacktracking guarantees linear O(N) runtime even on hostile unclosed markup like "[a](/" * N.
    private static readonly Regex HyperPhonemesRx = new(
        @"\[(.+?)\]\(\/(.+?)\/\)", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RegexTimeout);

    [GeneratedRegex(@"(\d{1,2})([apm]{2})|(\d{1,2}):(\d{2})", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TimeRx();

    [GeneratedRegex(@"[^\d\-]?-?\d+(?:[\.,]\d+)?[^\d]?", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex NumberInWordRx();

    private static readonly HashSet<char> Punctuation = ['.', ',', '!', '?', ' '];

    private static readonly HashSet<char> VowelDiacs =
    [
        '\u05B1', '\u05B2', '\u05B3', '\u05B4', '\u05B5', '\u05B6',
        '\u05B7', '\u05B8', '\u05B9', '\u05BA', '\u05BB', '\u05C7', '\u05BD',
    ];

    private static readonly Dictionary<string, string> LettersPhonemes = new(StringComparer.Ordinal)
    {
        ["א"] = "ʔ", ["ב"] = "v", ["ג"] = "g", ["ד"] = "d", ["ה"] = "h",
        ["ו"] = "v", ["ז"] = "z", ["ח"] = "x", ["ט"] = "t", ["י"] = "j",
        ["ך"] = "x", ["כ"] = "x", ["ל"] = "l", ["ם"] = "m", ["מ"] = "m",
        ["ן"] = "n", ["נ"] = "n", ["ס"] = "s", ["ע"] = "ʔ", ["פ"] = "f",
        ["ף"] = "f", ["ץ"] = "ts", ["צ"] = "ts", ["ק"] = "k", ["ר"] = "r",
        ["ש"] = "ʃ", ["ת"] = "t",
        ["בּ"] = "b", ["כּ"] = "k", ["פּ"] = "p",
        ["שׁ"] = "ʃ", ["שׂ"] = "s",
        ["'"] = "",
    };

    private static readonly Dictionary<char, string> GereshPhonemes = new()
    {
        ['ג'] = "dʒ", ['ז'] = "ʒ", ['ת'] = "ta", ['צ'] = "tʃ", ['ץ'] = "tʃ",
    };

    private static readonly Dictionary<char, string> Gnuva = new()
    {
        ['ח'] = "ax", ['ה'] = "ah", ['ע'] = "a",
    };

    private static readonly Dictionary<char, string> NikudPhonemes = new()
    {
        ['\u05B4'] = "i", // Hiriq
        ['\u05B1'] = "e", // Hataf segol
        ['\u05B5'] = "e", // Tsere
        ['\u05B6'] = "e", // Segol
        ['\u05B2'] = "a", // Hataf patah
        ['\u05B7'] = "a", // Patah
        ['\u05C7'] = "o", // Kamatz katan
        ['\u05B9'] = "o", // Holam
        ['\u05BA'] = "o", // Holam haser for vav
        ['\u05BB'] = "u", // Kubuts
        ['\u05B3'] = "o", // Hataf kamatz
        ['\u05B8'] = "a", // Kamatz
        [HatamaDiacritic] = "ˈ",
        [VocalShvaDiacritic] = "e",
    };

    // Single-character phoneme alphabet matching lexicon.SET_PHONEMES
    private static readonly HashSet<char> SetPhonemeChars =
    [
        'a', 'b', 'd', 'e', 'f', 'g', 'h', 'i', 'j', 'k', 'l', 'm', 'n',
        'o', 'p', 'r', 's', 't', 'u', 'v', 'w', 'x', 'z',
        'ɡ', 'ʁ', 'ʃ', 'ʒ', 'ʔ', 'ˈ', 'χ',
    ];

    private static readonly Dictionary<string, string> BuiltInDictionary = BuildDictionary();

    private static Dictionary<string, string> BuildDictionary()
    {
        var raw = new (string Key, string Value)[]
        {
            // rashej_tevot.json
            ("צה״ל", "tsˈahal"),
            // special.json
            ("וַאלְלָה", "wˈala"),
            ("וַסַבִּי", "wasˈabi"),
            ("פינגוין", "pinguwˈin"),
            ("וואצאפ", "wˈatsʔap"),
            ("וואטסאפ", "wˈatsʔap"),
            ("יאללה", "jˈala"),
            ("וולטר", "wˈolter"),
            // symbols.json
            ("₪", "ʃˈekel"),
            ("$", "dˈolar"),
            ("%", "axˈuz"),
        };

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in raw)
        {
            string nk = Normalize(k);
            if (nk.Length > 0 && v.Length > 0)
                dict[nk] = v;
        }
        return dict;
    }

    private sealed class Letter
    {
        public string Char { get; }
        public string AllDiac { get; set; }
        public string Diac { get; }

        public Letter(string ch, string diac)
        {
            Char = Normalize(ch);
            AllDiac = Normalize(diac);
            var sb = new StringBuilder(AllDiac.Length);
            foreach (char c in AllDiac)
            {
                if (c != HatamaDiacritic && c != PrefixDiacritic)
                    sb.Append(c);
            }
            Diac = sb.ToString();
        }

        public override string ToString() => Char + AllDiac;
    }

    /// <summary>
    /// Normalize Hebrew Unicode text (NFD, sort combining marks per letter,
    /// unify Hebrew geresh/gershayim/maqaf).
    /// </summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (Ascii.IsValid(text)) return text;

        string s = SafeNormalizeFormD(text);
        s = SortDiacriticsRx().Replace(s, static m =>
        {
            char[] marks = m.Groups[2].Value.ToCharArray();
            Array.Sort(marks);
            return m.Groups[1].Value + new string(marks);
        });
        if (s.AsSpan().ContainsAny('״', '׳', '־'))
            s = s.Replace("״", "\"").Replace("׳", "'").Replace("־", "-");
        return s;
    }

    private static string SafeNormalizeFormD(string text)
    {
        bool hasLone = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    i++;
                else
                {
                    hasLone = true;
                    break;
                }
            }
            else if (char.IsLowSurrogate(c))
            {
                hasLone = true;
                break;
            }
        }
        if (!hasLone)
            return text.Normalize(NormalizationForm.FormD);

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(text[++i]);
                }
                else
                {
                    sb.Append('\uFFFD');
                }
            }
            else if (char.IsLowSurrogate(c))
            {
                sb.Append('\uFFFD');
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormD);
    }

    /// <summary>Remove standard Hebrew nikud and Phonikud non-standard diacritics.</summary>
    public static string RemoveNikud(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!ContainsHebrewOrNikudMark(text)) return text;
        return HeNikudPatternRx().Replace(text, "");
    }

    private static bool ContainsHebrewOrNikudMark(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (c is (>= '\u05B0' and <= '\u05C7') or HatamaDiacritic or NikudHaserDiacritic or '|' or '\'')
                return true;
        }
        return false;
    }

    private static bool ContainsHePatternChar(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (c is (>= '\u05B0' and <= '\u05EA') or HatamaDiacritic or NikudHaserDiacritic or '|' or '\'' or '"')
                return true;
        }
        return false;
    }

    /// <summary>
    /// Convert vocalized Hebrew text (output of Phonikud ONNX diacritization)
    /// into an IPA phoneme string, matching <c>phonikud.phonemize()</c>.
    /// </summary>
    public static string Phonemize(
        string text,
        bool preservePunctuation = true,
        bool preserveStress = true,
        bool useExpander = true,
        bool usePostNormalize = true,
        bool predictStress = true,
        bool modernSchema = true)
    {
        if (string.IsNullOrEmpty(text)) return "";

        string s = Normalize(text);
        if (useExpander)
            s = ExpandText(s);

        if (ContainsHePatternChar(s))
        {
            string snapshot = s;
            s = HePatternRx().Replace(s, match =>
            {
                string word = match.Value;
                if (match.Index > 0 && snapshot[match.Index - 1] == '[')
                    return word;

                if (predictStress && !word.Contains(HatamaDiacritic))
                    word = AddMilraHatama(word);

                var letters = GetLetters(word);
                SortHatama(letters);
                var phonemesList = PhonemizeWord(letters);
                string phonemes = string.Concat(phonemesList);

                if (usePostNormalize)
                    phonemes = PostNormalize(phonemes);

                if (modernSchema)
                    phonemes = phonemes.Replace('x', 'χ').Replace('r', 'ʁ').Replace('g', 'ɡ');

                return phonemes;
            });
        }

        HashSet<char>? extraPhonemes = null;
        if (s.Contains("(/", StringComparison.Ordinal))
        {
            s = HyperPhonemesRx.Replace(s, match =>
            {
                string matchedPhonemes = match.Groups[2].Value;
                extraPhonemes ??= new HashSet<char>();
                foreach (char c in matchedPhonemes) extraPhonemes.Add(c);
                return matchedPhonemes;
            });
        }

        if (!preservePunctuation)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                if (!Punctuation.Contains(c) || c == ' ')
                    sb.Append(c);
            s = sb.ToString();
        }

        if (!preserveStress)
            s = s.Replace(StressPhoneme.ToString(), "");

        if (usePostNormalize)
            s = PostClean(s, extraPhonemes);

        return s;
    }

    /// <summary>
    /// Split an IPA phoneme string into Piper sentence symbol lists.
    /// Single-sentence input yields a single list matching <c>list(phonemes)</c>;
    /// multi-sentence paragraphs split cleanly at sentence-ending punctuation
    /// (<c>.</c>, <c>!</c>, <c>?</c>) followed by whitespace so Piper VITS renders
    /// each sentence with inter-sentence silence.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> ToSentenceSymbols(string ipa)
    {
        if (string.IsNullOrWhiteSpace(ipa))
            return Array.Empty<IReadOnlyList<string>>();

        var sentences = new List<IReadOnlyList<string>>();
        int start = 0;
        int len = ipa.Length;

        while (start < len && char.IsWhiteSpace(ipa[start]))
            start++;

        int i = start;
        while (i < len)
        {
            char c = ipa[i];
            if (c is '.' or '!' or '?')
            {
                int end = i + 1;
                while (end < len && ipa[end] is '.' or '!' or '?')
                    end++;

                int next = end;
                while (next < len && char.IsWhiteSpace(ipa[next]))
                    next++;

                if (next < len && next > end)
                {
                    AddSymbolSlice(sentences, ipa, start, end);
                    start = next;
                    i = start;
                    continue;
                }

                i = end;
                continue;
            }
            i++;
        }

        int tailEnd = len;
        while (tailEnd > start && char.IsWhiteSpace(ipa[tailEnd - 1]))
            tailEnd--;

        if (tailEnd > start)
            AddSymbolSlice(sentences, ipa, start, tailEnd);

        return sentences;
    }

    private static void AddSymbolSlice(List<IReadOnlyList<string>> sentences, string ipa, int start, int end)
    {
        if (end <= start) return;
        var symbols = new List<string>(end - start);
        for (int idx = start; idx < end;)
        {
            int step = char.IsHighSurrogate(ipa[idx]) && idx + 1 < end && char.IsLowSurrogate(ipa[idx + 1]) ? 2 : 1;
            symbols.Add(ipa.Substring(idx, step));
            idx += step;
        }
        if (symbols.Count > 0)
            sentences.Add(symbols);
    }

    // -------------------------------------------------------------- FST phonemizer

    private static List<Letter> GetLetters(string word)
    {
        var matches = LettersRx().Matches(word);
        var letters = new List<Letter>(matches.Count);
        foreach (Match m in matches)
            letters.Add(new Letter(m.Groups[1].Value, m.Groups[2].Value));
        return letters;
    }

    private static void SortHatama(List<Letter> letters)
    {
        for (int i = 0; i < letters.Count - 1; i++)
        {
            string diacs = letters[i].AllDiac;
            if (diacs.Contains(HatamaDiacritic) && diacs.Contains(NikudHaserDiacritic))
            {
                int idx = diacs.IndexOf(HatamaDiacritic);
                letters[i].AllDiac = diacs.Remove(idx, 1);
                letters[i + 1].AllDiac += HatamaDiacritic;
            }
        }
    }

    private static List<string> PhonemizeWord(List<Letter> letters)
    {
        var phonemes = new List<string>(letters.Count * 2);
        int i = 0;
        while (i < letters.Count)
        {
            Letter? prev = i > 0 ? letters[i - 1] : null;
            Letter? nxt = i + 1 < letters.Count ? letters[i + 1] : null;
            var (p, skip) = PhonemizeLetter(letters[i], prev, nxt);
            phonemes.AddRange(p);
            i += skip + 1;
        }
        return phonemes;
    }

    private static (List<string> Phonemes, int Skip) PhonemizeLetter(Letter cur, Letter? prev, Letter? nxt)
    {
        string d = cur.Diac;
        string ch = cur.Char;
        List<string> stress = cur.AllDiac.Contains(HatamaDiacritic) ? [StressPhoneme.ToString()] : [];

        // 1. Nikud haser
        if (cur.AllDiac.Contains(NikudHaserDiacritic))
            return ([], 0);

        // 2. Geresh overrides consonant (tav-geresh also skips vowels)
        if (d.Contains('\'') && ch.Length == 1 && GereshPhonemes.TryGetValue(ch[0], out string? gereshP))
            return Emit(cur, gereshP, ch == "ת" ? [] : null);

        // 3. Dagesh beged-kefet
        if (d.Contains(Dagesh) && LettersPhonemes.TryGetValue(ch + Dagesh, out string? dageshP))
            return Emit(cur, dageshP);

        // 4. Vav
        if (ch == "ו" && !cur.AllDiac.Contains(NikudHaserDiacritic))
            return PhonemizeVav(cur, prev, nxt, stress);

        // 5. Shin / Sin
        if (ch == "ש")
            return PhonemizeShin(cur, prev, nxt, stress);

        // 6. Patah gnuva — final patah on guttural
        if (nxt is null && d.Contains(Patah) && ch.Length == 1 && Gnuva.TryGetValue(ch[0], out string? gnuvaP))
            return Emit(cur, gnuvaP, stress);

        // 7. Kamatz before hataf-kamatz -> 'o'
        if (d.Contains(Kamatz) && nxt is not null && nxt.Diac.Contains(HatafKamatz))
        {
            var vow = new List<string>(1 + stress.Count) { "o" };
            vow.AddRange(stress);
            return Emit(cur, LettersPhonemes.GetValueOrDefault(ch, ""), vow);
        }

        // 8. Em kriah — silent alef mid-word (not before vav)
        if (ch == "א" && d.Length == 0 && prev is not null && nxt is not null && nxt.Char != "ו")
            return Emit(cur, "");

        // 9. Yud kriah — silent yud mid-word
        if (ch == "י"
            && d.Length == 0
            && prev is not null
            && nxt is not null
            && prev.Char + prev.Diac != "אֵ"
            && !(nxt.Char == "ו" && nxt.Diac.Length > 0 && !nxt.Diac.Contains(Shva)))
        {
            return Emit(cur, "");
        }

        // 10. Default consonant + vowels
        return Emit(cur, LettersPhonemes.GetValueOrDefault(ch, ""));
    }

    private static (List<string>, int) PhonemizeShin(Letter cur, Letter? prev, Letter? nxt, List<string> stress)
    {
        if (cur.Diac.Contains(Sin))
        {
            if (nxt is not null && nxt.Char == "ש" && nxt.Diac.Length == 0 && ContainsPatahLike(cur.Diac))
                return Emit(cur, "sa", stress, skip: 1);
            return Emit(cur, "s");
        }
        if (cur.Diac.Length == 0 && prev is not null && prev.Diac.Contains(Sin))
            return Emit(cur, "s");
        return Emit(cur, LettersPhonemes.GetValueOrDefault("ש", ""));
    }

    private static (List<string>, int) PhonemizeVav(Letter cur, Letter? prev, Letter? nxt, List<string> stress)
    {
        string d = cur.Diac;
        if (prev is not null && prev.Diac.Contains(Shva) && d.Contains(Holam))
            return Emit(cur, "vo", stress);

        if (nxt is not null && nxt.Char == "ו")
        {
            string dd = d + nxt.Diac;
            if (dd.Contains(Holam))
                return Emit(cur, "vo", stress, skip: 1);
            if (d == nxt.Diac)
                return Emit(cur, "vu", stress, skip: 1);
            string? v2 = VavVowel(d);
            if (v2 is not null)
                return Emit(cur, v2, stress);
            if (d.Contains(Shva) && nxt.Diac.Length == 0)
                return Emit(cur, "v", stress);
            return Emit(cur, "", stress);
        }

        string? v = VavVowel(d);
        if (v is not null)
            return Emit(cur, v, stress);
        if (d.Contains(Shva) && prev is null)
            return Emit(cur, "ve", stress);
        if (nxt is not null && d.Length == 0)
            return Emit(cur, "", stress);
        return Emit(cur, "v", stress);
    }

    private static string? VavVowel(string d)
    {
        if (ContainsPatahLike(d)) return "va";
        if (d.Contains(Tsere) || d.Contains(Segol) || d.Contains(VocalShvaDiacritic)) return "ve";
        if (d.Contains(Holam)) return "o";
        if (d.Contains(Kubuts) || d.Contains(Dagesh)) return "u";
        if (d.Contains(Hirik)) return "vi";
        return null;
    }

    private static bool ContainsPatahLike(string d) => d.Contains(Patah) || d.Contains(Kamatz);

    private static (List<string>, int) Emit(Letter cur, string con, List<string>? vow = null, int skip = 0)
    {
        var output = new List<string>();
        if (con.Length > 0) output.Add(con);
        if (vow is not null)
        {
            output.AddRange(vow);
        }
        else
        {
            foreach (char n in cur.AllDiac)
                output.Add(NikudPhonemes.GetValueOrDefault(n, ""));
        }

        SortStress(output);

        var cleaned = new List<string>(output.Count);
        foreach (string p in output)
        {
            if (p.Length == 0) continue;
            bool ok = true;
            foreach (char c in p)
            {
                if (!SetPhonemeChars.Contains(c))
                {
                    ok = false;
                    break;
                }
            }
            if (ok) cleaned.Add(p);
        }
        return (cleaned, skip);
    }

    private static void SortStress(List<string> syllable)
    {
        bool hasStress = false;
        bool hasVowel = false;
        foreach (string p in syllable)
        {
            foreach (char c in p)
            {
                if (c == StressPhoneme) hasStress = true;
                else if (IsLatinVowel(c)) hasVowel = true;
            }
        }
        if (!hasStress || !hasVowel) return;

        for (int i = 0; i < syllable.Count; i++)
            syllable[i] = syllable[i].Replace("ˈ", "");

        for (int i = 0; i < syllable.Count; i++)
        {
            string p = syllable[i];
            for (int j = 0; j < p.Length; j++)
            {
                if (IsLatinVowel(p[j]))
                {
                    syllable[i] = p.Insert(j, "ˈ");
                    return;
                }
            }
        }
    }

    private static bool IsLatinVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    private static string PostNormalize(string phonemes)
    {
        string[] words = phonemes.Split(' ');
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            if (w.EndsWith('ʔ')) w = w[..^1];
            if (w.EndsWith('h')) w = w[..^1];
            if (w.EndsWith("ˈh", StringComparison.Ordinal)) w = w[..^2];
            if (w.EndsWith("ij", StringComparison.Ordinal)) w = w[..^1];
            words[i] = w;
        }
        return string.Join(' ', words);
    }

    private static string PostClean(string phonemes, HashSet<char>? extraPhonemes)
    {
        var sb = new StringBuilder(phonemes.Length);
        foreach (char c in phonemes)
        {
            if (c == '-')
                sb.Append(' ');
            else if (SetPhonemeChars.Contains(c)
                     || (extraPhonemes is not null && extraPhonemes.Contains(c))
                     || c == ' '
                     || Punctuation.Contains(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------- syllabification

    private static bool HasVowelDiacs(string s)
    {
        if (s == "וּ") return true;
        foreach (char c in s)
            if (VowelDiacs.Contains(c))
                return true;
        return false;
    }

    private static List<string> GetSyllables(string word)
    {
        var letters = GetLetters(word);
        var syllables = new List<string>();
        string cur = "";
        bool vowelState = false;

        int i = 0;
        while (i < letters.Count)
        {
            Letter letter = letters[i];
            string letterStr = letter.ToString();
            bool hasVowel = HasVowelDiacs(letterStr) || (i == 0 && letter.AllDiac.Contains(Shva));

            bool vav1 = i + 2 < letters.Count && letters[i + 2].Char == "ו";
            bool vav2 = i + 3 < letters.Count && letters[i + 3].Char == "ו";

            if (hasVowel)
            {
                if (vowelState)
                {
                    syllables.Add(cur);
                    cur = letterStr;
                }
                else
                {
                    cur += letterStr;
                }
                vowelState = true;
            }
            else
            {
                cur += letterStr;
            }

            i++;

            if (vav1 && vav2)
            {
                if (cur.Length > 0)
                {
                    syllables.Add(cur + letters[i].ToString());
                    cur = "";
                }
                cur = letters[i + 1].ToString() + letters[i + 2].ToString();
                i += 3;
                vowelState = true;
            }
            else if (vav1 && letters[i + 1].Diac.Length > 0)
            {
                if (cur.Length > 0)
                {
                    syllables.Add(cur);
                    cur = "";
                }
                vowelState = false;
            }
        }

        if (cur.Length > 0)
            syllables.Add(cur);

        return syllables;
    }

    private static string AddMilraHatama(string word)
    {
        var syllables = GetSyllables(word);
        if (syllables.Count == 0) return word;

        int stressIndex = syllables.Count == 1 ? 0 : syllables.Count - 1;
        var letters = GetLetters(syllables[stressIndex]);
        if (letters.Count == 0) return word;

        letters[0].AllDiac += HatamaDiacritic;
        var sb = new StringBuilder();
        foreach (var l in letters) sb.Append(l.ToString());
        syllables[stressIndex] = sb.ToString();
        return string.Concat(syllables);
    }

    // --------------------------------------------------------------- expander

    private static string ExpandText(string text)
    {
        if (!HebrewNumberExpander.HasAsciiDigit(text))
        {
            string normalizedWs = NormalizeWhitespaceTokens(text);
            return ExpandDictionary(normalizedWs);
        }

        string[] sourceWords = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var expanded = new string[sourceWords.Length];

        for (int i = 0; i < sourceWords.Length; i++)
        {
            string sourceWord = sourceWords[i];
            if (!HebrewNumberExpander.HasAsciiDigit(sourceWord))
            {
                expanded[i] = sourceWord;
                continue;
            }

            try
            {
                string word = DateToWord(sourceWord);
                if (word == sourceWord)
                    word = TimeToWord(word);
                if (word == sourceWord)
                    word = NumToWord(word);
                expanded[i] = word;
            }
            catch
            {
                expanded[i] = sourceWord;
            }
        }

        string joined = string.Join(' ', expanded);
        return ExpandDictionary(joined);
    }

    private static string NormalizeWhitespaceTokens(string text)
    {
        if (text.Length == 0) return "";
        bool needsSplit = char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]);
        if (!needsSplit)
        {
            bool prevSpace = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    if (c != ' ' || prevSpace)
                    {
                        needsSplit = true;
                        break;
                    }
                    prevSpace = true;
                }
                else
                {
                    prevSpace = false;
                }
            }
        }
        return needsSplit
            ? string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            : text;
    }

    private static string ExpandDictionary(string text)
    {
        if (text.AsSpan().IndexOfAny('₪', '$', '%') < 0 && !ContainsHePatternChar(text))
            return text;

        return NonWhitespaceRx().Replace(text, static match =>
        {
            string rawSource = match.Value;
            if (IsAllNumeric(rawSource)) return rawSource;

            if (BuiltInDictionary.TryGetValue(rawSource, out string? rawLookup))
                return rawLookup;

            return HePatternRx().Replace(rawSource, static heMatch =>
            {
                string source = SafeNormalizeFormD(heMatch.Value);
                if (BuiltInDictionary.TryGetValue(source, out string? direct))
                    return direct;
                if (BuiltInDictionary.TryGetValue(RemoveNikud(source), out string? noNikud))
                    return noNikud;
                if (BuiltInDictionary.TryGetValue(Normalize(source), out string? normalized))
                    return normalized;
                return source;
            });
        });
    }

    private static bool IsAllNumeric(string s)
    {
        if (s.Length == 0) return false;
        foreach (char c in s)
            if (!char.IsNumber(c)) return false;
        return true;
    }

    // --------------------------------------------------------- dates expander

    private static string DateToWord(string word)
    {
        foreach (char sep in (ReadOnlySpan<char>)['-', '.', '/'])
        {
            if (HebrewNumberExpander.TryParseDateParts(word, sep, yearFirst: true, out int y, out int m, out int d))
                return $"{NumToWord(d.ToString(CultureInfo.InvariantCulture))} בֵּ{HebrewNumberExpander.GetMonthName(m, vocalized: true)} {NumToWord(y.ToString(CultureInfo.InvariantCulture))}";
        }
        foreach (char sep in (ReadOnlySpan<char>)['-', '.', '/'])
        {
            if (HebrewNumberExpander.TryParseDateParts(word, sep, yearFirst: false, out int y, out int m, out int d))
                return $"{NumToWord(d.ToString(CultureInfo.InvariantCulture))} בֵּ{HebrewNumberExpander.GetMonthName(m, vocalized: true)} {NumToWord(y.ToString(CultureInfo.InvariantCulture))}";
        }
        return word;
    }

    // ---------------------------------------------------------- time expander

    private static string TimeToWord(string text) =>
        TimeRx().Replace(text, static match =>
        {
            if (match.Groups[3].Success)
            {
                int h = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                int m = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
                return HebrewNumberExpander.ConvertVocalizedTimeToWord(h, m);
            }

            if (match.Groups[1].Success)
            {
                int h = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                string period = match.Groups[2].Value.ToLowerInvariant();
                if (period == "am" && h == 12) h = 0;
                else if (period == "pm" && h != 12) h += 12;
                return HebrewNumberExpander.ConvertVocalizedTimeToWord(h, 0);
            }

            return match.Value;
        });

    // -------------------------------------------------------- numbers expander

    private static string NumToWord(string maybeNumber) =>
        NumberInWordRx().Replace(maybeNumber, static match =>
        {
            string num = match.Value;
            string prefix = "";
            string suffix = "";

            if (!num.StartsWith('-') && !char.IsDigit(num[0]))
            {
                prefix = num[..1];
                num = num[1..];
            }
            if (num.Length > 0 && !char.IsDigit(num[^1]))
            {
                suffix = num[^1..];
                num = num[..^1];
            }

            string withDiacritics = HebrewNumberExpander.SpellVocalizedNumberWithDiacritics(num);
            return $"{prefix.Trim()} {withDiacritics.Trim()} {suffix.Trim()}".Trim();
        });
}
