using System.Text;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Phase 2 Milestone 2 verification tests for idle dictionary unloading via
/// <see cref="KokoroDictPhonemizer.Invalidate"/>,
/// <see cref="KokoroCjkDictPhonemizer.Invalidate"/>, and
/// <see cref="KokoroCompositePhonemizer.Invalidate"/>.
/// </summary>
public sealed class KokoroDictIdleUnloadTests : IDisposable
{
    private readonly string _lexDir = Path.Combine(
        Path.GetTempPath(), $"vst-kokoro-unload-{Guid.NewGuid():N}");

    public KokoroDictIdleUnloadTests() => Directory.CreateDirectory(_lexDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_lexDir)) Directory.Delete(_lexDir, recursive: true); } catch { }
    }

    private sealed class SpyEspeakPhonemizer : IKokoroPhonemizer
    {
        public int InvalidateCalls { get; private set; }
        public bool SupportsLanguage(string kokoroLanguage) => kokoroLanguage is "es" or "fr-fr";

        public KokoroPhonemization Phonemize(string text, string kokoroLanguage, CancellationToken cancellationToken = default) =>
            new("ola", [new KokoroPhonemeToken(text, 0, text.Length, "ola", false, IsWord: true)]);

        public void Invalidate() => InvalidateCalls++;
    }

    private static void WriteExactStamp(string path, string content, DateTime? preserveUtc = null)
    {
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (preserveUtc is { } dt)
            File.SetLastWriteTimeUtc(path, dt);
    }

    [Fact]
    public void KokoroDictPhonemizer_Invalidate_drops_cache_and_reloads_cleanly_on_demand()
    {
        string usPath = Path.Combine(_lexDir, KokoroDictPhonemizer.UsGoldFileName);
        string gbPath = Path.Combine(_lexDir, KokoroDictPhonemizer.GbGoldFileName);

        // Two payloads with IDENTICAL UTF-8 byte lengths so preserving mtime yields the same file stamp.
        string usV1 = "{\"hello\":\"həloʊ\"}   ";
        string usV2 = "{\"hello\":\"kæt\"}      ";
        Assert.Equal(Encoding.UTF8.GetByteCount(usV1), Encoding.UTF8.GetByteCount(usV2));

        string gbV1 = "{\"hello\":\"hələʊ\"}   ";
        string gbV2 = "{\"hello\":\"dɒɡ\"}      ";
        Assert.Equal(Encoding.UTF8.GetByteCount(gbV1), Encoding.UTF8.GetByteCount(gbV2));

        DateTime fixedUtc = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        WriteExactStamp(usPath, usV1, fixedUtc);
        WriteExactStamp(gbPath, gbV1, fixedUtc);

        var dict = new KokoroDictPhonemizer(_lexDir);
        Assert.Equal("həloʊ", dict.Phonemize("hello", "en-us").Phonemes);
        Assert.Equal("hələʊ", dict.Phonemize("hello", "en-gb").Phonemes);

        // Overwrite with identical length & mtime: cached dictionary stays pinned until Invalidate().
        WriteExactStamp(usPath, usV2, fixedUtc);
        WriteExactStamp(gbPath, gbV2, fixedUtc);
        Assert.Equal("həloʊ", dict.Phonemize("hello", "en-us").Phonemes);

        // Invalidate() must clear both _usDict and _gbDict so the next lookup reloads from disk.
        dict.Invalidate();
        Assert.Equal("kæt", dict.Phonemize("hello", "en-us").Phonemes);
        Assert.Equal("dɒɡ", dict.Phonemize("hello", "en-gb").Phonemes);

        // Deleting lexicon files after Invalidate() reports unavailable cleanly.
        File.Delete(usPath);
        dict.Invalidate();
        Assert.False(dict.IsLexiconAvailable("en-us"));
        Assert.Throws<InvalidOperationException>(() => dict.Phonemize("hello", "en-us"));

        // Restoring file reloads cleanly on demand.
        WriteExactStamp(usPath, usV1, fixedUtc);
        Assert.True(dict.IsLexiconAvailable("en-us"));
        Assert.Equal("həloʊ", dict.Phonemize("hello", "en-us").Phonemes);
    }

    [Fact]
    public void KokoroCjkDictPhonemizer_Invalidate_drops_zh_and_ja_caches_and_reloads_cleanly_on_demand()
    {
        string zhPath = Path.Combine(_lexDir, KokoroCjkDictPhonemizer.ZhPinyinFileName);
        string jaPath = Path.Combine(_lexDir, KokoroCjkDictPhonemizer.JaReadingsFileName);

        // Equal UTF-8 byte lengths for same-stamp reload detection.
        string zhV1 = "U+4E2D: zhong1  # 中\n";
        string zhV2 = "U+4E2D: zhong4  # 中\n";
        Assert.Equal(Encoding.UTF8.GetByteCount(zhV1), Encoding.UTF8.GetByteCount(zhV2));

        string jaV1 = "東京\tとうきょう\n";
        string jaV2 = "東京\tおおさかさ\n";
        Assert.Equal(Encoding.UTF8.GetByteCount(jaV1), Encoding.UTF8.GetByteCount(jaV2));

        DateTime fixedUtc = new(2026, 2, 2, 12, 0, 0, DateTimeKind.Utc);
        WriteExactStamp(zhPath, zhV1, fixedUtc);
        WriteExactStamp(jaPath, jaV1, fixedUtc);

        var cjk = new KokoroCjkDictPhonemizer(_lexDir);
        Assert.Equal("\uAB67ʊ→ŋ", cjk.Phonemize("中", "zh").Phonemes);
        Assert.Equal("toɯkʲoɯ", cjk.Phonemize("東京", "ja").Phonemes);

        // Overwrite with identical length & mtime: cached tables serve old values until Invalidate().
        WriteExactStamp(zhPath, zhV2, fixedUtc);
        WriteExactStamp(jaPath, jaV2, fixedUtc);
        Assert.Equal("\uAB67ʊ→ŋ", cjk.Phonemize("中", "zh").Phonemes);
        Assert.Equal("toɯkʲoɯ", cjk.Phonemize("東京", "ja").Phonemes);

        // Invalidate() clears both zh and ja caches; next call reloads from disk cleanly.
        cjk.Invalidate();
        Assert.Equal("\uAB67ʊ↘ŋ", cjk.Phonemize("中", "zh").Phonemes);
        Assert.Equal("oosakasa", cjk.Phonemize("東京", "ja").Phonemes);

        // Removing files + Invalidate() cleanly disables readiness; restoring recovers.
        File.Delete(zhPath);
        cjk.Invalidate();
        Assert.False(cjk.IsLanguageReady("zh"));
        Assert.Throws<InvalidOperationException>(() => cjk.Phonemize("中", "zh"));

        WriteExactStamp(zhPath, zhV1, fixedUtc);
        Assert.True(cjk.IsLanguageReady("zh"));
        Assert.Equal("\uAB67ʊ→ŋ", cjk.Phonemize("中", "zh").Phonemes);
    }

    [Fact]
    public void KokoroCompositePhonemizer_Invalidate_unloads_english_cjk_and_espeak_and_reloads_on_demand()
    {
        string usPath = Path.Combine(_lexDir, KokoroDictPhonemizer.UsGoldFileName);
        string zhPath = Path.Combine(_lexDir, KokoroCjkDictPhonemizer.ZhPinyinFileName);

        string usV1 = "{\"test\":\"tɛst\"}";
        string usV2 = "{\"test\":\"bɛst\"}";
        Assert.Equal(Encoding.UTF8.GetByteCount(usV1), Encoding.UTF8.GetByteCount(usV2));

        string zhV1 = "U+4E2D: zhong1  # 中\n";
        string zhV2 = "U+4E2D: zhong2  # 中\n";
        Assert.Equal(Encoding.UTF8.GetByteCount(zhV1), Encoding.UTF8.GetByteCount(zhV2));

        DateTime fixedUtc = new(2026, 2, 3, 12, 0, 0, DateTimeKind.Utc);
        WriteExactStamp(usPath, usV1, fixedUtc);
        WriteExactStamp(zhPath, zhV1, fixedUtc);

        var spyEspeak = new SpyEspeakPhonemizer();
        var composite = new KokoroCompositePhonemizer(_lexDir, spyEspeak);

        Assert.Equal("tɛst", composite.Phonemize("test", "en-us").Phonemes);
        Assert.Equal("\uAB67ʊ→ŋ", composite.Phonemize("中", "zh").Phonemes);
        Assert.Equal("ola", composite.Phonemize("hola", "es").Phonemes);

        WriteExactStamp(usPath, usV2, fixedUtc);
        WriteExactStamp(zhPath, zhV2, fixedUtc);

        // Before Invalidate(), cached values remain.
        Assert.Equal("tɛst", composite.Phonemize("test", "en-us").Phonemes);
        Assert.Equal("\uAB67ʊ→ŋ", composite.Phonemize("中", "zh").Phonemes);
        Assert.Equal(0, spyEspeak.InvalidateCalls);

        // Composite Invalidate() propagates to EnglishDict, CjkDict, and espeak phonemizer.
        composite.Invalidate();
        Assert.Equal(1, spyEspeak.InvalidateCalls);
        Assert.Equal("bɛst", composite.Phonemize("test", "en-us").Phonemes);
        Assert.Equal("\uAB67ʊ↗ŋ", composite.Phonemize("中", "zh").Phonemes);
    }
}
