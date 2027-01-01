using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// One user-defined text substitution applied to every text fragment before it
/// reaches the model. Designed for fixing mispronunciations that the model's
/// front-end can't help with — e.g. all-caps short tokens that get spelled as
/// letters ("NOT" → "N O T") or non-pronounceable glyphs ("Bᵠ" → "B phi").
/// </summary>
public sealed class PronunciationRule
{
    public bool   Enabled       { get; set; } = true;
    public string Match         { get; set; } = "";
    public string Replace       { get; set; } = "";
    public bool   WholeWord     { get; set; } = true;
    public bool   CaseSensitive { get; set; } = true;

    /// <summary>
    /// When true, <see cref="Match"/> is compiled directly as a .NET regular
    /// expression instead of being escaped as literal text. <see cref="WholeWord"/>
    /// is ignored in regex mode so authors write explicit anchors (<c>\b</c>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool   IsRegex       { get; set; } = false;

    public string Notes         { get; set; } = "";

    /// <summary>
    /// Optional language tag (<c>"en"</c>, <c>"de"</c>, <c>"en-GB"</c>) restricting
    /// when this rule fires (review item 99). Null or blank means universal —
    /// applied across every language.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; set; }

    /// <summary>Unknown keys preserved across cross-platform read/write cycles.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public PronunciationRule Clone()
    {
        var copy = (PronunciationRule)MemberwiseClone();
        copy.Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra);
        return copy;
    }

    /// <summary>
    /// True when <paramref name="ruleLanguage"/> applies to an utterance in
    /// <paramref name="activeLanguage"/>. A null or blank <paramref name="ruleLanguage"/>
    /// applies everywhere; a non-blank <paramref name="ruleLanguage"/> matches
    /// when <paramref name="activeLanguage"/> is provided and agrees on the
    /// exact normalized tag (when both carry regions) or on the primary subtag.
    /// </summary>
    public static bool MatchesLanguage(string? ruleLanguage, string? activeLanguage)
    {
        if (string.IsNullOrWhiteSpace(ruleLanguage)) return true;

        string ruleNorm = ScriptDetector.NormalizeTag(ruleLanguage);
        if (ruleNorm is "" or "*" or "all") return true;

        if (string.IsNullOrWhiteSpace(activeLanguage)) return false;
        string activeNorm = ScriptDetector.NormalizeTag(activeLanguage);
        if (activeNorm.Length == 0) return false;

        bool ruleHasRegion = ruleNorm.Contains('-');
        bool activeHasRegion = activeNorm.Contains('-');
        if (ruleHasRegion && activeHasRegion)
            return string.Equals(ruleNorm, activeNorm, StringComparison.Ordinal);

        return string.Equals(
            ScriptDetector.PrimarySubtag(ruleNorm),
            ScriptDetector.PrimarySubtag(activeNorm),
            StringComparison.Ordinal);
    }
}

/// <summary>
/// Persisted as JSON at <c>&lt;DataDir&gt;/pronunciations.json</c>. Read by the
/// engine on every Speak (mtime-cached by the host); written by the launcher's
/// Pronunciations tab.
///
/// This type used to exist twice — once in the engine and once in the launcher,
/// with a comment on each telling the reader to keep them in sync by hand. Both
/// now use this one, which is the point of Core: the launcher's "Test" pane and
/// the engine cannot disagree about what a rule does, because they run the same
/// code.
/// </summary>
public sealed class PronunciationsConfig
{
    /// <summary>
    /// Per-rule match timeout preventing catastrophic backtracking in user regexes
    /// from stalling speech synthesis.
    /// </summary>
    public static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromMilliseconds(500);

    public bool Enabled { get; set; } = true;
    public List<PronunciationRule> Rules { get; set; } = new();

    /// <summary>
    /// Apply every enabled rule in order, using regexes the caller has already
    /// compiled and cached. Returns the original string if the master switch is
    /// off, the list is empty, or no rule fires.
    /// </summary>
    public string Apply(string text, IReadOnlyList<Regex?> compiled) =>
        Apply(text, compiled, language: null, out _);

    /// <summary>
    /// Apply every enabled rule matching <paramref name="language"/> in order,
    /// using cached regexes when provided.
    /// </summary>
    public string Apply(string text, IReadOnlyList<Regex?>? compiled, string? language) =>
        Apply(text, compiled, language, out _);

    /// <summary>
    /// Apply every enabled rule in order, compiling regexes on demand. For
    /// callers that run this rarely enough not to want a cache — the launcher's
    /// Test pane — and want to be certain they see exactly what the engine will.
    /// </summary>
    public string Apply(string text) => Apply(text, null, language: null, out _);

    /// <summary>Apply every enabled rule matching <paramref name="language"/>, compiling on demand.</summary>
    public string Apply(string text, string? language) => Apply(text, null, language, out _);

    /// <summary>
    /// Apply every enabled universal rule in order and report where the result came from.
    /// </summary>
    public string Apply(string text, IReadOnlyList<Regex?>? compiled, out TextOffsetMap map) =>
        Apply(text, compiled, language: null, out map);

    /// <summary>
    /// Apply every enabled rule matching <paramref name="language"/> in order and
    /// report where the result came from.
    ///
    /// <paramref name="map"/> resolves an index in the returned string back to
    /// an index in <paramref name="text"/>. Without it, a length-changing rule
    /// silently shifts every later word-boundary offset by the accumulated
    /// delta — R-2, live on Windows since pronunciation rules shipped.
    ///
    /// Pass null for <paramref name="compiled"/> to compile on demand.
    /// </summary>
    public string Apply(string text, IReadOnlyList<Regex?>? compiled, string? language, out TextOffsetMap map) =>
        Apply(text, compiled, language, out map, ruleErrors: null);

