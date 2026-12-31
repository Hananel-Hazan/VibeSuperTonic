using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// Clean-room pure-C# Modern Hebrew text normalizer for neural Hebrew G2P frontends
/// (<c>RenikudPlus</c> / BlueTTS V3).
///
/// <para>Expands digits, gendered cardinals and ordinals, years, Gregorian/ISO dates,
/// clock times, currencies (<c>₪</c>, <c>ש"ח</c>, <c>$</c>, <c>€</c>, <c>£</c>),
/// percentages, ratios/scores, Israeli phone numbers, Hebrew proclitics attached to
/// Latin tokens (<c>ל-GPU</c> → <c>אל GPU</c>), Hebrew acronyms with gershayim
/// (<c>צה״ל</c>, <c>מנכ"ל</c>, <c>ארה״ב</c>), and maqaf/in-word hyphens while
/// preserving phonetic geresh (<c>ג׳</c>, <c>ז׳</c>, <c>צ׳</c>) and protected Latin
/// spans (e.g. <c>iPhone 15</c>, <c>Python 3.12</c>, <c>GPT-4</c>, <c>5G</c>) for
/// seamless inline HE+EN code-switching.</para>
/// </summary>
public static partial class HebrewTextNormalizer
{
    private const int RegexTimeoutMs = 2000;

    // Protected spans (explicit <lang>...</lang> tags or multi-word Latin runs like
    // "iPhone 15", "Python 3.12", "GPT-4", "www.example.com") are shielded from Hebrew
    // digit/punctuation expansion when preserveLatinSpans is enabled.
    private const string LatinChars = @"A-Za-z\u00C0-\u00D6\u00D8-\u00F6\u00F8-\u024F";
    private const string LatinWord = $@"\d*[{LatinChars}][{LatinChars}\d]*(?:['’.\-][{LatinChars}\d]+)*";

