using System.Buffers;
using System.Text;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// A contiguous slice of source text belonging to one detected script.
/// <see cref="Start"/> and <see cref="Length"/> are UTF-16 indices in the input
/// string, and the runs returned by <see cref="ScriptDetector.Split"/> partition
/// the entire input without gaps or overlaps.
/// </summary>
public readonly record struct ScriptRun(string Script, int Start, int Length);

/// <summary>Language entry for multilingual pickers (Supertonic + Piper + fallback scripts).</summary>
public sealed record LanguageOption(string Code, string DisplayName, string DefaultScript);

/// <summary>
/// Pure Unicode script run detector and script-to-language resolver (review item 97).
///
/// <para><b>Zero external dependencies.</b> Classifies UTF-16 text by Unicode
/// block via <see cref="Rune"/> so supplementary code points (CJK Extensions B–G,
/// Kana Supplement, emojis) never split a surrogate pair. Neutral characters
/// (spaces, digits, punctuation, symbols) merge into their neighbouring script
/// runs so sentences are never fractured on spaces or numbers.</para>
///
/// <para><b>Japanese Kanji + Kana coalescing.</b> Japanese prose mixes Han
/// ideographs (<c>Hani</c>) and Hiragana/Katakana (<c>Kana</c>) inside single
/// words (<c>日本語を話します</c>). Within a sentence, adjacent <c>Hani</c> and
/// <c>Kana</c> tokens coalesce into <c>Kana</c> (<c>ja</c>), while a sentence
/// containing only <c>Hani</c> stays <c>Hani</c> (<c>zh</c> by default, or
/// whatever <c>ScriptLanguages["Hani"]</c> specifies).</para>
/// </summary>
public static class ScriptDetector
{
    public const string Latn = "Latn";
    public const string Cyrl = "Cyrl";
    public const string Hebr = "Hebr";
    public const string Arab = "Arab";
    public const string Grek = "Grek";
    public const string Hang = "Hang";
    public const string Kana = "Kana";
    public const string Hira = "Hira";
    public const string Hani = "Hani";
    public const string Deva = "Deva";
    public const string Geor = "Geor";
    public const string Common = "Common";

    /// <summary>
    /// Canonical languages offered across Language Voices and Per-Language
    /// Pronunciations (all 31 Supertonic languages plus Hebrew, Chinese, and
    /// Piper catalog languages).
    /// </summary>
    public static readonly LanguageOption[] Languages =
    [
        new("en", "English", Latn),
        new("ar", "Arabic", Arab),
        new("bg", "Bulgarian", Cyrl),
        new("ca", "Catalan", Latn),
        new("zh", "Chinese", Hani),
        new("hr", "Croatian", Latn),
        new("cs", "Czech", Latn),
        new("da", "Danish", Latn),
        new("nl", "Dutch", Latn),
        new("et", "Estonian", Latn),
        new("fi", "Finnish", Latn),
        new("fr", "French", Latn),
        new("ka", "Georgian", Geor),
        new("de", "German", Latn),
        new("el", "Greek", Grek),
        new("he", "Hebrew", Hebr),
        new("hi", "Hindi", Deva),
        new("hu", "Hungarian", Latn),
        new("is", "Icelandic", Latn),
        new("id", "Indonesian", Latn),
        new("it", "Italian", Latn),
        new("ja", "Japanese", Kana),
        new("kk", "Kazakh", Cyrl),
        new("ko", "Korean", Hang),
        new("lv", "Latvian", Latn),
        new("lt", "Lithuanian", Latn),
        new("lb", "Luxembourgish", Latn),
        new("ne", "Nepali", Deva),
        new("no", "Norwegian", Latn),
        new("fa", "Persian", Arab),
        new("pl", "Polish", Latn),
        new("pt", "Portuguese", Latn),
        new("ro", "Romanian", Latn),
        new("ru", "Russian", Cyrl),
        new("sr", "Serbian", Cyrl),
        new("sk", "Slovak", Latn),
        new("sl", "Slovenian", Latn),
        new("es", "Spanish", Latn),
        new("sw", "Swahili", Latn),
        new("sv", "Swedish", Latn),
        new("tr", "Turkish", Latn),
        new("uk", "Ukrainian", Cyrl),
        new("vi", "Vietnamese", Latn),
        new("cy", "Welsh", Latn),
        new("yi", "Yiddish", Hebr),
    ];

