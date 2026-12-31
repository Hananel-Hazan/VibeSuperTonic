using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class Stage1PhonikudTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage1-core-{Guid.NewGuid():N}");

    public Stage1PhonikudTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ------------------------------------ WordPieceTokenizer char-level Split mode

    private const string PhonikudStyleTokenizerJson = """
    {
      "normalizer": {
        "type": "Sequence",
        "normalizers": [
          { "type": "NFKC" },
          { "type": "Lowercase" },
          { "type": "StripAccents" },
          { "type": "Replace", "pattern": { "String": "<foreign>" }, "content": "[UNK]" },
          { "type": "Replace", "pattern": { "Regex": "[^\u0590-\u05ff\u0000-\u007f]+" }, "content": "[UNK]" }
        ]
      },
      "pre_tokenizer": {
        "type": "Split",
        "pattern": { "Regex": "(\\[UNK\\]|[\\s\\S])" },
        "behavior": "Removed",
        "invert": true
      },
      "added_tokens": [
        { "id": 0, "content": "[UNK]", "special": true },
        { "id": 1, "content": "[CLS]", "special": true },
        { "id": 2, "content": "[SEP]", "special": true },
        { "id": 3, "content": "[PAD]", "special": true }
      ],
      "model": {
        "type": "WordPiece",
        "unk_token": "[UNK]",
        "continuing_subword_prefix": "##",
        "max_input_chars_per_word": 100,
        "vocab": {
          "[UNK]": 0, "[CLS]": 1, "[SEP]": 2, "[PAD]": 3,
          " ": 10, "!": 11, "a": 12, "b": 13, "f": 14, "i": 15,
          "ש": 20, "ל": 21, "ו": 22, "ם": 23, "ב": 24, "״": 25, "׳": 26
        }
      }
    }
    """;

    [Fact]
    public void WordPieceTokenizer_char_level_Split_preserves_whitespace_and_exact_offsets()
    {
        var tok = WordPieceTokenizer.FromTokenizerJson(PhonikudStyleTokenizerJson);
        Assert.True(tok.CharLevelSplit);

        var encoded = tok.EncodeWithOffsets("שלום! A<foreign>b 😀 בּ", addSpecialTokens: true);
        Assert.Equal(1, encoded[0].Id);   // [CLS]
        Assert.Equal(-1, encoded[0].Start);
        Assert.Equal(2, encoded[^1].Id);  // [SEP]

        // "שלום! " -> ids 20,21,22,23,11,10 with 1-char UTF-16 spans
        Assert.Equal(20, encoded[1].Id); Assert.Equal((0, 1), (encoded[1].Start, encoded[1].End));
        Assert.Equal(10, encoded[6].Id); Assert.Equal((5, 6), (encoded[6].Start, encoded[6].End));
        // "A" lowercased to "a" (id 12)
        Assert.Equal(12, encoded[7].Id); Assert.Equal((6, 7), (encoded[7].Start, encoded[7].End));
        // "<foreign>" collapsed to [UNK] (id 0) spanning its original slice
        Assert.Equal(0, encoded[8].Id);  Assert.Equal((7, 16), (encoded[8].Start, encoded[8].End));
        // "b" (id 13)
        Assert.Equal(13, encoded[9].Id); Assert.Equal((16, 17), (encoded[9].Start, encoded[9].End));
        // "😀" (UTF-16 surrogate pair length 2) collapsed to [UNK] spanning 2 UTF-16 code units
        var emojiTok = encoded[11];
        Assert.Equal(0, emojiTok.Id);
        Assert.Equal(2, emojiTok.End - emojiTok.Start);
        // "בּ" (U+FB31 BET WITH DAGESH) -> NFKC "ב\u05BC" -> StripAccents "ב" (id 24)
        Assert.Equal(24, encoded[^2].Id);
        Assert.Equal(1, encoded[^2].End - encoded[^2].Start);
    }

    // ----------------------------------------- PiperVoiceConfig phonikud support

    [Fact]
    public void PiperVoiceConfig_parses_phonikud_with_scalar_id_map_and_top_level_lang_code()
    {
        const string json = """
        {
          "engine": "piper",
          "phoneme_type": "phonikud",
          "lang_code": "he-IL",
          "audio": { "sample_rate": 22050 },
          "num_speakers": 1,
          "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
          "phoneme_id_map": {
            "_": 0,
            "^": 1,
            "$": 2,
            " ": 3,
            "ʃ": 96,
            "a": [14]
          }
        }
        """;

        var cfg = PiperVoiceConfig.Parse(json);
        Assert.True(cfg.IsPhonikud);
        Assert.Equal(PiperVoiceConfig.PhonikudPhonemeType, cfg.PhonemeType);
        Assert.Equal("", cfg.EspeakVoice);
        Assert.Equal("he-IL", cfg.LanguageCode);
        Assert.Equal(22050, cfg.SampleRate);
        Assert.Equal([96], cfg.PhonemeIdMap["ʃ"]);
        Assert.Equal([14], cfg.PhonemeIdMap["a"]);
    }

    [Fact]
    public void PiperVoiceConfig_still_refuses_unknown_phoneme_type()
    {
        const string json = """
        {
          "phoneme_type": "text",
          "audio": { "sample_rate": 22050 },
          "espeak": { "voice": "uk" },
          "phoneme_id_map": { "_": [0], "^": [1], "$": [2] }
        }
        """;

        var ex = Assert.Throws<InvalidDataException>(() => PiperVoiceConfig.Parse(json));
        Assert.Contains("espeak", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("phonikud", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ----------------------------------------- PiperCalibrator Hebrew probe text

    [Fact]
    public void PiperCalibrator_selects_Hebrew_probe_for_Phonikud_and_Hebrew_voices()
    {
        const string phonikudJson = """
        {
          "phoneme_type": "phonikud",
          "lang_code": "he-IL",
          "audio": { "sample_rate": 22050 },
          "phoneme_id_map": { "_": 0, "^": 1, "$": 2 }
        }
        """;
        var pkCfg = PiperVoiceConfig.Parse(phonikudJson);

        Assert.Equal(PiperCalibrator.HebrewProbeText, PiperCalibrator.ProbeTextFor(pkCfg));
        Assert.Equal(PiperCalibrator.HebrewProbeText, PiperCalibrator.ProbeTextFor(null, "he_IL-shaul-phonikud"));
        Assert.Equal(PiperCalibrator.HebrewProbeText, PiperCalibrator.ProbeTextForLanguage("he_IL"));
        Assert.Equal(PiperCalibrator.HebrewProbeText, PiperCalibrator.ProbeTextForLanguage("he"));
        Assert.Equal(PiperCalibrator.ProbeText, PiperCalibrator.ProbeTextForLanguage("en_US"));
        Assert.Contains('ש', PiperCalibrator.HebrewProbeText);
        Assert.DoesNotContain("quick brown fox", PiperCalibrator.HebrewProbeText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ru_RU")]
    [InlineData("uk_UA")]
    [InlineData("ar_JO")]
    [InlineData("zh_CN")]
    public void PiperCalibrator_ProbeTextForLanguage_returns_native_script_probe_for_non_English_languages(string languageCode)
    {
        string probe = PiperCalibrator.ProbeTextForLanguage(languageCode);
        Assert.NotEqual(PiperCalibrator.ProbeText, probe);
        Assert.Contains(probe, ch => ch > 0x7F);
    }

    // --------------------------------------------------- PhonikudG2p rule engine

    [Theory]
    [InlineData("שְׁלוֹם עוֹלָם!", "ʃlˈom ʔolˈam!")]
    [InlineData("צַ֫הַ״ל", "tsˈahal")]
    [InlineData("גֵ׳אז", "dʒˈez")]
    [InlineData("זַ׳אנֶר", "ʒanˈeʁ")]
    [InlineData("צִ׳יפְּס", "tʃˈips")]
    [InlineData("בַּ֫יִת", "bˈajit")]
    [InlineData("ר֫וּחַ", "ʁˈuaχ")]
    [InlineData("שִׂמְחָה", "simχˈa")]
    [InlineData("פינגוין", "pinguwˈin")]
    [InlineData("50 ₪", "χamiʃˈim ʃˈekel")]
    [InlineData("3.14", "ʃalˈoʃ nekudˈa ʔaχˈat ʔˈaʁba")]
    [InlineData("14:30", "ʃnajˈim veʃloʃˈim  dakˈot")]
    public void PhonikudG2p_phonemizes_Hebrew_FST_and_expander_cases_accurately(string input, string expected)
    {
        Assert.Equal(expected, PhonikudG2p.Phonemize(input));
    }

    [Fact]
    public void PhonikudG2p_handles_dates_negatives_hyperphonemes_and_sentence_splitting()
    {
        string datePhon = PhonikudG2p.Phonemize("2026-12-25");
        Assert.Contains("detsembeʁ", datePhon.Replace("ˈ", ""));

        string negPhon = PhonikudG2p.Phonemize("-5");
        Assert.Contains("mˈinus", negPhon);

        string hyper = PhonikudG2p.Phonemize("[שלום](/ʃaˈlom/)");
        Assert.Equal("ʃaˈlom", hyper);

        var split = PhonikudG2p.ToSentenceSymbols("ʃlˈom! mˈa koʁˈe? tˈov.");
        Assert.Equal(3, split.Count);
        Assert.Equal("ʃlˈom!", string.Concat(split[0]));
        Assert.Equal("mˈa koʁˈe?", string.Concat(split[1]));
        Assert.Equal("tˈov.", string.Concat(split[2]));

        Assert.Empty(PhonikudG2p.ToSentenceSymbols("   "));
        Assert.Equal("", PhonikudG2p.Phonemize(""));
    }

    [Fact]
    public void PhonikudG2p_survives_hostile_inputs_without_throwing()
    {
        Assert.Equal("", PhonikudG2p.Phonemize("😀🎉🔥\u200F\u200E\0"));
        string huge = string.Concat(Enumerable.Repeat("שָׁלוֹם עוֹלָם ", 500));
        string result = PhonikudG2p.Phonemize(huge);
        Assert.NotEmpty(result);
    }

    // ----------------------------------------- Shipped catalog & shared deps

    [Fact]
    public void Shipped_catalog_includes_he_IL_shaul_phonikud_and_pinned_shared_phonikud_dependency()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Resources");
        var catalog = PiperCatalog.TryLoad(path)!;
        Assert.NotNull(catalog);

        var shaul = catalog.Find("he_IL-shaul-phonikud");
        Assert.NotNull(shaul);
        Assert.True(shaul!.IsPhonikud);
        Assert.Equal("", shaul.EspeakVoice);
        Assert.Equal("he_IL", shaul.Language.Code);
        Assert.Equal(22050, shaul.SampleRate);
        Assert.True(shaul.Licence.IsNonCommercial);
        Assert.Contains(PhonikudAssets.DependencyId, shaul.SharedDependencies);

        Assert.True(catalog.SharedDependencies.TryGetValue(PhonikudAssets.DependencyId, out var dep));
        Assert.Equal(PhonikudAssets.FolderName, dep!.Folder);
        Assert.Contains(dep.Files, f => f.Name == PhonikudAssets.ModelFileName && f.Sha256.Length == 64);
        Assert.Contains(dep.Files, f => f.Name == PhonikudAssets.TokenizerFileName && f.Sha256.Length == 64);
        Assert.Equal(EngineCapabilities.Piper.EstimatedRamMb() + dep.EstimatedRamMb, catalog.EstimatedRamMb(shaul));

        // Manifest ordering: shared deps FIRST, then voice .onnx, then voice .onnx.json LAST.
        var manifest = PiperCatalog.ManifestFor(shaul, PiperVoiceInstaller.StoreFolderName, catalog);
        Assert.Equal(4, manifest.Files.Count);
        Assert.StartsWith("phonikud/", manifest.Files[0].Path);
        Assert.StartsWith("phonikud/", manifest.Files[1].Path);
        Assert.Equal("piper/he_IL-shaul-phonikud/he_IL-shaul-phonikud.onnx", manifest.Files[2].Path);
        Assert.Equal("piper/he_IL-shaul-phonikud/he_IL-shaul-phonikud.onnx.json", manifest.Files[3].Path);
    }

    [Fact]
    public void PiperCatalog_drops_shared_dependencies_with_path_traversal_and_voices_referencing_them()
    {
        const string hostile = """
        {
          "version": "1",
          "sharedDependencies": {
            "evil": {
              "id": "evil",
              "folder": "../escape",
              "files": [ { "name": "x.onnx", "url": "https://h/x", "sha256": "aa", "bytes": 10 } ]
            }
          },
          "voices": [
            {
              "id": "he_IL-evil-phonikud",
              "name": "evil",
              "quality": "phonikud",
              "phonemeType": "phonikud",
              "espeakVoice": "",
              "sharedDependencies": ["evil"],
              "language": { "code": "he_IL", "english": "Hebrew", "native": "עברית", "country": "Israel" },
              "sampleRate": 22050,
              "licence": { "name": "MIT", "class": "public", "url": "https://h" },
              "files": [
                { "name": "he_IL-evil-phonikud.onnx", "url": "https://h/a", "sha256": "aa", "bytes": 10 },
                { "name": "he_IL-evil-phonikud.onnx.json", "url": "https://h/b", "sha256": "bb", "bytes": 10 }
              ]
            }
          ]
        }
        """;

        var c = PiperCatalog.TryParse(hostile)!;
        Assert.Empty(c.SharedDependencies);
        Assert.Empty(c.Voices);
    }

    [Fact]
    public async Task PiperVoiceInstaller_installs_shared_phonikud_dep_and_removes_it_only_when_last_phonikud_voice_removed()
    {
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(models);

        byte[] pkModelBytes = Encoding.UTF8.GetBytes("fake-phonikud-onnx");
        byte[] pkTokBytes = Encoding.UTF8.GetBytes("{\"model\":{\"type\":\"WordPiece\"}}");
        byte[] voice1Onnx = Encoding.UTF8.GetBytes("fake-shaul-onnx");
        byte[] voice1Json = Encoding.UTF8.GetBytes("""
            { "phoneme_type": "phonikud", "lang_code": "he-IL", "audio": { "sample_rate": 22050 }, "phoneme_id_map": { "_": 0, "^": 1, "$": 2 } }
            """);

        static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

        var catalog = new PiperCatalog
        {
            SharedDependencies = new Dictionary<string, PiperSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [PhonikudAssets.DependencyId] = new()
                {
                    Id = PhonikudAssets.DependencyId,
                    Folder = PhonikudAssets.FolderName,
                    EstimatedRamMb = 640,
                    Files =
                    [
                        new() { Name = PhonikudAssets.ModelFileName, Url = "https://example.test/pk.onnx", Sha256 = Sha(pkModelBytes), Bytes = pkModelBytes.Length },
                        new() { Name = PhonikudAssets.TokenizerFileName, Url = "https://example.test/tok.json", Sha256 = Sha(pkTokBytes), Bytes = pkTokBytes.Length },
                    ],
                },
            },
        };

        var voice1 = new PiperCatalogVoice
        {
            Id = "he_IL-shaul-phonikud",
            Name = "shaul",
            Quality = "phonikud",
            PhonemeType = "phonikud",
            SampleRate = 22050,
            SharedDependencies = [PhonikudAssets.DependencyId],
            Licence = new("CC BY-NC 4.0", "nc", "https://example.test"),
            Files =
            [
                new() { Name = "he_IL-shaul-phonikud.onnx", Url = "https://example.test/v1.onnx", Sha256 = Sha(voice1Onnx), Bytes = voice1Onnx.Length },
                new() { Name = "he_IL-shaul-phonikud.onnx.json", Url = "https://example.test/v1.json", Sha256 = Sha(voice1Json), Bytes = voice1Json.Length },
            ],
        };
        catalog.Voices.Add(voice1);

        // Pre-populate files via a fake downloader hook by writing verified bytes before EnsureAllAsync verifies them.
        var installer = new PiperVoiceInstaller(models, manifest =>
        {
            foreach (var entry in manifest.Files)
            {
                string dest = StorePath.Under(models, entry.Path)!;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                byte[] payload = entry.Path switch
                {
                    "phonikud/phonikud-1.0.int8.onnx" => pkModelBytes,
                    "phonikud/tokenizer.json" => pkTokBytes,
                    "piper/he_IL-shaul-phonikud/he_IL-shaul-phonikud.onnx" => voice1Onnx,
                    "piper/he_IL-shaul-phonikud/he_IL-shaul-phonikud.onnx.json" => voice1Json,
                    _ => throw new InvalidOperationException(entry.Path),
                };
                File.WriteAllBytes(dest, payload);
            }
            return new ModelDownloader(models, manifest, maxConcurrency: 1);
        });

        var installed = await installer.InstallAsync(voice1, log: null, bytes: null, CancellationToken.None, catalog);
        Assert.True(installed.Ok, installed.Message);
        Assert.True(installer.IsInstalled("he_IL-shaul-phonikud"));
        Assert.True(PhonikudAssets.IsInstalled(models));

        // Add a second Phonikud voice on disk -> removing the first must KEEP models/phonikud/.
        string voice2Dir = Path.Combine(models, "piper", "he_IL-second-phonikud");
        Directory.CreateDirectory(voice2Dir);
        File.WriteAllBytes(Path.Combine(voice2Dir, "he_IL-second-phonikud.onnx"), voice1Onnx);
        File.WriteAllBytes(Path.Combine(voice2Dir, "he_IL-second-phonikud.onnx.json"), voice1Json);

        var rm1 = installer.Remove("he_IL-shaul-phonikud");
        Assert.True(rm1.Ok);
        Assert.True(PhonikudAssets.IsInstalled(models), "shared phonikud must stay while a second Phonikud voice exists");

        // Removing the LAST Phonikud voice reclaims models/phonikud/.
        var rm2 = installer.Remove("he_IL-second-phonikud");
        Assert.True(rm2.Ok);
        Assert.False(Directory.Exists(PhonikudAssets.DirectoryFor(models)));
    }

    [Fact]
    public void WordPieceTokenizer_and_PhonikudG2p_survive_unpaired_UTF16_surrogates_and_large_decimals()
    {
        var charTok = WordPieceTokenizer.FromTokenizerJson(PhonikudStyleTokenizerJson);
        string withHighSurrogate = "שלום \uD83D עולם";
        string withLowSurrogate = "שלום \uDE00 עולם";

        var encodedHigh = charTok.EncodeWithOffsets(withHighSurrogate, addSpecialTokens: true);
        Assert.True(encodedHigh.Count >= 2);
        var encodedLow = charTok.EncodeWithOffsets(withLowSurrogate, addSpecialTokens: true);
        Assert.True(encodedLow.Count >= 2);

        // Standard BERT WordPiece with stripAccents: true must also survive lone surrogates.
        var bertTok = new WordPieceTokenizer(
            new Dictionary<string, int> { ["[UNK]"] = 0, ["hello"] = 1, ["world"] = 2 },
            lowercase: true,
            stripAccents: true);
        var bertEncoded = bertTok.EncodeWithOffsets("hello \uD83D world");
        Assert.Contains(bertEncoded, t => t.Token == "hello");
        Assert.Contains(bertEncoded, t => t.Token == "world");

        // PhonikudG2p.Normalize and Phonemize must not throw ArgumentException on lone surrogates.
        string norm = PhonikudG2p.Normalize(withHighSurrogate);
        Assert.NotEmpty(norm);
        string phon = PhonikudG2p.Phonemize("שְׁלוֹם \uD83D עוֹלָם");
        Assert.Contains("ʃlˈom", phon);
        Assert.Contains("ʔolˈam", phon);

        // Large decimal (> long.MaxValue) must expand cleanly without long truncation overflow.
        string bigDecimal = PhonikudG2p.Phonemize("10000000000000000000.5");
        Assert.Contains("nekudˈa", bigDecimal);
        Assert.Contains("χamˈeʃ", bigDecimal);
    }

    [Fact]
    public async Task PiperVoiceInstaller_failed_shared_dep_prunes_voice_and_mirror_failover_succeeds_over_HTTP()
    {
        byte[] pkModelBytes = Encoding.UTF8.GetBytes("real-phonikud-onnx-payload");
        byte[] pkTokBytes = Encoding.UTF8.GetBytes("{\"model\":{\"type\":\"WordPiece\"}}");
        byte[] voiceOnnx = Encoding.UTF8.GetBytes("real-shaul-onnx-payload");
        byte[] voiceJson = Encoding.UTF8.GetBytes("""
            { "phoneme_type": "phonikud", "lang_code": "he-IL", "audio": { "sample_rate": 22050 }, "phoneme_id_map": { "_": 0, "^": 1, "$": 2 } }
            """);
        static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

        var routes = new Dictionary<string, (int Status, byte[] Body)>(StringComparer.Ordinal)
        {
            ["/pk-fail.onnx"] = (503, Encoding.UTF8.GetBytes("unavailable")),
            ["/pk-ok.onnx"] = (200, pkModelBytes),
            ["/tok.json"] = (200, pkTokBytes),
            ["/shaul.onnx"] = (200, voiceOnnx),
            ["/shaul.onnx.json"] = (200, voiceJson),
        };

        using var server = new LoopbackHttpServer(routes);

        // Case 1: Shared dep fails on both primary & mirror, while voice .onnx + .onnx.json succeed.
        // PruneAsync MUST remove piper/he_IL-shaul-phonikud/ so no broken half-installed voice remains.
        string modelsFail = Path.Combine(_root, "models-fail");
        Directory.CreateDirectory(modelsFail);
        var failCatalog = new PiperCatalog
        {
            SharedDependencies = new Dictionary<string, PiperSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                ["customdep"] = new()
                {
                    Id = "customdep",
                    Folder = "customdep",
                    EstimatedRamMb = 640,
                    Files =
                    [
                        new() { Name = PhonikudAssets.ModelFileName, Url = server.Url("/pk-fail.onnx"), Sha256 = Sha(pkModelBytes), Bytes = pkModelBytes.Length },
                        new() { Name = PhonikudAssets.TokenizerFileName, Url = server.Url("/tok.json"), Sha256 = Sha(pkTokBytes), Bytes = pkTokBytes.Length },
                    ],
                },
            },
        };
        var failVoice = new PiperCatalogVoice
        {
            Id = "he_IL-shaul-phonikud",
            Name = "shaul",
            Quality = "phonikud",
            PhonemeType = "phonikud",
            SampleRate = 22050,
            SharedDependencies = ["customdep"],
            Licence = new("CC BY-NC 4.0", "nc", "https://example.test"),
            Files =
            [
                new() { Name = "he_IL-shaul-phonikud.onnx", Url = server.Url("/shaul.onnx"), Sha256 = Sha(voiceOnnx), Bytes = voiceOnnx.Length },
                new() { Name = "he_IL-shaul-phonikud.onnx.json", Url = server.Url("/shaul.onnx.json"), Sha256 = Sha(voiceJson), Bytes = voiceJson.Length },
            ],
        };
        failCatalog.Voices.Add(failVoice);

        // Pre-seed a corrupt file in models/customdep/ to confirm PruneAsync deletes corrupt non-phonikud shared dep files too.
        string customDepDir = Path.Combine(modelsFail, "customdep");
        Directory.CreateDirectory(customDepDir);
        string corruptSharedPath = Path.Combine(customDepDir, PhonikudAssets.ModelFileName);
        File.WriteAllText(corruptSharedPath, "corrupt-bytes");

        var failInstaller = new PiperVoiceInstaller(modelsFail);
        var failRes = await failInstaller.InstallAsync(failVoice, log: null, bytes: null, CancellationToken.None, failCatalog);
        Assert.False(failRes.Ok);
        Assert.False(failInstaller.IsInstalled("he_IL-shaul-phonikud"),
            "Failed shared dependency download must NEVER leave the Phonikud voice marked installed!");
        Assert.False(Directory.Exists(failInstaller.DirectoryFor("he_IL-shaul-phonikud")),
            "Voice directory must be cleaned up when shared dependency failed.");
        Assert.False(File.Exists(corruptSharedPath),
            "Corrupt file in any declared shared dependency folder must be pruned.");
        Assert.True(File.Exists(Path.Combine(customDepDir, PhonikudAssets.TokenizerFileName)),
            "Verified shared dependency file should be preserved for retry.");

        // Case 2: Primary fails (503) for phonikud-1.0.int8.onnx, mirror succeeds (200) -> full install succeeds.
        string modelsMirror = Path.Combine(_root, "models-mirror");
        Directory.CreateDirectory(modelsMirror);
        var mirrorCatalog = new PiperCatalog
        {
            SharedDependencies = new Dictionary<string, PiperSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [PhonikudAssets.DependencyId] = new()
                {
                    Id = PhonikudAssets.DependencyId,
                    Folder = PhonikudAssets.FolderName,
                    EstimatedRamMb = 640,
                    Files =
                    [
                        new()
                        {
                            Name = PhonikudAssets.ModelFileName,
                            Url = server.Url("/pk-fail.onnx"),
                            Mirrors = [server.Url("/pk-ok.onnx")],
                            Sha256 = Sha(pkModelBytes),
                            Bytes = pkModelBytes.Length,
                        },
                        new() { Name = PhonikudAssets.TokenizerFileName, Url = server.Url("/tok.json"), Sha256 = Sha(pkTokBytes), Bytes = pkTokBytes.Length },
                    ],
                },
            },
        };
        var mirrorVoice = new PiperCatalogVoice
        {
            Id = "he_IL-shaul-phonikud",
            Name = "shaul",
            Quality = "phonikud",
            PhonemeType = "phonikud",
            SampleRate = 22050,
            SharedDependencies = [PhonikudAssets.DependencyId],
            Licence = new("CC BY-NC 4.0", "nc", "https://example.test"),
            Files =
            [
                new() { Name = "he_IL-shaul-phonikud.onnx", Url = server.Url("/shaul.onnx"), Sha256 = Sha(voiceOnnx), Bytes = voiceOnnx.Length },
                new() { Name = "he_IL-shaul-phonikud.onnx.json", Url = server.Url("/shaul.onnx.json"), Sha256 = Sha(voiceJson), Bytes = voiceJson.Length },
            ],
        };
        mirrorCatalog.Voices.Add(mirrorVoice);

        var mirrorInstaller = new PiperVoiceInstaller(modelsMirror);
        var mirrorRes = await mirrorInstaller.InstallAsync(mirrorVoice, log: null, bytes: null, CancellationToken.None, mirrorCatalog);
        Assert.True(mirrorRes.Ok, mirrorRes.Message);
        Assert.True(mirrorInstaller.IsInstalled("he_IL-shaul-phonikud"));
        Assert.True(PhonikudAssets.IsInstalled(modelsMirror));
    }

    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Dictionary<string, (int Status, byte[] Body)> _routes;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port { get; }

        public LoopbackHttpServer(Dictionary<string, (int Status, byte[] Body)> routes)
        {
            _routes = routes;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
                {
                    string? requestLine = await reader.ReadLineAsync();
                    if (string.IsNullOrEmpty(requestLine)) return;
                    while (true)
                    {
                        string? header = await reader.ReadLineAsync();
                        if (string.IsNullOrEmpty(header)) break;
                    }

                    string[] parts = requestLine.Split(' ');
                    string path = parts.Length >= 2 ? parts[1] : "/";
                    var (status, body) = _routes.TryGetValue(path, out var hit)
                        ? hit
                        : (404, Encoding.ASCII.GetBytes("not found"));

                    string reason = status == 200 ? "OK" : status == 503 ? "Service Unavailable" : "Not Found";
                    string headers =
                        $"HTTP/1.1 {status} {reason}\r\n" +
                        $"Content-Length: {body.Length}\r\n" +
                        "Connection: close\r\n\r\n";
                    byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
                    await stream.WriteAsync(headerBytes);
                    await stream.WriteAsync(body);
                    await stream.FlushAsync();
                }
            }
            catch { /* client closed */ }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
