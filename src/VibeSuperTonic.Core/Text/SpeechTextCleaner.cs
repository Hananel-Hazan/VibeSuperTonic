using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Settings;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// Smart, deterministic speech text cleaner that strips or summarizes noisy
/// formatting (fenced code blocks, Markdown, URLs, emails, dividers, hashes,
/// deep file paths, emojis, PDF ligatures, and opt-in timestamps/citations/
/// code identifiers) while maintaining an exact <see cref="TextOffsetMap"/>
/// back to the source string so Reader and SAPI highlights stay aligned.
///
/// <para><b>Zero dependencies and identity fast path.</b> Plain prose that no
/// enabled rule touches returns the original string reference and
/// <see cref="TextOffsetMap.Identity"/> with zero per-character map allocation.</para>
/// </summary>
public static partial class SpeechTextCleaner
{
    private readonly record struct SpanEdit(
        int Start,
        int Length,
        string Replacement,
        int[]? InnerOrigins = null,
        int LinearOriginStart = -1);

    private const int RegexTimeoutMs = 1000;

    // 1. Fenced code blocks: ```lang\n...\n``` or ~~~lang\n...\n~~~
    [GeneratedRegex(
        @"(?m)^[ \t]*(```|~~~)[ \t]*([A-Za-z0-9_+#.-]*)[ \t]*\r?\n[\s\S]*?^[ \t]*\1[ \t]*\r?$",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex FencedCodeRx();

    // 2a. Quoted email thread separator + trailing quoted block
    [GeneratedRegex(
        @"(?im)^[ \t]*-{2,}[ \t]*Original Message[ \t]*-{2,}[\s\S]*$",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex EmailReplyHeaderRx();

    [GeneratedRegex(
        @"(?im)^[ \t]*On [^\r\n]{4,120} wrote:[ \t]*(?:\r?\n[ \t]*>[^\r\n]*)*",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex EmailOnWroteRx();

    [GeneratedRegex(
        @"(?m)(?:^[ \t]*>[^\r\n]*(?:\r?\n|$))+",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex QuotedLinesRx();

    // 2b. ISO timestamps & bracketed chat timestamps
    [GeneratedRegex(
        @"(?:\[\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}(?::\d{2})?(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\]|\[\d{1,2}:\d{2}(?::\d{2})?(?:[ \t]*[AP]M)?\]|\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2})?(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\b|\b\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\b)",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TimestampRx();

    // 3a. Markdown links: [label](url) (allowing one level of balanced parens in url)
    [GeneratedRegex(
        @"!?\[([^\[\]\r\n]+)\]\(((?:[^()\s]|\([^()\s]*\))+)\)",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MarkdownLinkRx();

    // 3b. Inline code `code`
    [GeneratedRegex(
        @"`([^`\r\n]+)`",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex InlineCodeRx();

    // 3c. Bold **text** or __text__, strikethrough ~~text~~, italic *text* or _text_
    // Math guard: never match `*` surrounded by spaces (`2 * 3 * 4`); never match `_` inside snake_case.
    [GeneratedRegex(
        @"\*\*(?=\S)([^\r\n]+?)(?<=\S)\*\*|(?<!\w)__(?=\S)([^\r\n]+?)(?<=\S)__(?!\w)|~~(?=\S)([^\r\n]+?)(?<=\S)~~|(?<!\*)\*(?=\S)([^*\r\n]+?)(?<=\S)\*(?!\*)|(?<!\w)_(?=\S)([^_\r\n]+?)(?<=\S)_(?!\w)",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MarkdownInlineRx();

    // 3d. Line-start Markdown headings (### ) and blockquotes (> )
    [GeneratedRegex(
        @"(?m)^[ \t]*(?:#{1,6}[ \t]+|(?:>[ \t]?)+)",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MarkdownLinePrefixRx();

    // 4. URLs: http(s)://, ftp://, mailto:, bare www.<host>
    [GeneratedRegex(
        @"(?i)\b(?:(?:https?|ftp)://[^\s<>""'`]+|mailto:[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,12}\b|www\.[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+(?:[/#?][^\s<>""'`]*)?)",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex UrlRx();

    // 5. Email addresses (conservative TLD so @handles stay untouched)
    [GeneratedRegex(
        @"(?<![\w.+-])([A-Za-z0-9._%+-]+)@([A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,12})\b",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex EmailRx();

    // 6a. Markdown table separator line |---|---|
    [GeneratedRegex(
        @"(?m)^[ \t]*\|?(?:[ \t]*:?-{2,}:?[ \t]*\|)+[ \t]*:?-{2,}:?[ \t]*\|?[ \t]*$",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TableBorderRx();

    // 6b. 4+ repeated symbol runs (never touching --, ---, or ...)
    [GeneratedRegex(
        @"([=\-*_~#])\1{3,}",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex DividerRunRx();

    // 7a. UUID (8-4-4-4-12 hex)
    [GeneratedRegex(
        @"(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex UuidRx();

    // 7b. >=16-char pure hex hash OR >=24-char opaque token (filtered further in code)
    [GeneratedRegex(
        @"\b(?:[0-9a-fA-F]{16,}|[A-Za-z0-9_-]{24,})\b",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HashOrTokenRx();

    // 7c. Deep Unix (>=3 segments) or Windows drive path (>=2 backslashes).
    // Negative lookbehind includes '/' so it never matches inside `https://host/a/b` when Urls == "literal".
    [GeneratedRegex(
        @"(?:(?<![A-Za-z0-9_:/])/(?:[A-Za-z0-9._-]+/){2,}[A-Za-z0-9._-]+|(?<![A-Za-z0-9_:/])(?:[A-Za-z0-9._-]+/){3,}[A-Za-z0-9._-]+|\b[A-Za-z]:\\(?:[^\\\s:*?""<>|]+\\){2,}[^\\\s:*?""<>|]+)",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex DeepPathRx();

    // 8. Wikipedia / academic citations
    [GeneratedRegex(
        @"(?:\[\s*(?:\d+(?:\s*[-–,]\s*\d+)*|citation needed|note\s+\d+)\s*\]|\(\s*[A-Z][A-Za-z'-]+(?:\s+(?:et\s+al\.|&\s*[A-Z][A-Za-z'-]+))?,\s*\d{4}[a-z]?(?:\s*;\s*[A-Z][A-Za-z'-]+(?:\s+(?:et\s+al\.|&\s*[A-Z][A-Za-z'-]+))?,\s*\d{4}[a-z]?)*\s*\))",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CitationRx();

    // 10. Code identifiers (snake_case, camelCase, PascalCase incl. acronyms like HTMLParser)
    [GeneratedRegex(
        @"\b[A-Za-z][A-Za-z0-9_]*\b",
        RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex IdentifierTokenRx();

    private sealed record LocalizedLabels(
        string CodeBlock,
        string Url,
        string Email,
        string Uuid,
        string Hash,
        string LinkToFormat,
        string EmailAtFormat);

    private static readonly LocalizedLabels EnglishLabels = new(
        CodeBlock: "code block",
        Url: "URL link",
        Email: "email address",
        Uuid: "ID",
        Hash: "hash",
        LinkToFormat: "link to {0}",
        EmailAtFormat: "email at {0}");

    private static readonly Dictionary<string, LocalizedLabels> LabelsByLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = EnglishLabels,
        ["he"] = new("קטע קוד", "קישור", "כתובת אימייל", "מזהה", "גיבוב", "קישור אל {0}", "אימייל ב {0}"),
        ["iw"] = new("קטע קוד", "קישור", "כתובת אימייל", "מזהה", "גיבוב", "קישור אל {0}", "אימייל ב {0}"),
        ["yi"] = new("קאָד בלאָק", "לינק", "אימעיל אַדרעס", "אידענטיפֿיקאַטאָר", "העש", "לינק צו {0}", "אימעיל אויף {0}"),
        ["es"] = new("bloque de código", "enlace web", "correo electrónico", "ID", "hash", "enlace a {0}", "correo en {0}"),
        ["fr"] = new("bloc de code", "lien web", "adresse e-mail", "identifiant", "empreinte", "lien vers {0}", "e-mail sur {0}"),
        ["de"] = new("Codeblock", "Weblink", "E-Mail-Adresse", "Kennung", "Hash", "Link zu {0}", "E-Mail bei {0}"),
        ["it"] = new("blocco di codice", "collegamento web", "indirizzo email", "ID", "hash", "collegamento a {0}", "email su {0}"),
        ["pt"] = new("bloco de código", "link da web", "endereço de e-mail", "ID", "hash", "link para {0}", "e-mail em {0}"),
        ["ru"] = new("блок кода", "ссылка", "электронная почта", "идентификатор", "хеш", "ссылка на {0}", "почта на {0}"),
        ["ar"] = new("مقطع برمجي", "رابط", "عنوان بريد إلكتروني", "معرف", "تجزئة", "رابط إلى {0}", "بريد في {0}"),
        ["hi"] = new("कोड ब्लॉक", "वेब लिंक", "ईमेल पता", "आईडी", "हैश", "{0} का लिंक", "{0} पर ईमेल"),
        ["zh"] = new("代码块", "网页链接", "电子邮箱", "编号", "哈希值", "指向 {0} 的链接", "{0} 的邮箱"),
        ["ja"] = new("コードブロック", "リンク", "メールアドレス", "ID", "ハッシュ", "{0} へのリンク", "{0} のメール"),
    };

    private static LocalizedLabels LabelsFor(string? language)
    {
        string primary = ScriptDetector.PrimarySubtag(language);
        return primary.Length > 0 && LabelsByLanguage.TryGetValue(primary, out var labels)
            ? labels
            : EnglishLabels;
    }

    /// <summary>
    /// Resolve a spoken replacement label: use the user's explicit custom label
    /// when it differs from the default English placeholder, otherwise pick the
    /// localized default for <paramref name="language"/>.
    /// </summary>
    private static string ResolveLabel(string? configured, string englishDefault, string localizedDefault)
    {
        if (string.IsNullOrWhiteSpace(configured)) return localizedDefault;
        string trimmed = configured.Trim();
        return string.Equals(trimmed, englishDefault, StringComparison.Ordinal)
            ? localizedDefault
            : trimmed;
    }

    /// <summary>
    /// Clean <paramref name="text"/> according to <paramref name="options"/> and
    /// produce an exact <see cref="TextOffsetMap"/> mapping cleaned indices back
    /// to <paramref name="text"/>.
    /// </summary>
    public static string Clean(string text, TextCleanupOptions? options, out TextOffsetMap map) =>
        Clean(text, options, out map, language: null);

    /// <summary>
    /// Clean <paramref name="text"/> according to <paramref name="options"/> and
    /// <paramref name="language"/> (localizing default spoken labels for URLs,
    /// emails, code blocks, UUIDs, and hashes) while maintaining an exact
    /// <see cref="TextOffsetMap"/> back to <paramref name="text"/>.
    /// </summary>
    public static string Clean(string text, TextCleanupOptions? options, out TextOffsetMap map, string? language)
    {
        if (string.IsNullOrEmpty(text) || options is null || !options.Enabled)
        {
            map = TextOffsetMap.Identity(text?.Length ?? 0);
            return text ?? "";
        }

        var labels = LabelsFor(language);
        string current = text;
        TextOffsetMap combined = TextOffsetMap.Identity(text.Length);

        void ApplyPass(Func<string, (string Next, TextOffsetMap PassMap)> pass)
        {
            if (current.Length == 0) return;
            var (next, passMap) = pass(current);
            if (!ReferenceEquals(next, current) || !passMap.IsIdentity)
            {
                current = next;
                combined = TextOffsetMap.Chain(passMap, combined);
            }
        }

        // 1. Fenced code blocks (require a matching closing fence before running regex)
        string codeMode = NormalizeMode(options.CodeBlocks, "label");
        if (codeMode != "literal" && HasPairedFence(current))
        {
            string label = ResolveLabel(options.CodeBlockLabel, EnglishLabels.CodeBlock, labels.CodeBlock);
            ApplyPass(s => ApplyRegexEdits(s, FencedCodeRx(), m =>
            {
                if (codeMode == "skip") return new SpanEdit(m.Index, m.Length, "");
                string lang = m.Groups[2].Value.Trim();
                string rep = lang.Length > 0 ? $"{lang} {label}" : label;
                return new SpanEdit(m.Index, m.Length, rep);
            }));
        }

        // 2. Chat/log timestamps & quoted email threads (opt-in)
        if (options.TimestampsAndQuotes)
        {
            if (current.Contains("Original Message", StringComparison.OrdinalIgnoreCase))
                ApplyPass(s => ApplyRegexEdits(s, EmailReplyHeaderRx(), m => new SpanEdit(m.Index, m.Length, "")));
            if (current.Contains("wrote:", StringComparison.OrdinalIgnoreCase))
                ApplyPass(s => ApplyRegexEdits(s, EmailOnWroteRx(), m => new SpanEdit(m.Index, m.Length, "")));
            if (current.Contains('>'))
                ApplyPass(s => ApplyRegexEdits(s, QuotedLinesRx(), m => new SpanEdit(m.Index, m.Length, "")));
            if (current.Contains(':'))
                ApplyPass(s => ApplyRegexEdits(s, TimestampRx(), m => new SpanEdit(m.Index, m.Length, "")));
        }

        // 3. Inline Markdown (links first, BEFORE URL rule)
        if (options.Markdown)
        {
            if (current.Contains("](", StringComparison.Ordinal))
            {
                ApplyPass(s => ApplyRegexEdits(s, MarkdownLinkRx(), m =>
                {
                    var labelGroup = m.Groups[1];
                    return new SpanEdit(m.Index, m.Length, labelGroup.Value, LinearOriginStart: labelGroup.Index);
                }));
            }
            if (current.Contains('`'))
            {
                ApplyPass(s => ApplyRegexEdits(s, InlineCodeRx(), m =>
                {
                    var g = m.Groups[1];
                    return new SpanEdit(m.Index, m.Length, g.Value, LinearOriginStart: g.Index);
                }));
            }
            if (current.Contains('*') || current.Contains('_') || current.Contains('~'))
            {
                ApplyPass(s => ApplyRegexEdits(s, MarkdownInlineRx(), m =>
                {
                    Group g = m.Groups[1].Success ? m.Groups[1]
                            : m.Groups[2].Success ? m.Groups[2]
                            : m.Groups[3].Success ? m.Groups[3]
                            : m.Groups[4].Success ? m.Groups[4]
                            : m.Groups[5];
                    return new SpanEdit(m.Index, m.Length, g.Value, LinearOriginStart: g.Index);
                }));
            }
            if (current.Contains('#') || current.Contains('>'))
            {
                ApplyPass(s => ApplyRegexEdits(s, MarkdownLinePrefixRx(), m => new SpanEdit(m.Index, m.Length, "")));
            }
        }

        // 4. URLs (BEFORE Email rule so mailto: is handled cleanly)
        string urlMode = NormalizeMode(options.Urls, "label");
        if (urlMode != "literal" && MightContainUrl(current))
        {
            string urlLabel = ResolveLabel(options.UrlLabel, EnglishLabels.Url, labels.Url);
            ApplyPass(s => CleanUrls(s, urlMode, urlLabel, labels));
        }

        // 5. Email addresses
        string emailMode = NormalizeMode(options.Emails, "label");
        if (emailMode != "literal" && current.Contains('@'))
        {
            string emailLabel = ResolveLabel(options.EmailLabel, EnglishLabels.Email, labels.Email);
            ApplyPass(s => ApplyRegexEdits(s, EmailRx(), m =>
            {
                string rep = emailMode switch
                {
                    "skip" => "",
                    "domain" => string.Format(CultureInfo.InvariantCulture, labels.EmailAtFormat, m.Groups[2].Value),
                    _ => emailLabel,
                };
                return new SpanEdit(m.Index, m.Length, rep);
            }));
        }

        // 6. Decorative dividers & Markdown table borders
        if (options.Dividers && MightContainDivider(current))
        {
            if (current.Contains('|') && current.Contains("--", StringComparison.Ordinal))
                ApplyPass(s => ApplyRegexEdits(s, TableBorderRx(), m => new SpanEdit(m.Index, m.Length, "")));
            ApplyPass(s => ApplyRegexEdits(s, DividerRunRx(), m => new SpanEdit(m.Index, m.Length, "")));
        }

        // 7. Long hashes, UUIDs, opaque tokens & deep file paths
        string hashMode = NormalizeMode(options.HashesAndPaths, "short");
        if (hashMode != "literal")
        {
            string uuidLabel = ResolveLabel(options.UuidLabel, EnglishLabels.Uuid, labels.Uuid);
            string hashLabel = ResolveLabel(options.HashLabel, EnglishLabels.Hash, labels.Hash);

            if (current.Contains('-'))
            {
                ApplyPass(s => ApplyRegexEdits(s, UuidRx(), m =>
                    new SpanEdit(m.Index, m.Length, hashMode == "skip" ? "" : uuidLabel)));
            }

            if (current.Length >= 16 && ContainsDigit(current))
            {
                ApplyPass(s => ApplyRegexEdits(s, HashOrTokenRx(), m =>
                {
                    if (!IsHashOrOpaqueToken(m.Value)) return null;
                    return new SpanEdit(m.Index, m.Length, hashMode == "skip" ? "" : hashLabel);
                }));
            }

            if (current.Contains('/') || current.Contains('\\'))
            {
                ApplyPass(s => ApplyRegexEdits(s, DeepPathRx(), m =>
                {
                    string raw = m.Value;
                    if (IsDateLikePath(raw)) return null;
                    if (hashMode == "skip") return new SpanEdit(m.Index, m.Length, "");
                    int lastSep = Math.Max(raw.LastIndexOf('/'), raw.LastIndexOf('\\'));
                    if (lastSep < 0 || lastSep >= raw.Length - 1) return null;
                    string fileName = raw[(lastSep + 1)..];
                    return new SpanEdit(
                        m.Index, m.Length, fileName,
                        LinearOriginStart: m.Index + lastSep + 1);
                }));
            }
        }

        // 8. Wikipedia / academic citations (opt-in)
        if (options.Citations && (current.Contains('[') || current.Contains('(')))
        {
            ApplyPass(s => ApplyRegexEdits(s, CitationRx(), m => new SpanEdit(m.Index, m.Length, "")));
        }

        // 9. Emojis & PDF ligatures
        if (options.EmojisAndLigatures && MightContainEmojiOrLigature(current))
        {
            ApplyPass(CleanEmojisAndLigatures);
        }

        // 10. Code identifiers (opt-in)
        if (options.SplitIdentifiers && MightContainSplitIdentifier(current))
        {
            ApplyPass(SplitCodeIdentifiers);
        }

        map = combined;
        return current;
    }

    // ------------------------------------------------------------- rule helpers

    private static (string Next, TextOffsetMap PassMap) CleanUrls(
        string input, string mode, string urlLabel, LocalizedLabels labels)
    {
        var edits = new List<SpanEdit>();
        try
        {
            foreach (Match m in UrlRx().Matches(input))
            {
                int start = m.Index;
                int len = TrimUrlLength(input, start, m.Length);
                if (len <= 0) continue;

                string url = input.Substring(start, len);
                string replacement = mode switch
                {
                    "skip" => "",
                    "domain" => DescribeUrlDomain(url, urlLabel, labels),
                    _ => urlLabel,
                };
                edits.Add(new SpanEdit(start, len, replacement));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return (input, TextOffsetMap.Identity(input.Length));
        }
        return ApplySpanEdits(input, edits);
    }

    /// <summary>
    /// Trim trailing sentence punctuation (`.`, `,`, `;`, `!`, `?`, `:`) and
    /// unmatched closing brackets (`)`, `]`, `}`) while keeping balanced
    /// parentheses inside Wikipedia-style URLs.
    /// </summary>
    private static int TrimUrlLength(string input, int start, int length)
    {
        int end = start + length;
        while (end > start)
        {
            char last = input[end - 1];
            if (last is '.' or ',' or ';' or '!' or '?' or ':')
            {
                end--;
                continue;
            }
            if (last == ')' && CountChar(input, start, end, '(') < CountChar(input, start, end, ')'))
            {
                end--;
                continue;
            }
            if (last == ']' && CountChar(input, start, end, '[') < CountChar(input, start, end, ']'))
            {
                end--;
                continue;
            }
            if (last == '}' && CountChar(input, start, end, '{') < CountChar(input, start, end, '}'))
            {
                end--;
                continue;
            }
            break;
        }
        return end - start;
    }

    private static int CountChar(string s, int start, int end, char target)
    {
        int n = 0;
        for (int i = start; i < end; i++)
            if (s[i] == target) n++;
        return n;
    }

    private static string DescribeUrlDomain(string url, string fallbackLabel, LocalizedLabels labels)
    {
        if (url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            int at = url.IndexOf('@');
            if (at > 0 && at + 1 < url.Length)
                return string.Format(CultureInfo.InvariantCulture, labels.EmailAtFormat, url[(at + 1)..]);
            return fallbackLabel;
        }

        string withScheme = url.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? "https://" + url
            : url;
        if (Uri.TryCreate(withScheme, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            string host = uri.Host;
            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                host = host[4..];
            return string.Format(CultureInfo.InvariantCulture, labels.LinkToFormat, host);
        }
        return fallbackLabel;
    }

    private static (string Next, TextOffsetMap PassMap) CleanEmojisAndLigatures(string input)
    {
        StringBuilder? sb = null;
        List<int>? origins = null;

        int i = 0;
        while (i < input.Length)
        {
            char c = input[i];

            // PDF ligatures (U+FB00..U+FB06)
            string? lig = c switch
            {
                '\uFB00' => "ff",
                '\uFB01' => "fi",
                '\uFB02' => "fl",
                '\uFB03' => "ffi",
                '\uFB04' => "ffl",
                '\uFB05' => "st",
                '\uFB06' => "st",
                _ => null,
            };

            if (lig is not null)
            {
                EnsureBuilder(input, i, ref sb, ref origins);
                for (int k = 0; k < lig.Length; k++)
                {
                    sb!.Append(lig[k]);
                    origins!.Add(i);
                }
                i++;
                continue;
            }

            // Keycap emoji sequence: [0-9#*] + optional U+FE0F + U+20E3
            if (c is (>= '0' and <= '9') or '#' or '*')
            {
                int keycapEnd = MatchKeycapEmoji(input, i);
                if (keycapEnd > i)
                {
                    EnsureBuilder(input, i, ref sb, ref origins);
                    i = keycapEnd;
                    continue;
                }
            }

            // Standalone variation selector U+FE0F or emoji cluster
            int runeLen = char.IsHighSurrogate(c) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]) ? 2 : 1;
            int cp = runeLen == 2 ? char.ConvertToUtf32(c, input[i + 1]) : c;

            if (IsEmojiCodePoint(cp) || cp == 0xFE0F)
            {
                EnsureBuilder(input, i, ref sb, ref origins);
                i += runeLen;
                // Consume trailing emoji modifiers, variation selectors, ZWJ continuations, and flags.
                while (i < input.Length)
                {
                    int nextLen = char.IsHighSurrogate(input[i]) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]) ? 2 : 1;
                    int nextCp = nextLen == 2 ? char.ConvertToUtf32(input[i], input[i + 1]) : input[i];
                    if (nextCp is 0xFE0F or 0xFE0E or 0x20E3 || IsEmojiModifier(nextCp) || IsRegionalIndicator(nextCp))
                    {
                        i += nextLen;
                        continue;
                    }
                    if (nextCp == 0x200D && i + nextLen < input.Length)
                    {
                        // ZWJ + joined emoji rune
                        int afterZwj = i + nextLen;
                        int joinLen = char.IsHighSurrogate(input[afterZwj]) && afterZwj + 1 < input.Length && char.IsLowSurrogate(input[afterZwj + 1]) ? 2 : 1;
                        int joinCp = joinLen == 2 ? char.ConvertToUtf32(input[afterZwj], input[afterZwj + 1]) : input[afterZwj];
                        if (IsEmojiCodePoint(joinCp))
                        {
                            i = afterZwj + joinLen;
                            continue;
                        }
                    }
                    break;
                }
                continue;
            }

            if (sb is not null)
            {
                sb.Append(c);
                origins!.Add(i);
                if (runeLen == 2)
                {
                    sb.Append(input[i + 1]);
                    origins.Add(i + 1);
                }
            }
            i += runeLen;
        }

        if (sb is null)
            return (input, TextOffsetMap.Identity(input.Length));

        return (sb.ToString(), TextOffsetMap.FromOrigins(origins!.ToArray(), input.Length));
    }

    private static int MatchKeycapEmoji(string input, int i)
    {
        int j = i + 1;
        if (j < input.Length && input[j] == '\uFE0F') j++;
        if (j < input.Length && input[j] == '\u20E3') return j + 1;
        return i;
    }

    private static bool IsEmojiCodePoint(int cp) =>
        (cp >= 0x1F300 && cp <= 0x1FAFF) // Misc Symbols & Pictographs, Emoticons, Transport, Supplemental, Extended-A
        || (cp >= 0x1F000 && cp <= 0x1F0FF) // Mahjong, Domino, Playing Cards
        || (cp >= 0x1F1E6 && cp <= 0x1F1FF) // Regional indicator flags
        || (cp >= 0x2600 && cp <= 0x27BF)   // Misc Symbols & Dingbats
        || cp is 0x231A or 0x231B or 0x23E9 or 0x23EA or 0x23EB or 0x23EC or 0x23F0 or 0x23F3;

    private static bool IsEmojiModifier(int cp) =>
        cp >= 0x1F3FB && cp <= 0x1F3FF;

    private static bool IsRegionalIndicator(int cp) =>
        cp >= 0x1F1E6 && cp <= 0x1F1FF;

    private static (string Next, TextOffsetMap PassMap) SplitCodeIdentifiers(string input)
    {
        var edits = new List<SpanEdit>();
        foreach (Match m in IdentifierTokenRx().Matches(input))
        {
            string tok = m.Value;
            if (!NeedsIdentifierSplit(tok)) continue;

            var sb = new StringBuilder(tok.Length + 8);
            var orig = new List<int>(tok.Length + 8);
            for (int i = 0; i < tok.Length; i++)
            {
                char ch = tok[i];
                if (ch == '_')
                {
                    if (sb.Length > 0 && sb[^1] != ' ')
                    {
                        sb.Append(' ');
                        orig.Add(m.Index + i);
                    }
                    continue;
                }

                if (i > 0 && sb.Length > 0 && sb[^1] != ' ')
                {
                    char prev = tok[i - 1];
                    bool boundary =
                        (char.IsLower(prev) && char.IsUpper(ch))
                        || (char.IsDigit(prev) && char.IsLetter(ch))
                        || (char.IsLetter(prev) && char.IsDigit(ch))
                        || (char.IsUpper(prev) && char.IsUpper(ch)
                            && i + 1 < tok.Length && char.IsLower(tok[i + 1]));
                    if (boundary)
                    {
                        sb.Append(' ');
                        orig.Add(m.Index + i);
                    }
                }

                sb.Append(ch);
                orig.Add(m.Index + i);
            }

            // Trim trailing space from trailing underscores
            while (sb.Length > 0 && sb[^1] == ' ')
            {
                sb.Length--;
                orig.RemoveAt(orig.Count - 1);
            }

            string rep = sb.ToString();
            if (rep != tok)
                edits.Add(new SpanEdit(m.Index, m.Length, rep, orig.ToArray()));
        }

        return ApplySpanEdits(input, edits);
    }

    private static bool NeedsIdentifierSplit(string tok)
    {
        if (tok.Length < 3) return false;
        bool hasUnderscore = false;
        bool hasLower = false;
        bool hasUpperAfterFirst = false;
        for (int i = 0; i < tok.Length; i++)
        {
            char c = tok[i];
            if (c == '_') hasUnderscore = true;
            else if (char.IsLower(c)) hasLower = true;
            else if (i > 0 && char.IsUpper(c)) hasUpperAfterFirst = true;
        }
        return hasUnderscore || (hasLower && hasUpperAfterFirst);
    }

    // ------------------------------------------------------------- edit engine

    private static (string Next, TextOffsetMap PassMap) ApplyRegexEdits(
        string input, Regex regex, Func<Match, SpanEdit?> selector)
    {
        List<SpanEdit>? edits = null;
        try
        {
            for (Match m = regex.Match(input); m.Success; m = m.NextMatch())
            {
                var edit = selector(m);
                if (edit is null) continue;
                edits ??= [];
                edits.Add(edit.Value);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return (input, TextOffsetMap.Identity(input.Length));
        }
        return edits is null ? (input, TextOffsetMap.Identity(input.Length)) : ApplySpanEdits(input, edits);
    }

    private static (string Next, TextOffsetMap PassMap) ApplySpanEdits(string input, List<SpanEdit> edits)
    {
        if (edits.Count == 0)
            return (input, TextOffsetMap.Identity(input.Length));

        var sb = new StringBuilder(input.Length);
        var origins = new List<int>(input.Length);
        int cursor = 0;

        foreach (var edit in edits)
        {
            if (edit.Start < cursor) continue; // skip overlapping match

            // Copy unchanged prefix in bulk
            if (edit.Start > cursor)
            {
                sb.Append(input, cursor, edit.Start - cursor);
                for (int i = cursor; i < edit.Start; i++) origins.Add(i);
            }

            // Emit replacement with exact origins
            if (edit.Replacement.Length > 0)
            {
                sb.Append(edit.Replacement);
                if (edit.LinearOriginStart >= 0)
                {
                    int baseIdx = edit.LinearOriginStart;
                    for (int k = 0; k < edit.Replacement.Length; k++)
                        origins.Add(baseIdx + k);
                }
                else if (edit.InnerOrigins is { Length: > 0 } inner && inner.Length == edit.Replacement.Length)
                {
                    for (int k = 0; k < edit.Replacement.Length; k++)
                        origins.Add(inner[k]);
                }
                else
                {
                    for (int k = 0; k < edit.Replacement.Length; k++)
                        origins.Add(edit.Start);
                }
            }

            cursor = edit.Start + edit.Length;
        }

        // Copy unchanged tail in bulk
        if (cursor < input.Length)
        {
            sb.Append(input, cursor, input.Length - cursor);
            for (int i = cursor; i < input.Length; i++) origins.Add(i);
        }

        return (sb.ToString(), TextOffsetMap.FromOrigins(origins.ToArray(), input.Length));
    }

    private static bool HasPairedFence(string s)
    {
        int back = s.IndexOf("```", StringComparison.Ordinal);
        if (back >= 0 && s.IndexOf("```", back + 3, StringComparison.Ordinal) >= 0) return true;
        int tilde = s.IndexOf("~~~", StringComparison.Ordinal);
        return tilde >= 0 && s.IndexOf("~~~", tilde + 3, StringComparison.Ordinal) >= 0;
    }

    private static bool IsHashOrOpaqueToken(string token)
    {
        int digits = 0;
        int letters = 0;
        bool allHex = true;
        foreach (char c in token)
        {
            if (char.IsAsciiDigit(c)) digits++;
            else if (char.IsAsciiLetter(c))
            {
                letters++;
                if (!char.IsAsciiHexDigit(c)) allHex = false;
            }
            else
            {
                allHex = false;
            }
        }
        if (digits == 0) return false;
        // Pure hex >=16 chars with at least one digit (git SHA, MD5, SHA-256).
        if (allHex) return true;
        // Non-hex opaque token (>=24 chars): require >=3 digits alongside letters
        // so normal code identifiers like Http2ConnectionPoolManager or
        // v2_authentication_middleware are never replaced with "hash".
        return token.Length >= 24 && letters > 0 && digits >= 3;
    }

    private static void EnsureBuilder(string input, int copyUpTo, ref StringBuilder? sb, ref List<int>? origins)
    {
        if (sb is not null) return;
        sb = new StringBuilder(input.Length);
        origins = new List<int>(input.Length);
        for (int k = 0; k < copyUpTo; k++)
        {
            sb.Append(input[k]);
            origins.Add(k);
        }
    }

    // ------------------------------------------------------------- fast-path scans

    private static bool MightContainUrl(string s) =>
        s.Contains("://", StringComparison.Ordinal)
        || s.Contains("mailto:", StringComparison.OrdinalIgnoreCase)
        || s.Contains("www.", StringComparison.OrdinalIgnoreCase);

    private static bool MightContainDivider(string s) =>
        s.Contains("----", StringComparison.Ordinal)
        || s.Contains("====", StringComparison.Ordinal)
        || s.Contains("****", StringComparison.Ordinal)
        || s.Contains("____", StringComparison.Ordinal)
        || s.Contains("~~~~", StringComparison.Ordinal)
        || s.Contains("####", StringComparison.Ordinal)
        || (s.Contains('|') && s.Contains("--", StringComparison.Ordinal));

    private static bool MightContainEmojiOrLigature(string s)
    {
        foreach (char c in s)
        {
            if (c >= '\u200D' && (c is >= '\uFB00' and <= '\uFB06'
                                  || c is >= '\u2600' and <= '\u27BF'
                                  || c is '\uFE0F' or '\u20E3'
                                  || c is '\u231A' or '\u231B' or '\u23E9' or '\u23EA' or '\u23EB' or '\u23EC' or '\u23F0' or '\u23F3'
                                  || char.IsHighSurrogate(c)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MightContainSplitIdentifier(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '_') return true;
            if (i > 0 && char.IsUpper(c) && (char.IsLower(s[i - 1]) || (i + 1 < s.Length && char.IsLower(s[i + 1]) && char.IsUpper(s[i - 1]))))
                return true;
        }
        return false;
    }

    private static bool ContainsDigit(string s)
    {
        foreach (char c in s)
            if (char.IsAsciiDigit(c)) return true;
        return false;
    }

    private static bool IsDateLikePath(string raw)
    {
        // Avoid rewriting numeric dates like 2026/12/06/01
        foreach (char c in raw)
        {
            if (c != '/' && c != '\\' && !char.IsAsciiDigit(c))
                return false;
        }
        return true;
    }

    private static string NormalizeMode(string? raw, string fallback) =>
        string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim().ToLowerInvariant();
}
