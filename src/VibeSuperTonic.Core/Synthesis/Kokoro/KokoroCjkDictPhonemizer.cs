using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace VibeSuperTonic.Core.Synthesis.Kokoro;

/// <summary>
/// Pure-C# Mandarin Chinese (<c>zh</c>) and Japanese (<c>ja</c>) dictionary-backed
/// phonemizer for Kokoro 82M v1.0.
///
/// <para><b>NEVER invokes <c>espeak-ng</c></b> and never relies on <c>ja_dict</c> in
/// <c>espeak-ng-data</c> (<c>build/check-speechd-payload.sh</c> asserts <c>ja</c> is
/// absent from the shipped espeak payload). Instead, it loads explicit downloaded
/// permissive lexicons under <c>models/kokoro/lexicons/</c>:</para>
/// <list type="bullet">
///   <item>Chinese (<c>zh</c>): <c>zh_pinyin.txt</c> (MIT <c>mozillazg/pinyin-data</c>)
///   + optional <c>zh_phrases.txt</c> (MIT <c>mozillazg/phrase-pinyin-data</c>),
///   converted to Kokoro v1.0 IPA via an exact pure-C# port of
///   <c>misaki/transcription.py</c> + <c>ZHG2P.retone</c>.</item>
///   <item>Japanese (<c>ja</c>): <c>ja_kanji.json</c> (MIT <c>davidluzgouveia/kanji-data</c>)
///   and/or optional <c>ja_readings.tsv</c>, converted to Kokoro v1.0 IPA via an exact
///   pure-C# port of <c>misaki/cutlet.py</c> (<c>HEPBURN</c> + sokuon + moraic nasal).</item>
/// </list>
///
/// <para><b>Clean gating:</b> when the required lexicon table for <c>zh</c> or <c>ja</c>
/// is absent on disk, <see cref="IsLanguageReady"/> returns <c>false</c> and
/// <see cref="Phonemize"/> throws an actionable <see cref="InvalidOperationException"/>
/// rather than producing garbled phonemes or falling back to <c>espeak-ng</c>.</para>
/// </summary>
public sealed class KokoroCjkDictPhonemizer : IKokoroPhonemizer
{
    public const string ZhPinyinFileName = "zh_pinyin.txt";
    public const string ZhPhrasesFileName = "zh_phrases.txt";
    public const string JaKanjiFileName = "ja_kanji.json";
    public const string JaReadingsFileName = "ja_readings.tsv";

    private readonly string? _lexiconsDir;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _zhLoadGate = new(1, 1);
    private readonly SemaphoreSlim _jaLoadGate = new(1, 1);

    private Dictionary<int, string>? _zhCharPinyin;
    private Dictionary<string, string[]>? _zhPhrasePinyin;
    private int _zhMaxPhraseLen;
    private long? _zhLoadedStamp;

    private Dictionary<char, (string On, string Kun)>? _jaKanjiReadings;
    private Dictionary<string, string>? _jaWordReadings;
    private int _jaMaxWordLen;
    private long? _jaLoadedStamp;

    public KokoroCjkDictPhonemizer(string? lexiconsDir)
    {
        _lexiconsDir = string.IsNullOrWhiteSpace(lexiconsDir) ? null : lexiconsDir;
    }

