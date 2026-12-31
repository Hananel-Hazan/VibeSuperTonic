using System.Text;
using System.Text.Json;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Core.Synthesis.Kokoro;

/// <summary>
/// Pure-C# English dictionary G2P for Kokoro 82M (<c>en-us</c> and <c>en-gb</c>),
/// powered by the Apache-2.0 Misaki Gold lexicons (<c>us_gold.json</c> / <c>gb_gold.json</c>)
/// downloaded on demand into <c>models/kokoro/lexicons/</c>.
///
/// <para>Zero <c>espeak-ng</c> dependency — keeps Windows MIT ZIP 100% MIT + Apache-2.0.
/// Also accepts an optional OOV fallback (<see cref="IKokoroPhonemizer"/>, e.g.
/// <c>KokoroEspeakPhonemizer</c> on Linux) or uses a clean built-in English
/// grapheme-to-phoneme fallback when running completely standalone.</para>
/// </summary>
public sealed class KokoroDictPhonemizer : IKokoroPhonemizer
{
    public const string UsGoldFileName = "us_gold.json";
    public const string UsSilverFileName = "us_silver.json";
    public const string GbGoldFileName = "gb_gold.json";
    public const string GbSilverFileName = "gb_silver.json";

    private readonly string? _lexiconsDir;
    private readonly IKokoroPhonemizer? _oovFallback;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _usLoadGate = new(1, 1);
    private readonly SemaphoreSlim _gbLoadGate = new(1, 1);
    private Dictionary<string, string>? _usDict;
    private Dictionary<string, string>? _gbDict;
    private long? _usLoadedStamp;
    private long? _gbLoadedStamp;

    /// <summary>
    /// Create a lazy-loading dictionary phonemizer reading from <paramref name="lexiconsDir"/>
    /// (typically <c>models/kokoro/lexicons</c>).
    /// </summary>
    public KokoroDictPhonemizer(string? lexiconsDir, IKokoroPhonemizer? oovFallback = null)
    {
        _lexiconsDir = string.IsNullOrWhiteSpace(lexiconsDir) ? null : lexiconsDir;
        _oovFallback = oovFallback;
    }

    /// <summary>Create an in-memory dictionary phonemizer (for unit tests and offline verification).</summary>
    public KokoroDictPhonemizer(
        IReadOnlyDictionary<string, string>? usDict,
        IReadOnlyDictionary<string, string>? gbDict = null,
        IKokoroPhonemizer? oovFallback = null)
    {
        _lexiconsDir = null;
        _oovFallback = oovFallback;
        if (usDict is not null)
        {
            _usDict = new Dictionary<string, string>(usDict, StringComparer.OrdinalIgnoreCase);
            _usLoadedStamp = 0;
        }
        if (gbDict is not null)
        {
            _gbDict = new Dictionary<string, string>(gbDict, StringComparer.OrdinalIgnoreCase);
            _gbLoadedStamp = 0;
        }
    }

    /// <summary>Drop cached on-disk English lexicon tables so the next lookup reloads from disk.</summary>
    public void Invalidate()
    {
        if (_lexiconsDir is null) return;
        lock (_gate)
        {
            _usDict = null;
            _usLoadedStamp = null;
            _gbDict = null;
            _gbLoadedStamp = null;
        }
    }

    /// <summary>Whether the on-disk or in-memory English lexicon is available for <paramref name="kokoroLanguage"/>.</summary>
    public bool IsLexiconAvailable(string kokoroLanguage)
    {
        string norm = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        if (norm is not ("en-us" or "en-gb"))
            return false;

        bool british = norm == "en-gb";
        if (_lexiconsDir is null)
        {
            lock (_gate) return british ? _gbDict is { Count: > 0 } : _usDict is { Count: > 0 };
        }

        var (hasRequired, stamp) = ProbeEnFiles(british);
        if (!hasRequired)
        {
            ClearCache(british);
            return false;
        }

        lock (_gate)
        {
            if (british && _gbLoadedStamp == stamp)
                return _gbDict is { Count: > 0 };
            if (!british && _usLoadedStamp == stamp)
                return _usDict is { Count: > 0 };
        }
        return true;
    }