    /// <summary>
    /// Apply every enabled rule matching <paramref name="language"/> in order,
    /// optionally recording per-rule runtime warnings (such as regex timeouts)
    /// into <paramref name="ruleErrors"/>.
    /// </summary>
    public string Apply(
        string text,
        IReadOnlyList<Regex?>? compiled,
        string? language,
        out TextOffsetMap map,
        ICollection<string>? ruleErrors)
    {
        if (string.IsNullOrEmpty(text))
        {
            map = TextOffsetMap.Identity(0);
            return text;
        }

        int sourceLength = text.Length;
        map = TextOffsetMap.Identity(sourceLength);
        if (!Enabled || Rules.Count == 0) return text;

        string current = text;
        // origin[i] = index in the ORIGINAL text of current[i]. Stays null until
        // a rule actually fires, so the no-op case allocates nothing at all.
        int[]? origin = null;

        for (int i = 0; i < Rules.Count; i++)
        {
            var rule = Rules[i];
            if (!rule.Enabled || string.IsNullOrEmpty(rule.Match)) continue;
            if (!PronunciationRule.MatchesLanguage(rule.Language, language)) continue;

            Regex? re = compiled is null
                ? Compile(rule)
                : (i < compiled.Count ? compiled[i] : null);
            if (re is null) continue; // rule failed to compile — skip silently

            try
            {
                Match first = re.Match(current);
                if (!first.Success) continue;

                var sb = new StringBuilder(current.Length);
                var next = new List<int>(current.Length);
                int last = 0;

                for (Match m = first; m.Success; m = m.NextMatch())
                {
                    if (m.Index > last)
                    {
                        sb.Append(current, last, m.Index - last);
                        for (int k = last; k < m.Index; k++)
                            next.Add(OriginOf(origin, k, sourceLength));
                    }

                    // Match.Result is what Regex.Replace calls per match, so "$&",
                    // "$1", etc. in a replacement work consistently across both
                    // literal and regex rules.
                    string replacement = m.Result(rule.Replace ?? "");
                    int anchor = OriginOf(origin, m.Index, sourceLength);
                    sb.Append(replacement);
                    for (int k = 0; k < replacement.Length; k++) next.Add(anchor);

                    last = m.Index + m.Length;
                }

                if (last < current.Length)
                {
                    sb.Append(current, last, current.Length - last);
                    for (int k = last; k < current.Length; k++)
                        next.Add(OriginOf(origin, k, sourceLength));
                }

                current = sb.ToString();
                origin = next.ToArray();
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip a pathological regex rather than freezing or aborting speech.
                ruleErrors?.Add($"Rule \"{rule.Match}\" timed out and was skipped.");
            }
        }

        if (origin is not null) map = TextOffsetMap.FromOrigins(origin, sourceLength);
        return current;
    }

    private static int OriginOf(int[]? origin, int index, int sourceLength)
    {
        if (origin is null) return index < sourceLength ? index : sourceLength;
        return index < origin.Length ? origin[index] : sourceLength;
    }

    public static Regex? Compile(PronunciationRule r) =>
        TryCompile(r, out var compiled, out _) ? compiled : null;

    /// <summary>
    /// Compile a rule into a <see cref="Regex"/>, reporting a parse error when
    /// a regex rule contains invalid syntax.
    /// </summary>
    public static bool TryCompile(
        PronunciationRule r,
        out Regex? compiled,
        out string? error,
        TimeSpan? matchTimeout = null)
    {
        compiled = null;
        error = null;
        if (string.IsNullOrEmpty(r.Match)) return false;

        var timeout = matchTimeout ?? DefaultMatchTimeout;
        var opts = RegexOptions.CultureInvariant;
        if (!r.CaseSensitive) opts |= RegexOptions.IgnoreCase;

        try
        {
            if (r.IsRegex)
            {
                compiled = new Regex(r.Match, opts, timeout);
                return true;
            }

            string pattern = Regex.Escape(r.Match);

            // Text from Word, browsers and PDFs writes the apostrophe as U+2019
            // (or U+02BC); a rule typed with ' must still fire on it, and the
            // reverse. Each such character becomes a class of all three, which
            // keeps the match the same length, so offsets are unaffected.
            if (pattern.IndexOfAny(['\'', '\u2019', '\u02BC']) >= 0)
            {
                var sb = new StringBuilder(pattern.Length + 16);
                foreach (char c in pattern)
                {
                    if (c is '\'' or '\u2019' or '\u02BC') sb.Append("['\u2019\u02BC]");
                    else sb.Append(c);
                }
                pattern = sb.ToString();
            }

            if (r.WholeWord)
            {
                if (IsWordCharStart(r.Match)) pattern = @"\b" + pattern;
                if (IsWordCharEnd(r.Match)) pattern += @"\b";
            }

            compiled = new Regex(pattern, opts, timeout);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Exact match for .NET regex <c>\w</c> (<c>[\p{L}\p{Mn}\p{Nd}\p{Pc}]</c>)
    /// including combining marks (e.g. Hebrew niqqud, accents) and supplementary
    /// Unicode code points so <c>\b</c> anchors only when <c>\w</c> matches.
    /// </summary>
    private static bool IsRegexWordRune(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter
            or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter
            or UnicodeCategory.NonSpacingMark
            or UnicodeCategory.DecimalDigitNumber
            or UnicodeCategory.ConnectorPunctuation;

    private static bool IsWordCharStart(string s) =>
        Rune.DecodeFromUtf16(s, out Rune first, out _) == System.Buffers.OperationStatus.Done
        && IsRegexWordRune(first);

    private static bool IsWordCharEnd(string s) =>
        Rune.DecodeLastFromUtf16(s, out Rune last, out _) == System.Buffers.OperationStatus.Done
        && IsRegexWordRune(last);
}
