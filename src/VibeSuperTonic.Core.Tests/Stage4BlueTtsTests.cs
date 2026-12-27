using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class Stage4BlueTtsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"vst-stage4-core-{Guid.NewGuid():N}");

    public Stage4BlueTtsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string ShippedCatalogDir =>
        Path.Combine(AppContext.BaseDirectory, "Resources");

    // --------------------------------------------------- polyg2p SafeHandle concurrency, fuzz & dispose-race

    [Fact]
    public void Polyg2pLibrary_phonemizes_all_non_Hebrew_languages_when_native_lib_present()
    {
        string? libPath = Polyg2pLibrary.ProbeLibraryPath();
        if (libPath is null) return; // Windows CI or pre-build environment without libpolyg2p.so

        using var poly = new Polyg2pLibrary(libPath, dataDirectory: null);
        Assert.False(poly.IsDisposed);

        foreach (var (lang, text) in new[]
        {
            ("en", "Hello world, this is BlueTTS."),
            ("es", "Hola mundo, buenos días."),
            ("es-419", "Hola amigos, buenas tardes."),
            ("it", "Ciao mondo, come stai?"),
            ("de", "Hallo Welt, guten Morgen."),
            ("ru", "Привет мир, добрый день."),
        })
        {
            string ipa = poly.Phonemize(text, lang);
            Assert.False(string.IsNullOrWhiteSpace(ipa), $"polyg2p returned empty IPA for {lang}");
        }
    }

    [Fact]
    public void Polyg2pLibrary_SafeHandle_survives_16_thread_parallel_stress_deterministically()
    {
        string? libPath = Polyg2pLibrary.ProbeLibraryPath();
        if (libPath is null) return;

        using var poly = new Polyg2pLibrary(libPath, dataDirectory: null);
        string[] samples =
        [
            "The quick brown fox jumps over the lazy dog.",
            "Please verify version 2.4.1 on March 15, 2026.",
            "Hola mundo, la reunión empieza a las nueve.",
            "Guten Morgen! Wie spät ist es heute?",
            "Ciao mondo, questa è una prova in italiano.",
            "Привет мир, это тест на русском языке.",
        ];
        string[] langs = ["en", "en", "es", "de", "it", "ru"];
        string[] expected = Enumerable.Range(0, samples.Length)
            .Select(i => poly.Phonemize(samples[i], langs[i]))
            .ToArray();

        const int threads = 16;
        const int iters = 150;
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();

        Parallel.For(0, threads, t =>
        {
            for (int i = 0; i < iters; i++)
            {
                int idx = (t + i) % samples.Length;
                string got = poly.Phonemize(samples[idx], langs[idx]);
                if (!string.Equals(got, expected[idx], StringComparison.Ordinal))
                {
                    errors.Add($"thread={t} iter={i} idx={idx}: got='{got}' expected='{expected[idx]}'");
                    break;
                }
            }
        });

        Assert.Empty(errors);
    }

    [Fact]
    public void Polyg2pLibrary_SafeHandle_fuzz_inputs_never_crash_or_leak()
    {
        string? libPath = Polyg2pLibrary.ProbeLibraryPath();
        if (libPath is null) return;

        using var poly = new Polyg2pLibrary(libPath, dataDirectory: null);

        string[] fuzzInputs =
        [
            "",
            "   \t\r\n  ",
            "hello\0world\0tail",
            "😀🔥🚀🎉✨",
            "lone high surrogate \uD800 and low \uDC00 end",
            "שלום עולם مرحبا بالعالم 你好世界",
            "((( [[[ {{{ <> \"\" '' ;;; --- ... !!! ???",
            "<en>nested</en> [laugh] {pause}",
            new string('a', 100_000),
            string.Join(" ", Enumerable.Repeat("testing 123!", 500)),
        ];

        foreach (string input in fuzzInputs)
        {
            string res = poly.Phonemize(input, "en");
            Assert.NotNull(res);
        }

        // Unknown language code must fail cleanly with ArgumentException (never segfault or leak).
        Assert.Throws<ArgumentException>(() => poly.Phonemize("Hello world", "zz-unknown"));
    }

    [Fact]
    public async Task Polyg2pLibrary_SafeHandle_concurrent_dispose_during_calls_never_crashes_and_rejects_after()
    {
        string? libPath = Polyg2pLibrary.ProbeLibraryPath();
        if (libPath is null) return;

        for (int round = 0; round < 20; round++)
        {
            var poly = new Polyg2pLibrary(libPath, dataDirectory: null);
            using var start = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, 8).Select(workerIdx => Task.Run(() =>
            {
                _ = workerIdx;
                start.Wait();
                for (int i = 0; i < 40; i++)
                {
                    try
                    {
                        string ipa = poly.Phonemize("The quick brown fox jumps over the lazy dog.", "en");
                        Assert.NotNull(ipa);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            })).ToArray();

            start.Set();
            Thread.SpinWait(500);
            poly.Dispose();
            poly.Dispose(); // double dispose must be idempotent

            await Task.WhenAll(tasks);
            Assert.True(poly.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => poly.Phonemize("after dispose", "en"));
        }
    }

    // --------------------------------------------------- HebrewTextNormalizer

    [Fact]
    public void HebrewTextNormalizer_expands_numbers_dates_times_currency_percent_ratios_phones_and_acronyms()
    {
        // Currency (₪, ש"ח, $, €, £)
        string ils = HebrewTextNormalizer.Normalize("המחיר הוא ₪125.");
        Assert.DoesNotContain("125", ils);
        Assert.Contains("שקלים", ils);

        string shach = HebrewTextNormalizer.Normalize("שילמתי 50 ש\"ח במזומן.");
        Assert.DoesNotContain("50", shach);
        Assert.Contains("חמישים", shach);
        Assert.Contains("שקלים", shach);

        string usd = HebrewTextNormalizer.Normalize("זה עולה $12.50.");
        Assert.DoesNotContain("12", usd);
        Assert.Contains("דולר", usd);

        // Percentages & ratios
        string pct = HebrewTextNormalizer.Normalize("השיפור הוא 75%.");
        Assert.DoesNotContain("75", pct);
        Assert.Contains("אחוז", pct);

        string ratio = HebrewTextNormalizer.Normalize("היחס הוא 16:9.");
        Assert.DoesNotContain("16", ratio);
        Assert.DoesNotContain(":", ratio);

        // Clock time & dates (08:30 -> "שמונה וחצי")
        string time = HebrewTextNormalizer.Normalize("הפגישה בשעה 08:30 בבוקר.");
        Assert.DoesNotContain("08:30", time);
        Assert.Contains("שמונה", time);
        Assert.Contains("וחצי", time);

        string date = HebrewTextNormalizer.Normalize("האירוע ב-15/03/2026.");
        Assert.DoesNotContain("2026", date);
        Assert.Contains("מרץ", date);

        // Israeli phone number
        string phone = HebrewTextNormalizer.Normalize("התקשר ל-050-1234567.");
        Assert.DoesNotContain("050", phone);
        Assert.DoesNotContain("1234567", phone);

        // Acronyms & phonetic geresh preservation
        string acr = HebrewTextNormalizer.Normalize("דובר צה״ל ומנכ\"ל החברה נפגשו.");
        Assert.Contains("צהל", acr);
        Assert.Contains("מנכל", acr);
        Assert.DoesNotContain("צה״ל", acr);
        Assert.DoesNotContain("מנכ\"ל", acr);

        string geresh = HebrewTextNormalizer.Normalize("ניגנו ג׳אז ואכלנו צ׳יפס בז׳אנר חדש.");
        Assert.Contains("ג׳אז", geresh);
        Assert.Contains("צ׳יפס", geresh);
        Assert.Contains("ז׳אנר", geresh);
    }

    [Fact]
    public void HebrewTextNormalizer_expands_proclitics_before_Latin_and_protects_Latin_spans_for_code_switching()
    {
        string mixed = "אני מחבר ל-GPU את iPhone 15 עם Python 3.12 ו-5G ב-100%.";
        string norm = HebrewTextNormalizer.Normalize(mixed, preserveLatinSpans: true);

        // Proclitic ל-GPU -> אל GPU
        Assert.Contains("אל GPU", norm);
        // Protected Latin spans keep their English digits untouched!
        Assert.Contains("iPhone 15", norm);
        Assert.Contains("Python 3.12", norm);
        Assert.Contains("5G", norm);
        // Pure Hebrew percentage IS expanded!
        Assert.DoesNotContain("100%", norm);
        Assert.Contains("אחוז", norm);
    }

    // --------------------------------------------------- BlueTtsIpaText & code-switching offset integrity

    [Fact]
    public void BlueTtsIpaText_normalizes_affricates_Hebrew_r_g_tags_Latin_and_bounds_chunks()
    {
        // Affricate ligatures (tʃ->ʧ, dʒ->ʤ, t͡s->ʦ; plus Hebrew r->ʁ / g->ɡ)
        Assert.Equal("ʧiːz ʤʌʤ ʦaɪt", BlueTtsIpaText.NormalizeIpa("tʃiːz dʒʌdʒ t\u0361saɪt", "en", finalPeriod: false));
        Assert.Equal("ʃalˈom ʁˈuɑχ ɡadˈol", BlueTtsIpaText.NormalizeIpa("ʃalˈom rˈuɑχ gadˈol", "he", finalPeriod: false));

        // TagLatinRuns splits CamelCase BlueTTS -> Blue TTS and wraps English in <en>...</en>
        string tagged = BlueTtsIpaText.TagLatinRuns("אני משתמש ב-BlueTTS על Linux.", "he");
        Assert.Contains("<en>Blue TTS</en>", tagged);
        Assert.Contains("<en>Linux</en>", tagged);

        // Non-Hebrew primary lang does not insert <en> tags.
        Assert.Equal("Hello Linux world.", BlueTtsIpaText.TagLatinRuns("Hello Linux world.", "en"));

        // Long IPA splits cleanly below maxTokens (300) without dropping tokens.
        string longIpa = string.Join(" ", Enumerable.Repeat("həˈloʊ wˈɜːld, ðˈɪs ɪz ə lˈɔŋ sˈɛntəns.", 20));
        var chunks = BlueTtsIpaText.ChunkPhonemes(longIpa, "en", maxTokens: 120);
        Assert.True(chunks.Count >= 4);
        foreach (string ch in chunks)
        {
            Assert.False(string.IsNullOrWhiteSpace(ch));
            Assert.True(ch.Length <= 120, $"Chunk exceeded 120 chars: {ch.Length}");
        }
    }

    [Fact]
    public void BlueTtsAssets_EffectiveMaxChunkTokens_caps_below_tail_click_cliff_and_scales_for_slow_speed()
    {
        // Upstream tts.json declares 300 tokens, which exceeds the ~220-token / ~170-frame
        // end-of-chunk instability cliff. EffectiveMaxChunkTokens must cap at SafeMaxChunkTokens (200).
        Assert.Equal(BlueTtsAssets.SafeMaxChunkTokens, BlueTtsAssets.EffectiveMaxChunkTokens(300, 1.0f));
        Assert.Equal(BlueTtsAssets.SafeMaxChunkTokens, BlueTtsAssets.EffectiveMaxChunkTokens(0, 1.0f));
        Assert.Equal(BlueTtsAssets.SafeMaxChunkTokens, BlueTtsAssets.EffectiveMaxChunkTokens(300, 1.4f));

        // Lower configured caps are respected without inflating them.
        Assert.Equal(150, BlueTtsAssets.EffectiveMaxChunkTokens(150, 1.0f));

        // Slower engine speed expands latent frame count (~1/speed), so the token cap scales down
        // proportionally to keep latent duration safely below the vocoder instability cliff.
        int slowCap = BlueTtsAssets.EffectiveMaxChunkTokens(300, 0.72f);
        Assert.Equal((int)MathF.Floor(BlueTtsAssets.SafeMaxChunkTokens * 0.72f), slowCap);
        Assert.Equal(BlueTtsAssets.MinScaledChunkTokens, BlueTtsAssets.EffectiveMaxChunkTokens(300, 0.25f));

        // Real 265-token semicolon sentence that reproduced the between-sentence click must split
        // cleanly into chunks <= SafeMaxChunkTokens (160) under EffectiveMaxChunkTokens(300, 1.0f).
        string longClauseIpa =
            "aɪ ˈɔːlsoʊ θˈɪŋk sˈʌmwʌn/sˈʌmθɪŋ ˈækʧuəli hˈæz tuː ɹˈʌn ðə daɪnˈæmɪks æt sˈʌm pˈɔɪnt ɪn tˈaɪm tuː sˈiː hˈaʊ jˈuːsfəl ə pɑːɹtˈɪkjələɹ pˈætəɹn (ɔːɹ pɹˈɑːsɛs) ɪz fɔːɹ ə pɑːɹtˈɪkjələɹ tˈæsk; " +
            "aɪ θˈɪŋk ðˈɛɹz ə stɹˈɔŋ kənˈɛkʃən tuː kˌɑːmpjutˈeɪʃənəl ˌɪɹɪdjˌuːsəbˈɪləti hˈɪɹ.";
        Assert.True(BlueTtsIpaText.TaggedLength(longClauseIpa, "en") > BlueTtsAssets.SafeMaxChunkTokens);
        var split = BlueTtsIpaText.ChunkPhonemes(longClauseIpa, "en", BlueTtsAssets.EffectiveMaxChunkTokens(300, 1.0f));
        Assert.True(split.Count >= 2);
        Assert.All(split, ch => Assert.True(BlueTtsIpaText.TaggedLength(ch, "en") <= BlueTtsAssets.SafeMaxChunkTokens));
    }

    [Fact]
    public void Inline_Hebrew_English_code_switching_preserves_SentenceChunker_TextOffsetMap_and_BoundaryPlanner_offsets()
    {
        string source =
            "שלום עולם, אני בודק את BlueTTS על Linux עם Python 3.12! " +
            "הפגישה ב-Zoom מתחילה עכשיו. " +
            "המנוע שומר על מיקום מדויק בתוך הטקסט המקורי.";

        // 1. TextOffsetMap maps cleaned text back to exact UTF-16 source spans with zero <en> tags.
        string cleaned = SpeechTextCleaner.Clean(source, options: null, out TextOffsetMap map);
        Assert.DoesNotContain("<en>", cleaned);
        Assert.DoesNotContain("</en>", cleaned);
        Assert.Equal(cleaned.Length, map.RewrittenLength);

        // 2. SentenceChunker + BoundaryPlanner produce exact non-overlapping, in-bounds source offsets.
        var chunks = SentenceChunker.ChunkWithOffsets(cleaned, maxChars: 240);
        Assert.True(chunks.Count >= 1);

        int prevSourceEnd = 0;
        long streamFrame = 0;
        foreach (var ch in chunks)
        {
            Assert.DoesNotContain("<en>", ch.Text);
            Assert.DoesNotContain("</en>", ch.Text);
            var chainedMap = TextOffsetMap.Chain(ch.Map, map);
            int srcStart = chainedMap.ToSource(0);
            int srcEnd = chainedMap.ToSource(ch.Text.Length);
            Assert.True(srcStart >= prevSourceEnd, "Chunks must remain strictly monotonic in source offsets.");
            Assert.True(srcEnd <= source.Length);
            prevSourceEnd = srcEnd;

            // BoundaryPlanner computes exact intra-chunk boundaries on the unmodified chunk text.
            var events = new List<BoundaryEvent>();
            BoundaryPlanner.PlanChunk(events, ch.Text, chainedMap, sourceBase: 0, chunkFrames: 44100 * 2, streamStartFrame: streamFrame);
            streamFrame += 44100 * 2;
            var words = events.Where(e => e.Kind == BoundaryKind.Word).ToList();
            Assert.True(words.Count >= 3);
            foreach (var w in words)
            {
                Assert.True(w.SourceOffset >= 0 && w.SourceOffset + w.SourceLength <= source.Length);
                string wordSlice = source.Substring(w.SourceOffset, w.SourceLength);
                Assert.DoesNotContain("<en>", wordSlice);
                Assert.DoesNotContain("</en>", wordSlice);
            }

            // BlueTtsIpaText tagging happens strictly inside BlueTTS G2P, never mutating chunk text.
            string tagged = BlueTtsIpaText.TagLatinRuns(ch.Text, "he");
            if (ch.Text.Contains("BlueTTS", StringComparison.Ordinal))
                Assert.Contains("<en>Blue TTS</en>", tagged);
        }
    }

    // --------------------------------------------------- Shipped bluetts-voices.json catalog invariants

    [Fact]
    public void Shipped_bluetts_catalog_is_valid_15_voices_zero_CC_BY_SA_and_hash_pinned()
    {
        var catalog = BlueTtsCatalog.TryLoad(ShippedCatalogDir);
        Assert.NotNull(catalog);
        Assert.Equal(15, catalog!.Voices.Count);

        // All 4 shared packs present.
        foreach (string packId in new[]
        {
            BlueTtsCatalog.Int8DependencyId,
            BlueTtsCatalog.Fp32DependencyId,
            BlueTtsCatalog.HebrewDependencyId,
            BlueTtsCatalog.ClonerDependencyId,
        })
        {
            Assert.True(catalog.SharedDependencies.TryGetValue(packId, out var dep), $"Missing pack {packId}");
            Assert.NotEmpty(dep!.Files);
            Assert.False(string.IsNullOrWhiteSpace(dep.Licence.Name));
            foreach (var f in dep.Files)
            {
                Assert.Equal(64, f.Sha256.Length);
                Assert.True(f.Bytes > 0);
                // ZERO CC-BY-SA lexicons allowed anywhere in the catalog!
                Assert.DoesNotContain("de.lex", f.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("it.lex", f.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("CC-BY-SA", dep.Licence.Name, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Default INT8 pack includes the 4 core ONNX graphs + configs + permissive polyg2p_data (no RenikudPlus, no cloner).
        var int8Files = catalog.SharedDependencies[BlueTtsCatalog.Int8DependencyId].Files.Select(f => f.Name).ToHashSet();
        Assert.Contains("duration_predictor_style.onnx", int8Files);
        Assert.Contains("text_encoder.onnx", int8Files);
        Assert.Contains("vector_estimator.int8.onnx", int8Files);
        Assert.Contains("vocoder.onnx", int8Files);
        Assert.Contains("tts.json", int8Files);
        Assert.Contains("vocab.json", int8Files);
        Assert.Contains("polyg2p_data/en.lex", int8Files);
        Assert.Contains("polyg2p_data/en-large.g2p", int8Files);
        Assert.DoesNotContain("renikud/model_int8.onnx", int8Files);
        Assert.DoesNotContain("reference_encoder.onnx", int8Files);

        // Every voice has safe id, 44.1 kHz, OpenRAIL-M licence, and builds a valid manifest.
        foreach (var v in catalog.Voices)
        {
            Assert.True(StorePath.IsSafeVoiceId(v.Id));
            Assert.Equal(44100, v.SampleRate);
            Assert.Contains("OpenRAIL", v.Licence.Name, StringComparison.OrdinalIgnoreCase);
            var manifest = BlueTtsCatalog.ManifestFor(v, catalog, BlueTtsAssets.PrecisionInt8, includeHebrew: false);
            Assert.Contains(manifest.Files, f => f.Path == $"bluetts/voices/{v.Id}.json");
            Assert.DoesNotContain(manifest.Files, f => f.Path.Contains("renikud", StringComparison.Ordinal));
        }

        // Manifest with includeHebrew=true pulls RenikudPlus on demand.
        var heManifest = BlueTtsCatalog.ManifestFor(catalog.Voices[0], catalog, BlueTtsAssets.PrecisionInt8, includeHebrew: true);
        Assert.Contains(heManifest.Files, f => f.Path == "bluetts/renikud/model_int8.onnx");
    }

    // --------------------------------------------------- BlueTtsVoiceInstaller loopback HTTP, pruning & reclamation

    [Fact]
    public async Task BlueTtsVoiceInstaller_installs_verifies_packs_prunes_failures_and_reclaims_shared_on_last_remove()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/duration_predictor_style.onnx"] = Encoding.UTF8.GetBytes("dp-onnx-bytes"),
            ["/text_encoder.onnx"] = Encoding.UTF8.GetBytes("te-onnx-bytes"),
            ["/vector_estimator.int8.onnx"] = Encoding.UTF8.GetBytes("vf-int8-bytes"),
            ["/vocoder.onnx"] = Encoding.UTF8.GetBytes("voc-onnx-bytes"),
            ["/tts.json"] = Encoding.UTF8.GetBytes("{\"blue_release\":{\"model\":\"blue-v3\"}}"),
            ["/vocab.json"] = Encoding.UTF8.GetBytes("{\"pad_id\":0}"),
            ["/renikud/model_int8.onnx"] = Encoding.UTF8.GetBytes("renikud-int8-bytes"),
            ["/reference_encoder.onnx"] = Encoding.UTF8.GetBytes("ref-enc-bytes"),
            ["/voices/adam.json"] = Encoding.UTF8.GetBytes("{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[0]]]}}"),
            ["/voices/noa.json"] = Encoding.UTF8.GetBytes("{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[1]]]}}"),
        };

        bool failDownloads = false;
        using var server = new LoopbackFileServer(path =>
            failDownloads ? null : payloads.GetValueOrDefault(path));
        string baseUrl = server.BaseUrl;

        BlueTtsCatalogFile MakeFile(string name, string route) => new()
        {
            Name = name,
            Url = baseUrl + route,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(payloads[route])),
            Bytes = payloads[route].Length,
        };

        var catalog = new BlueTtsCatalog
        {
            SharedDependencies = new Dictionary<string, BlueTtsSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [BlueTtsCatalog.Int8DependencyId] = new()
                {
                    Id = BlueTtsCatalog.Int8DependencyId,
                    Name = "BlueTTS V3 INT8",
                    Folder = "bluetts",
                    Precision = "int8",
                    EstimatedRamMb = 475,
                    Licence = new("OpenRAIL-M", "rail", "https://example.invalid"),
                    Files =
                    [
                        MakeFile("duration_predictor_style.onnx", "/duration_predictor_style.onnx"),
                        MakeFile("text_encoder.onnx", "/text_encoder.onnx"),
                        MakeFile("vector_estimator.int8.onnx", "/vector_estimator.int8.onnx"),
                        MakeFile("vocoder.onnx", "/vocoder.onnx"),
                        MakeFile("tts.json", "/tts.json"),
                        MakeFile("vocab.json", "/vocab.json"),
                    ],
                },
                [BlueTtsCatalog.HebrewDependencyId] = new()
                {
                    Id = BlueTtsCatalog.HebrewDependencyId,
                    Name = "RenikudPlus",
                    Folder = "bluetts",
                    EstimatedRamMb = 297,
                    Licence = new("Apache-2.0", "permissive", "https://example.invalid"),
                    Files = [MakeFile("renikud/model_int8.onnx", "/renikud/model_int8.onnx")],
                },
                [BlueTtsCatalog.ClonerDependencyId] = new()
                {
                    Id = BlueTtsCatalog.ClonerDependencyId,
                    Name = "Reference Encoder",
                    Folder = "bluetts",
                    Licence = new("MIT", "permissive", "https://example.invalid"),
                    Files = [MakeFile("reference_encoder.onnx", "/reference_encoder.onnx")],
                },
            },
            Voices =
            [
                new BlueTtsCatalogVoice
                {
                    Id = "adam", Name = "Adam", Language = "en",
                    Licence = new("OpenRAIL-M", "rail", "https://example.invalid"),
                    Files = [MakeFile("adam.json", "/voices/adam.json")],
                },
                new BlueTtsCatalogVoice
                {
                    Id = "noa", Name = "Noa", Language = "he",
                    Licence = new("OpenRAIL-M", "rail", "https://example.invalid"),
                    Files = [MakeFile("noa.json", "/voices/noa.json")],
                },
            ],
        };

        string modelsRoot = Path.Combine(_root, "models");
        var installer = new BlueTtsVoiceInstaller(modelsRoot);

        // 1. Failed first install leaves ZERO orphan files behind.
        failDownloads = true;
        var failed = await installer.InstallAsync(catalog.Voices[0], catalog, null, null, CancellationToken.None);
        Assert.False(failed.Ok);
        Assert.False(installer.IsModelInstalled());
        Assert.Empty(installer.Installed());

        // 2. Successful install of adam (EN-only: Hebrew pack & cloner remain absent!).
        failDownloads = false;
        var ok1 = await installer.InstallAsync(catalog.Voices[0], catalog, null, null, CancellationToken.None);
        Assert.True(ok1.Ok, ok1.Message);
        Assert.True(installer.IsInstalled("adam"));
        Assert.False(installer.HasHebrewPack);
        Assert.False(installer.HasReferenceEncoder);

        // 3. On-demand Hebrew pack & Stage 4B cloner pack install cleanly.
        var okHe = await installer.InstallHebrewPackAsync(catalog, null, null, CancellationToken.None);
        Assert.True(okHe.Ok, okHe.Message);
        Assert.True(installer.HasHebrewPack);

        var okCloner = await installer.InstallClonerAsync(catalog, null, null, CancellationToken.None);
        Assert.True(okCloner.Ok, okCloner.Message);
        Assert.True(installer.HasReferenceEncoder);

        // 4. Install second voice noa; removing adam keeps shared weights; removing noa reclaims entire bluetts folder!
        var ok2 = await installer.InstallAsync(catalog.Voices[1], catalog, null, null, CancellationToken.None);
        Assert.True(ok2.Ok, ok2.Message);
        Assert.Equal(["adam", "noa"], installer.Installed());

        var rm1 = installer.Remove("bluetts:adam");
        Assert.True(rm1.Ok);
        Assert.True(installer.IsModelInstalled());
        Assert.Equal(["noa"], installer.Installed());

        var rm2 = installer.Remove("bluetts:noa");
        Assert.True(rm2.Ok);
        Assert.False(installer.IsModelInstalled());
        Assert.False(Directory.Exists(installer.StoreRoot));
    }

    [Fact]
    public void CtlArgs_and_Protocol_handle_voice_clone_and_BlueTTS_pack_flags()
    {
        var parsed = CtlArgs.Parse(["voice", "clone", "my_voice", "/tmp/ref.wav", "--accept-licence"]);
        Assert.Equal(CtlOutcome.Run, parsed.Outcome);
        Assert.Equal(RequestVerb.VoiceClone, parsed.Verb);
        Assert.Equal("my_voice", parsed.VoiceSubject);
        Assert.Equal("/tmp/ref.wav", parsed.Positional[1]);
        Assert.True(parsed.AcceptLicence);

        // Missing wav path fails cleanly.
        var bad = CtlArgs.Parse(["voice", "clone", "my_voice"]);
        Assert.Equal(CtlOutcome.Error, bad.Outcome);

        // Protocol round-trip preserves BlueTtsHebrewInstalled / BlueTtsClonerInstalled.
        var payload = new VoicesPayload([], [], "/tmp/models", BlueTtsHebrewInstalled: true, BlueTtsClonerInstalled: false);
        string json = JsonSerializer.Serialize(new Response { Ok = true, Voices = payload }, ProtocolJson.Default.Response);
        var back = JsonSerializer.Deserialize(json, ProtocolJson.Default.Response);
        Assert.NotNull(back?.Voices);
        Assert.True(back!.Voices!.BlueTtsHebrewInstalled);
        Assert.False(back.Voices.BlueTtsClonerInstalled);
    }

    // --------------------------------------------------- Audit regressions (H3, H5, M1, M4, L1, L3)

    [Fact]
    public void H3_HebrewTextNormalizer_is_immune_to_PUA_sentinel_collision_and_amplification_DoS()
    {
        // Pre-existing PUA sentinels must NOT expand into placeholders[0].
        string tricky = "שלום \uE000\uE010\uE001 hello";
        string norm = HebrewTextNormalizer.Normalize(tricky, preserveLatinSpans: true);
        Assert.Equal("שלום \uE000\uE010\uE001 hello", norm);

        // 2,000 PUA sentinels + 10 KB Latin token must stay O(N), never amplifying to 20 MB.
        string payload = string.Concat(Enumerable.Repeat("\uE000\uE010\uE001", 2000)) + " " + new string('A', 10_000);
        string outStr = HebrewTextNormalizer.Normalize(payload, preserveLatinSpans: true);
        Assert.True(outStr.Length < payload.Length + 1024, $"Unexpected expansion: {outStr.Length}");
    }

    [Fact]
    public void M4_HebrewTextNormalizer_and_BlueTtsIpaText_do_not_backtrack_on_unclosed_angle_tags()
    {
        string evil = string.Concat(Enumerable.Repeat("<a>", 4000)) + " שלום Linux";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string norm = HebrewTextNormalizer.Normalize(evil, preserveLatinSpans: true);
        string tagged = BlueTtsIpaText.TagLatinRuns(evil, "he");
        var spans = BlueTtsIpaText.SplitInlineSpans(tagged, "he");
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Regex took {sw.ElapsedMilliseconds} ms (possible backtracking)");
        Assert.Contains("Linux", norm);
        Assert.Contains(spans, s => s.Lang == "en" && s.Text == "Linux");
    }

    [Fact]
    public void L3_HebrewTextNormalizer_uses_post_nominal_agreement_for_singular_one_plus_noun()
    {
        Assert.Equal("יום אחד", HebrewTextNormalizer.Normalize("1 יום"));
        Assert.Equal("שעה אחת", HebrewTextNormalizer.Normalize("1 שעה"));
    }

    [Fact]
    public void M1_BlueTtsIpaText_ChunkPhonemes_preserves_surrogate_pairs_without_dropping_chars()
    {
        // Non-emoji astral plane surrogate pair (U+10400 Deseret Letter Long I: D801 DC00)
        // so StripEmoji preserves it and ChunkPhonemes hard-slices across the surrogate boundary.
        string astral = "\U00010400";
        string word = string.Concat(Enumerable.Repeat(astral, 40)); // 80 UTF-16 chars
        // Force odd sliceMax = 25 (maxTokens = 35, overhead = 10 -> sliceMax = 25 -> hits mid-surrogate!)
        var chunks = BlueTtsIpaText.ChunkPhonemes(word, "en", maxTokens: 35);
        Assert.True(chunks.Count >= 3);
        foreach (string ch in chunks)
        {
            Assert.False(char.IsLowSurrogate(ch[0]), "Orphaned low surrogate at start of chunk");
            Assert.False(char.IsHighSurrogate(ch[^1]), "Orphaned high surrogate at end of chunk");
        }
        Assert.Equal(word, string.Concat(chunks));
    }

    [Fact]
    public void L1_BlueTtsIpaText_EncodeTagged_falls_back_to_padId_for_missing_open_and_close_tags()
    {
        var vocab = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["e"] = 10, ["n"] = 11, ["/"] = 12, ["a"] = 13, ["."] = 14,
        };
        long[] ids = BlueTtsIpaText.EncodeTagged("a", "en", vocab, padId: 7);
        // Expected: < e n > a . < / e n > -> [7, 10, 11, 7, 13, 14, 7, 12, 10, 11, 7]
        Assert.Equal(new long[] { 7, 10, 11, 7, 13, 14, 7, 12, 10, 11, 7 }, ids);
    }

    [Fact]
    public void H5_Polyg2pLibrary_catches_panic_from_corrupt_truncated_data_files_instead_of_aborting()
    {
        string? libPath = Polyg2pLibrary.ProbeLibraryPath();
        if (libPath is null) return;

        string badData = Path.Combine(_root, "corrupt_polyg2p_data");
        Directory.CreateDirectory(badData);
        // Craft a magic-matched PGLX header claiming fst_len = 1 MiB in a 24-byte file:
        // triggers a genuine slice out-of-bounds panic in upstream polyg2p::lexicon::from_backing!
        byte[] corruptLex = new byte[24];
        Encoding.ASCII.GetBytes("PGLX").CopyTo(corruptLex, 0);
        BitConverter.GetBytes(1u).CopyTo(corruptLex, 4);
        BitConverter.GetBytes(1024UL * 1024UL).CopyTo(corruptLex, 8);
        File.WriteAllBytes(Path.Combine(badData, "en.lex"), corruptLex);

        using var poly = new Polyg2pLibrary(libPath, badData);
        // Must throw clean managed exception (from NULL return via catch_unwind), NEVER SIGABRT!
        Assert.Throws<ArgumentException>(() => poly.Phonemize("hello world", "en"));
    }

    private sealed class LoopbackFileServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public LoopbackFileServer(Func<string, byte[]?> handler)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _loop = Task.Run(() => ServeAsync(handler, _cts.Token));
        }

        private async Task ServeAsync(Func<string, byte[]?> handler, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client, handler, ct), ct);
            }
        }

        private static async Task HandleClientAsync(TcpClient client, Func<string, byte[]?> handler, CancellationToken ct)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
            {
                string? requestLine = await reader.ReadLineAsync(ct);
                if (string.IsNullOrEmpty(requestLine)) return;
                while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }

                string[] parts = requestLine.Split(' ');
                string route = parts.Length >= 2 ? parts[1] : "/";
                byte[]? body = handler(route);
                if (body is null)
                {
                    byte[] hdr = Encoding.ASCII.GetBytes("HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(hdr, ct);
                    return;
                }

                byte[] okHdr = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(okHdr, ct);
                await stream.WriteAsync(body, ct);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }
}