    public bool SupportsLanguage(string kokoroLanguage)
    {
        string norm = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        return norm is "en-us" or "en-gb";
    }

    public KokoroPhonemization Phonemize(
        string text,
        string kokoroLanguage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string norm = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        if (norm is not ("en-us" or "en-gb"))
            throw new NotSupportedException(
                $"KokoroDictPhonemizer supports English ('en-us', 'en-gb') only, not '{kokoroLanguage}'.");

        if (string.IsNullOrWhiteSpace(text))
            return KokoroPhonemization.Empty;

        bool british = norm == "en-gb";
        var dict = EnsureLoaded(british);
        if (dict is null || dict.Count == 0)
        {
            if (_oovFallback is not null && _oovFallback.SupportsLanguage(norm))
                return _oovFallback.Phonemize(text, norm, cancellationToken);

            string expected = british ? GbGoldFileName : UsGoldFileName;
            throw new InvalidOperationException(
                $"Kokoro pure-C# English dictionary ({expected}) is not installed under " +
                $"'{_lexiconsDir ?? "(none)"}'. Download the Kokoro '{norm}' lexicon pack to speak without espeak-ng.");
        }

        // Expand numbers/currency/percentages/units with an exact offset map back to the input chunk.
        string normalized = SpeechNumberNormalizer.Normalize(text, out var offsetMap, "en");
        var segments = KokoroTextNormalizer.SplitSegments(normalized);
        var tokens = new List<KokoroPhonemeToken>(segments.Count * 4);

        for (int s = 0; s < segments.Count; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seg = segments[s];
            string slice = normalized.Substring(seg.Start, seg.Length);

            if (seg.IsPunctuation)
            {
                string punct = KokoroTextNormalizer.MapPunctuation(slice);
                if (punct.Length == 0) continue;

                // Attach closing/stopping punctuation directly to the preceding token without an extra space before it.
                bool isOpening = punct[0] is '(' or '“';
                if (!isOpening && tokens.Count > 0)
                {
                    var prev = tokens[^1];
                    if (prev.HasTrailingSpace)
                        tokens[^1] = prev with { HasTrailingSpace = false };
                }

                bool spaceAfter = !isOpening && s + 1 < segments.Count;
                int srcOff = offsetMap.ToSource(seg.Start);
                int srcLen = BoundaryPlanner.SourceLengthAt(offsetMap, seg.Start, seg.Length);
                tokens.Add(new KokoroPhonemeToken(slice, srcOff, srcLen, punct, spaceAfter, IsWord: false));
                continue;
            }

            var words = KokoroTextNormalizer.ExtractWordSpans(normalized, seg.Start, seg.Length);
            bool hasFollowingContent = s + 1 < segments.Count && !segments[s + 1].IsPunctuation;

            for (int w = 0; w < words.Count; w++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (wStart, wLen) = words[w];
                string word = normalized.Substring(wStart, wLen);
                string ipa = LookupWord(word, dict, british, norm, cancellationToken);
                if (ipa.Length == 0) continue;

                int srcOff = offsetMap.ToSource(wStart);
                int srcLen = BoundaryPlanner.SourceLengthAt(offsetMap, wStart, wLen);
                bool trailingSpace = w + 1 < words.Count || hasFollowingContent;

                // If multiple expanded words map to the exact same source token (e.g. "42" -> "forty two"),
                // merge consecutive phonemes into one WordTiming covering the original source span.
                if (tokens.Count > 0 && tokens[^1].IsWord
                    && tokens[^1].CharOffset == srcOff && tokens[^1].CharLength == srcLen
                    && srcLen > 0)
                {
                    var prev = tokens[^1];
                    string merged = prev.Phonemes.Length > 0 ? prev.Phonemes + " " + ipa : ipa;
                    tokens[^1] = prev with { Phonemes = merged, HasTrailingSpace = trailingSpace };
                }
                else
                {
                    tokens.Add(new KokoroPhonemeToken(word, srcOff, srcLen, ipa, trailingSpace, IsWord: true));
                }
            }
        }

        string assembled = KokoroTextNormalizer.AssemblePhonemes(tokens);
        return new KokoroPhonemization(assembled, tokens);
    }