    private struct RawSpan
    {
        public string Script;
        public int Start;
        public int Length;
    }

    /// <summary>
    /// Partition <paramref name="text"/> into contiguous <see cref="ScriptRun"/>
    /// spans. Returns an empty list only when <paramref name="text"/> is null or empty.
    /// </summary>
    public static IReadOnlyList<ScriptRun> Split(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<ScriptRun>();

        var raw = new List<RawSpan>();
        string lastBaseScript = Common;
        int i = 0;

        while (i < text.Length)
        {
            var status = Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int consumed);
            if (status != OperationStatus.Done || consumed <= 0)
            {
                consumed = 1;
                rune = Rune.ReplacementChar;
            }

            string script = ClassifyRune(rune, lastBaseScript, out bool isCombiningOrJoiner);
            if (!isCombiningOrJoiner)
                lastBaseScript = script;

            if (raw.Count > 0 && raw[^1].Script == script)
            {
                var prev = raw[^1];
                raw[^1] = new RawSpan { Script = prev.Script, Start = prev.Start, Length = prev.Length + consumed };
            }
            else
            {
                raw.Add(new RawSpan { Script = script, Start = i, Length = consumed });
            }

            i += consumed;
        }

        // Coalesce Hani + Kana within the same sentence/clause into Kana (Japanese).
        CoalesceJapanese(text, raw);

        // Find all non-Common script indices.
        int firstScriptIdx = -1;
        for (int k = 0; k < raw.Count; k++)
        {
            if (raw[k].Script != Common)
            {
                firstScriptIdx = k;
                break;
            }
        }

        if (firstScriptIdx < 0)
            return [new ScriptRun(Common, 0, text.Length)];

        var result = new List<ScriptRun>();

        // Attach any leading Common span to the first real script run.
        int curStart = 0;
        string curScript = raw[firstScriptIdx].Script;
        int curEnd = raw[firstScriptIdx].Start + raw[firstScriptIdx].Length;

        int pos = firstScriptIdx + 1;
        while (pos < raw.Count)
        {
            if (raw[pos].Script != Common)
            {
                string nextScript = raw[pos].Script;
                if (nextScript == curScript)
                {
                    curEnd = raw[pos].Start + raw[pos].Length;
                }
                else
                {
                    result.Add(new ScriptRun(curScript, curStart, curEnd - curStart));
                    curStart = raw[pos].Start;
                    curScript = nextScript;
                    curEnd = raw[pos].Start + raw[pos].Length;
                }
                pos++;
                continue;
            }

            // raw[pos] is Common. Look ahead for the next non-Common span.
            int commonStart = raw[pos].Start;
            int commonEnd = commonStart + raw[pos].Length;
            int nextIdx = pos + 1;
            while (nextIdx < raw.Count && raw[nextIdx].Script == Common)
            {
                commonEnd = raw[nextIdx].Start + raw[nextIdx].Length;
                nextIdx++;
            }

            if (nextIdx >= raw.Count)
            {
                // Trailing Common at the end of the text attaches to the last script run.
                curEnd = commonEnd;
                break;
            }

            string afterScript = raw[nextIdx].Script;
            if (afterScript == curScript)
            {
                // Same script on both sides: bridge across the Common span.
                curEnd = raw[nextIdx].Start + raw[nextIdx].Length;
                pos = nextIdx + 1;
                continue;
            }

            // Different scripts on either side: keep trailing punctuation/whitespace
            // with curScript, but attach any immediately-preceding opening bracket or
            // quote (after whitespace) to afterScript so "Hello («Привет»)" keeps "«"
            // with "Привет".
            int splitAt = FindCommonSplitPoint(text, commonStart, commonEnd);
            curEnd = splitAt;
            result.Add(new ScriptRun(curScript, curStart, curEnd - curStart));

            curStart = splitAt;
            curScript = afterScript;
            curEnd = raw[nextIdx].Start + raw[nextIdx].Length;
            pos = nextIdx + 1;
        }

