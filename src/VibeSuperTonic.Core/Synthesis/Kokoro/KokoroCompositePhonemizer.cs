namespace VibeSuperTonic.Core.Synthesis.Kokoro;

/// <summary>
/// Unified Kokoro 82M phonemizer dispatcher that enforces strict language boundaries:
/// <list type="bullet">
///   <item><c>zh</c> and <c>ja</c> ALWAYS route exclusively to <see cref="KokoroCjkDictPhonemizer"/>
///   and NEVER touch <c>espeak-ng</c>.</item>
///   <item><c>en-us</c> and <c>en-gb</c> prefer <see cref="KokoroDictPhonemizer"/> when its
///   Apache-2.0 Misaki Gold dictionary is installed (with optional espeak OOV fallback), and
///   otherwise delegate to the espeak phonemizer when available.</item>
///   <item><c>es</c>, <c>fr-fr</c>, <c>hi</c>, <c>it</c>, and <c>pt-br</c> route to the
///   espeak-backed phonemizer (on Linux) or throw an explicit unsupported-language message
///   when running in a pure-MIT build without espeak.</item>
/// </list>
/// </summary>
public sealed class KokoroCompositePhonemizer : IKokoroPhonemizer
{
    private readonly IKokoroPhonemizer? _espeak;
    private readonly KokoroDictPhonemizer _englishDict;
    private readonly KokoroCjkDictPhonemizer _cjkDict;

    public KokoroCompositePhonemizer(
        string? lexiconsDir,
        IKokoroPhonemizer? espeakPhonemizer = null)
        : this(
            new KokoroDictPhonemizer(lexiconsDir, espeakPhonemizer),
            new KokoroCjkDictPhonemizer(lexiconsDir),
            espeakPhonemizer)
    {
    }

    public KokoroCompositePhonemizer(
        KokoroDictPhonemizer englishDict,
        KokoroCjkDictPhonemizer cjkDict,
        IKokoroPhonemizer? espeakPhonemizer = null)
    {
        _englishDict = englishDict ?? throw new ArgumentNullException(nameof(englishDict));
        _cjkDict = cjkDict ?? throw new ArgumentNullException(nameof(cjkDict));
        _espeak = espeakPhonemizer;
    }

    public KokoroDictPhonemizer EnglishDict => _englishDict;
    public KokoroCjkDictPhonemizer CjkDict => _cjkDict;

    /// <summary>Drop cached on-disk lexicon tables so the next lookup reloads from disk.</summary>
    public void Invalidate()
    {
        _englishDict.Invalidate();
        _cjkDict.Invalidate();
        _espeak?.Invalidate();
    }

    public bool SupportsLanguage(string kokoroLanguage)
    {
        string norm = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        if (norm is "zh" or "ja")
            return _cjkDict.IsLanguageReady(norm);
        if (norm is "en-us" or "en-gb")
            return _englishDict.IsLexiconAvailable(norm) || (_espeak?.SupportsLanguage(norm) ?? false);
        return _espeak?.SupportsLanguage(norm) ?? false;
    }

    public KokoroPhonemization Phonemize(
        string text,
        string kokoroLanguage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
            return KokoroPhonemization.Empty;

        string norm = KokoroVocab.NormalizeLanguage(kokoroLanguage);

        // HARD INVARIANT: zh and ja NEVER touch espeak-ng.
        if (norm is "zh" or "ja")
            return _cjkDict.Phonemize(text, norm, cancellationToken);

        // English: prefer Misaki Gold dictionary when installed (works identically on Linux & Windows MIT ZIP),
        // falling back to espeak-ng on Linux if the optional English dict pack has not been downloaded.
        if (norm is "en-us" or "en-gb")
        {
            if (_englishDict.IsLexiconAvailable(norm))
                return _englishDict.Phonemize(text, norm, cancellationToken);
            if (_espeak is not null && _espeak.SupportsLanguage(norm))
                return _espeak.Phonemize(text, norm, cancellationToken);
            return _englishDict.Phonemize(text, norm, cancellationToken); // produces actionable missing-lexicon message
        }

        if (_espeak is not null && _espeak.SupportsLanguage(norm))
            return _espeak.Phonemize(text, norm, cancellationToken);

        throw new InvalidOperationException(
            $"Kokoro language '{norm}' requires espeak-ng, which is not available in this configuration.");
    }
}