    private string LookupWord(
        string rawWord,
        Dictionary<string, string> dict,
        bool british,
        string kokoroLang,
        CancellationToken ct)
    {
        // Normalize typographic apostrophes.
        string word = rawWord.Replace('\u2019', '\'').Replace('\u02BC', '\'');
        if (TryDictExact(dict, word, out string ipa))
            return ipa;

        // Hyphenated compound (e.g. "well-known"): split and join phonemes.
        if (word.Contains('-'))
        {
            string[] parts = word.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1)
            {
                var sb = new StringBuilder();
                foreach (string part in parts)
                {
                    string p = LookupWord(part, dict, british, kokoroLang, ct);
                    if (p.Length == 0) continue;
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(p);
                }
                if (sb.Length > 0) return sb.ToString();
            }
        }

        // Possessive "'s" or plural possessive "s'".
        if (word.EndsWith("'s", StringComparison.OrdinalIgnoreCase) && word.Length > 2)
        {
            string stem = word[..^2];
            if (TryDictExact(dict, stem, out string stemIpa))
                return AppendPluralS(stemIpa);
        }
        else if (word.EndsWith('\'') && word.Length > 1)
        {
            if (TryDictExact(dict, word[..^1], out string stemIpa))
                return stemIpa;
        }

        // Regular English inflections (-s, -es, -ed, -ing, -ly) when base is in the gold dictionary.
        string lower = word.ToLowerInvariant();
        if (TryInflectedLookup(lower, dict, out string inflected))
            return inflected;