    [GeneratedRegex(
        $@"<(he|en|es|it|de|ru|ge)>[^<]*</\1>|{LatinWord}(?:\s+(?:{LatinWord}|\d+(?:[.,]\d+)*(?![{LatinChars}\d])))*",
        RegexOptions.Singleline | RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex ProtectedSpanRx();

    // Hebrew proclitic + hyphen + Latin token: ל-GPU -> אל GPU, ב-API -> ב API, etc.
    [GeneratedRegex(
        $@"(?<![\u0590-\u05FF{LatinChars}])([בכלמהשו])[-־](?=[{LatinChars}])",
        RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex HebrewPrefixLatinRx();

    // Hebrew proclitic + hyphen + digits: ב-2026 -> ב 2026, מ-10 -> מ 10, ל-50 -> אל 50, כ-30 -> כ 30
    [GeneratedRegex(
        @"(?<![\u0590-\u05FFA-Za-z])([בכלמהשו])[-־](?=\d)",
        RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex HebrewPrefixDigitRx();

    // ISO date YYYY-MM-DD
    [GeneratedRegex(@"(?<!\d)(\d{4})-(\d{1,2})-(\d{1,2})(?!\d)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex IsoDateRx();

    // Gregorian date DD/MM/YYYY or DD.MM.YYYY (4-digit year)
    [GeneratedRegex(@"(?<!\d)(\d{1,2})[/.](\d{1,2})[/.](\d{4})(?!\d)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex FullDateRx();

    // Short date DD/MM (only slash, to avoid colliding with decimal numbers like 3.14)
    [GeneratedRegex(@"(?<!\d)(\d{1,2})/(\d{1,2})(?![\d/])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex ShortDateRx();

    // Israeli phone numbers: 050-1234567, 052-123-4567, 03-1234567, 1-800-123-456, *2700
    [GeneratedRegex(
        @"(?<!\d)(?:1-[78]00-\d{3}-\d{3}|0(?:5\d|7\d|[23489])-\d{3}-?\d{4}|\*\d{4})(?!\d)",
        RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex PhoneRx();

    // Clock time HH:MM (2-digit minutes 00..59, hour 0..23)
    [GeneratedRegex(@"(?<!\d)([01]?\d|2[0-3]):([0-5]\d)(?![\d:])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex ClockTimeRx();

    // Ratios / scores: 3:1, 16:9, 2:0 (anything remaining with digits:digits)
    [GeneratedRegex(@"(?<!\d)(\d{1,4}):(\d{1,4})(?!\d)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex RatioRx();

    // Currency symbol before number: ₪100, $50.25, €20, £15
    [GeneratedRegex(@"([₪$€£])\s*(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d{1,2}))?(?!\d)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex PrefixCurrencyRx();

    // Currency after number: 100₪, 100 ₪, 100 ש"ח, 100 ש״ח, 50$, 20€, 15£
    [GeneratedRegex(@"(?<!\d)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d{1,2}))?\s*(₪|ש[""״]ח|\$|€|£)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex SuffixCurrencyRx();

    // Percentages: 50%, 12.5%, %100
    [GeneratedRegex(
        @"(?<!\d)(-?\d{1,3}(?:,\d{3})+|-?\d+)(?:\.(\d+))?\s*%|%\s*(-?\d{1,3}(?:,\d{3})+|-?\d+)(?:\.(\d+))?(?!\d)",
        RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex PercentRx();

    // Numeric range: 10-20, 1990-2000 (not already caught as ISO date or phone)
    [GeneratedRegex(@"(?<!\d)(\d{1,4})[-–—](\d{1,4})(?!\d)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex RangeRx();

    // General numbers (with optional negative sign, thousands commas, decimals) + optional following Hebrew word
    [GeneratedRegex(
        @"(?<![\d.,])(-?)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?(?![\d])(\s+([\u05D0-\u05EA]+))?",
        RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex NumberWithContextRx();

    // Hebrew acronym with gershayim (״ or "): e.g. צה״ל, מנכ"ל, ארה״ב (optional single proclitic)
    [GeneratedRegex(@"([\u05D0-\u05EA]+)[""״]([\u05D0-\u05EA])(?![\u05D0-\u05EA])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AcronymGershayimRx();

    // Hebrew abbreviation ending with geresh (׳ or '): e.g. וכו׳, פרופ׳, עמ׳
    [GeneratedRegex(@"(?<![\u05D0-\u05EA])([\u05D0-\u05EA]{2,})[׳'](?![\u05D0-\u05EA])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AbbrevGereshRx();

    // Hyphen / maqaf between Hebrew letters
    [GeneratedRegex(@"(?<=[\u05D0-\u05EA])[-־](?=[\u05D0-\u05EA])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HebrewHyphenRx();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MultiSpaceRx();

    // Any character that can trigger a normalization pass inside NormalizeHebrewSegment / Normalize.
    private static readonly SearchValues<char> SpecialChars = SearchValues.Create("0123456789-\u05BE\"\u05F4'\u05F3");
    private static readonly SearchValues<char> CurrencyHintChars = SearchValues.Create("₪$€£ש");
    private static readonly SearchValues<char> NewlineChars = SearchValues.Create("\r\n\v\f");

    private static readonly Dictionary<string, string> KnownAcronyms = new(StringComparer.Ordinal)
    {
        ["ארה\"ב"] = "ארצות הברית",
        ["ש\"ח"] = "שקלים חדשים",
        ["ת\"א"] = "תל אביב",
        ["ב\"ש"] = "באר שבע",
        ["ד\"ר"] = "דוקטור",
        ["עו\"ד"] = "עורך דין",
        ["רו\"ח"] = "רואה חשבון",
        ["ח\"כ"] = "חבר כנסת",
        ["רה\"מ"] = "ראש הממשלה",
        ["מו\"מ"] = "משא ומתן",
        ["בע\"מ"] = "בערבון מוגבל",
        ["ק\"מ"] = "קילומטר",
        ["ק\"ג"] = "קילוגרם",
        ["מ\"ר"] = "מטר רבוע",
        ["ס\"מ"] = "סנטימטר",
        ["מ\"מ"] = "מילימטר",
        ["מ\"ל"] = "מיליליטר",
        ["ביה\"ס"] = "בית הספר",
        ["ביה\"ח"] = "בית החולים",
        ["ביהמ\"ש"] = "בית המשפט",
        ["ת\"ז"] = "תעודת זהות",
        ["קופ\"ח"] = "קופת חולים",
        ["יו\"ר"] = "יושב ראש",
        ["ע\"פ"] = "על פי",
        ["ע\"י"] = "על ידי",
        ["ע\"ג"] = "על גבי",
        ["ז\"ל"] = "זכרונו לברכה",
        ["בע\"ה"] = "בעזרת השם",
        ["בס\"ד"] = "בסיעתא דשמיא",
        ["ב\"ה"] = "ברוך השם",
        ["נ\"ב"] = "נזכרתי בדבר",
        ["תו\"כ"] = "תוך כדי",
        ["וכיו\"ב"] = "וכיוצא בזה",
        ["צה\"ל"] = "צהל",
        ["מנכ\"ל"] = "מנכל",
        ["סמנכ\"ל"] = "סמנכל",
        ["או\"ם"] = "אום",
        ["שב\"כ"] = "שבק",
        ["נתב\"ג"] = "נתבג",
        ["דו\"ח"] = "דוח",
        ["מו\"ל"] = "מול",
        ["חו\"ל"] = "חול",
        ["יח\"צ"] = "יחץ",
        ["רמ\"ט"] = "רמט",
        ["שליט\"א"] = "שליטא",
    };

    private static readonly Dictionary<string, string> KnownAbbreviations = new(StringComparer.Ordinal)
    {
        ["וכו"] = "וכולי",
        ["פרופ"] = "פרופסור",
        ["לדוג"] = "לדוגמה",
        ["עמ"] = "עמוד",
        ["מס"] = "מספר",
        ["טל"] = "טלפון",
        ["רח"] = "רחוב",
        ["שד"] = "שדרות",
        ["תא"] = "תל אביב",
        ["גב"] = "גברת",
    };

    // Nouns whose preceding cardinal takes masculine agreement in Modern Hebrew.
    private static readonly HashSet<string> MasculineNouns = new(StringComparer.Ordinal)
    {
        "שקל", "שקלים", "דולר", "דולרים", "אירו", "יורו",
        "יום", "ימים", "חודש", "חודשים", "שבוע", "שבועות", "רגע", "רגעים",
        "אחוז", "אחוזים", "מטר", "מטרים", "קילומטר", "קילומטרים", "סנטימטר", "סנטימטרים",
        "קילוגרם", "קילוגרמים", "גרם", "גרמים", "ליטר", "ליטרים",
        "אנשים", "איש", "ילדים", "ילד", "גברים", "בנים", "ספרים", "ספר",
        "תלמידים", "סטודנטים", "עובדים", "חיילים", "חברים", "דברים", "מקומות",
        "בתים", "חדרים", "רכבים", "מטוסים", "עצים", "פרחים", "שירים", "סרטים",
        "משחקים", "שערים", "גולים", "נקודות", "אחים", "הורים", "מחשבים", "טלפונים",
        "פרקים", "עמודים", "מספרים", "קולות", "צעדים", "מיליון", "מיליארד", "אלף",
    };

    // Nouns whose preceding cardinal takes feminine agreement (also default standalone).
    private static readonly HashSet<string> FeminineNouns = new(StringComparer.Ordinal)
    {
        "שעה", "שעות", "דקה", "דקות", "שנייה", "שניות", "שנה", "שנים",
        "פעם", "פעמים", "אגורה", "אגורות", "לירה", "לירות",
        "נשים", "ילדות", "בנות", "מילים", "אותיות", "שורות", "שאלות", "תשובות",
        "תמונות", "מדינות", "ערים", "מכוניות", "דלתות", "חלונות", "קבוצות", "בעיות",
    };

    /// <summary>
    /// Normalize Modern Hebrew text for neural G2P.
    /// </summary>
    /// <param name="text">Input Hebrew (or mixed Hebrew/Latin) text.</param>
    /// <param name="preserveLatinSpans">
    /// When true (default), Latin-script runs and their trailing numbers (e.g. <c>iPhone 15</c>,
    /// <c>Python 3.12</c>, <c>GPT-4</c>, <c>5G</c>) are left intact for English G2P while
    /// Hebrew proclitics attached to them (<c>ל-GPU</c> → <c>אל GPU</c>) are expanded.
    /// </param>
    public static string Normalize(string text, bool preserveLatinSpans = true)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? string.Empty;

        ReadOnlySpan<char> span = text.AsSpan();
        bool hasSpecial = span.ContainsAny(SpecialChars);
        if (!hasSpecial && (!preserveLatinSpans || !span.ContainsAny(NewlineChars)))
            return CollapseHorizontalSpacesAndTrim(text);

        string working = text;
        if (span.ContainsAny('-', '־'))
        {
            // First expand Hebrew proclitics before Latin tokens (ל-GPU -> אל GPU) BEFORE shielding
            // Latin spans so the Latin token stays clean while its Hebrew prefix is spoken naturally.
            if (ContainsHebrewLetter(span))
                working = HebrewPrefixLatinRx().Replace(working, m => ExpandProclitic(m.Groups[1].Value[0]) + " ");

            // Special Jerusalem shorthand י-ם -> ירושלים
            if (working.Contains("י-ם", StringComparison.Ordinal) || working.Contains("י־ם", StringComparison.Ordinal))
                working = working.Replace("י-ם", "ירושלים", StringComparison.Ordinal)
                                 .Replace("י־ם", "ירושלים", StringComparison.Ordinal);
        }

        if (!preserveLatinSpans)
            return NormalizeHebrewSegment(working);

        // Walk protected spans directly in O(N) without sentinel substitution so
        // pre-existing PUA codepoints in user input can never collide or amplify memory.
        var sb = new StringBuilder(working.Length + 32);
        int last = 0;
        foreach (Match m in ProtectedSpanRx().Matches(working))
        {
            if (m.Index > last)
                AppendNormalizedSlice(sb, working[last..m.Index]);
            sb.Append(m.Value);
            last = m.Index + m.Length;
        }
        if (last < working.Length)
            AppendNormalizedSlice(sb, working[last..]);

        return CollapseHorizontalSpacesAndTrim(sb.ToString());
    }

    private static bool ContainsHebrewLetter(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (c is >= '\u0590' and <= '\u05FF')
                return true;
        }
        return false;
    }

    private static string CollapseHorizontalSpacesAndTrim(string s)
    {
        if (s.Length == 0) return string.Empty;
        if (!char.IsWhiteSpace(s[0]) && !char.IsWhiteSpace(s[^1])
            && !s.Contains("  ", StringComparison.Ordinal) && !s.Contains('\t')
            && !s.Contains(" \t", StringComparison.Ordinal) && !s.Contains("\t ", StringComparison.Ordinal))
        {
            return s;
        }
        return MultiSpaceRx().Replace(s, " ").Trim();
    }

    private static void AppendNormalizedSlice(StringBuilder sb, string slice)
    {
        bool hadLeadSpace = slice.Length > 0 && char.IsWhiteSpace(slice[0]);
        bool hadTrailSpace = slice.Length > 0 && char.IsWhiteSpace(slice[^1]);
        string norm = NormalizeHebrewSegment(slice);
        if (norm.Length == 0)
        {
            if (hadLeadSpace || hadTrailSpace) sb.Append(' ');
            return;
        }
        if (hadLeadSpace) sb.Append(' ');
        sb.Append(norm);
        if (hadTrailSpace) sb.Append(' ');
    }

    /// <summary>Expand a Hebrew cardinal integer into spoken Modern Hebrew words.</summary>
    public static string SpellCardinal(BigInteger n, bool masculine = false, bool construct = false) =>
        HebrewNumberExpander.SpellCardinal(n, masculine, construct);

    /// <summary>Expand a small ordinal (1..10) into spoken Modern Hebrew, falling back to cardinal.</summary>
    public static string SpellOrdinal(int n, bool masculine = true) =>
        HebrewNumberExpander.SpellOrdinal(n, masculine);

    /// <summary>Spell a string of ASCII digits digit-by-digit in Hebrew (feminine, standard for phones/codes).</summary>
    public static string SpellDigits(string digits) =>
        HebrewNumberExpander.SpellDigits(digits);

    private static string NormalizeHebrewSegment(string s)
    {
        if (!s.AsSpan().ContainsAny(SpecialChars))
            return CollapseHorizontalSpacesAndTrim(s);

        bool hasDigit = HebrewNumberExpander.HasAsciiDigit(s);
        bool hasHyphenOrMaqaf = s.AsSpan().ContainsAny('-', '־');

        // 1. Proclitics attached to digits: ל-100 -> אל 100, ב-2026 -> ב 2026
        if (hasDigit && hasHyphenOrMaqaf)
            s = HebrewPrefixDigitRx().Replace(s, m => ExpandProclitic(m.Groups[1].Value[0]) + " ");

        // 2. Israeli phone numbers BEFORE dates/ranges/numbers
        if (hasDigit && s.AsSpan().ContainsAny('-', '*'))
            s = PhoneRx().Replace(s, m => HebrewNumberExpander.ExpandPhone(m.Value));

        // 3. Dates (ISO YYYY-MM-DD, full DD/MM/YYYY or DD.MM.YYYY, short DD/MM)
        if (hasDigit && s.Contains('-'))
            s = IsoDateRx().Replace(s, m => HebrewNumberExpander.ExpandDateOrKeep(m.Value, m.Groups[3].Value, m.Groups[2].Value, m.Groups[1].Value));
        if (hasDigit && s.AsSpan().ContainsAny('/', '.'))
            s = FullDateRx().Replace(s, m => HebrewNumberExpander.ExpandDateOrKeep(m.Value, m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value));
        if (hasDigit && s.Contains('/'))
            s = ShortDateRx().Replace(s, m => HebrewNumberExpander.ExpandShortDateOrKeep(m.Value, m.Groups[1].Value, m.Groups[2].Value));

        // 4. Clock times (HH:MM) and remaining numeric ratios/scores (3:1, 16:9)
        if (hasDigit && s.Contains(':'))
        {
            s = ClockTimeRx().Replace(s, m => HebrewNumberExpander.ExpandTime(
                int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)));
            s = RatioRx().Replace(s, m =>
            {
                var left = BigInteger.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var right = BigInteger.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                return $"{SpellCardinal(left, masculine: false)} ל{SpellCardinal(right, masculine: false)}";
            });
        }

        // 5. Currency (prefix and suffix)
        if (hasDigit && s.AsSpan().ContainsAny(CurrencyHintChars))
        {
            s = PrefixCurrencyRx().Replace(s, m =>
                HebrewNumberExpander.ExpandCurrency(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value));
            s = SuffixCurrencyRx().Replace(s, m =>
                HebrewNumberExpander.ExpandCurrency(m.Groups[3].Value, m.Groups[1].Value, m.Groups[2].Value));
        }

        // 6. Percentages
        if (hasDigit && s.Contains('%'))
        {
            s = PercentRx().Replace(s, m =>
            {
                string intPart = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value;
                string fracPart = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Value;
                return HebrewNumberExpander.ExpandPercent(intPart, fracPart);
            });
        }

        // 7. Numeric ranges (10-20 -> עשר עד עשרים)
        if (hasDigit && s.AsSpan().ContainsAny('-', '–', '—'))
        {
            s = RangeRx().Replace(s, m =>
            {
                var a = BigInteger.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var b = BigInteger.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                return $"{SpellCardinal(a, masculine: false)} עד {SpellCardinal(b, masculine: false)}";
            });
        }

        // 8. Remaining numbers with gender agreement from following Hebrew noun
        if (hasDigit)
        {
            s = NumberWithContextRx().Replace(s, m =>
            {
                bool neg = m.Groups[1].Value == "-";
                string intStr = m.Groups[2].Value.Replace(",", "", StringComparison.Ordinal);
                string fracStr = m.Groups[3].Value;
                string trailWsAndNoun = m.Groups[4].Value;
                string noun = m.Groups[5].Value;

                if (!BigInteger.TryParse(intStr, NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger intVal))
                    return m.Value;

                if (!string.IsNullOrEmpty(fracStr))
                {
                    string spoken = (neg ? "מינוס " : "") + HebrewNumberExpander.SpellDecimal(intVal, fracStr);
                    return spoken + trailWsAndNoun;
                }

                bool masc = !string.IsNullOrEmpty(noun) && MasculineNouns.Contains(noun);
                bool fem = !string.IsNullOrEmpty(noun) && FeminineNouns.Contains(noun);
                bool useMasc = masc && !fem;
                bool useConstruct = !string.IsNullOrEmpty(noun) && intVal == 2;

                if (intVal == 1 && !neg && !string.IsNullOrEmpty(noun) && (masc || fem))
                {
                    // Post-nominal agreement in Modern Hebrew ("1 יום" -> "יום אחד", "1 שעה" -> "שעה אחת").
                    return noun + " " + SpellCardinal(intVal, useMasc);
                }

                string numberWords = (neg ? "מינוס " : "") + SpellCardinal(intVal, useMasc, useConstruct);
                return numberWords + trailWsAndNoun;
            });
        }

        // 9. Hebrew acronyms with gershayim (צה״ל, מנכ"ל, ארה״ב, ...)
        if (s.AsSpan().ContainsAny('"', '״'))
            s = AcronymGershayimRx().Replace(s, ExpandAcronym);

        // 10. Known abbreviations ending with geresh (וכו׳, פרופ׳, עמ׳, ...), preserving phonetic
        //     geresh on single-letter foreign consonants (ג׳, ז׳, צ׳) in words like ג׳אז / צ׳יפס.
        if (s.AsSpan().ContainsAny('\'', '׳'))
        {
            s = AbbrevGereshRx().Replace(s, m =>
            {
                string stem = m.Groups[1].Value;
                if (KnownAbbreviations.TryGetValue(stem, out string? expanded))
                    return expanded;
                // Preserve phonetic geresh if final letter is ג, ז, צ, ץ
                char last = stem[^1];
                if (last is 'ג' or 'ז' or 'צ' or 'ץ')
                    return m.Value;
                return stem;
            });
        }

        // 11. Maqaf / in-word hyphen between Hebrew words -> space (e.g. בית־ספר -> בית ספר)
        if (s.AsSpan().ContainsAny('-', '־'))
            s = HebrewHyphenRx().Replace(s, " ");

        return CollapseHorizontalSpacesAndTrim(s);
    }

    private static string ExpandProclitic(char p) => p switch
    {
        'ל' => "אל",
        'מ' => "מן",
        'ב' => "ב",
        'כ' => "כ",
        'ה' => "ה",
        'ש' => "ש",
        'ו' => "ו",
        _ => p.ToString(),
    };

    private static string ExpandAcronym(Match m)
    {
        string prefix = m.Groups[1].Value;
        string last = m.Groups[2].Value;
        string canonical = prefix + "\"" + last;
        if (KnownAcronyms.TryGetValue(canonical, out string? full))
            return full;

        // Check with leading single-letter proclitic (e.g. בצה״ל -> ב צהל, לארה״ב -> לארצות הברית)
        if (prefix.Length >= 2 && "בכלמהשו".Contains(prefix[0]))
        {
            string rest = prefix[1..] + "\"" + last;
            if (KnownAcronyms.TryGetValue(rest, out string? restFull))
                return prefix[0] + restFull;
        }

        // Default: strip gershayim so RenikudPlus reads pronounceable acronym naturally (e.g. מנכ״ל -> מנכל).
        return prefix + last;
    }
}