        result.Add(new ScriptRun(curScript, curStart, curEnd - curStart));
        return result;
    }

    /// <summary>
    /// Resolve a detected <paramref name="script"/> to a primary language code
    /// (<c>en</c>, <c>ru</c>, <c>he</c>, <c>ar</c>, …), honouring user overrides in
    /// <paramref name="scriptLanguages"/> and preserving <paramref name="fallbackLanguage"/>
    /// when it already belongs to <paramref name="script"/>.
    /// </summary>
    public static string ResolveLanguage(
        string script,
        string? fallbackLanguage = null,
        IReadOnlyDictionary<string, string>? scriptLanguages = null,
        string? runText = null)
    {
        string normalizedFallback = PrimarySubtag(fallbackLanguage);
        if (string.IsNullOrEmpty(normalizedFallback))
            normalizedFallback = SupertonicLanguages.Default;

        if (string.IsNullOrWhiteSpace(script) || string.Equals(script, Common, StringComparison.OrdinalIgnoreCase))
            return normalizedFallback;

        // 1. Explicit ScriptLanguages override (e.g. Cyrl -> uk/bg, Hani -> ja/zh).
        if (TryLookupScriptOverride(scriptLanguages, script, out string? overridden))
            return overridden!;

        // 2. Distinctive Cyrillic letters disambiguate Ukrainian automatically when
        //    no ScriptLanguages["Cyrl"] override was set: і, ї, є, ґ occur in
        //    Ukrainian and not in Russian or Bulgarian.
        if (string.Equals(script, Cyrl, StringComparison.OrdinalIgnoreCase) && runText is { Length: > 0 }
            && ContainsUkrainianDistinctiveLetter(runText))
        {
            return "uk";
        }

        // 3. If the caller's configured fallback language already writes in this
        //    script (e.g. default "de" on a Latn run, or default "uk" on a Cyrl run),
        //    keep that language rather than collapsing Latn to English.
        if (string.Equals(ScriptForLanguage(normalizedFallback), NormalizeScriptName(script), StringComparison.OrdinalIgnoreCase))
            return normalizedFallback;

        return NormalizeScriptName(script) switch
        {
            Latn => "en",
            Cyrl => "ru",
            Hebr => "he",
            Arab => "ar",
            Grek => "el",
            Hang => "ko",
            Kana => "ja",
            Hani => "zh",
            Deva => "hi",
            Geor => "ka",
            _ => normalizedFallback,
        };
    }

    /// <summary>
    /// Return the ISO 15924 script normally used by <paramref name="languageCode"/>,
    /// or <see cref="Common"/> when unknown.
    /// </summary>
    public static string ScriptForLanguage(string? languageCode)
    {
        string primary = PrimarySubtag(languageCode);
        if (primary.Length == 0) return Common;

        foreach (var l in Languages)
        {
            if (string.Equals(l.Code, primary, StringComparison.OrdinalIgnoreCase))
                return l.DefaultScript;
        }
        return Common;
    }

    /// <summary>
    /// Look up a configured voice in <paramref name="languageVoices"/> by language
    /// code (exact or primary subtag, e.g. <c>ru</c> / <c>ru_RU</c>) or by script
    /// code (<c>Cyrl</c>, <c>Hebr</c>).
    /// </summary>
    public static string? LookupLanguageVoice(
        IReadOnlyDictionary<string, string>? languageVoices,
        string? language,
        string? script = null)
    {
        if (languageVoices is null || languageVoices.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(language))
        {
            string normLang = NormalizeTag(language);
            string primary = PrimarySubtag(normLang);

            // Exact normalized tag match first (e.g. pt-br -> pt_BR).
            foreach (var (k, v) in languageVoices)
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                if (string.Equals(NormalizeTag(k), normLang, StringComparison.Ordinal))
                    return v.Trim();
            }

            // Primary language match (e.g. "ru" <-> "ru_RU").
            if (primary.Length > 0)
            {
                foreach (var (k, v) in languageVoices)
                {
                    if (string.IsNullOrWhiteSpace(v)) continue;
                    if (string.Equals(PrimarySubtag(k), primary, StringComparison.Ordinal))
                        return v.Trim();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(script) && !string.Equals(script, Common, StringComparison.OrdinalIgnoreCase))
        {
            string normScript = NormalizeScriptName(script);
            foreach (var (k, v) in languageVoices)
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                if (string.Equals(NormalizeScriptName(k), normScript, StringComparison.OrdinalIgnoreCase))
                    return v.Trim();
            }
        }

        return null;
    }

    /// <summary>Extract lowercase primary BCP-47/POSIX language subtag (e.g. <c>de_DE</c> → <c>de</c>).</summary>
    public static string PrimarySubtag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "";
        string t = tag.Trim();
        int sep = t.IndexOfAny(['-', '_']);
        return (sep >= 0 ? t[..sep] : t).ToLowerInvariant();
    }

    /// <summary>Normalize a language tag to lowercase hyphen-separated form.</summary>
    public static string NormalizeTag(string? tag) =>
        string.IsNullOrWhiteSpace(tag) ? "" : tag.Trim().Replace('_', '-').ToLowerInvariant();

    private static string NormalizeScriptName(string script)
    {
        string s = script.Trim();
        if (string.Equals(s, Hira, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "Jpan", StringComparison.OrdinalIgnoreCase))
            return Kana;
        return s;
    }

    private static bool TryLookupScriptOverride(
        IReadOnlyDictionary<string, string>? scriptLanguages,
        string script,
        out string? language)
    {
        language = null;
        if (scriptLanguages is null || scriptLanguages.Count == 0) return false;

        string target = NormalizeScriptName(script);
        foreach (var (k, v) in scriptLanguages)
        {
            if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(v)) continue;
            if (string.Equals(NormalizeScriptName(k), target, StringComparison.OrdinalIgnoreCase))
            {
                string primary = PrimarySubtag(v);
                if (primary.Length > 0)
                {
                    language = primary;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool ContainsUkrainianDistinctiveLetter(string s)
    {
        foreach (char c in s)
        {
            if (c is 'і' or 'І' or 'ї' or 'Ї' or 'є' or 'Є' or 'ґ' or 'Ґ')
                return true;
        }
        return false;
    }

    private static void CoalesceJapanese(string text, List<RawSpan> raw)
    {
        // Within any sentence segment (no sentence-ending punctuation between
        // spans), if both Kana and Hani appear with no third script between them,
        // promote the Hani spans in that segment to Kana.
        int segStart = 0;
        while (segStart < raw.Count)
        {
            int segEnd = segStart;
            bool hasKana = false;
            bool hasHani = false;

            while (segEnd < raw.Count)
            {
                string sc = raw[segEnd].Script;
                if (sc == Kana) hasKana = true;
                else if (sc == Hani) hasHani = true;
                else if (sc != Common) break;
                else if (ContainsSentenceBreak(text.AsSpan(raw[segEnd].Start, raw[segEnd].Length)))
                {
                    segEnd++;
                    break;
                }
                segEnd++;
            }

            if (hasKana && hasHani)
            {
                for (int k = segStart; k < segEnd; k++)
                {
                    if (raw[k].Script == Hani)
                        raw[k] = raw[k] with { Script = Kana };
                }
            }

            segStart = segEnd > segStart ? segEnd : segStart + 1;
        }
    }

    private static bool ContainsSentenceBreak(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (c is '.' or '!' or '?' or '。' or '！' or '？' or '\n' or '\r' or '؟' or '۔' or '।')
                return true;
        }
        return false;
    }

    private static int FindCommonSplitPoint(string text, int start, int end)
    {
        // Walk backwards from end over opening punctuation/quotes. If preceded by
        // whitespace (or sitting at start after sentence punctuation), split right
        // before those openers so they stay with the script they enclose.
        int p = end;
        while (p > start && IsOpeningPunctuation(text[p - 1]))
            p--;

        if (p < end && (p == start || char.IsWhiteSpace(text[p - 1])))
            return p;

        return end;
    }

    private static bool IsOpeningPunctuation(char c) =>
        c is '(' or '[' or '{' or '«' or '„' or '“' or '‘' or '「' or '『' or '【' or '⟨' or '¿' or '¡';

    private static string ClassifyRune(Rune rune, string previousScript, out bool isCombiningOrJoiner)
    {
        int v = rune.Value;

        // Combining marks, zero-width joiners, and variation selectors stay with
        // the character they immediately follow.
        var cat = Rune.GetUnicodeCategory(rune);
        if (cat is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark
            || v is 0x200C or 0x200D or (>= 0xFE00 and <= 0xFE0F))
        {
            isCombiningOrJoiner = true;
            return previousScript;
        }
        isCombiningOrJoiner = false;

        // Hebrew (including Alphabetic Presentation Forms Hebrew subset)
        if ((v >= 0x0590 && v <= 0x05FF) || (v >= 0xFB1D && v <= 0xFB4F))
            return Hebr;

        // Arabic (Arabic, Supplement, Extended-A/B/C, Presentation Forms A & B)
        if ((v >= 0x0600 && v <= 0x06FF)
            || (v >= 0x0750 && v <= 0x077F)
            || (v >= 0x0870 && v <= 0x08FF)
            || (v >= 0xFB50 && v <= 0xFDFF)
            || (v >= 0xFE70 && v <= 0xFEFF))
        {
            // U+060C (Arabic comma), U+061B (semicolon), U+061F (question mark) are
            // shared script punctuation, fine inside Arab runs; U+FEFF is BOM (Common).
            if (v == 0xFEFF) return Common;
            return Arab;
        }

        // Cyrillic
        if ((v >= 0x0400 && v <= 0x052F)
            || (v >= 0x1C80 && v <= 0x1C8F)
            || (v >= 0x2DE0 && v <= 0x2DFF)
            || (v >= 0xA640 && v <= 0xA69F))
        {
            return Cyrl;
        }

        // Greek and Coptic + Greek Extended
        if ((v >= 0x0370 && v <= 0x03FF) || (v >= 0x1F00 && v <= 0x1FFF))
            return Rune.IsLetter(rune) ? Grek : Common;

        // Devanagari + Devanagari Extended (exclude danda U+0964/U+0965 so shared punctuation stays Common)
        if (((v >= 0x0900 && v <= 0x097F) || (v >= 0xA8E0 && v <= 0xA8FF)) && v is not (0x0964 or 0x0965))
            return Deva;

        // Georgian
        if ((v >= 0x10A0 && v <= 0x10FF) || (v >= 0x1C90 && v <= 0x1CBF) || (v >= 0x2D00 && v <= 0x2D2F))
            return Rune.IsLetter(rune) ? Geor : Common;

        // Hangul Syllables + Jamo + Compatibility Jamo
        if ((v >= 0xAC00 && v <= 0xD7AF)
            || (v >= 0x1100 && v <= 0x11FF)
            || (v >= 0x3130 && v <= 0x318F)
            || (v >= 0xA960 && v <= 0xA97F)
            || (v >= 0xD7B0 && v <= 0xD7FF))
        {
            return Hang;
        }

        // Hiragana + Katakana + Phonetic Extensions + Halfwidth Katakana + Kana Supplement/Ext
        if ((v >= 0x3040 && v <= 0x309F)
            || (v >= 0x30A0 && v <= 0x30FF && v != 0x30FB) // U+30FB katakana middle dot can also appear in names; keep letters/prolonged mark
            || (v >= 0x31F0 && v <= 0x31FF)
            || (v >= 0xFF66 && v <= 0xFF9F)
            || (v >= 0x1B000 && v <= 0x1B16F))
        {
            return Kana;
        }

        // Han / CJK Unified Ideographs + Compatibility + Extensions A–H
        if ((v >= 0x4E00 && v <= 0x9FFF)
            || (v >= 0x3400 && v <= 0x4DBF)
            || (v >= 0xF900 && v <= 0xFAFF)
            || (v >= 0x20000 && v <= 0x2EBEF)
            || (v >= 0x30000 && v <= 0x323AF))
        {
            return Hani;
        }

        // Latin letters (Basic, Latin-1 Supplement, Extended A–G, ligatures, fullwidth)
        if (((v >= 'A' && v <= 'Z') || (v >= 'a' && v <= 'z'))
            || (Rune.IsLetter(rune) && (
                (v >= 0x00C0 && v <= 0x02AF)
                || (v >= 0x1D00 && v <= 0x1EFF)
                || (v >= 0x2C60 && v <= 0x2C7F)
                || (v >= 0xA720 && v <= 0xA7FF)
                || (v >= 0xAB30 && v <= 0xAB6F)
                || (v >= 0xFB00 && v <= 0xFB06)
                || (v >= 0xFF21 && v <= 0xFF5A))))
        {
            return Latn;
        }

        return Common;
    }
}