        // All-caps short acronym (e.g. "API", "CPU", "TTS") -> spell letter names from dictionary.
        if (word.Length is >= 2 and <= 6 && word.All(char.IsAsciiLetterUpper))
        {
            var sb = new StringBuilder();
            bool allFound = true;
            foreach (char letter in word)
            {
                if (dict.TryGetValue(letter.ToString(), out string? lIpa) && !string.IsNullOrEmpty(lIpa))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(lIpa);
                }
                else
                {
                    allFound = false;
                    break;
                }
            }
            if (allFound && sb.Length > 0) return sb.ToString();
        }

        // Optional OOV fallback (e.g. espeak on Linux).
        if (_oovFallback is not null && _oovFallback.SupportsLanguage(kokoroLang))
        {
            string fb = _oovFallback.Phonemize(word, kokoroLang, ct).Phonemes;
            if (fb.Length > 0) return fb;
        }

        // Pure-C# rule-based fallback so Windows MIT ZIP never drops an unknown English word silently.
        return FallbackEnglishGraphemeToIpa(lower, british);
    }

    private static bool TryDictExact(Dictionary<string, string> dict, string word, out string ipa)
    {
        if (dict.TryGetValue(word, out string? exact) && !string.IsNullOrEmpty(exact))
        {
            ipa = exact;
            return true;
        }
        string lower = word.ToLowerInvariant();
        if (dict.TryGetValue(lower, out string? low) && !string.IsNullOrEmpty(low))
        {
            ipa = low;
            return true;
        }
        ipa = "";
        return false;
    }

    private static bool TryInflectedLookup(
        string lower, Dictionary<string, string> dict, out string ipa)
    {
        // -ies -> -y + z (e.g. "libraries")
        if (lower.EndsWith("ies", StringComparison.Ordinal) && lower.Length > 4
            && dict.TryGetValue(lower[..^3] + "y", out string? yStem))
        {
            ipa = yStem + "z";
            return true;
        }
        // -es (e.g. "boxes", "watches")
        if (lower.EndsWith("es", StringComparison.Ordinal) && lower.Length > 3
            && dict.TryGetValue(lower[..^2], out string? esStem))
        {
            ipa = AppendPluralS(esStem);
            return true;
        }
        // -s (e.g. "cats", "dogs")
        if (lower.EndsWith('s') && lower.Length > 2 && !lower.EndsWith("ss", StringComparison.Ordinal)
            && dict.TryGetValue(lower[..^1], out string? sStem))
        {
            ipa = AppendPluralS(sStem);
            return true;
        }
        // -ed (e.g. "walked", "played", "rated")
        if (lower.EndsWith("ed", StringComparison.Ordinal) && lower.Length > 3)
        {
            if (dict.TryGetValue(lower[..^2], out string? edStem)
                || dict.TryGetValue(lower[..^1], out edStem))
            {
                ipa = AppendPastEd(edStem);
                return true;
            }
        }
        // -ing (e.g. "coding", "testing")
        if (lower.EndsWith("ing", StringComparison.Ordinal) && lower.Length > 4)
        {
            if (dict.TryGetValue(lower[..^3], out string? ingStem)
                || dict.TryGetValue(lower[..^3] + "e", out ingStem))
            {
                ipa = ingStem + "ɪŋ";
                return true;
            }
        }
        // -ly (e.g. "smoothly")
        if (lower.EndsWith("ly", StringComparison.Ordinal) && lower.Length > 4
            && dict.TryGetValue(lower[..^2], out string? lyStem))
        {
            ipa = lyStem + "li";
            return true;
        }

        ipa = "";
        return false;
    }

    private static string AppendPluralS(string stemIpa)
    {
        if (stemIpa.Length == 0) return "s";
        char last = stemIpa[^1];
        if (last is 's' or 'z' or 'ʃ' or 'ʒ' or 'ʧ' or 'ʤ')
            return stemIpa + "ɪz";
        if (last is 'p' or 't' or 'k' or 'f' or 'θ')
            return stemIpa + "s";
        return stemIpa + "z";
    }

    private static string AppendPastEd(string stemIpa)
    {
        if (stemIpa.Length == 0) return "d";
        char last = stemIpa[^1];
        if (last is 't' or 'd' or 'T')
            return stemIpa + "ɪd";
        if (last is 'p' or 'k' or 'f' or 's' or 'ʃ' or 'ʧ' or 'θ')
            return stemIpa + "t";
        return stemIpa + "d";
    }

    /// <summary>Deterministic English letter-to-Kokoro-IPA fallback for out-of-vocabulary words.</summary>
    internal static string FallbackEnglishGraphemeToIpa(string lowerWord, bool british)
    {
        if (string.IsNullOrEmpty(lowerWord)) return "";
        var sb = new StringBuilder(lowerWord.Length * 2);
        int i = 0;
        int n = lowerWord.Length;
        while (i < n)
        {
            string rem = lowerWord[i..];
            if (rem.StartsWith("tion", StringComparison.Ordinal)) { sb.Append("ʃən"); i += 4; continue; }
            if (rem.StartsWith("sion", StringComparison.Ordinal)) { sb.Append("ʒən"); i += 4; continue; }
            if (rem.StartsWith("ough", StringComparison.Ordinal)) { sb.Append(british ? "Q" : "O"); i += 4; continue; }
            if (rem.StartsWith("igh", StringComparison.Ordinal)) { sb.Append('I'); i += 3; continue; }
            if (rem.StartsWith("tch", StringComparison.Ordinal)) { sb.Append('ʧ'); i += 3; continue; }
            if (rem.StartsWith("ch", StringComparison.Ordinal)) { sb.Append('ʧ'); i += 2; continue; }
            if (rem.StartsWith("sh", StringComparison.Ordinal)) { sb.Append('ʃ'); i += 2; continue; }
            if (rem.StartsWith("th", StringComparison.Ordinal)) { sb.Append('θ'); i += 2; continue; }
            if (rem.StartsWith("ph", StringComparison.Ordinal)) { sb.Append('f'); i += 2; continue; }
            if (rem.StartsWith("ng", StringComparison.Ordinal)) { sb.Append('ŋ'); i += 2; continue; }
            if (rem.StartsWith("ck", StringComparison.Ordinal)) { sb.Append('k'); i += 2; continue; }
            if (rem.StartsWith("qu", StringComparison.Ordinal)) { sb.Append("kw"); i += 2; continue; }
            if (rem.StartsWith("ee", StringComparison.Ordinal) || rem.StartsWith("ea", StringComparison.Ordinal)) { sb.Append('i'); i += 2; continue; }
            if (rem.StartsWith("oo", StringComparison.Ordinal)) { sb.Append('u'); i += 2; continue; }
            if (rem.StartsWith("ou", StringComparison.Ordinal) || rem.StartsWith("ow", StringComparison.Ordinal)) { sb.Append('W'); i += 2; continue; }
            if (rem.StartsWith("oi", StringComparison.Ordinal) || rem.StartsWith("oy", StringComparison.Ordinal)) { sb.Append('Y'); i += 2; continue; }
            if (rem.StartsWith("ai", StringComparison.Ordinal) || rem.StartsWith("ay", StringComparison.Ordinal)) { sb.Append('A'); i += 2; continue; }
            if (rem.StartsWith("oa", StringComparison.Ordinal)) { sb.Append(british ? 'Q' : 'O'); i += 2; continue; }
            if (rem.StartsWith("er", StringComparison.Ordinal) || rem.StartsWith("ir", StringComparison.Ordinal) || rem.StartsWith("ur", StringComparison.Ordinal))
            {
                sb.Append(british ? "ɜː" : "ɜɹ");
                i += 2;
                continue;
            }
            if (rem.StartsWith("ar", StringComparison.Ordinal)) { sb.Append(british ? "ɑː" : "ɑɹ"); i += 2; continue; }
            if (rem.StartsWith("or", StringComparison.Ordinal)) { sb.Append(british ? "ɔː" : "ɔɹ"); i += 2; continue; }

            char c = lowerWord[i++];
            switch (c)
            {
                case 'a': sb.Append('æ'); break;
                case 'b': sb.Append('b'); break;
                case 'c': sb.Append(i < n && lowerWord[i] is 'e' or 'i' or 'y' ? 's' : 'k'); break;
                case 'd': sb.Append('d'); break;
                case 'e': if (i < n || sb.Length == 0) sb.Append('ɛ'); break;
                case 'f': sb.Append('f'); break;
                case 'g': sb.Append(i < n && lowerWord[i] is 'e' or 'i' or 'y' ? 'ʤ' : 'ɡ'); break;
                case 'h': sb.Append('h'); break;
                case 'i': sb.Append('ɪ'); break;
                case 'j': sb.Append('ʤ'); break;
                case 'k': sb.Append('k'); break;
                case 'l': sb.Append('l'); break;
                case 'm': sb.Append('m'); break;
                case 'n': sb.Append('n'); break;
                case 'o': sb.Append(british ? 'ɒ' : 'ɑ'); break;
                case 'p': sb.Append('p'); break;
                case 'q': sb.Append('k'); break;
                case 'r': sb.Append('ɹ'); break;
                case 's': sb.Append('s'); break;
                case 't': sb.Append('t'); break;
                case 'u': sb.Append('ʌ'); break;
                case 'v': sb.Append('v'); break;
                case 'w': sb.Append('w'); break;
                case 'x': sb.Append("ks"); break;
                case 'y': sb.Append(i == 1 ? 'j' : 'i'); break;
                case 'z': sb.Append('z'); break;
            }
        }
        return KokoroVocab.FilterToVocab(sb.ToString());
    }

    private Dictionary<string, string>? EnsureLoaded(bool british)
    {
        if (_lexiconsDir is null)
        {
            lock (_gate) return british ? _gbDict : _usDict;
        }

        var (hasRequired, stamp) = ProbeEnFiles(british);
        if (!hasRequired)
        {
            ClearCache(british);
            return null;
        }

        lock (_gate)
        {
            if (british && _gbLoadedStamp == stamp) return _gbDict;
            if (!british && _usLoadedStamp == stamp) return _usDict;
        }

        var loadGate = british ? _gbLoadGate : _usLoadGate;
        loadGate.Wait();
        try
        {
            (hasRequired, stamp) = ProbeEnFiles(british);
            if (!hasRequired)
            {
                ClearCache(british);
                return null;
            }

            lock (_gate)
            {
                if (british && _gbLoadedStamp == stamp) return _gbDict;
                if (!british && _usLoadedStamp == stamp) return _usDict;
            }

            Dictionary<string, string>? loaded = null;
            try
            {
                string goldPath = Path.Combine(_lexiconsDir, british ? GbGoldFileName : UsGoldFileName);
                string silverPath = Path.Combine(_lexiconsDir, british ? GbSilverFileName : UsSilverFileName);
                if (File.Exists(goldPath))
                {
                    loaded = new Dictionary<string, string>(100_000, StringComparer.OrdinalIgnoreCase);
                    // Load silver first if present so gold entries always take precedence.
                    if (File.Exists(silverPath))
                        LoadMisakiJsonInto(silverPath, loaded);
                    LoadMisakiJsonInto(goldPath, loaded);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                ClearCache(british);
                return null;
            }

            lock (_gate)
            {
                if (british)
                {
                    _gbDict = loaded;
                    _gbLoadedStamp = loaded is not null ? stamp : null;
                    return _gbDict;
                }
                else
                {
                    _usDict = loaded;
                    _usLoadedStamp = loaded is not null ? stamp : null;
                    return _usDict;
                }
            }
        }
        finally
        {
            loadGate.Release();
        }
    }

    private void ClearCache(bool british)
    {
        lock (_gate)
        {
            if (british)
            {
                _gbDict = null;
                _gbLoadedStamp = null;
            }
            else
            {
                _usDict = null;
                _usLoadedStamp = null;
            }
        }
    }

    private (bool HasRequired, long Stamp) ProbeEnFiles(bool british)
    {
        string goldPath = Path.Combine(_lexiconsDir!, british ? GbGoldFileName : UsGoldFileName);
        if (!TryFileStamp(goldPath, out long goldStamp))
            return (false, 0);

        string silverPath = Path.Combine(_lexiconsDir!, british ? GbSilverFileName : UsSilverFileName);
        long silverStamp = TryFileStamp(silverPath, out long ss) ? ss : 0;
        return (true, unchecked(goldStamp * 31 + silverStamp));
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

    /// <summary>
    /// Parse a Misaki JSON lexicon (<c>us_gold.json</c> / <c>gb_gold.json</c>) where each
    /// entry maps a word either directly to an IPA string or to a POS dictionary containing
    /// a <c>"DEFAULT"</c> pronunciation.
    /// </summary>
    public static void LoadMisakiJsonInto(string path, Dictionary<string, string> target)
    {
        using var fs = File.OpenRead(path);
        using var doc = JsonDocument.Parse(fs);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            string? val = null;
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                val = prop.Value.GetString();
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                if (prop.Value.TryGetProperty("DEFAULT", out var def) && def.ValueKind == JsonValueKind.String)
                {
                    val = def.GetString();
                }
                else
                {
                    foreach (var sub in prop.Value.EnumerateObject())
                    {
                        if (sub.Value.ValueKind == JsonValueKind.String)
                        {
                            val = sub.Value.GetString();
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(val)) continue;
            string filtered = KokoroVocab.FilterToVocab(val);
            if (filtered.Length > 0)
                target[prop.Name] = filtered;
        }
    }
}
