using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// Pure-C# offset-mapped English number, currency, percentage, version, ordinal,
/// and unit normalizer for neural TTS frontends without an external G2P
/// (e.g. Phonon 31M).
///
/// <para>Returns the original string reference and <see cref="TextOffsetMap.Identity"/>
/// with zero allocations when no rule matches or when <paramref name="language"/> is
/// non-English (preventing English words from ever being injected into Hebrew or
/// other-language text).</para>
/// </summary>
public static partial class SpeechNumberNormalizer
{
    private readonly record struct SpanEdit(int Start, int Length, string Replacement);

    private const int RegexTimeoutMs = 1000;

    // 1. Currency: $12.50, $3.5M, €100, £1,200, ¥500, ₪45
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(-?)([$€£¥₪])(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?([KMBTkmbt])?(?![A-Za-z0-9])",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CurrencyRx();

    // 2. Version numbers: v2.1.3, V1.0, or multi-dot 1.22.1 (never inside identifiers like v2_auth)
    [GeneratedRegex(
        @"(?<![A-Za-z0-9_])(?:[vV](\d+(?:\.\d+)+)|(\d+\.\d+\.\d+(?:\.\d+)*))(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex VersionRx();

    // 3. Percentages: 50%, 3.5%, -12.25%
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(-?)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?%",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex PercentRx();

    // 4. Numbers with unambiguous units (ordered longest-first inside alternation)
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(-?)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?[ \t]*(dBFS|km/h|kHz|MHz|GHz|KiB|MiB|GiB|TiB|mAh|mph|fps|lbs|°C|°F|Hz|km|kg|mg|ml|cm|mm|ms|KB|MB|GB|TB|dB|kW|lb|oz|ft|px|°)(?![A-Za-z0-9])",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex UnitRx();

    // 5. Ordinals: 1st, 2nd, 3rd, 4th, 21st
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(\d+)(st|nd|rd|th)(?![A-Za-z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex OrdinalRx();

    // 6. Standalone numbers: -5, 1,234, 3.14, 42 (guarded against identifiers like x64, mp3, v2_auth)
    [GeneratedRegex(
        @"(?<![A-Za-z0-9_])(-?)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex NumberRx();

    private static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine",
        "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen",
        "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] Tens =
    [
        "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety",
    ];

    private static readonly Dictionary<string, (string Singular, string Plural)> Units = new(StringComparer.Ordinal)
    {
        ["km"] = ("kilometer", "kilometers"),
        ["kg"] = ("kilogram", "kilograms"),
        ["mg"] = ("milligram", "milligrams"),
        ["ml"] = ("milliliter", "milliliters"),
        ["cm"] = ("centimeter", "centimeters"),
        ["mm"] = ("millimeter", "millimeters"),
        ["Hz"] = ("hertz", "hertz"),
        ["kHz"] = ("kilohertz", "kilohertz"),
        ["MHz"] = ("megahertz", "megahertz"),
        ["GHz"] = ("gigahertz", "gigahertz"),
        ["ms"] = ("millisecond", "milliseconds"),
        ["KB"] = ("kilobyte", "kilobytes"),
        ["MB"] = ("megabyte", "megabytes"),
        ["GB"] = ("gigabyte", "gigabytes"),
        ["TB"] = ("terabyte", "terabytes"),
        ["KiB"] = ("kibibyte", "kibibytes"),
        ["MiB"] = ("mebibyte", "mebibytes"),
        ["GiB"] = ("gibibyte", "gibibytes"),
        ["TiB"] = ("tebibyte", "tebibytes"),
        ["mph"] = ("mile per hour", "miles per hour"),
        ["km/h"] = ("kilometer per hour", "kilometers per hour"),
        ["fps"] = ("frame per second", "frames per second"),
        ["°C"] = ("degree Celsius", "degrees Celsius"),
        ["°F"] = ("degree Fahrenheit", "degrees Fahrenheit"),
        ["°"] = ("degree", "degrees"),
        ["lb"] = ("pound", "pounds"),
        ["lbs"] = ("pound", "pounds"),
        ["oz"] = ("ounce", "ounces"),
        ["ft"] = ("foot", "feet"),
        ["px"] = ("pixel", "pixels"),
        ["dB"] = ("decibel", "decibels"),
        ["dBFS"] = ("decibel full scale", "decibels full scale"),
        ["kW"] = ("kilowatt", "kilowatts"),
        ["mAh"] = ("milliamp hour", "milliamp hours"),
    };

    /// <summary>
    /// Normalize currency, versions, percentages, units, ordinals, and numbers in
    /// <paramref name="text"/> into spoken English words while producing an exact
    /// <see cref="TextOffsetMap"/> back to <paramref name="text"/>.
    /// </summary>
    public static string Normalize(string text, out TextOffsetMap map, string? language = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            map = TextOffsetMap.Identity(0);
            return text ?? "";
        }

        // Only expand English words for English (or unspecified) text.
        if (!string.IsNullOrWhiteSpace(language)
            && !string.Equals(ScriptDetector.PrimarySubtag(language), "en", StringComparison.OrdinalIgnoreCase))
        {
            map = TextOffsetMap.Identity(text.Length);
            return text;
        }

        if (!ContainsAsciiDigit(text))
        {
            map = TextOffsetMap.Identity(text.Length);
            return text;
        }

        string current = text;
        TextOffsetMap combined = TextOffsetMap.Identity(text.Length);

        void ApplyPass(Regex regex, Func<Match, string?> format)
        {
            if (current.Length == 0) return;
            var (next, passMap) = ApplyRegexEdits(current, regex, format);
            if (!ReferenceEquals(next, current) || !passMap.IsIdentity)
            {
                current = next;
                combined = TextOffsetMap.Chain(passMap, combined);
            }
        }

        if (ContainsAny(current, '$', '€', '£', '¥', '₪'))
            ApplyPass(CurrencyRx(), FormatCurrency);

        if (current.Contains('.'))
            ApplyPass(VersionRx(), FormatVersion);

        if (current.Contains('%'))
            ApplyPass(PercentRx(), FormatPercent);

        ApplyPass(UnitRx(), FormatUnit);
        ApplyPass(OrdinalRx(), FormatOrdinal);
        ApplyPass(NumberRx(), FormatNumber);

        map = combined;
        return current;
    }

    private static string? FormatCurrency(Match m)
    {
        bool neg = m.Groups[1].Length > 0;
        char symbol = m.Groups[2].Value[0];
        string intRaw = m.Groups[3].Value.Replace(",", "", StringComparison.Ordinal);
        string fracRaw = m.Groups[4].Success ? m.Groups[4].Value : "";
        string mag = m.Groups[5].Success ? m.Groups[5].Value.ToUpperInvariant() : "";

        var (majorSing, majorPlur, minorSing, minorPlur) = symbol switch
        {
            '$' => ("dollar", "dollars", "cent", "cents"),
            '€' => ("euro", "euros", "cent", "cents"),
            '£' => ("pound", "pounds", "penny", "pence"),
            '¥' => ("yen", "yen", "", ""),
            '₪' => ("shekel", "shekels", "agora", "agorot"),
            _ => ("dollar", "dollars", "cent", "cents"),
        };

        string prefix = neg ? "minus " : "";

        if (mag.Length > 0)
        {
            string magWord = mag switch
            {
                "K" => "thousand",
                "M" => "million",
                "B" => "billion",
                "T" => "trillion",
                _ => "",
            };
            string numStr = fracRaw.Length > 0
                ? $"{SpeakIntegerString(intRaw)} point {SpeakDigits(fracRaw)}"
                : SpeakIntegerString(intRaw);
            return $"{prefix}{numStr} {magWord} {majorPlur}";
        }

        if (fracRaw.Length == 2 && minorSing.Length > 0
            && long.TryParse(intRaw, NumberStyles.None, CultureInfo.InvariantCulture, out long majorVal)
            && int.TryParse(fracRaw, NumberStyles.None, CultureInfo.InvariantCulture, out int minorVal))
        {
            if (majorVal == 0 && minorVal > 0)
                return $"{prefix}{SpeakCardinal(minorVal)} {(minorVal == 1 ? minorSing : minorPlur)}";

            string majorPart = $"{SpeakCardinal(majorVal)} {(majorVal == 1 ? majorSing : majorPlur)}";
            if (minorVal == 0)
                return $"{prefix}{majorPart}";

            return $"{prefix}{majorPart} and {SpeakCardinal(minorVal)} {(minorVal == 1 ? minorSing : minorPlur)}";
        }

        if (fracRaw.Length > 0)
            return $"{prefix}{SpeakIntegerString(intRaw)} point {SpeakDigits(fracRaw)} {majorPlur}";

        bool isOne = intRaw == "1";
        return $"{prefix}{SpeakIntegerString(intRaw)} {(isOne ? majorSing : majorPlur)}";
    }

    private static string? FormatVersion(Match m)
    {
        bool hasPrefix = m.Groups[1].Success;
        string body = hasPrefix ? m.Groups[1].Value : m.Groups[2].Value;
        string[] parts = body.Split('.');
        var sb = new StringBuilder();
        if (hasPrefix) sb.Append("version ");
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append(" point ");
            sb.Append(SpeakIntegerString(parts[i]));
        }
        return sb.ToString();
    }

    private static string? FormatPercent(Match m)
    {
        bool neg = m.Groups[1].Length > 0;
        string intRaw = m.Groups[2].Value.Replace(",", "", StringComparison.Ordinal);
        string fracRaw = m.Groups[3].Success ? m.Groups[3].Value : "";
        return $"{FormatDecimalCore(neg, intRaw, fracRaw)} percent";
    }

    private static string? FormatUnit(Match m)
    {
        bool neg = m.Groups[1].Length > 0;
        string intRaw = m.Groups[2].Value.Replace(",", "", StringComparison.Ordinal);
        string fracRaw = m.Groups[3].Success ? m.Groups[3].Value : "";
        string unitKey = m.Groups[4].Value;
        if (!Units.TryGetValue(unitKey, out var names)) return null;

        bool singular = fracRaw.Length == 0 && intRaw == "1";
        return $"{FormatDecimalCore(neg, intRaw, fracRaw)} {(singular ? names.Singular : names.Plural)}";
    }

    private static string? FormatOrdinal(Match m)
    {
        string digits = m.Groups[1].Value;
        string suffix = m.Groups[2].Value;
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long n)
            || n <= 0 || n > 999_999_999_999L)
        {
            return null;
        }

        long mod100 = n % 100;
        string expectedSuffix = mod100 is >= 11 and <= 13
            ? "th"
            : (n % 10) switch
            {
                1 => "st",
                2 => "nd",
                3 => "rd",
                _ => "th",
            };
        if (!string.Equals(suffix, expectedSuffix, StringComparison.OrdinalIgnoreCase))
            return null;

        return SpeakOrdinal(n);
    }

    private static string? FormatNumber(Match m)
    {
        bool neg = m.Groups[1].Length > 0;
        string intRaw = m.Groups[2].Value.Replace(",", "", StringComparison.Ordinal);
        string fracRaw = m.Groups[3].Success ? m.Groups[3].Value : "";
        return FormatDecimalCore(neg, intRaw, fracRaw);
    }

    private static string FormatDecimalCore(bool negative, string intRaw, string fracRaw)
    {
        string prefix = negative ? "minus " : "";
        if (fracRaw.Length > 0)
            return $"{prefix}{SpeakIntegerString(intRaw)} point {SpeakDigits(fracRaw)}";
        return $"{prefix}{SpeakIntegerString(intRaw)}";
    }

    private static string SpeakIntegerString(string digits)
    {
        // Preserve leading zeros (e.g. "007") or >12-digit IDs by reading digit-by-digit.
        if (digits.Length > 12 || (digits.Length > 1 && digits[0] == '0'))
            return SpeakDigits(digits);

        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long val)
            ? SpeakCardinal(val)
            : SpeakDigits(digits);
    }

    private static string SpeakDigits(string digits)
    {
        var sb = new StringBuilder(digits.Length * 6);
        for (int i = 0; i < digits.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            int d = digits[i] - '0';
            sb.Append((uint)d < 10 ? Ones[d] : digits[i].ToString());
        }
        return sb.ToString();
    }

    /// <summary>Convert any signed 64-bit integer to English cardinal words (safe for <see cref="long.MinValue"/>).</summary>
    public static string SpeakCardinal(long n)
    {
        if (n < 0)
        {
            // Avoid signed overflow on -long.MinValue by converting magnitude in ulong space.
            ulong mag = unchecked((ulong)(-(n + 1))) + 1UL;
            return "minus " + SpeakCardinalUnsigned(mag);
        }
        return SpeakCardinalUnsigned((ulong)n);
    }

    private static string SpeakCardinalUnsigned(ulong n)
    {
        if (n < 20) return Ones[n];
        if (n < 100)
        {
            ulong t = n / 10;
            ulong r = n % 10;
            return r == 0 ? Tens[t] : $"{Tens[t]}-{Ones[r]}";
        }
        if (n < 1000)
        {
            ulong h = n / 100;
            ulong r = n % 100;
            return r == 0 ? $"{Ones[h]} hundred" : $"{Ones[h]} hundred {SpeakCardinalUnsigned(r)}";
        }

        var parts = new List<string>();
        AppendScale(parts, ref n, 1_000_000_000_000_000_000UL, "quintillion");
        AppendScale(parts, ref n, 1_000_000_000_000_000UL, "quadrillion");
        AppendScale(parts, ref n, 1_000_000_000_000UL, "trillion");
        AppendScale(parts, ref n, 1_000_000_000UL, "billion");
        AppendScale(parts, ref n, 1_000_000UL, "million");
        AppendScale(parts, ref n, 1_000UL, "thousand");
        if (n > 0) parts.Add(SpeakCardinalUnsigned(n));
        return string.Join(' ', parts);

        static void AppendScale(List<string> list, ref ulong value, ulong unit, string name)
        {
            if (value >= unit)
            {
                list.Add($"{SpeakCardinalUnsigned(value / unit)} {name}");
                value %= unit;
            }
        }
    }

    /// <summary>Convert a positive integer to English ordinal words (e.g. 21 -> "twenty-first").</summary>
    public static string SpeakOrdinal(long n)
    {
        string cardinal = SpeakCardinal(n);
        int sep = cardinal.LastIndexOfAny([' ', '-']);
        string head = sep >= 0 ? cardinal[..(sep + 1)] : "";
        string tail = sep >= 0 ? cardinal[(sep + 1)..] : cardinal;

        string ordTail = tail switch
        {
            "one" => "first",
            "two" => "second",
            "three" => "third",
            "five" => "fifth",
            "eight" => "eighth",
            "nine" => "ninth",
            "twelve" => "twelfth",
            _ when tail.EndsWith('y') => tail[..^1] + "ieth",
            _ => tail + "th",
        };
        return head + ordTail;
    }

    private static (string Next, TextOffsetMap PassMap) ApplyRegexEdits(
        string input, Regex regex, Func<Match, string?> format)
    {
        List<SpanEdit>? edits = null;
        try
        {
            for (Match m = regex.Match(input); m.Success; m = m.NextMatch())
            {
                string? rep = format(m);
                if (rep is null || rep == m.Value) continue;
                edits ??= [];
                edits.Add(new SpanEdit(m.Index, m.Length, rep));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return (input, TextOffsetMap.Identity(input.Length));
        }

        if (edits is null || edits.Count == 0)
            return (input, TextOffsetMap.Identity(input.Length));

        var sb = new StringBuilder(input.Length + 32);
        var origins = new List<int>(input.Length + 32);
        int cursor = 0;

        foreach (var edit in edits)
        {
            if (edit.Start < cursor) continue;
            if (edit.Start > cursor)
            {
                sb.Append(input, cursor, edit.Start - cursor);
                for (int i = cursor; i < edit.Start; i++) origins.Add(i);
            }

            sb.Append(edit.Replacement);
            for (int k = 0; k < edit.Replacement.Length; k++) origins.Add(edit.Start);

            cursor = edit.Start + edit.Length;
        }

        if (cursor < input.Length)
        {
            sb.Append(input, cursor, input.Length - cursor);
            for (int i = cursor; i < input.Length; i++) origins.Add(i);
        }

        return (sb.ToString(), TextOffsetMap.FromOrigins(origins.ToArray(), input.Length));
    }

    private static bool ContainsAsciiDigit(string s)
    {
        foreach (char c in s)
            if (char.IsAsciiDigit(c)) return true;
        return false;
    }

    private static bool ContainsAny(string s, char a, char b, char c, char d, char e)
    {
        foreach (char ch in s)
            if (ch == a || ch == b || ch == c || ch == d || ch == e) return true;
        return false;
    }
}