    /// <summary>Create an in-memory CJK dictionary phonemizer (for unit tests and parity checks).</summary>
    public KokoroCjkDictPhonemizer(
        IReadOnlyDictionary<int, string>? zhCharPinyin,
        IReadOnlyDictionary<string, string[]>? zhPhrasePinyin = null,
        IReadOnlyDictionary<char, (string On, string Kun)>? jaKanjiReadings = null,
        IReadOnlyDictionary<string, string>? jaWordReadings = null)
    {
        _lexiconsDir = null;
        if (zhCharPinyin is not null)
        {
            _zhCharPinyin = new Dictionary<int, string>(zhCharPinyin);
            _zhPhrasePinyin = zhPhrasePinyin is not null
                ? new Dictionary<string, string[]>(zhPhrasePinyin, StringComparer.Ordinal)
                : new Dictionary<string, string[]>(StringComparer.Ordinal);
            _zhMaxPhraseLen = _zhPhrasePinyin.Count > 0 ? _zhPhrasePinyin.Keys.Max(k => k.Length) : 0;
            _zhLoadedStamp = 0;
        }
        if (jaKanjiReadings is not null || jaWordReadings is not null)
        {
            _jaKanjiReadings = jaKanjiReadings is not null
                ? new Dictionary<char, (string On, string Kun)>(jaKanjiReadings)
                : new Dictionary<char, (string On, string Kun)>();
            _jaWordReadings = jaWordReadings is not null
                ? new Dictionary<string, string>(jaWordReadings, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            _jaMaxWordLen = _jaWordReadings.Count > 0 ? _jaWordReadings.Keys.Max(k => k.Length) : 0;
            _jaLoadedStamp = 0;
        }
    }

    /// <summary>Drop cached on-disk CJK lexicon tables so the next lookup reloads from disk.</summary>
    public void Invalidate()
    {
        if (_lexiconsDir is null) return;
        lock (_gate)
        {
            _zhCharPinyin = null;
            _zhPhrasePinyin = null;
            _zhMaxPhraseLen = 0;
            _zhLoadedStamp = null;

            _jaKanjiReadings = null;
            _jaWordReadings = null;
            _jaMaxWordLen = 0;
            _jaLoadedStamp = null;
        }
    }

    public bool SupportsLanguage(string kokoroLanguage) =>
        KokoroVocab.IsCjkLanguage(kokoroLanguage);

    /// <summary>True when the required lexicon table for <c>zh</c> or <c>ja</c> is installed and ready.</summary>
    public bool IsLanguageReady(string kokoroLanguage)
    {
        string norm = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        if (norm == "zh")
        {
            if (_lexiconsDir is null)
            {
                lock (_gate) return _zhCharPinyin is { Count: > 0 };
            }

            var (hasRequired, stamp) = ProbeZhFiles();
            if (!hasRequired)
            {
                ClearChineseCache();
                return false;
            }

            lock (_gate)
            {
                if (_zhLoadedStamp == stamp)
                    return _zhCharPinyin is { Count: > 0 };
            }
            return true;
        }

        if (norm == "ja")
        {
            if (_lexiconsDir is null)
            {
                lock (_gate) return (_jaKanjiReadings is { Count: > 0 }) || (_jaWordReadings is { Count: > 0 });
            }

            var (hasRequired, stamp) = ProbeJaFiles();
            if (!hasRequired)
            {
                ClearJapaneseCache();
                return false;
            }

            lock (_gate)
            {
                if (_jaLoadedStamp == stamp)
                    return (_jaKanjiReadings is { Count: > 0 }) || (_jaWordReadings is { Count: > 0 });
            }
            return true;
        }

        return false;
    }

    public KokoroPhonemization Phonemize(
        string text,
        string kokoroLanguage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string norm = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        if (norm is not ("zh" or "ja"))
            throw new NotSupportedException(
                $"KokoroCjkDictPhonemizer supports 'zh' and 'ja' only, not '{kokoroLanguage}'.");

        if (string.IsNullOrWhiteSpace(text))
            return KokoroPhonemization.Empty;

        return norm == "zh"
            ? PhonemizeChinese(text, cancellationToken)
            : PhonemizeJapanese(text, cancellationToken);
    }

    // =========================================================================
    // Mandarin Chinese (zh) — pure-C# pinyin-to-IPA (misaki/transcription.py)
    // =========================================================================

    private KokoroPhonemization PhonemizeChinese(string text, CancellationToken ct)
    {
        var (zhCharPinyin, zhPhrasePinyin, zhMaxPhraseLen) = EnsureChineseLoaded();
        if (zhCharPinyin is null || zhCharPinyin.Count == 0)
        {
            throw new InvalidOperationException(
                $"Kokoro Mandarin Chinese requires the '{ZhPinyinFileName}' lexicon pack under " +
                $"'{_lexiconsDir ?? "models/kokoro/lexicons"}'. Install a Chinese Kokoro voice " +
                "(or the 'zh' lexicon pack) before speaking Chinese; espeak-ng is never used for Kokoro zh.");
        }

        var tokens = new List<KokoroPhonemeToken>(text.Length);
        int i = 0;
        int n = text.Length;

        while (i < n)
        {
            ct.ThrowIfCancellationRequested();
            char c = text[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Punctuation
            string punct = KokoroTextNormalizer.MapPunctuation(c.ToString());
            if (!IsHanzi(c) && !char.IsAsciiDigit(c) && !char.IsLetter(c) && punct.Length > 0)
            {
                bool isOpen = punct[0] is '(' or '“';
                if (!isOpen && tokens.Count > 0 && tokens[^1].HasTrailingSpace)
                    tokens[^1] = tokens[^1] with { HasTrailingSpace = false };
                tokens.Add(new KokoroPhonemeToken(
                    c.ToString(), i, 1, punct, HasTrailingSpace: !isOpen && i + 1 < n, IsWord: false));
                i++;
                continue;
            }

            // Arabic numerals -> spoken Mandarin Chinese digits/numbers
            if (char.IsAsciiDigit(c))
            {
                int start = i;
                while (i < n && (char.IsAsciiDigit(text[i]) || (text[i] == '.' && i + 1 < n && char.IsAsciiDigit(text[i + 1]))))
                    i++;
                string numStr = text[start..i];
                string cnNum = NumberToChinese(numStr);
                string ipa = HanziStringToIpa(cnNum, zhCharPinyin);
                if (ipa.Length > 0)
                    tokens.Add(new KokoroPhonemeToken(numStr, start, i - start, ipa, HasTrailingSpace: i < n, IsWord: true));
                continue;
            }

            // Hanzi phrase longest-match, then single-character lookup
            if (IsHanzi(c))
            {
                if (zhPhrasePinyin is { Count: > 0 } && zhMaxPhraseLen >= 2)
                {
                    int maxTry = Math.Min(zhMaxPhraseLen, n - i);
                    bool matchedPhrase = false;
                    var phraseLookup = zhPhrasePinyin.GetAlternateLookup<ReadOnlySpan<char>>();
                    for (int len = maxTry; len >= 2; len--)
                    {
                        ReadOnlySpan<char> sub = text.AsSpan(i, len);
                        if (phraseLookup.TryGetValue(sub, out var syllables))
                        {
                            string ipa = PinyinSyllablesToIpa(syllables);
                            if (ipa.Length > 0)
                            {
                                tokens.Add(new KokoroPhonemeToken(
                                    sub.ToString(), i, len, ipa, HasTrailingSpace: i + len < n, IsWord: true));
                            }
                            i += len;
                            matchedPhrase = true;
                            break;
                        }
                    }
                    if (matchedPhrase) continue;
                }

                if (zhCharPinyin.TryGetValue(c, out string? py))
                {
                    string ipa = PinyinToKokoroIpa(py);
                    if (ipa.Length > 0)
                        tokens.Add(new KokoroPhonemeToken(c.ToString(), i, 1, ipa, HasTrailingSpace: i + 1 < n, IsWord: true));
                }
                i++;
                continue;
            }

            // Skip any non-Hanzi / non-punctuation character cleanly (or consume Latin token without crashing).
            i++;
        }

        // Remove trailing space on last token.
        if (tokens.Count > 0 && tokens[^1].HasTrailingSpace)
            tokens[^1] = tokens[^1] with { HasTrailingSpace = false };

        return new KokoroPhonemization(KokoroTextNormalizer.AssemblePhonemes(tokens), tokens);
    }

    private static string HanziStringToIpa(string hanzi, Dictionary<int, string> zhCharPinyin)
    {
        var sb = new StringBuilder(hanzi.Length * 4);
        foreach (char ch in hanzi)
        {
            if (zhCharPinyin.TryGetValue(ch, out string? py))
                sb.Append(PinyinToKokoroIpa(py));
        }
        return sb.ToString();
    }

    private static string PinyinSyllablesToIpa(string[] syllables)
    {
        var sb = new StringBuilder(syllables.Length * 4);
        foreach (string syl in syllables)
            sb.Append(PinyinToKokoroIpa(syl));
        return sb.ToString();
    }

    /// <summary>
    /// Convert a single Mandarin pinyin syllable (either tone-marked like <c>"zhōng"</c> / <c>"lǚ"</c>
    /// or tone3 like <c>"zhong1"</c> / <c>"lv3"</c>) into Kokoro v1.0 IPA symbols, matching
    /// upstream <c>misaki/transcription.py</c> + <c>ZHG2P.retone</c>.
    /// </summary>
    public static string PinyinToKokoroIpa(string rawPinyin)
    {
        if (string.IsNullOrWhiteSpace(rawPinyin)) return "";

        var (normal, tone) = NormalizePinyinToBaseAndTone(rawPinyin.Trim().ToLowerInvariant());
        if (normal.Length == 0) return "";

        string toneArrow = tone switch
        {
            1 => "→",
            2 => "↗",
            3 => "↓",
            4 => "↘",
            _ => "",
        };

        // Interjections and syllabic consonants (misaki/transcription.py)
        string? special = normal switch
        {
            "er" => "ɚ" + toneArrow,
            "o" => "ɔ" + toneArrow,
            "ê" => "ɛ" + toneArrow,
            "io" => "jɔ" + toneArrow,
            "hm" => "hm" + toneArrow,
            "hng" => "hŋ" + toneArrow,
            "m" => "m" + toneArrow,
            "n" => "n" + toneArrow,
            "ng" => "ŋ" + toneArrow,
            _ => null,
        };
        if (special is not null)
            return KokoroVocab.FilterToVocab(special);

        var (initial, final) = SplitPinyinInitialFinal(normal);
        string initIpa = initial.Length > 0 && ZhInitialMap.TryGetValue(initial, out string? initVal) ? initVal : "";

        // Apical vowels after zh/ch/sh/r (ɻ̩ -> ɨ) and z/c/s (ɹ̩ -> ɨ) after retone!
        if (final == "i" && initial is "zh" or "ch" or "sh" or "r" or "z" or "c" or "s")
            return KokoroVocab.FilterToVocab(initIpa + "ɨ" + toneArrow);

        if (!ZhFinalMap.TryGetValue(final, out string? finalTemplate))
            return "";

        string finalIpa = finalTemplate.Replace("0", toneArrow, StringComparison.Ordinal);
        return KokoroVocab.FilterToVocab(initIpa + finalIpa);
    }

    private static (string Normal, int Tone) NormalizePinyinToBaseAndTone(string py)
    {
        int tone = 5;
        var sb = new StringBuilder(py.Length);
        foreach (char c in py)
        {
            switch (c)
            {
                case 'ā': sb.Append('a'); tone = 1; break;
                case 'á': sb.Append('a'); tone = 2; break;
                case 'ǎ': sb.Append('a'); tone = 3; break;
                case 'à': sb.Append('a'); tone = 4; break;
                case 'ē': sb.Append('e'); tone = 1; break;
                case 'é': sb.Append('e'); tone = 2; break;
                case 'ě': sb.Append('e'); tone = 3; break;
                case 'è': sb.Append('e'); tone = 4; break;
                case 'ī': sb.Append('i'); tone = 1; break;
                case 'í': sb.Append('i'); tone = 2; break;
                case 'ǐ': sb.Append('i'); tone = 3; break;
                case 'ì': sb.Append('i'); tone = 4; break;
                case 'ō': sb.Append('o'); tone = 1; break;
                case 'ó': sb.Append('o'); tone = 2; break;
                case 'ǒ': sb.Append('o'); tone = 3; break;
                case 'ò': sb.Append('o'); tone = 4; break;
                case 'ū': sb.Append('u'); tone = 1; break;
                case 'ú': sb.Append('u'); tone = 2; break;
                case 'ǔ': sb.Append('u'); tone = 3; break;
                case 'ù': sb.Append('u'); tone = 4; break;
                case 'ǖ': sb.Append('ü'); tone = 1; break;
                case 'ǘ': sb.Append('ü'); tone = 2; break;
                case 'ǚ': sb.Append('ü'); tone = 3; break;
                case 'ǜ': sb.Append('ü'); tone = 4; break;
                case 'ń': sb.Append('n'); tone = 2; break;
                case 'ň': sb.Append('n'); tone = 3; break;
                case 'ǹ': sb.Append('n'); tone = 4; break;
                case 'ḿ': sb.Append('m'); tone = 2; break;
                case 'v': sb.Append('ü'); break;
                case '1' or '2' or '3' or '4' or '5':
                    tone = c - '0';
                    break;
                default:
                    if (c is (>= 'a' and <= 'z') or 'ü' or 'ê')
                        sb.Append(c);
                    break;
            }
        }
        return (sb.ToString(), tone);
    }

    private static (string Initial, string Final) SplitPinyinInitialFinal(string normal)
    {
        // Zero-initial y- / w- forms (matching pypinyin to_finals(strict=True, v_to_u=True))
        if (normal.StartsWith('y'))
        {
            string rest = normal[1..];
            string fin = rest switch
            {
                "i" => "i",
                "in" => "in",
                "ing" => "ing",
                "u" => "ü",
                "ue" => "üe",
                "uan" => "üan",
                "un" => "ün",
                "ou" => "iou",
                _ => "i" + rest,
            };
            return ("", fin);
        }
        if (normal.StartsWith('w'))
        {
            string rest = normal[1..];
            string fin = rest switch
            {
                "u" => "u",
                "ei" => "uei",
                "en" => "uen",
                _ => "u" + rest,
            };
            return ("", fin);
        }

        string initial = "";
        string final = normal;
        if (normal.Length >= 2 && normal[..2] is "zh" or "ch" or "sh")
        {
            initial = normal[..2];
            final = normal[2..];
        }
        else if (normal.Length >= 1 && ZhInitialMap.ContainsKey(normal[..1]))
        {
            initial = normal[..1];
            final = normal[1..];
        }

        // Canonicalize abbreviated finals (iu->iou, ui->uei, un->uen) and j/q/x + u -> ü.
        if (initial is "j" or "q" or "x" && final.StartsWith('u'))
            final = "ü" + final[1..];

        final = final switch
        {
            "iu" => "iou",
            "ui" => "uei",
            "un" => "uen",
            _ => final,
        };

        return (initial, final);
    }

    private static readonly FrozenDictionary<string, string> ZhInitialMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["b"] = "p",
        ["c"] = "ʦʰ",
        ["ch"] = "\uAB67ʰ",
        ["d"] = "t",
        ["f"] = "f",
        ["g"] = "k",
        ["h"] = "x",
        ["j"] = "ʨ",
        ["k"] = "kʰ",
        ["l"] = "l",
        ["m"] = "m",
        ["n"] = "n",
        ["p"] = "pʰ",
        ["q"] = "ʨʰ",
        ["r"] = "ɻ",
        ["s"] = "s",
        ["sh"] = "ʂ",
        ["t"] = "tʰ",
        ["x"] = "ɕ",
        ["z"] = "ʦ",
        ["zh"] = "\uAB67",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // Exact misaki/transcription.py FINAL_MAPPING (with non-vocab combining inverted breve U+032F stripped,
    // matching ZHG2P.legacy_call's `.replace(chr(815), '')`).
    private static readonly FrozenDictionary<string, string> ZhFinalMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["a"] = "a0",
        ["ai"] = "ai0",
        ["an"] = "a0n",
        ["ang"] = "a0ŋ",
        ["ao"] = "au0",
        ["e"] = "ɤ0",
        ["ei"] = "ei0",
        ["en"] = "ə0n",
        ["eng"] = "ə0ŋ",
        ["i"] = "i0",
        ["ia"] = "ja0",
        ["ian"] = "jɛ0n",
        ["iang"] = "ja0ŋ",
        ["iao"] = "jau0",
        ["ie"] = "je0",
        ["in"] = "i0n",
        ["iou"] = "jou0",
        ["ing"] = "i0ŋ",
        ["iong"] = "jʊ0ŋ",
        ["ong"] = "ʊ0ŋ",
        ["ou"] = "ou0",
        ["u"] = "u0",
        ["uei"] = "wei0",
        ["ua"] = "wa0",
        ["uai"] = "wai0",
        ["uan"] = "wa0n",
        ["uen"] = "wə0n",
        ["uang"] = "wa0ŋ",
        ["ueng"] = "wə0ŋ",
        ["uo"] = "wo0",
        ["o"] = "wo0",
        ["ü"] = "y0",
        ["üe"] = "ɥe0",
        ["üan"] = "ɥɛ0n",
        ["ün"] = "y0n",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static bool IsHanzi(char c) =>
        c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF') or '\u3007';

    private static string NumberToChinese(string numStr)
    {
        const string digits = "零一二三四五六七八九";
        if (numStr.Contains('.'))
        {
            string[] parts = numStr.Split('.', 2);
            var sb = new StringBuilder();
            sb.Append(NumberToChinese(parts[0]));
            sb.Append('点');
            foreach (char d in parts[1])
                if (d is >= '0' and <= '9') sb.Append(digits[d - '0']);
            return sb.ToString();
        }

        if (long.TryParse(numStr, out long val) && val >= 0 && val <= 9999)
        {
            if (val == 0) return "零";
            var sb = new StringBuilder();
            long thousands = val / 1000;
            long hundreds = (val % 1000) / 100;
            long tens = (val % 100) / 10;
            long ones = val % 10;
            bool needZero = false;

            if (thousands > 0) { sb.Append(digits[(int)thousands]).Append('千'); needZero = true; }
            if (hundreds > 0) { sb.Append(digits[(int)hundreds]).Append('百'); needZero = true; }
            else if (needZero && (tens > 0 || ones > 0)) { sb.Append('零'); needZero = false; }
            if (tens > 0)
            {
                if (tens == 1 && thousands == 0 && hundreds == 0) sb.Append('十');
                else sb.Append(digits[(int)tens]).Append('十');
                needZero = true;
            }
            else if (needZero && ones > 0 && sb.Length > 0 && sb[^1] != '零')
            {
                sb.Append('零');
            }
            if (ones > 0) sb.Append(digits[(int)ones]);
            return sb.ToString();
        }

        var fallback = new StringBuilder(numStr.Length);
        foreach (char d in numStr)
            if (d is >= '0' and <= '9') fallback.Append(digits[d - '0']);
        return fallback.ToString();
    }

    private (Dictionary<int, string>? CharMap, Dictionary<string, string[]>? PhraseMap, int MaxPhrase) EnsureChineseLoaded()
    {
        if (_lexiconsDir is null)
        {
            lock (_gate) return (_zhCharPinyin, _zhPhrasePinyin, _zhMaxPhraseLen);
        }

        var (hasRequired, stamp) = ProbeZhFiles();
        if (!hasRequired)
        {
            ClearChineseCache();
            return (null, null, 0);
        }

        lock (_gate)
        {
            if (_zhLoadedStamp == stamp)
                return (_zhCharPinyin, _zhPhrasePinyin, _zhMaxPhraseLen);
        }

        _zhLoadGate.Wait();
        try
        {
            (hasRequired, stamp) = ProbeZhFiles();
            if (!hasRequired)
            {
                ClearChineseCache();
                return (null, null, 0);
            }

            lock (_gate)
            {
                if (_zhLoadedStamp == stamp)
                    return (_zhCharPinyin, _zhPhrasePinyin, _zhMaxPhraseLen);
            }

            Dictionary<int, string>? charMap = null;
            Dictionary<string, string[]>? phraseMap = null;
            int maxPhrase = 0;

            try
            {
                string charPath = Path.Combine(_lexiconsDir, ZhPinyinFileName);
                if (File.Exists(charPath))
                {
                    charMap = LoadZhPinyinFile(charPath);
                    string phrasePath = Path.Combine(_lexiconsDir, ZhPhrasesFileName);
                    if (File.Exists(phrasePath))
                    {
                        phraseMap = LoadZhPhrasesFile(phrasePath, out maxPhrase);
                    }
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                ClearChineseCache();
                return (null, null, 0);
            }

            lock (_gate)
            {
                if (charMap is null)
                {
                    _zhCharPinyin = null;
                    _zhPhrasePinyin = null;
                    _zhMaxPhraseLen = 0;
                    _zhLoadedStamp = null;
                }
                else
                {
                    _zhCharPinyin = charMap;
                    _zhPhrasePinyin = phraseMap;
                    _zhMaxPhraseLen = maxPhrase;
                    _zhLoadedStamp = stamp;
                }
                return (_zhCharPinyin, _zhPhrasePinyin, _zhMaxPhraseLen);
            }
        }
        finally
        {
            _zhLoadGate.Release();
        }
    }

    private void ClearChineseCache()
    {
        lock (_gate)
        {
            if (_zhCharPinyin is null && _zhPhrasePinyin is null && _zhLoadedStamp is null)
                return;
            _zhCharPinyin = null;
            _zhPhrasePinyin = null;
            _zhMaxPhraseLen = 0;
            _zhLoadedStamp = null;
        }
    }

    private (bool HasRequired, long Stamp) ProbeZhFiles()
    {
        string charPath = Path.Combine(_lexiconsDir!, ZhPinyinFileName);
        if (!TryFileStamp(charPath, out long charStamp))
            return (false, 0);

        string phrasePath = Path.Combine(_lexiconsDir!, ZhPhrasesFileName);
        long phraseStamp = TryFileStamp(phrasePath, out long ps) ? ps : 0;
        return (true, unchecked(charStamp * 31 + phraseStamp));
    }

    /// <summary>Parse <c>mozillazg/pinyin-data</c> <c>pinyin.txt</c> lines (<c>U+4E2D: zhōng,zhòng  # 中</c>).</summary>
    public static Dictionary<int, string> LoadZhPinyinFile(string path)
    {
        var map = new Dictionary<int, string>(42_000);
        foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            if (rawLine.Length < 8 || rawLine[0] == '#') continue;
            if (!rawLine.StartsWith("U+", StringComparison.OrdinalIgnoreCase)) continue;
            int colon = rawLine.IndexOf(':');
            if (colon < 3) continue;

            if (!int.TryParse(rawLine.AsSpan(2, colon - 2), System.Globalization.NumberStyles.HexNumber, null, out int cp))
                continue;

            int hash = rawLine.IndexOf('#', colon + 1);
            ReadOnlySpan<char> rhs = (hash >= 0 ? rawLine.AsSpan(colon + 1, hash - colon - 1) : rawLine.AsSpan(colon + 1)).Trim();
            if (rhs.IsEmpty) continue;

            int comma = rhs.IndexOf(',');
            string first = (comma >= 0 ? rhs[..comma] : rhs).Trim().ToString();
            if (first.Length > 0)
                map[cp] = first;
        }
        return map;
    }

    /// <summary>Parse <c>mozillazg/phrase-pinyin-data</c> <c>pinyin.txt</c> lines (<c>中国: zhōng guó</c>).</summary>
    public static Dictionary<string, string[]> LoadZhPhrasesFile(string path, out int maxLen)
    {
        var map = new Dictionary<string, string[]>(64_000, StringComparer.Ordinal);
        maxLen = 0;
        foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            if (rawLine.Length < 4 || rawLine[0] == '#') continue;
            int colon = rawLine.IndexOf(':');
            if (colon <= 1) continue;

            string phrase = rawLine[..colon].Trim();
            if (phrase.Length < 2) continue;

            string rhs = rawLine[(colon + 1)..].Trim();
            if (rhs.Length == 0) continue;

            string[] syllables = rhs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (syllables.Length == 0) continue;

            map[phrase] = syllables;
            if (phrase.Length > maxLen) maxLen = phrase.Length;
        }
        return map;
    }

    // =========================================================================
    // Japanese (ja) — pure-C# kanji/kana-to-IPA (misaki/cutlet.py HEPBURN)
    // =========================================================================

    private KokoroPhonemization PhonemizeJapanese(string text, CancellationToken ct)
    {
        var (jaKanjiReadings, jaWordReadings, jaMaxWordLen) = EnsureJapaneseLoaded();
        bool hasDict = (jaKanjiReadings is { Count: > 0 }) || (jaWordReadings is { Count: > 0 });
        if (!hasDict)
        {
            throw new InvalidOperationException(
                $"Kokoro Japanese requires the '{JaKanjiFileName}' (or '{JaReadingsFileName}') lexicon pack under " +
                $"'{_lexiconsDir ?? "models/kokoro/lexicons"}'. Install a Japanese Kokoro voice " +
                "(or the 'ja' lexicon pack) before speaking Japanese; espeak-ng is never used for Kokoro ja.");
        }

        var tokens = new List<KokoroPhonemeToken>(text.Length);
        int i = 0;
        int n = text.Length;

        while (i < n)
        {
            ct.ThrowIfCancellationRequested();
            char c = text[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Punctuation
            string punct = KokoroTextNormalizer.MapPunctuation(c.ToString());
            if (!IsJapaneseWordChar(c) && punct.Length > 0)
            {
                bool isOpen = punct[0] is '(' or '“';
                if (!isOpen && tokens.Count > 0 && tokens[^1].HasTrailingSpace)
                    tokens[^1] = tokens[^1] with { HasTrailingSpace = false };
                tokens.Add(new KokoroPhonemeToken(
                    c.ToString(), i, 1, punct, HasTrailingSpace: !isOpen && i + 1 < n, IsWord: false));
                i++;
                continue;
            }

            // Optional multi-char Japanese word table longest-match
            if (jaWordReadings is { Count: > 0 } && jaMaxWordLen >= 2)
            {
                int maxTry = Math.Min(jaMaxWordLen, n - i);
                bool matchedWord = false;
                var wordLookup = jaWordReadings.GetAlternateLookup<ReadOnlySpan<char>>();
                for (int len = maxTry; len >= 2; len--)
                {
                    ReadOnlySpan<char> sub = text.AsSpan(i, len);
                    if (wordLookup.TryGetValue(sub, out string? kana))
                    {
                        string ipa = KanaToKokoroIpa(kana);
                        if (ipa.Length > 0)
                            tokens.Add(new KokoroPhonemeToken(sub.ToString(), i, len, ipa, HasTrailingSpace: i + len < n, IsWord: true));
                        i += len;
                        matchedWord = true;
                        break;
                    }
                }
                if (matchedWord) continue;
            }

            // Pure Hiragana / Katakana run
            if (IsKana(c))
            {
                int start = i;
                while (i < n && IsKana(text[i])) i++;
                string run = text[start..i];
                string ipa = KanaToKokoroIpa(run);
                if (ipa.Length > 0)
                    tokens.Add(new KokoroPhonemeToken(run, start, i - start, ipa, HasTrailingSpace: i < n, IsWord: true));
                continue;
            }

            // Kanji run -> resolve readings via Jouyou kanji table (on'yomi in compounds, kun'yomi standalone)
            if (IsHanzi(c))
            {
                int start = i;
                while (i < n && IsHanzi(text[i])) i++;
                string run = text[start..i];
                bool compound = run.Length > 1;
                var kanaSb = new StringBuilder(run.Length * 3);
                foreach (char k in run)
                {
                    if (jaKanjiReadings is not null && jaKanjiReadings.TryGetValue(k, out var rd))
                    {
                        string chosen = compound
                            ? (!string.IsNullOrEmpty(rd.On) ? rd.On : rd.Kun)
                            : (!string.IsNullOrEmpty(rd.Kun) ? rd.Kun : rd.On);
                        kanaSb.Append(chosen);
                    }
                }
                string ipa = KanaToKokoroIpa(kanaSb.ToString());
                if (ipa.Length > 0)
                    tokens.Add(new KokoroPhonemeToken(run, start, i - start, ipa, HasTrailingSpace: i < n, IsWord: true));
                continue;
            }

            // Arabic digits -> Japanese digit readings
            if (char.IsAsciiDigit(c))
            {
                int start = i;
                while (i < n && char.IsAsciiDigit(text[i])) i++;
                string digits = text[start..i];
                string kana = DigitsToJapaneseKana(digits);
                string ipa = KanaToKokoroIpa(kana);
                if (ipa.Length > 0)
                    tokens.Add(new KokoroPhonemeToken(digits, start, i - start, ipa, HasTrailingSpace: i < n, IsWord: true));
                continue;
            }

            i++;
        }

        if (tokens.Count > 0 && tokens[^1].HasTrailingSpace)
            tokens[^1] = tokens[^1] with { HasTrailingSpace = false };

        return new KokoroPhonemization(KokoroTextNormalizer.AssemblePhonemes(tokens), tokens);
    }

    /// <summary>
    /// Convert Hiragana and/or Katakana into Kokoro v1.0 IPA symbols, matching
    /// upstream <c>misaki/cutlet.py</c> (<c>HEPBURN</c> + digraphs + <c>ー</c> + <c>っ</c> + <c>ん</c>).
    /// </summary>
    public static string KanaToKokoroIpa(string kana)
    {
        if (string.IsNullOrEmpty(kana)) return "";

        // Normalize Katakana (ァ..ヶ) to Hiragana (ぁ..ゖ), preserving ヷ..ヺ and ー.
        var hiraSb = new StringBuilder(kana.Length);
        foreach (char c in kana)
        {
            if (c is >= '\u30A1' and <= '\u30F6')
                hiraSb.Append((char)(c - 0x60));
            else
                hiraSb.Append(c);
        }

        string hira = hiraSb.ToString();
        var outSb = new StringBuilder(hira.Length * 2);

        for (int i = 0; i < hira.Length; i++)
        {
            char kk = hira[i];
            char? pk = i > 0 ? hira[i - 1] : null;
            char? nk = i + 1 < hira.Length ? hira[i + 1] : null;

            // Already consumed as second half of a digraph?
            if (pk is { } prev && JaHepburn.TryGetValue(string.Concat(prev, kk), out string? digraph))
            {
                outSb.Append(digraph);
                continue;
            }
            if (nk is { } next && JaHepburn.ContainsKey(string.Concat(kk, next)))
                continue;

            if (nk is { } nextSmall && JaSutegana.Contains(nextSmall))
            {
                if (kk == 'っ') continue;
                if (JaHepburn.TryGetValue(kk.ToString(), out string? baseIpa) && baseIpa.Length > 0
                    && JaHepburn.TryGetValue(nextSmall.ToString(), out string? smallIpa))
                {
                    outSb.Append(baseIpa[..^1]).Append(smallIpa);
                }
                continue;
            }

            if (JaSutegana.Contains(kk))
                continue;

            if (kk == 'ー')
            {
                outSb.Append('ː');
                continue;
            }
            if (kk == 'っ')
            {
                outSb.Append('ʔ');
                continue;
            }
            if (kk == 'ん')
            {
                if (nk is { } nNext && JaHepburn.TryGetValue(nNext.ToString(), out string? tnk) && tnk.Length > 0)
                {
                    if (tnk[0] is 'm' or 'p' or 'b') outSb.Append('m');
                    else if (tnk[0] is 'k' or 'ɡ') outSb.Append('ŋ');
                    else if (tnk.StartsWith("ɲ", StringComparison.Ordinal)
                             || tnk.StartsWith("ʨ", StringComparison.Ordinal)
                             || tnk.StartsWith("ʥ", StringComparison.Ordinal)) outSb.Append('ɲ');
                    else if (tnk[0] is 'n' or 't' or 'd' or 'ɾ' or 'z') outSb.Append('n');
                    else outSb.Append('ɴ');
                }
                else
                {
                    outSb.Append('ɴ');
                }
                continue;
            }

            if (JaHepburn.TryGetValue(kk.ToString(), out string? single))
                outSb.Append(single);
        }

        return KokoroVocab.FilterToVocab(outSb.ToString());
    }

    private static bool IsKana(char c) =>
        c is (>= '\u3041' and <= '\u3096') or (>= '\u30A1' and <= '\u30FA') or '\u30FC';

    private static bool IsJapaneseWordChar(char c) =>
        IsKana(c) || IsHanzi(c) || char.IsLetterOrDigit(c);

    private static string DigitsToJapaneseKana(string digits)
    {
        string[] map = ["ぜろ", "いち", "に", "さん", "よん", "ご", "ろく", "なな", "はち", "きゅう"];
        var sb = new StringBuilder(digits.Length * 3);
        foreach (char d in digits)
            if (d is >= '0' and <= '9') sb.Append(map[d - '0']);
        return sb.ToString();
    }

    private static readonly HashSet<char> JaSutegana = ['ぁ', 'ぃ', 'ぅ', 'ぇ', 'ぉ', 'ゃ', 'ゅ', 'ょ', 'ゎ'];

    // Exact misaki/cutlet.py HEPBURN mapping table (84 base hiragana + 4 v-katakana + digraphs).
    private static readonly FrozenDictionary<string, string> JaHepburn = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ぁ"] = "a", ["あ"] = "a", ["ぃ"] = "i", ["い"] = "i",
        ["ぅ"] = "ɯ", ["う"] = "ɯ", ["ぇ"] = "e", ["え"] = "e",
        ["ぉ"] = "o", ["お"] = "o",
        ["か"] = "ka", ["が"] = "ɡa", ["き"] = "kʲi", ["ぎ"] = "ɡʲi",
        ["く"] = "kɯ", ["ぐ"] = "ɡɯ", ["け"] = "ke", ["げ"] = "ɡe",
        ["こ"] = "ko", ["ご"] = "ɡo",
        ["さ"] = "sa", ["ざ"] = "ʣa", ["し"] = "ɕi", ["じ"] = "ʥi",
        ["す"] = "sɨ", ["ず"] = "zɨ", ["せ"] = "se", ["ぜ"] = "ʣe",
        ["そ"] = "so", ["ぞ"] = "ʣo",
        ["た"] = "ta", ["だ"] = "da", ["ち"] = "ʨi", ["ぢ"] = "ʥi",
        ["つ"] = "ʦɨ", ["づ"] = "zɨ", ["て"] = "te", ["で"] = "de",
        ["と"] = "to", ["ど"] = "do",
        ["な"] = "na", ["に"] = "ɲi", ["ぬ"] = "nɯ", ["ね"] = "ne", ["の"] = "no",
        ["は"] = "ha", ["ば"] = "ba", ["ぱ"] = "pa",
        ["ひ"] = "çi", ["び"] = "bʲi", ["ぴ"] = "pʲi",
        ["ふ"] = "ɸɯ", ["ぶ"] = "bɯ", ["ぷ"] = "pɯ",
        ["へ"] = "he", ["べ"] = "be", ["ぺ"] = "pe",
        ["ほ"] = "ho", ["ぼ"] = "bo", ["ぽ"] = "po",
        ["ま"] = "ma", ["み"] = "mʲi", ["む"] = "mɯ", ["め"] = "me", ["も"] = "mo",
        ["ゃ"] = "ja", ["や"] = "ja", ["ゅ"] = "jɯ", ["ゆ"] = "jɯ", ["ょ"] = "jo", ["よ"] = "jo",
        ["ら"] = "ɾa", ["り"] = "ɾʲi", ["る"] = "ɾɯ", ["れ"] = "ɾe", ["ろ"] = "ɾo",
        ["ゎ"] = "βa", ["わ"] = "βa", ["ゐ"] = "i", ["ゑ"] = "e", ["を"] = "o",
        ["ゔ"] = "vɯ", ["ゕ"] = "ka", ["ゖ"] = "ke",
        ["ヷ"] = "va", ["ヸ"] = "vʲi", ["ヹ"] = "ve", ["ヺ"] = "vo",
        // Palatalized & labialized digraphs
        ["いぇ"] = "je", ["うぃ"] = "βi", ["うぇ"] = "βe", ["うぉ"] = "βo",
        ["きぇ"] = "kʲe", ["きゃ"] = "kʲa", ["きゅ"] = "kʲɨ", ["きょ"] = "kʲo",
        ["ぎゃ"] = "ɡʲa", ["ぎゅ"] = "ɡʲɨ", ["ぎょ"] = "ɡʲo",
        ["くぁ"] = "kᵝa", ["くぃ"] = "kᵝi", ["くぇ"] = "kᵝe", ["くぉ"] = "kᵝo",
        ["ぐぁ"] = "ɡᵝa", ["ぐぃ"] = "ɡᵝi", ["ぐぇ"] = "ɡᵝe", ["ぐぉ"] = "ɡᵝo",
        ["しぇ"] = "ɕe", ["しゃ"] = "ɕa", ["しゅ"] = "ɕɨ", ["しょ"] = "ɕo",
        ["じぇ"] = "ʥe", ["じゃ"] = "ʥa", ["じゅ"] = "ʥɨ", ["じょ"] = "ʥo",
        ["ちぇ"] = "ʨe", ["ちゃ"] = "ʨa", ["ちゅ"] = "ʨɨ", ["ちょ"] = "ʨo",
        ["ぢゃ"] = "ʥa", ["ぢゅ"] = "ʥɨ", ["ぢょ"] = "ʥo",
        ["つぁ"] = "ʦa", ["つぃ"] = "ʦʲi", ["つぇ"] = "ʦe", ["つぉ"] = "ʦo",
        ["てぃ"] = "tʲi", ["てゅ"] = "tʲɨ", ["でぃ"] = "dʲi", ["でゅ"] = "dʲɨ",
        ["とぅ"] = "tɯ", ["どぅ"] = "dɯ",
        ["にぇ"] = "ɲe", ["にゃ"] = "ɲa", ["にゅ"] = "ɲɨ", ["にょ"] = "ɲo",
        ["ひぇ"] = "çe", ["ひゃ"] = "ça", ["ひゅ"] = "çɨ", ["ひょ"] = "ço",
        ["びゃ"] = "bʲa", ["びゅ"] = "bʲɨ", ["びょ"] = "bʲo",
        ["ぴゃ"] = "pʲa", ["ぴゅ"] = "pʲɨ", ["ぴょ"] = "pʲo",
        ["ふぁ"] = "ɸa", ["ふぃ"] = "ɸʲi", ["ふぇ"] = "ɸe", ["ふぉ"] = "ɸo", ["ふゅ"] = "ɸʲɨ",
        ["みゃ"] = "mʲa", ["みゅ"] = "mʲɨ", ["みょ"] = "mʲo",
        ["りゃ"] = "ɾʲa", ["りゅ"] = "ɾʲɨ", ["りょ"] = "ɾʲo",
        ["ゔぁ"] = "va", ["ゔぃ"] = "vʲi", ["ゔぇ"] = "ve", ["ゔぉ"] = "vo",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private (Dictionary<char, (string On, string Kun)>? KanjiMap, Dictionary<string, string>? WordMap, int MaxWord) EnsureJapaneseLoaded()
    {
        if (_lexiconsDir is null)
        {
            lock (_gate) return (_jaKanjiReadings, _jaWordReadings, _jaMaxWordLen);
        }

        var (hasRequired, stamp) = ProbeJaFiles();
        if (!hasRequired)
        {
            ClearJapaneseCache();
            return (null, null, 0);
        }

        lock (_gate)
        {
            if (_jaLoadedStamp == stamp)
                return (_jaKanjiReadings, _jaWordReadings, _jaMaxWordLen);
        }

        _jaLoadGate.Wait();
        try
        {
            (hasRequired, stamp) = ProbeJaFiles();
            if (!hasRequired)
            {
                ClearJapaneseCache();
                return (null, null, 0);
            }

            lock (_gate)
            {
                if (_jaLoadedStamp == stamp)
                    return (_jaKanjiReadings, _jaWordReadings, _jaMaxWordLen);
            }

            Dictionary<char, (string On, string Kun)>? kanjiMap = null;
            Dictionary<string, string>? wordMap = null;
            int maxWord = 0;

            try
            {
                string kanjiPath = Path.Combine(_lexiconsDir, JaKanjiFileName);
                if (File.Exists(kanjiPath))
                    kanjiMap = LoadJaKanjiJson(kanjiPath);

                string readingsPath = Path.Combine(_lexiconsDir, JaReadingsFileName);
                if (File.Exists(readingsPath))
                    wordMap = LoadJaReadingsTsv(readingsPath, out maxWord);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                ClearJapaneseCache();
                return (null, null, 0);
            }

            lock (_gate)
            {
                if (kanjiMap is null && wordMap is null)
                {
                    _jaKanjiReadings = null;
                    _jaWordReadings = null;
                    _jaMaxWordLen = 0;
                    _jaLoadedStamp = null;
                }
                else
                {
                    _jaKanjiReadings = kanjiMap;
                    _jaWordReadings = wordMap;
                    _jaMaxWordLen = maxWord;
                    _jaLoadedStamp = stamp;
                }
                return (_jaKanjiReadings, _jaWordReadings, _jaMaxWordLen);
            }
        }
        finally
        {
            _jaLoadGate.Release();
        }
    }

    private void ClearJapaneseCache()
    {
        lock (_gate)
        {
            if (_jaKanjiReadings is null && _jaWordReadings is null && _jaLoadedStamp is null)
                return;
            _jaKanjiReadings = null;
            _jaWordReadings = null;
            _jaMaxWordLen = 0;
            _jaLoadedStamp = null;
        }
    }

    private (bool HasRequired, long Stamp) ProbeJaFiles()
    {
        string kanjiPath = Path.Combine(_lexiconsDir!, JaKanjiFileName);
        bool hasKanji = TryFileStamp(kanjiPath, out long kanjiStamp);

        string readingsPath = Path.Combine(_lexiconsDir!, JaReadingsFileName);
        bool hasReadings = TryFileStamp(readingsPath, out long readingsStamp);

        if (!hasKanji && !hasReadings)
            return (false, 0);

        return (true, unchecked((hasKanji ? kanjiStamp : 0) * 31 + (hasReadings ? readingsStamp : 0)));
    }

    private static bool TryFileStamp(string path, out long stamp)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                stamp = 0;
                return false;
            }
            stamp = unchecked(17L * 31 + fi.Length);
            stamp = unchecked(stamp * 31 + fi.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch
        {
            stamp = 0;
            return false;
        }
    }

    /// <summary>Parse MIT <c>kanji-jouyou.json</c> into single-kanji primary on'yomi / kun'yomi readings.</summary>
    public static Dictionary<char, (string On, string Kun)> LoadJaKanjiJson(string path)
    {
        var map = new Dictionary<char, (string On, string Kun)>(2500);
        using var fs = File.OpenRead(path);
        using var doc = JsonDocument.Parse(fs);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Name.Length != 1 || prop.Value.ValueKind != JsonValueKind.Object) continue;
            string on = ExtractFirstReading(prop.Value, "readings_on");
            string kun = ExtractFirstReading(prop.Value, "readings_kun");
            if (on.Length > 0 || kun.Length > 0)
                map[prop.Name[0]] = (on, kun);
        }
        return map;
    }

    private static string ExtractFirstReading(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return "";
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String) continue;
            string raw = el.GetString() ?? "";
            // Strip okurigana marker ('.'), prefix/suffix hyphens ('-'), and WaniKani '!' markers.
            int dot = raw.IndexOf('.');
            if (dot > 0) raw = raw[..dot];
            string clean = raw.Replace("-", "", StringComparison.Ordinal)
                              .Replace("!", "", StringComparison.Ordinal)
                              .Trim();
            if (clean.Length > 0) return clean;
        }
        return "";
    }

    /// <summary>
    /// Parse a tab-separated Japanese reading table: either 2-column (<c>surface\tkana</c>)
    /// or 5-column Mozc format (<c>kana\tlid\trid\tcost\tsurface</c>).
    /// </summary>
    public static Dictionary<string, string> LoadJaReadingsTsv(string path, out int maxLen)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        maxLen = 0;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] cols = line.Split('\t');
            string surface;
            string kana;
            if (cols.Length == 2)
            {
                surface = cols[0].Trim();
                kana = cols[1].Trim();
            }
            else if (cols.Length >= 5)
            {
                kana = cols[0].Trim();
                surface = cols[4].Trim();
            }
            else
            {
                continue;
            }

            if (surface.Length == 0 || kana.Length == 0) continue;
            if (!map.ContainsKey(surface))
            {
                map[surface] = kana;
                if (surface.Length > maxLen) maxLen = surface.Length;
            }
        }
        return map;
    }
}
