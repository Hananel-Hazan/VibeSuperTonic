using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// Shared pure-C# Hebrew number, date, time, currency, percentage, and phone
/// expansion tables and helpers used by both <see cref="HebrewTextNormalizer"/>
/// (unvocalized Modern Hebrew for RenikudPlus / BlueTTS) and
/// <see cref="Synthesis.Piper.PhonikudG2p"/> (vocalized Phonikud nikud forms for Piper).
/// </summary>
internal static class HebrewNumberExpander
{
    private static readonly SearchValues<char> AsciiDigitsSearch = SearchValues.Create("0123456789");

    public static bool HasAsciiDigit(ReadOnlySpan<char> span) =>
        span.ContainsAny(AsciiDigitsSearch);

    public static bool IsAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty) return false;
        foreach (char c in span)
        {
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    // ------------------------------------------------------------- Month tables

    private static readonly string[] UnvocalizedMonths =
    [
        "",
        "ינואר", "פברואר", "מרץ", "אפריל", "מאי", "יוני",
        "יולי", "אוגוסט", "ספטמבר", "אוקטובר", "נובמבר", "דצמבר",
    ];

    private static readonly string[] VocalizedMonths =
    [
        "",
        "יָ֫נוּאָר", "פֶ֫בְרוּאָר", "מֵ֫רְץ", "אֵפְרִיל", "מַאי", "י֫וּנִי",
        "י֫וּלִי", "א֫וֹגֻסְט", "סֶפְּטֶ֫מְבֶּר", "אוֹקְט֫וֹבֶּר", "נוֹבֶ֫מְבֶּר", "דֶּצֶ֫מְבֶּר",
    ];

    public static string GetMonthName(int month, bool vocalized = false) =>
        vocalized ? VocalizedMonths[month] : UnvocalizedMonths[month];

    // ------------------------------------------------------------- Shared unit/scale tables

    internal static readonly string[] FemUnits =
        ["אפס", "אחת", "שתיים", "שלוש", "ארבע", "חמש", "שש", "שבע", "שמונה", "תשע"];

    internal static readonly string[] MascUnits =
        ["אפס", "אחד", "שניים", "שלושה", "ארבעה", "חמישה", "שישה", "שבעה", "שמונה", "תשעה"];

    private static readonly string[] MasculineConstructUnits =
        ["", "אחד", "שני", "שלושת", "ארבעת", "חמשת", "ששת", "שבעת", "שמונת", "תשעת", "עשרת"];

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

    private static readonly string[] LargeScaleNames =
    [
        "מיליון", "מיליארד", "טריליון", "קוודריליון", "קווינטיליון",
        "סקסטיליון", "ספטיליון", "אוקטיליון", "נוניליון", "דסיליון",
        "אונדסיליון", "דואודסיליון", "טרדסיליון", "קווטואורדסיליון", "קווינדסיליון",
        "סקסדסיליון", "ספטנדסיליון", "אוקטודסיליון", "נובמדסיליון", "ויגינטיליון",
    ];

    private static readonly BigInteger MaxLargeHebrewNumber = BigInteger.Pow(10, 66);

    // ------------------------------------------------------------- Unvocalized Modern Hebrew (RenikudPlus)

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
                <= 10 => $"{MasculineConstructUnits[(int)k]} אלפים",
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

    public static string SpellOrdinal(int n, bool masculine = true)
    {
        if (n is >= 1 and <= 10)
            return masculine ? MascOrdinals[n] : FemOrdinals[n];
        return SpellCardinal(n, masculine);
    }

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

    public static string ExpandDateOrKeep(string original, string dayStr, string monthStr, string yearStr)
    {
        if (!int.TryParse(dayStr, NumberStyles.None, CultureInfo.InvariantCulture, out int day)
            || !int.TryParse(monthStr, NumberStyles.None, CultureInfo.InvariantCulture, out int month)
            || !int.TryParse(yearStr, NumberStyles.None, CultureInfo.InvariantCulture, out int year))
            return original;

        if (day is < 1 or > 31 || month is < 1 or > 12 || year is < 1000 or > 2999)
            return original;

        string dayWords = day == 1 ? "אחד" : SpellCardinal(day, masculine: true);
        string monthName = UnvocalizedMonths[month];
        string yearWords = SpellCardinal(year, masculine: false);
        return $"{dayWords} ב{monthName} {yearWords}";
    }

    public static string ExpandShortDateOrKeep(string original, string dayStr, string monthStr)
    {
        if (!int.TryParse(dayStr, NumberStyles.None, CultureInfo.InvariantCulture, out int day)
            || !int.TryParse(monthStr, NumberStyles.None, CultureInfo.InvariantCulture, out int month))
            return original;

        if (day is < 1 or > 31 || month is < 1 or > 12)
            return original;

        string dayWords = day == 1 ? "אחד" : SpellCardinal(day, masculine: true);
        return $"{dayWords} ב{UnvocalizedMonths[month]}";
    }

    public static string ExpandTime(int hour, int minute)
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

    public static string ExpandCurrency(string symbol, string intStr, string fracStr)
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

    public static string ExpandPercent(string intStr, string fracStr)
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

    public static string ExpandPhone(string phone)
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

    public static string SpellDecimal(BigInteger whole, string fracDigits)
    {
        string wholeWords = SpellCardinal(whole, masculine: false);
        string trimmed = fracDigits.TrimEnd('0');
        if (trimmed.Length == 0)
            return wholeWords;
        string fracWords = trimmed.Length <= 2 && trimmed[0] != '0'
            ? SpellCardinal(int.Parse(trimmed, CultureInfo.InvariantCulture), masculine: false)
            : SpellDigits(fracDigits);
        return $"{wholeWords} נקודה {fracWords}";
    }

    private static string JoinWithVav(string head, string tail, long rem)
    {
        if (rem < 100 || rem % 100 == 0)
        {
            if (!tail.Contains(' ') || rem is >= 11 and <= 19)
                return $"{head} ו{tail}";
        }
        return $"{head} {tail}";
    }

    // ------------------------------------------------------------- Vocalized Phonikud helpers

    public static bool TryParseDateParts(string word, char sep, bool yearFirst, out int year, out int month, out int day)
    {
        year = month = day = 0;
        int first = word.IndexOf(sep);
        if (first <= 0) return false;
        int second = word.IndexOf(sep, first + 1);
        if (second <= first + 1 || second >= word.Length - 1) return false;
        if (word.IndexOf(sep, second + 1) >= 0) return false;

        ReadOnlySpan<char> p0 = word.AsSpan(0, first);
        ReadOnlySpan<char> p1 = word.AsSpan(first + 1, second - first - 1);
        ReadOnlySpan<char> p2 = word.AsSpan(second + 1);

        if (!IsAsciiDigits(p0) || !IsAsciiDigits(p1) || !IsAsciiDigits(p2))
            return false;

        ReadOnlySpan<char> ySpan = yearFirst ? p0 : p2;
        ReadOnlySpan<char> mSpan = p1;
        ReadOnlySpan<char> dSpan = yearFirst ? p2 : p0;

        if (ySpan.Length is < 1 or > 4 || mSpan.Length is < 1 or > 2 || dSpan.Length is < 1 or > 2)
            return false;

        if (!int.TryParse(ySpan, NumberStyles.None, CultureInfo.InvariantCulture, out year)
            || !int.TryParse(mSpan, NumberStyles.None, CultureInfo.InvariantCulture, out month)
            || !int.TryParse(dSpan, NumberStyles.None, CultureInfo.InvariantCulture, out day))
            return false;

        if (year < 1 || year > 9999 || month < 1 || month > 12)
            return false;

        return day >= 1 && day <= DateTime.DaysInMonth(year, month);
    }

    private static readonly string[] VocalizedTimeHours =
    [
        "אֶפֶס", "אַחַת", "שְׁנַיִם", "שָׁלוֹשׁ", "אַ֫רְבַּע", "חָמֵשׁ",
        "שֵׁשׁ", "שֶׁ֫בַע", "שְׁמ֫וֹנֵה", "תֵּ֫שַׁע", "עֵ֫שֵׂר", "אַחַת עֶשְׂרֵה", "שְׁתֵּים עֶשְׂרֵה",
    ];

    private static readonly string[] VocalizedTimeTens =
        ["", "עֵשֵׂר", "עֶשְׂרִים", "שְׁלוֹשִׁים", "אַרְבָּעִים", "חֲמִשִּׁים"];

    private static readonly string[] VocalizedTimeTenToTwenty =
    [
        "עֵ֫שֵׂר", "אַחַת עֶשְׂרֵה", "שְׁתֵּים עֶשְׂרֵה", "שְׁלוֹשׁ עֶשְׂרֵה", "אַרְבַּע עֶשְׂרֵה",
        "חֲמֵשׁ עֶשְׂרֵה", "שֵׁשׁ עֶשְׂרֵה", "שְׁבַע עֶשְׂרֵה", "שְׁמוֹנֶה עֶשְׂרֵה", "תְּשַׁע עֶשְׂרֵה",
    ];

    public static string ConvertVocalizedTimeToWord(int h, int m)
    {
        if (h == 0) h = 12;
        else if (h > 12) h -= 12;

        string hourWord = VocalizedTimeHours[h];

        if (m == 0)
            return hourWord;

        if (m >= 1 && m <= 9)
        {
            string minuteWord = m == 2 ? "שְׁתֵּי" : VocalizedTimeHours[m];
            return $"{hourWord} וֵ{minuteWord} דַּקּוֹת";
        }

        if (m >= 10 && m <= 19)
            return $"{hourWord} וֵ{VocalizedTimeTenToTwenty[m - 10]} דַּקּוֹת";

        string tensPart = $"וֵ{VocalizedTimeTens[m / 10]}";
        string unitsPart = m % 10 != 0 ? $"וֵ{VocalizedTimeHours[m % 10]}" : "";
        return $"{hourWord} {tensPart} {unitsPart} דַּקּוֹת".Trim();
    }

    private static readonly Dictionary<string, string> VocalizedNumberNames = new(StringComparer.Ordinal)
    {
        // ZERO
        ["אפס"] = "אֶ֫פֶס",
        // ONES
        ["אחת"] = "אַחַת", ["אחד"] = "אֶחָד", ["ראשונה"] = "רִאשׁוֹנָה", ["ראשון"] = "רִאשׁוֹן",
        ["ראשונות"] = "רִאשׁוֹנוֹת", ["ראשונים"] = "רִאשׁוֹנִים",
        ["שתיים"] = "שְׁתַּ֫יִם", ["שניים"] = "שְׁנַ֫יִם", ["שתי"] = "שְׁתֵּי", ["שני"] = "שְׁנֵי",
        ["שנייה"] = "שְׁנִיָּה", ["שניות"] = "שְׁנִיּוֹת",
        ["שלוש"] = "שָׁלוֹשׁ", ["שלושה"] = "שְׁלוֹשָׁה", ["שלושת"] = "שְׁל֫וֹשֶׁת",
        ["שלישית"] = "שְׁלִישִׁית", ["שלישי"] = "שְׁלִישִׁי", ["שלישיות"] = "שְׁלִישִׁיּוֹת", ["שלישיים"] = "שְׁלִישִׁיִּים",
        ["ארבע"] = "אַ֫רְבַּע", ["ארבעה"] = "אַרְבַּעָה", ["ארבעת"] = "אַרְבַּ֫עַת",
        ["רביעית"] = "רֵבִיעִית", ["רביעי"] = "רֵבִיעִי", ["רביעיות"] = "רֵבִיעִיוֹת", ["רביעיים"] = "רֵבִיעִיִּים",
        ["חמש"] = "חָמֵשׁ", ["חמישה"] = "חֲמִשָּׁה", ["חמשת"] = "חֲמֵ֫שֶׁת",
        ["חמישית"] = "חֲמִישִּׁית", ["חמישי"] = "חֲמִישִּׁי", ["חמישיות"] = "חֲמִישִּׁיוֹת", ["חמישיים"] = "חֲמִישִּׁיִּים",
        ["שש"] = "שֵׁשׁ", ["שישה"] = "שִׁשָּׁה", ["ששת"] = "שֵׁ֫שֶׁת",
        ["שישית"] = "שִׁשִּׁית", ["שישי"] = "שִׁשִּׁי", ["שישיות"] = "שִׁשִּׁיוֹת", ["שישיים"] = "שִׁשִּׁיִּים",
        ["שבע"] = "שֶׁ֫בַע", ["שבעה"] = "שִׁבְעָה", ["שבעת"] = "שִׁבְעַת",
        ["שביעית"] = "שְׁבִיעִית", ["שביעי"] = "שְׁבִיעִי", ["שביעיות"] = "שְׁבִיעִיוֹת", ["שביעיים"] = "שְׁבִיעִיִּים",
        ["שמונה"] = "שְׁמ֫וֹנֶה", ["שמונת"] = "שְׁמוֹנַת",
        ["שמינית"] = "שְׁמִינִית", ["שמיני"] = "שְׁמִינִי", ["שמיניות"] = "שְׁמִינִיוֹת", ["שמיניים"] = "שְׁמִינִיִּים",
        ["תשע"] = "תֵּשַׁע", ["תשעה"] = "תִּשְׁעָה", ["תשעת"] = "תִּשְׁעַת",
        ["תשיעית"] = "תְּשִׁיעִית", ["תשיעי"] = "תְּשִׁיעִי", ["תשיעיות"] = "תְּשִׁיעִיּוֹת", ["תשיעיים"] = "תְּשִׁיעִיִּים",
        // TENS
        ["עשר"] = "עֶ֫שֶׂר", ["עשרה"] = "עֶשְׂרֵה", ["עשרת"] = "עֲשֶׂ֫רֶת",
        ["עשירית"] = "עֲשִׂירִית", ["עשירי"] = "עֲשִׂירִי", ["עשיריות"] = "עֲשִׂירִיּוֹת", ["עשיריים"] = "עֲשִׂירִיִּים",
        ["שתים עשרה"] = "שְׁתֵּ֫ים עֶשְׂרֵה", ["שנים עשר"] = "שְׁנֵים עָשָׂר",
        // TWENTIES
        ["עשרים"] = "עֶשְׂרִ֫ים", ["שלושים"] = "שְׁלוֹשִׁים", ["ארבעים"] = "אַרְבָּעִים",
        ["חמישים"] = "חֲמִשִּׁים", ["שישים"] = "שִׁשִּׁים", ["שבעים"] = "שִׁבְעִים",
        ["שמונים"] = "שְׁמוֹנִים", ["תשעים"] = "תִּשְׁעִים",
        // HUNDREDS
        ["מאה"] = "מֵ֫אָה", ["מאת"] = "מֵאַת", ["מאתיים"] = "מָאתַ֫יִם", ["מאות"] = "מֵאוֹת",
        // THOUSANDS
        ["אלף"] = "אֶ֫לֶף", ["אלפיים"] = "אַלְפַּ֫יִם", ["אלפים"] = "אֲלָפִים", ["אלפי"] = "אַלְפִּי",
        // LARGE
        ["מיליון"] = "מִילְיוֹן", ["מיליוני"] = "מִילְיוֹנִי",
        ["מיליארד"] = "מִילְיַארְד", ["מיליארדי"] = "מִילְיַ֫ארְדִּי",
        ["טריליון"] = "טְרִילְיוֹן", ["טריליוני"] = "טְרִילְיוֹנִי",
        ["קוודריליון"] = "קוֹוַדְרִילְיוֹן", ["קוודריליוני"] = "קוֹוַדְרִילְיוֹנִי",
        ["קווינטיליון"] = "קוִוִּנְטִילְיוֹן", ["קווינטיליוני"] = "קוִוִּנְטִילְיוֹנִי",
        ["סקסטיליון"] = "סְקֶסְטִילְיוֹן", ["סקסטיליוני"] = "סְקֶסְטִילְיוֹנִי",
        ["ספטיליון"] = "סְפֶּטִילְיוֹן", ["ספטיליוני"] = "סְפֶּטִילְיוֹנִי",
        ["אוקטיליון"] = "אוֹקְטִילְיוֹן", ["אוקטיליוני"] = "אוֹקְטִילְיוֹנִי",
        ["נוניליון"] = "נוּנִילְיוֹן", ["נוניליוני"] = "נוּנִילְיוֹנִי",
        ["דסיליון"] = "דֶּסִילְיוֹן", ["דסיליוני"] = "דֶּסִילְיוֹנִי",
        ["אונדסיליון"] = "אוּנְדְסִילְיוֹן", ["אונדסיליוני"] = "אוּנְדְסִילְיוֹנִי",
        ["דואודסיליון"] = "דוּאודְסִילְיוֹן", ["דואודסיליוני"] = "דוּאודְסִילְיוֹנִי",
        ["טרדסיליון"] = "טֶרְדְסִילְיוֹן", ["טרדסיליוני"] = "טֶרְדְסִילְיוֹנִי",
        ["קווטואורדסיליון"] = "קוּוטְוָאורְדְסִילְיוֹן", ["קווטואורדסיליוני"] = "קוּוטְוָאורְדְסִילְיוֹנִי",
        ["קווינדסיליון"] = "קוִוִּנְדְסִילְיוֹן", ["קווינדסיליוני"] = "קוִוִּנְדְסִילְיוֹנִי",
        ["סקסדסיליון"] = "סֶקְסְדְסִילְיוֹן", ["סקסדסיליוני"] = "סֶקְסְדְסִילְיוֹנִי",
        ["ספטנדסיליון"] = "סְפֶּטַנְדְסִילְיוֹן", ["ספטנדסיליוני"] = "סְפֶּטַנְדְסִילְיוֹנִי",
        ["אוקטודסיליון"] = "אוֹקְטוֹדְסִילְיוֹן", ["אוקטודסיליוני"] = "אוֹקְטוֹדְסִילְיוֹנִי",
        ["נובמדסיליון"] = "נוֹבְמַדְסִילְיוֹן", ["נובמדסיליוני"] = "נוֹבְמַדְסִילְיוֹנִי",
        ["ויגינטיליון"] = "וִיגִּינְטִילְיוֹן", ["ויגינטיליוני"] = "וִיגִּינְטִילְיוֹנִי",
        // LETTERS
        ["ו"] = "וֵ", ["ה"] = "הַ",
        // CURRENCY
        ["שקל"] = "שֵׁ֫קֶל", ["שקלים"] = "שְׁקָלִים", ["אגורה"] = "אֲגוֹרָה", ["אגורות"] = "אֲגוֹרוֹת",
        ["אירו"] = "אֵ֫ירוֹ", ["סנט"] = "סֵנְט", ["סנטים"] = "סֵ֫נְטִים",
        ["דולר"] = "ד֫וֹלָר", ["דולרים"] = "דוֹלָ֫רִים",
        // POINTS
        ["מינוס"] = "מִ֫ינּוּס", ["נקודה"] = "נְֽקֻדָּה",
    };

    public static string SpellVocalizedNumberWithDiacritics(string raw)
    {
        string words = SpellLargeHebrewNumber(raw);
        return AddNumberDiacritics(words);
    }

    public static string AddNumberDiacritics(string words)
    {
        string[] parts = words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string w = parts[i];
            if (VocalizedNumberNames.TryGetValue(w, out string? direct))
            {
                parts[i] = direct;
            }
            else if (w.Length > 1
                     && VocalizedNumberNames.TryGetValue(w[1..], out string? tail)
                     && VocalizedNumberNames.TryGetValue(w[..1], out string? head))
            {
                parts[i] = head + tail;
            }
        }
        return string.Join(' ', parts);
    }

    public static string SpellLargeHebrewNumber(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Contains(','))
            throw new FormatException($"Invalid Hebrew numeric literal: {raw}");

        bool negative = raw.StartsWith('-');
        ReadOnlySpan<char> body = negative ? raw.AsSpan(1) : raw.AsSpan();

        int dot = body.IndexOf('.');
        if (dot >= 0)
        {
            ReadOnlySpan<char> wholeSpan = body[..dot];
            ReadOnlySpan<char> fracSpan = body[(dot + 1)..];
            if (!IsAsciiDigits(wholeSpan) || !IsAsciiDigits(fracSpan))
                throw new FormatException($"Invalid decimal literal: {raw}");

            BigInteger whole = BigInteger.Parse(wholeSpan, CultureInfo.InvariantCulture);
            if (whole >= MaxLargeHebrewNumber)
                throw new OverflowException($"Number out of range: {raw}");

            ReadOnlySpan<char> trimmedFrac = fracSpan.TrimEnd('0');
            if (trimmedFrac.IsEmpty)
            {
                string intSpelled = SpellLargeHebrewInteger(whole);
                return negative && whole > 0 ? "מינוס " + intSpelled : intSpelled;
            }

            var sb = new StringBuilder(64);
            if (negative) sb.Append("מינוס ");
            sb.Append(SpellLargeHebrewInteger(whole));
            sb.Append(" נקודה");
            foreach (char d in trimmedFrac)
            {
                sb.Append(' ');
                sb.Append(FemUnits[d - '0']);
            }
            return sb.ToString();
        }

        if (!IsAsciiDigits(body))
            throw new FormatException($"Invalid integer literal: {raw}");

        BigInteger value = BigInteger.Parse(body, CultureInfo.InvariantCulture);
        if (value >= MaxLargeHebrewNumber)
            throw new OverflowException($"Number out of range: {raw}");

        string spelled = SpellLargeHebrewInteger(value);
        return negative && value > 0 ? "מינוס " + spelled : spelled;
    }

    private static string SpellLargeHebrewInteger(BigInteger value)
    {
        if (value.IsZero) return "אפס";

        string digits = value.ToString(CultureInfo.InvariantCulture);
        int groupCount = (digits.Length + 2) / 3;
        var tokens = new List<string>(groupCount * 3);
        var triadTokens = new List<string>(4);
        int nonZeroTriads = 0;
        bool lastTriadHadConjunction = false;

        int pos = 0;
        int firstLen = digits.Length % 3;
        if (firstLen == 0) firstLen = 3;

        for (int g = 0; g < groupCount; g++)
        {
            int len = g == 0 ? firstLen : 3;
            int triad = int.Parse(digits.AsSpan(pos, len), CultureInfo.InvariantCulture);
            pos += len;
            if (triad == 0) continue;

            triadTokens.Clear();
            int scaleIndex = groupCount - 1 - g;
            AppendTriad(triadTokens, triad, scaleIndex);

            bool triadHasConjunction = triadTokens.Count > 1;
            if (triadHasConjunction)
                triadTokens[^1] = "ו" + triadTokens[^1];

            tokens.AddRange(triadTokens);
            nonZeroTriads++;
            lastTriadHadConjunction = triadHasConjunction;
        }

        if (nonZeroTriads > 1 && !lastTriadHadConjunction && tokens.Count > 1)
            tokens[^1] = "ו" + tokens[^1];

        return string.Join(' ', tokens);
    }

    private static void AppendTriad(List<string> tokens, int triad, int scaleIndex)
    {
        if (scaleIndex == 0)
        {
            AppendUnderThousand(tokens, triad, masculine: false);
            return;
        }

        if (scaleIndex == 1)
        {
            if (triad == 1)
                tokens.Add("אלף");
            else if (triad == 2)
                tokens.Add("אלפיים");
            else if (triad <= 10)
                tokens.Add(MasculineConstructUnits[triad] + " אלפים");
            else
            {
                AppendUnderThousand(tokens, triad, masculine: true);
                tokens[^1] += " אלף";
            }
            return;
        }

        string scale = LargeScaleNames[scaleIndex - 2];
        if (triad == 1)
            tokens.Add(scale);
        else if (triad == 2)
            tokens.Add("שני " + scale);
        else if (triad <= 9)
            tokens.Add(MascUnits[triad] + " " + scale);
        else if (triad == 10)
            tokens.Add("עשרה " + scale);
        else
        {
            AppendUnderThousand(tokens, triad, masculine: true);
            tokens[^1] += " " + scale;
        }
    }

    private static void AppendUnderThousand(List<string> tokens, int n, bool masculine)
    {
        int hundreds = n / 100;
        int rem = n % 100;

        if (hundreds == 1)
            tokens.Add("מאה");
        else if (hundreds == 2)
            tokens.Add("מאתיים");
        else if (hundreds >= 3)
            tokens.Add(FemUnits[hundreds] + " מאות");

        if (rem == 0) return;

        string[] units = masculine ? MascUnits : FemUnits;
        if (rem <= 9)
        {
            tokens.Add(units[rem]);
        }
        else if (rem == 10)
        {
            tokens.Add(masculine ? "עשרה" : "עשר");
        }
        else if (rem == 12)
        {
            tokens.Add(masculine ? "שנים עשר" : "שתים עשרה");
        }
        else if (rem < 20)
        {
            tokens.Add(units[rem - 10] + (masculine ? " עשר" : " עשרה"));
        }
        else
        {
            int tens = rem / 10;
            int ones = rem % 10;
            tokens.Add(Tens[tens]);
            if (ones > 0)
                tokens.Add(units[ones]);
        }
    }
}
