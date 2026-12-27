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
public static class HebrewTextNormalizer
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    // Protected spans (explicit <lang>...</lang> tags or multi-word Latin runs like
    // "iPhone 15", "Python 3.12", "GPT-4", "www.example.com") are shielded from Hebrew
    // digit/punctuation expansion when preserveLatinSpans is enabled.
    private const string LatinChars = @"A-Za-z\u00C0-\u00D6\u00D8-\u00F6\u00F8-\u024F";
    private const string LatinWord = $@"\d*[{LatinChars}][{LatinChars}\d]*(?:['’.\-][{LatinChars}\d]+)*";

    private static readonly Regex ProtectedSpanRx = new(
        $@"<(he|en|es|it|de|ru|ge)>[^<]*</\1>|{LatinWord}(?:\s+(?:{LatinWord}|\d+(?:[.,]\d+)*(?![{LatinChars}\d])))*",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Hebrew proclitic + hyphen + Latin token: ל-GPU -> אל GPU, ב-API -> ב API, etc.
    private static readonly Regex HebrewPrefixLatinRx = new(
        $@"(?<![\u0590-\u05FF{LatinChars}])([בכלמהשו])[-־](?=[{LatinChars}])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Hebrew proclitic + hyphen + digits: ב-2026 -> ב 2026, מ-10 -> מ 10, ל-50 -> אל 50, כ-30 -> כ 30
    private static readonly Regex HebrewPrefixDigitRx = new(
        @"(?<![\u0590-\u05FFA-Za-z])([בכלמהשו])[-־](?=\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // ISO date YYYY-MM-DD
    private static readonly Regex IsoDateRx = new(
        @"(?<!\d)(\d{4})-(\d{1,2})-(\d{1,2})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Gregorian date DD/MM/YYYY or DD.MM.YYYY (4-digit year)
    private static readonly Regex FullDateRx = new(
        @"(?<!\d)(\d{1,2})[/.](\d{1,2})[/.](\d{4})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Short date DD/MM (only slash, to avoid colliding with decimal numbers like 3.14)
    private static readonly Regex ShortDateRx = new(
        @"(?<!\d)(\d{1,2})/(\d{1,2})(?![\d/])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Israeli phone numbers: 050-1234567, 052-123-4567, 03-1234567, 1-800-123-456, *2700
    private static readonly Regex PhoneRx = new(
        @"(?<!\d)(?:1-[78]00-\d{3}-\d{3}|0(?:5\d|7\d|[23489])-\d{3}-?\d{4}|\*\d{4})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Clock time HH:MM (2-digit minutes 00..59, hour 0..23)
    private static readonly Regex ClockTimeRx = new(
        @"(?<!\d)([01]?\d|2[0-3]):([0-5]\d)(?![\d:])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Ratios / scores: 3:1, 16:9, 2:0 (anything remaining with digits:digits)
    private static readonly Regex RatioRx = new(
        @"(?<!\d)(\d{1,4}):(\d{1,4})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Currency symbol before number: ₪100, $50.25, €20, £15
    private static readonly Regex PrefixCurrencyRx = new(
        @"([₪$€£])\s*(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d{1,2}))?(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Currency after number: 100₪, 100 ₪, 100 ש"ח, 100 ש״ח, 50$, 20€, 15£
    private static readonly Regex SuffixCurrencyRx = new(
        @"(?<!\d)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d{1,2}))?\s*(₪|ש[""״]ח|\$|€|£)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Percentages: 50%, 12.5%, %100
    private static readonly Regex PercentRx = new(
        @"(?<!\d)(-?\d{1,3}(?:,\d{3})+|-?\d+)(?:\.(\d+))?\s*%|%\s*(-?\d{1,3}(?:,\d{3})+|-?\d+)(?:\.(\d+))?(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Numeric range: 10-20, 1990-2000 (not already caught as ISO date or phone)
    private static readonly Regex RangeRx = new(
        @"(?<!\d)(\d{1,4})[-–—](\d{1,4})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // General numbers (with optional negative sign, thousands commas, decimals) + optional following Hebrew word
    private static readonly Regex NumberWithContextRx = new(
        @"(?<![\d.,])(-?)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?(?![\d])(\s+([\u05D0-\u05EA]+))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Hebrew acronym with gershayim (״ or "): e.g. צה״ל, מנכ"ל, ארה״ב (optional single proclitic)
    private static readonly Regex AcronymGershayimRx = new(
        @"([\u05D0-\u05EA]+)[""״]([\u05D0-\u05EA])(?![\u05D0-\u05EA])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Hebrew abbreviation ending with geresh (׳ or '): e.g. וכו׳, פרופ׳, עמ׳
    private static readonly Regex AbbrevGereshRx = new(
        @"(?<![\u05D0-\u05EA])([\u05D0-\u05EA]{2,})[׳'](?![\u05D0-\u05EA])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    // Hyphen / maqaf between Hebrew letters
    private static readonly Regex HebrewHyphenRx = new(
        @"(?<=[\u05D0-\u05EA])[-־](?=[\u05D0-\u05EA])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex MultiSpaceRx = new(
        @"[ \t]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly string[] Months =
    [
        "",
        "ינואר", "פברואר", "מרץ", "אפריל", "מאי", "יוני",
        "יולי", "אוגוסט", "ספטמבר", "אוקטובר", "נובמבר", "דצמבר",
    ];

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

    private static readonly string[] FemUnits =
        ["אפס", "אחת", "שתיים", "שלוש", "ארבע", "חמש", "שש", "שבע", "שמונה", "תשע"];

    private static readonly string[] MascUnits =
        ["אפס", "אחד", "שניים", "שלושה", "ארבעה", "חמישה", "שישה", "שבעה", "שמונה", "תשעה"];

    private static readonly string[] FemTeens =
    [
        "עשר", "אחת עשרה", "שתים עשרה", "שלוש עשרה", "ארבע עשרה",
        "חמש עשרה", "שש עשרה", "שבע עשרה", "שמונה עשרה", "תשע עשרה",
    ];

    private static readonly string[] MascTeens =
    [
        "עשרה", "אחד עשר", "שנים עשר", "שלושה עשר", "ארבעה עשר",
        "חמישה עשר", "שישה עשר", "שבעה עשר", "שמונה עשר", "תשעה עשר",
    ];

    private static readonly string[] Tens =
        ["", "עשר", "עשרים", "שלושים", "ארבעים", "חמישים", "שישים", "שבעים", "שמונים", "תשעים"];

    private static readonly string[] Hundreds =
    [
        "", "מאה", "מאתיים", "שלוש מאות", "ארבע מאות",
        "חמש מאות", "שש מאות", "שבע מאות", "שמונה מאות", "תשע מאות",
    ];

    private static readonly string[] MascOrdinals =
    [
        "", "ראשון", "שני", "שלישי", "רביעי", "חמישי",
        "שישי", "שביעי", "שמיני", "תשיעי", "עשירי",
    ];

    private static readonly string[] FemOrdinals =
    [
        "", "ראשונה", "שנייה", "שלישית", "רביעית", "חמישית",
        "שישית", "שביעית", "שמינית", "תשיעית", "עשירית",
    ];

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

        // First expand Hebrew proclitics before Latin tokens (ל-GPU -> אל GPU) BEFORE shielding
        // Latin spans so the Latin token stays clean while its Hebrew prefix is spoken naturally.
        string working = HebrewPrefixLatinRx.Replace(text, m => ExpandProclitic(m.Groups[1].Value[0]) + " ");

        // Special Jerusalem shorthand י-ם -> ירושלים
        working = working.Replace("י-ם", "ירושלים", StringComparison.Ordinal)
                         .Replace("י־ם", "ירושלים", StringComparison.Ordinal);

        if (!preserveLatinSpans)
            return NormalizeHebrewSegment(working);

        // Walk protected spans directly in O(N) without sentinel substitution so
        // pre-existing PUA codepoints in user input can never collide or amplify memory.
        var sb = new StringBuilder(working.Length + 32);
        int last = 0;
        foreach (Match m in ProtectedSpanRx.Matches(working))
        {
            if (m.Index > last)
                AppendNormalizedSlice(sb, working[last..m.Index]);
            sb.Append(m.Value);
            last = m.Index + m.Length;
        }
        if (last < working.Length)
            AppendNormalizedSlice(sb, working[last..]);

        return MultiSpaceRx.Replace(sb.ToString(), " ").Trim();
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
    public static string SpellCardinal(BigInteger n, bool masculine = false, bool construct = false)
    {
        if (n < 0)
            return "מינוס " + SpellCardinal(-n, masculine, construct);
        if (n == 0)
            return "אפס";
        if (n <= 9)
        {
            int v = (int)n;
            if (construct && v == 2) return masculine ? "שני" : "שתי";
            return masculine ? MascUnits[v] : FemUnits[v];
        }
        if (n <= 19)
            return masculine ? MascTeens[(int)n - 10] : FemTeens[(int)n - 10];
        if (n <= 99)
        {
            int t = (int)(n / 10);
            int u = (int)(n % 10);
            if (u == 0) return Tens[t];
            string unit = masculine ? MascUnits[u] : FemUnits[u];
            return $"{Tens[t]} ו{unit}";
        }
        if (n <= 999)
        {
            int h = (int)(n / 100);
            int rem = (int)(n % 100);
            if (rem == 0) return Hundreds[h];
            string tail = SpellCardinal(rem, masculine, construct: false);
            return JoinWithVav(Hundreds[h], tail, rem);
        }
        if (n <= 999_999)
        {
            long k = (long)(n / 1000);
            int rem = (int)(n % 1000);
            string head = k switch
            {
                1 => "אלף",
                2 => "אלפיים",
                <= 10 => $"{SpellThousandsPrefix((int)k)} אלפים",
                _ => $"{SpellCardinal(k, masculine: false)} אלף",
            };
            if (rem == 0) return head;
            string tail = SpellCardinal(rem, masculine, construct: false);
            return JoinWithVav(head, tail, rem);
        }
        if (n <= 999_999_999)
        {
            long m = (long)(n / 1_000_000);
            long rem = (long)(n % 1_000_000);
            string head = m switch
            {
                1 => "מיליון",
                2 => "שני מיליון",
                _ => $"{SpellCardinal(m, masculine: true, construct: m == 2)} מיליון",
            };
            if (rem == 0) return head;
            string tail = SpellCardinal(rem, masculine, construct: false);
            return JoinWithVav(head, tail, rem);
        }
        if (n <= 999_999_999_999L)
        {
            long b = (long)(n / 1_000_000_000);
            long rem = (long)(n % 1_000_000_000);
            string head = b switch
            {
                1 => "מיליארד",
                2 => "שני מיליארד",
                _ => $"{SpellCardinal(b, masculine: true, construct: b == 2)} מיליארד",
            };
            if (rem == 0) return head;
            string tail = SpellCardinal(rem, masculine, construct: false);
            return JoinWithVav(head, tail, rem);
        }

        return SpellDigits(n.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Expand a small ordinal (1..10) into spoken Modern Hebrew, falling back to cardinal.</summary>
    public static string SpellOrdinal(int n, bool masculine = true)
    {
        if (n is >= 1 and <= 10)
            return masculine ? MascOrdinals[n] : FemOrdinals[n];
        return SpellCardinal(n, masculine);
    }

    /// <summary>Spell a string of ASCII digits digit-by-digit in Hebrew (feminine, standard for phones/codes).</summary>
    public static string SpellDigits(string digits)
    {
        var parts = new List<string>(digits.Length);
        foreach (char c in digits)
        {
            if (c is >= '0' and <= '9')
                parts.Add(FemUnits[c - '0']);
        }
        return string.Join(' ', parts);
    }

    private static string NormalizeHebrewSegment(string s)
    {
        // 1. Proclitics attached to digits: ל-100 -> אל 100, ב-2026 -> ב 2026
        s = HebrewPrefixDigitRx.Replace(s, m => ExpandProclitic(m.Groups[1].Value[0]) + " ");

        // 2. Israeli phone numbers BEFORE dates/ranges/numbers
        s = PhoneRx.Replace(s, m => ExpandPhone(m.Value));

        // 3. Dates (ISO YYYY-MM-DD, full DD/MM/YYYY or DD.MM.YYYY, short DD/MM)
        s = IsoDateRx.Replace(s, m => ExpandDateOrKeep(m.Value, m.Groups[3].Value, m.Groups[2].Value, m.Groups[1].Value));
        s = FullDateRx.Replace(s, m => ExpandDateOrKeep(m.Value, m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value));
        s = ShortDateRx.Replace(s, m => ExpandShortDateOrKeep(m.Value, m.Groups[1].Value, m.Groups[2].Value));

        // 4. Clock times (HH:MM) and remaining numeric ratios/scores (3:1, 16:9)
        s = ClockTimeRx.Replace(s, m => ExpandTime(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                                                   int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)));
        s = RatioRx.Replace(s, m =>
        {
            var left = BigInteger.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var right = BigInteger.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return $"{SpellCardinal(left, masculine: false)} ל{SpellCardinal(right, masculine: false)}";
        });

        // 5. Currency (prefix and suffix)
        s = PrefixCurrencyRx.Replace(s, m =>
            ExpandCurrency(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value));
        s = SuffixCurrencyRx.Replace(s, m =>
            ExpandCurrency(m.Groups[3].Value, m.Groups[1].Value, m.Groups[2].Value));

        // 6. Percentages
        s = PercentRx.Replace(s, m =>
        {
            string intPart = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value;
            string fracPart = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Value;
            return ExpandPercent(intPart, fracPart);
        });

        // 7. Numeric ranges (10-20 -> עשר עד עשרים)
        s = RangeRx.Replace(s, m =>
        {
            var a = BigInteger.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var b = BigInteger.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return $"{SpellCardinal(a, masculine: false)} עד {SpellCardinal(b, masculine: false)}";
        });

        // 8. Remaining numbers with gender agreement from following Hebrew noun
        s = NumberWithContextRx.Replace(s, m =>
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
                string spoken = (neg ? "מינוס " : "") + SpellDecimal(intVal, fracStr);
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

        // 9. Hebrew acronyms with gershayim (צה״ל, מנכ"ל, ארה״ב, ...)
        s = AcronymGershayimRx.Replace(s, ExpandAcronym);

        // 10. Known abbreviations ending with geresh (וכו׳, פרופ׳, עמ׳, ...), preserving phonetic
        //     geresh on single-letter foreign consonants (ג׳, ז׳, צ׳) in words like ג׳אז / צ׳יפס.
        s = AbbrevGereshRx.Replace(s, m =>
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

        // 11. Maqaf / in-word hyphen between Hebrew words -> space (e.g. בית־ספר -> בית ספר)
        s = HebrewHyphenRx.Replace(s, " ");

        return MultiSpaceRx.Replace(s, " ").Trim();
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

    private static string ExpandDateOrKeep(string original, string dayStr, string monthStr, string yearStr)
    {
        if (!int.TryParse(dayStr, NumberStyles.None, CultureInfo.InvariantCulture, out int day)
            || !int.TryParse(monthStr, NumberStyles.None, CultureInfo.InvariantCulture, out int month)
            || !int.TryParse(yearStr, NumberStyles.None, CultureInfo.InvariantCulture, out int year))
            return original;

        if (day is < 1 or > 31 || month is < 1 or > 12 || year is < 1000 or > 2999)
            return original;

        string dayWords = day == 1 ? "אחד" : SpellCardinal(day, masculine: true);
        string monthName = Months[month];
        string yearWords = SpellCardinal(year, masculine: false);
        return $"{dayWords} ב{monthName} {yearWords}";
    }

    private static string ExpandShortDateOrKeep(string original, string dayStr, string monthStr)
    {
        if (!int.TryParse(dayStr, NumberStyles.None, CultureInfo.InvariantCulture, out int day)
            || !int.TryParse(monthStr, NumberStyles.None, CultureInfo.InvariantCulture, out int month))
            return original;

        if (day is < 1 or > 31 || month is < 1 or > 12)
            return original;

        string dayWords = day == 1 ? "אחד" : SpellCardinal(day, masculine: true);
        return $"{dayWords} ב{Months[month]}";
    }

    private static string ExpandTime(int hour, int minute)
    {
        string hourWords = hour == 0 ? "אפס" : SpellCardinal(hour, masculine: false);
        return minute switch
        {
            0 => hourWords,
            15 => $"{hourWords} ורבע",
            30 => $"{hourWords} וחצי",
            < 10 => $"{hourWords} ואפס {SpellCardinal(minute, masculine: false)}",
            _ => $"{hourWords} ו{SpellCardinal(minute, masculine: false)}",
        };
    }

    private static string ExpandCurrency(string symbol, string intStr, string fracStr)
    {
        string clean = intStr.Replace(",", "", StringComparison.Ordinal);
        if (!BigInteger.TryParse(clean, NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger whole))
            return $"{symbol}{intStr}";

        bool isShekel = symbol == "₪" || symbol.StartsWith('ש');
        bool isDollar = symbol == "$";
        bool isEuro = symbol == "€";
        bool isPound = symbol == "£";

        string main;
        if (isShekel)
        {
            main = whole == 1 ? "שקל אחד"
                 : whole == 2 ? "שני שקלים"
                 : $"{SpellCardinal(whole, masculine: true)} שקלים";
        }
        else if (isDollar)
        {
            main = whole == 1 ? "דולר אחד"
                 : whole == 2 ? "שני דולר"
                 : $"{SpellCardinal(whole, masculine: true)} דולר";
        }
        else if (isEuro)
        {
            main = whole == 1 ? "אירו אחד"
                 : $"{SpellCardinal(whole, masculine: true, construct: whole == 2)} אירו";
        }
        else if (isPound)
        {
            main = whole == 1 ? "לירה שטרלינג אחת"
                 : whole == 2 ? "שתי לירות שטרלינג"
                 : $"{SpellCardinal(whole, masculine: false)} לירות שטרלינג";
        }
        else
        {
            main = SpellCardinal(whole, masculine: true);
        }

        if (string.IsNullOrEmpty(fracStr))
            return main;

        string padded = fracStr.Length == 1 ? fracStr + "0" : fracStr;
        if (int.TryParse(padded, NumberStyles.None, CultureInfo.InvariantCulture, out int sub) && sub > 0)
        {
            string subUnit = isShekel ? (sub == 1 ? "אגורה" : "אגורות")
                           : isDollar || isEuro ? (sub == 1 ? "סנט" : "סנט")
                           : "פני";
            string subWords = isShekel
                ? (sub == 1 ? "אגורה אחת" : $"{SpellCardinal(sub, masculine: false, construct: sub == 2)} {subUnit}")
                : $"{SpellCardinal(sub, masculine: true, construct: sub == 2)} {subUnit}";
            return $"{main} ו{subWords}";
        }

        return main;
    }

    private static string ExpandPercent(string intStr, string fracStr)
    {
        bool neg = intStr.StartsWith('-');
        string clean = (neg ? intStr[1..] : intStr).Replace(",", "", StringComparison.Ordinal);
        if (!BigInteger.TryParse(clean, NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger whole))
            return intStr + "%";

        string prefix = neg ? "מינוס " : "";
        if (!string.IsNullOrEmpty(fracStr))
            return $"{prefix}{SpellDecimal(whole, fracStr)} אחוז";

        if (whole == 1 && !neg)
            return "אחוז אחד";
        if (whole == 2 && !neg)
            return "שני אחוזים";

        string unit = whole <= 10 ? "אחוזים" : "אחוז";
        return $"{prefix}{SpellCardinal(whole, masculine: true)} {unit}";
    }

    private static string ExpandPhone(string phone)
    {
        bool star = phone.StartsWith('*');
        string body = star ? phone[1..] : phone;
        string[] groups = body.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var spoken = new List<string>(groups.Length);
        foreach (string g in groups)
            spoken.Add(SpellDigits(g));
        string joined = string.Join(", ", spoken);
        return star ? "כוכבית " + joined : joined;
    }

    private static string SpellDecimal(BigInteger whole, string fracDigits)
    {
        string wholeWords = SpellCardinal(whole, masculine: false);
        string trimmed = fracDigits.TrimEnd('0');
        if (trimmed.Length == 0)
            return wholeWords;
        // Read 1-2 fractional digits cleanly (if no leading zero, natural number; else digit-by-digit)
        string fracWords = trimmed.Length <= 2 && trimmed[0] != '0'
            ? SpellCardinal(int.Parse(trimmed, CultureInfo.InvariantCulture), masculine: false)
            : SpellDigits(fracDigits);
        return $"{wholeWords} נקודה {fracWords}";
    }

    private static string SpellThousandsPrefix(int k) => k switch
    {
        3 => "שלושת",
        4 => "ארבעת",
        5 => "חמשת",
        6 => "ששת",
        7 => "שבעת",
        8 => "שמונת",
        9 => "תשעת",
        10 => "עשרת",
        _ => SpellCardinal(k, masculine: true),
    };

    private static string JoinWithVav(string head, string tail, long rem)
    {
        // Standard Modern Hebrew adds "ו" before the final component when rem < 100 or rem % 100 == 0.
        if (rem < 100 || rem % 100 == 0)
        {
            if (!tail.Contains(' ') || rem is >= 11 and <= 19)
                return $"{head} ו{tail}";
        }
        return $"{head} {tail}";
    }
}
