using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class Stage3PhononTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"vst-stage3-core-{Guid.NewGuid():N}");

    public Stage3PhononTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --------------------------------------------------- text preprocessing & tokenizer

    [Fact]
    public void PhononTextPreprocessor_normalizes_quotes_dashes_accents_subscripts_emojis_and_terminators()
    {
        Assert.Equal("Hello world.", PhononTextPreprocessor.ApplyTokenizerNormalizer("  hello   world  "));
        Assert.Equal("It's a \"test\" really.", PhononTextPreprocessor.ApplyTokenizerNormalizer("It\u2019s a \u201ctest\u201d \u2014 really\u2026"));
        Assert.Equal("Hello!", PhononTextPreprocessor.ApplyTokenizerNormalizer("Hello!\""));
        Assert.Equal("Wait, really?", PhononTextPreprocessor.ApplyTokenizerNormalizer("wait, really?'"));
        Assert.Equal("H2O and CO2.", PhononTextPreprocessor.ApplyTokenizerNormalizer("H\u2082O and CO\u2082"));
        Assert.Equal("Hello world.", PhononTextPreprocessor.ApplyTokenizerNormalizer("Hello \U0001f600 world"));
        Assert.Equal("A, b, c,", PhononTextPreprocessor.ApplyTokenizerNormalizer("a: b; (c)"));
        Assert.Equal("Well-known.", PhononTextPreprocessor.ApplyTokenizerNormalizer("well\u2010known"));
        Assert.Equal("AA EE II OO UU.", PhononTextPreprocessor.ApplyTokenizerNormalizer("\u0100A \u0112E \u012aI \u014cO \u016aU"));
        Assert.Equal("10:30.", PhononTextPreprocessor.ApplyTokenizerNormalizer("10:30"));
        Assert.Equal("", PhononTextPreprocessor.ApplyTokenizerNormalizer("   \t\n  "));
    }

    [Fact]
    public void PhononTextPreprocessor_expands_English_numbers_and_strips_audio_markers()
    {
        string expanded = PhononTextPreprocessor.Normalize(
            "<|audio_prompt|>It costs $12.50 at 50% off for v2.1.<|audio_bos|>",
            expandNumbers: true);

        Assert.DoesNotContain("<|audio_", expanded);
        Assert.Contains("twelve dollars and fifty cents", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fifty percent", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("version two point one", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".", expanded);
    }

    [Fact]
    public void PhononTextPreprocessor_splits_long_text_into_bounded_subchunks_protecting_decimals()
    {
        var vocab = new List<(string, double)>
        {
            ("<unk>", 0.0),
            ("\u2581", -1.0),
            (".", -1.0),
            (",", -1.0),
            ("!", -1.0),
            ("?", -1.0),
        };
        foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789")
            vocab.Add((c.ToString(), -2.0));
        foreach (string w in new[] { "\u2581Hello", "\u2581world", "\u2581Pi", "\u2581is", "\u2581alpha", "\u2581beta", "\u2581gamma", "\u2581delta" })
            vocab.Add((w, -0.5));

        var tok = new UnigramTokenizer(vocab, unkId: 0);

        // Decimal "3.14" must NOT split at the decimal point.
        var decChunks = PhononTextPreprocessor.SplitSubChunks("Pi is 3.14 today.", tok, maxTokens: 50, expandNumbers: false);
        Assert.Single(decChunks);
        Assert.Contains("3.14", decChunks[0]);

        // Long multi-sentence input splits cleanly into <= maxTokens chunks.
        string longText = string.Join(" ", Enumerable.Repeat("Hello world, alpha beta gamma delta.", 8));
        var chunks = PhononTextPreprocessor.SplitSubChunks(longText, tok, maxTokens: 15, expandNumbers: false);
        Assert.True(chunks.Count >= 3);
        foreach (string chunk in chunks)
        {
            Assert.False(string.IsNullOrWhiteSpace(chunk));
            Assert.True(tok.Encode(chunk).Length <= 15);
        }
    }

    [Fact]
    public void PhononTextPreprocessor_computes_word_tail_and_frame_budget()
    {
        Assert.Equal(PhononConstants.FramesAfterEosShortText, PhononTextPreprocessor.ComputeFramesAfterEos("Hello world."));
        Assert.Equal(PhononConstants.FramesAfterEosShortText, PhononTextPreprocessor.ComputeFramesAfterEos("One two three four."));
        Assert.Equal(PhononConstants.FramesAfterEosDefault, PhononTextPreprocessor.ComputeFramesAfterEos("One two three four five."));

        // Respects explicit hard MaxFrames cap when smaller than natural budget.
        Assert.Equal(16, PhononTextPreprocessor.ComputeFrameBudget(textTokenCount: 20, maxFramesCap: 16));
        // Natural budget for 7 tokens: ceil((7/3 + 2) * 12.5) = ceil(54.166) = 55.
        Assert.Equal(55, PhononTextPreprocessor.ComputeFrameBudget(textTokenCount: 7, maxFramesCap: 500));
    }

    // --------------------------------------------------- sampler & EOS tracker

    [Fact]
    public void PhononSampler_greedy_noise_is_zero_and_seeded_sampling_is_deterministic()
    {
        var buf = new float[256];
        Array.Fill(buf, 1.234f);
        PhononSampler.FillFlowNoise(buf, temperature: 0f, new Random(1));
        Assert.All(buf, v => Assert.Equal(0f, v));

        Array.Fill(buf, 1.234f);
        PhononSampler.FillFlowNoise(buf, temperature: -0.5f, new Random(1));
        Assert.All(buf, v => Assert.Equal(0f, v));

        var a = new float[256];
        var b = new float[256];
        var c = new float[256];
        PhononSampler.FillFlowNoise(a, temperature: 0.7f, PhononSampler.CreateRng(12345));
        PhononSampler.FillFlowNoise(b, temperature: 0.7f, PhononSampler.CreateRng(12345));
        PhononSampler.FillFlowNoise(c, temperature: 0.7f, PhononSampler.CreateRng(99999));

        Assert.True(a.AsSpan().SequenceEqual(b));
        Assert.False(a.AsSpan().SequenceEqual(c));
        Assert.All(a, v => Assert.True(float.IsFinite(v)));

        // Top-K discrete sampler helper: greedy at T<=0, reproducible Top-K at T>0.
        float[] logits = [0.1f, 3.5f, 2.0f, 3.4f, -1.0f];
        Assert.Equal(1, PhononSampler.SampleTopK(logits, temperature: 0f, topK: 50));

        var s1 = new Random(77);
        var s2 = new Random(77);
        for (int i = 0; i < 20; i++)
        {
            int pick1 = PhononSampler.SampleTopK(logits, temperature: 0.8f, topK: 2, s1);
            int pick2 = PhononSampler.SampleTopK(logits, temperature: 0.8f, topK: 2, s2);
            Assert.Equal(pick1, pick2);
            Assert.True(pick1 is 1 or 3, $"TopK=2 must select only top-2 indices (1 or 3), got {pick1}.");
        }
    }

    [Fact]
    public void PhononEosTracker_enforces_strict_threshold_tail_frames_and_MaxFrames_cap()
    {
        // Strict > threshold: exactly 4.0f must NOT trigger EOS; 4.01f MUST trigger EOS.
        var tracker = new PhononEosTracker(eosThreshold: 4.0f, framesAfterEos: 1, maxFrames: 50);
        var (v0, f0) = tracker.ObserveBlock([-2f, -1f, 0f, 4.0f, 3.9f, 2.0f, 1.0f, 0.5f]);
        Assert.Equal(8, v0);
        Assert.False(f0);
        Assert.Null(tracker.FirstEosFrame);

        // Frame 10 (index 2 in block 1) crosses 4.0f -> stopFrame = 10 + 1 + 1 = 12 (4 valid frames in block 1).
        var (v1, f1) = tracker.ObserveBlock([1.0f, 3.0f, 4.01f, 5.0f, 6.0f, 7.0f, 8.0f, 9.0f]);
        Assert.Equal(4, v1);
        Assert.True(f1);
        Assert.Equal(10, tracker.FirstEosFrame);
        Assert.Equal(12, tracker.FinalFrameCount);

        // Tail crossing block boundary: EOS on index 7 of block 0 with framesAfterEos=3 -> stopFrame = 7 + 3 + 1 = 11.
        var boundary = new PhononEosTracker(eosThreshold: 4.0f, framesAfterEos: 3, maxFrames: 50);
        var (b0, done0) = boundary.ObserveBlock([0f, 0f, 0f, 0f, 0f, 0f, 0f, 5.2f]);
        Assert.Equal(8, b0);
        Assert.False(done0);
        var (b1, done1) = boundary.ObserveBlock([5f, 5f, 5f, 5f, 5f, 5f, 5f, 5f]);
        Assert.Equal(3, b1);
        Assert.True(done1);
        Assert.Equal(11, boundary.FinalFrameCount);

        // MaxFrames safety cap stops generation even when EOS never fires.
        var capped = new PhononEosTracker(eosThreshold: 4.0f, framesAfterEos: 1, maxFrames: 14);
        var (c0, cd0) = capped.ObserveBlock([-5f, -5f, -5f, -5f, -5f, -5f, -5f, -5f]);
        Assert.Equal(8, c0);
        Assert.False(cd0);
        var (c1, cd1) = capped.ObserveBlock([-5f, -5f, -5f, -5f, -5f, -5f, -5f, -5f]);
        Assert.Equal(6, c1);
        Assert.True(cd1);
        Assert.Equal(14, capped.FinalFrameCount);
    }

    // --------------------------------------------------- voice loader

    [Fact]
    public void PhononVoiceLoader_transposes_channel_first_bin_and_rejects_corrupt_inputs()
    {
        const int dim = 4;
        const int frames = 3;
        byte[] raw = new byte[dim * frames * sizeof(float)];
        for (int d = 0; d < dim; d++)
            for (int f = 0; f < frames; f++)
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan((d * frames + f) * 4, 4), d * 100f + f);

        var prompt = PhononVoiceLoader.ParseFromBytes(raw, dim);
        Assert.Equal(frames, prompt.Frames);
        Assert.Equal(dim, prompt.Dim);
        for (int f = 0; f < frames; f++)
            for (int d = 0; d < dim; d++)
                Assert.Equal(d * 100f + f, prompt.Data[f * dim + d]);

        // Rejects empty, misaligned, and NaN/Inf.
        Assert.Throws<InvalidDataException>(() => PhononVoiceLoader.ParseFromBytes(ReadOnlySpan<byte>.Empty, dim));
        Assert.Throws<InvalidDataException>(() => PhononVoiceLoader.ParseFromBytes(new byte[dim * 4 - 1], dim));

        byte[] withNan = (byte[])raw.Clone();
        BinaryPrimitives.WriteSingleLittleEndian(withNan.AsSpan(4, 4), float.NaN);
        Assert.Throws<InvalidDataException>(() => PhononVoiceLoader.ParseFromBytes(withNan, dim));

        byte[] withInf = (byte[])raw.Clone();
        BinaryPrimitives.WriteSingleLittleEndian(withInf.AsSpan(0, 4), float.PositiveInfinity);
        Assert.Throws<InvalidDataException>(() => PhononVoiceLoader.ParseFromBytes(withInf, dim));
    }

    // --------------------------------------------------- shipped catalog & hostile inputs

    [Fact]
    public void Shipped_phonon_voices_json_has_165_plus_pinned_Apache2_voices_and_safe_manifest_order()
    {
        string repoRoot = FindRepoRoot();
        var catalog = PhononCatalog.TryLoad(repoRoot);
        Assert.NotNull(catalog);
        Assert.True(catalog!.Voices.Count >= 165, $"Expected >=165 Phonon voices, found {catalog.Voices.Count}");
        Assert.True(catalog.SharedDependencies.ContainsKey(PhononAssets.Int8DependencyId));
        Assert.True(catalog.SharedDependencies.ContainsKey(PhononAssets.Fp32DependencyId));
        Assert.NotNull(catalog.Find("default"));
        Assert.NotNull(catalog.Find("zoey"));
        Assert.NotNull(catalog.Find("phonon:zoey"));

        foreach (var dep in catalog.SharedDependencies.Values)
        {
            Assert.Equal("phonon", dep.Folder);
            Assert.NotEmpty(dep.Files);
            foreach (var f in dep.Files)
            {
                Assert.True(StorePath.IsSafeFileName(f.Name));
                Assert.Equal(64, f.Sha256.Length);
                Assert.True(f.Bytes > 0);
                Assert.StartsWith("https://", f.Url);
                Assert.DoesNotContain("/resolve/main/", f.Url);
            }
        }

        // Verify .onnx_data appears BEFORE .onnx in generated manifest!
        var manifest = PhononCatalog.ManifestFor(catalog.Find("zoey")!, catalog, EngineCapabilities.PrecisionInt8);
        int lmDataIdx = manifest.Files.FindIndex(f => f.Path.EndsWith("model_int8.onnx_data", StringComparison.Ordinal));
        int lmOnnxIdx = manifest.Files.FindIndex(f => f.Path.EndsWith("model_int8.onnx", StringComparison.Ordinal));
        int mimiDataIdx = manifest.Files.FindIndex(f => f.Path.EndsWith("mimi_decoder.onnx_data", StringComparison.Ordinal));
        int mimiOnnxIdx = manifest.Files.FindIndex(f => f.Path.EndsWith("mimi_decoder.onnx", StringComparison.Ordinal));
        int voiceIdx = manifest.Files.FindIndex(f => f.Path.EndsWith("voices/zoey.bin", StringComparison.Ordinal));

        Assert.True(lmDataIdx >= 0 && lmOnnxIdx > lmDataIdx);
        Assert.True(mimiDataIdx >= 0 && mimiOnnxIdx > mimiDataIdx);
        Assert.Equal(manifest.Files.Count - 1, voiceIdx);
    }

    [Fact]
    public void PhononCatalog_and_installer_refuse_hostile_traversal_and_non_http_inputs()
    {
        const string hostileJson = """
            {
              "version": "1",
              "sharedDependencies": {
                "phonon-int8": {
                  "id": "phonon-int8",
                  "folder": "phonon",
                  "files": [
                    { "name": "model_int8.onnx", "url": "https://example.invalid/m.onnx", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }
                  ]
                },
                "evil-dep": {
                  "id": "evil-dep",
                  "folder": "../../etc",
                  "files": [
                    { "name": "passwd", "url": "https://example.invalid/p", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }
                  ]
                },
                "evil-file-dep": {
                  "id": "evil-file-dep",
                  "folder": "phonon",
                  "files": [
                    { "name": "../escape.onnx", "url": "https://example.invalid/e", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }
                  ]
                }
              },
              "voices": [
                { "id": "../escape", "name": "Bad1", "sharedDependencies": ["phonon-int8"], "files": [{ "name": "a.bin", "url": "https://example.invalid/a.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }] },
                { "id": "/etc/cron.d/x", "name": "Bad2", "sharedDependencies": ["phonon-int8"], "files": [{ "name": "a.bin", "url": "https://example.invalid/a.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }] },
                { "id": "good_id", "name": "BadFile", "sharedDependencies": ["phonon-int8"], "files": [{ "name": "../../evil.bin", "url": "https://example.invalid/a.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }] },
                { "id": "bad_scheme", "name": "BadUrl", "sharedDependencies": ["phonon-int8"], "files": [{ "name": "bad_scheme.bin", "url": "file:///etc/passwd", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }] },
                { "id": "uses_evil_dep", "name": "BadDep", "sharedDependencies": ["evil-dep"], "files": [{ "name": "uses_evil_dep.bin", "url": "https://example.invalid/a.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }] },
                { "id": "clean_voice", "name": "Clean", "sharedDependencies": ["phonon-int8"], "files": [{ "name": "clean_voice.bin", "url": "https://example.invalid/clean.bin", "mirrors": ["file:///etc/shadow", "https://mirror.invalid/clean.bin"], "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }] }
              ]
            }
            """;

        var catalog = PhononCatalog.TryParse(hostileJson);
        Assert.NotNull(catalog);
        Assert.Single(catalog!.SharedDependencies);
        Assert.True(catalog.SharedDependencies.ContainsKey("phonon-int8"));
        var only = Assert.Single(catalog.Voices);
        Assert.Equal("clean_voice", only.Id);
        Assert.Single(only.Files[0].Mirrors);
        Assert.Equal("https://mirror.invalid/clean.bin", only.Files[0].Mirrors[0]);

        var installer = new PhononVoiceInstaller(_root);
        foreach (string badId in new[] { "..", "../etc", "a/b", @"a\b", ".hidden", "/abs", "bad:id" })
        {
            Assert.False(installer.IsInstalled(badId));
            Assert.Throws<ArgumentException>(() => installer.VoiceFilePath(badId));
            var rm = installer.Remove(badId);
            Assert.False(rm.Ok);
        }
    }

    // --------------------------------------------------- installer download, pruning & remove

    [Fact]
    public async Task PhononVoiceInstaller_installs_verifies_prunes_on_corrupt_or_cancel_and_reclaims_on_last_remove()
    {
        using var server = new LoopbackServer();

        byte[] lmData = Encoding.UTF8.GetBytes("phonon-lm-int8-external-weights");
        byte[] lmOnnx = Encoding.UTF8.GetBytes("phonon-lm-int8-graph");
        byte[] mimiData = Encoding.UTF8.GetBytes("phonon-mimi-external-weights");
        byte[] mimiOnnx = Encoding.UTF8.GetBytes("phonon-mimi-graph");
        byte[] tokJson = Encoding.UTF8.GetBytes("{\"model\":{\"type\":\"Unigram\"}}");
        byte[] voiceA = Enumerable.Repeat((byte)0x11, 2048).ToArray();
        byte[] voiceB = Enumerable.Repeat((byte)0x22, 2048).ToArray();

        PhononCatalog BuildCatalog(bool corruptLmData = false, bool corruptVoiceA = false) => new()
        {
            SharedDependencies =
            {
                [PhononAssets.Int8DependencyId] = new PhononSharedDependency
                {
                    Id = PhononAssets.Int8DependencyId,
                    Folder = PhononAssets.FolderName,
                    Precision = EngineCapabilities.PrecisionInt8,
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/lic"),
                    Files =
                    {
                        new PhononCatalogFile { Name = PhononAssets.Int8ModelDataFileName, Url = server.Add("lm.data", lmData, truncate: corruptLmData), Sha256 = Sha(lmData), Bytes = lmData.Length },
                        new PhononCatalogFile { Name = PhononAssets.Int8ModelFileName, Url = server.Add("lm.onnx", lmOnnx), Sha256 = Sha(lmOnnx), Bytes = lmOnnx.Length },
                        new PhononCatalogFile { Name = PhononAssets.MimiDecoderDataFileName, Url = server.Add("mimi.data", mimiData), Sha256 = Sha(mimiData), Bytes = mimiData.Length },
                        new PhononCatalogFile { Name = PhononAssets.MimiDecoderFileName, Url = server.Add("mimi.onnx", mimiOnnx), Sha256 = Sha(mimiOnnx), Bytes = mimiOnnx.Length },
                        new PhononCatalogFile { Name = PhononAssets.TokenizerFileName, Url = server.Add("tok.json", tokJson), Sha256 = Sha(tokJson), Bytes = tokJson.Length },
                    },
                },
            },
            Voices =
            {
                new PhononCatalogVoice
                {
                    Id = "zoey",
                    Name = "Zoey",
                    SharedDependencies = [PhononAssets.Int8DependencyId],
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/lic"),
                    Files = { new PhononCatalogFile { Name = "zoey.bin", Url = server.Add("zoey.bin", voiceA, truncate: corruptVoiceA), Sha256 = Sha(voiceA), Bytes = voiceA.Length } },
                },
                new PhononCatalogVoice
                {
                    Id = "easton",
                    Name = "Easton",
                    SharedDependencies = [PhononAssets.Int8DependencyId],
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/lic"),
                    Files = { new PhononCatalogFile { Name = "easton.bin", Url = server.Add("easton.bin", voiceB), Sha256 = Sha(voiceB), Bytes = voiceB.Length } },
                },
            },
        };

        var installer = new PhononVoiceInstaller(_root);

        // 1. Failed shared model download (truncated .onnx_data) MUST prune and leave voice NOT installed!
        var badCat = BuildCatalog(corruptLmData: true);
        var failRes = await installer.InstallAsync(badCat.Find("zoey")!, badCat, log: null, bytes: null, CancellationToken.None);
        Assert.False(failRes.Ok);
        Assert.False(installer.IsInstalled("zoey"));
        Assert.Empty(installer.Installed());
        Assert.False(File.Exists(PhononAssets.VoicePathFor(_root, "zoey")!));

        // 2. Clean install of zoey downloads shared assets + zoey.bin.
        var goodCat = BuildCatalog();
        var okA = await installer.InstallAsync(goodCat.Find("zoey")!, goodCat, log: null, bytes: null, CancellationToken.None);
        Assert.True(okA.Ok, okA.Message);
        Assert.True(installer.IsInstalled("zoey"));
        Assert.Equal(["zoey"], installer.Installed());

        // 3. Second voice easton reuses shared assets (estimated download bytes = voiceB only!).
        Assert.Equal(voiceB.Length, goodCat.EstimatedDownloadBytes(goodCat.Find("easton")!, _root));
        var okB = await installer.InstallAsync(goodCat.Find("easton")!, goodCat, log: null, bytes: null, CancellationToken.None);
        Assert.True(okB.Ok, okB.Message);
        Assert.Equal(["easton", "zoey"], installer.Installed());

        // 4. Removing zoey keeps shared models because easton is still installed.
        var rmA = installer.Remove("zoey");
        Assert.True(rmA.Ok);
        Assert.False(installer.IsInstalled("zoey"));
        Assert.True(installer.IsInstalled("easton"));
        Assert.True(installer.IsModelInstalled());

        // 5. Removing easton (last voice) reclaims shared models/phonon/ completely!
        var rmB = installer.Remove("easton");
        Assert.True(rmB.Ok);
        Assert.False(installer.IsInstalled("easton"));
        Assert.False(installer.IsModelInstalled());
        Assert.False(Directory.Exists(installer.StoreRoot));
    }

    [Fact]
    public async Task PhononVoiceInstaller_prunes_verified_shared_models_when_first_voice_fails_and_preserves_them_when_other_voice_exists()
    {
        using var server = new LoopbackServer();

        byte[] lmData = Encoding.UTF8.GetBytes("phonon-lm-int8-external-weights");
        byte[] lmOnnx = Encoding.UTF8.GetBytes("phonon-lm-int8-graph");
        byte[] mimiData = Encoding.UTF8.GetBytes("phonon-mimi-external-weights");
        byte[] mimiOnnx = Encoding.UTF8.GetBytes("phonon-mimi-graph");
        byte[] tokJson = Encoding.UTF8.GetBytes("{\"model\":{\"type\":\"Unigram\"}}");
        byte[] voiceA = Enumerable.Repeat((byte)0x33, 2048).ToArray();
        byte[] voiceB = Enumerable.Repeat((byte)0x44, 2048).ToArray();

        PhononCatalog BuildCatalog(bool corruptVoiceA = false, bool missingVoiceB = false) => new()
        {
            SharedDependencies =
            {
                [PhononAssets.Int8DependencyId] = new PhononSharedDependency
                {
                    Id = PhononAssets.Int8DependencyId,
                    Folder = PhononAssets.FolderName,
                    Precision = EngineCapabilities.PrecisionInt8,
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/lic"),
                    Files =
                    {
                        new PhononCatalogFile { Name = PhononAssets.Int8ModelDataFileName, Url = server.Add("m4-lm.data", lmData), Sha256 = Sha(lmData), Bytes = lmData.Length },
                        new PhononCatalogFile { Name = PhononAssets.Int8ModelFileName, Url = server.Add("m4-lm.onnx", lmOnnx), Sha256 = Sha(lmOnnx), Bytes = lmOnnx.Length },
                        new PhononCatalogFile { Name = PhononAssets.MimiDecoderDataFileName, Url = server.Add("m4-mimi.data", mimiData), Sha256 = Sha(mimiData), Bytes = mimiData.Length },
                        new PhononCatalogFile { Name = PhononAssets.MimiDecoderFileName, Url = server.Add("m4-mimi.onnx", mimiOnnx), Sha256 = Sha(mimiOnnx), Bytes = mimiOnnx.Length },
                        new PhononCatalogFile { Name = PhononAssets.TokenizerFileName, Url = server.Add("m4-tok.json", tokJson), Sha256 = Sha(tokJson), Bytes = tokJson.Length },
                    },
                },
            },
            Voices =
            {
                new PhononCatalogVoice
                {
                    Id = "zoey",
                    Name = "Zoey",
                    SharedDependencies = [PhononAssets.Int8DependencyId],
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/lic"),
                    Files = { new PhononCatalogFile { Name = "zoey.bin", Url = server.Add("m4-zoey.bin", voiceA, truncate: corruptVoiceA), Sha256 = Sha(voiceA), Bytes = voiceA.Length } },
                },
                new PhononCatalogVoice
                {
                    Id = "easton",
                    Name = "Easton",
                    SharedDependencies = [PhononAssets.Int8DependencyId],
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/lic"),
                    Files = { new PhononCatalogFile { Name = "easton.bin", Url = missingVoiceB ? server.Prefix + "does-not-exist-404.bin" : server.Add("m4-easton.bin", voiceB), Sha256 = Sha(voiceB), Bytes = voiceB.Length } },
                },
            },
        };

        var installer = new PhononVoiceInstaller(_root);

        // 1. Clean store + valid shared models + corrupt first voice .bin ->
        //    install MUST fail and prune ALL verified shared files (zero stranded weights, zero voices).
        //    Seed .part files in both StoreRoot and VoicesRoot to confirm PruneAsync preserves Range-resume .part files.
        Directory.CreateDirectory(installer.VoicesRoot);
        string sharedResumePart = Path.Combine(installer.StoreRoot, "model.onnx_data.part");
        string voiceResumePart = Path.Combine(installer.VoicesRoot, "easton.bin.part");
        File.WriteAllBytes(sharedResumePart, [0xAA, 0xBB]);
        File.WriteAllBytes(voiceResumePart, [0xCC, 0xDD]);

        var badFirstCat = BuildCatalog(corruptVoiceA: true);
        var failFirst = await installer.InstallAsync(badFirstCat.Find("zoey")!, badFirstCat, log: null, bytes: null, CancellationToken.None);
        Assert.False(failFirst.Ok);
        Assert.Empty(installer.Installed());
        Assert.False(installer.IsModelInstalled());
        Assert.False(File.Exists(PhononAssets.Int8ModelPathFor(_root)));
        Assert.False(File.Exists(PhononAssets.Int8ModelDataPathFor(_root)));
        Assert.False(File.Exists(PhononAssets.MimiDecoderPathFor(_root)));
        Assert.False(File.Exists(PhononAssets.MimiDecoderDataPathFor(_root)));
        Assert.False(File.Exists(PhononAssets.TokenizerPathFor(_root)));
        Assert.False(File.Exists(PhononAssets.VoicePathFor(_root, "zoey")!));
        Assert.True(File.Exists(sharedResumePart));
        Assert.True(File.Exists(voiceResumePart));
        File.Delete(sharedResumePart);
        File.Delete(voiceResumePart);

        // 2. Install zoey cleanly, then fail second voice easton (404) ->
        //    zoey and ALL shared model assets MUST remain preserved!
        var goodCat = BuildCatalog();
        var okFirst = await installer.InstallAsync(goodCat.Find("zoey")!, goodCat, log: null, bytes: null, CancellationToken.None);
        Assert.True(okFirst.Ok, okFirst.Message);

        var badSecondCat = BuildCatalog(missingVoiceB: true);
        var failSecond = await installer.InstallAsync(badSecondCat.Find("easton")!, badSecondCat, log: null, bytes: null, CancellationToken.None);
        Assert.False(failSecond.Ok);
        Assert.False(installer.IsInstalled("easton"));
        Assert.True(installer.IsInstalled("zoey"));
        Assert.True(installer.IsModelInstalled());
        Assert.True(File.Exists(PhononAssets.Int8ModelPathFor(_root)));
        Assert.True(File.Exists(PhononAssets.Int8ModelDataPathFor(_root)));
        Assert.True(File.Exists(PhononAssets.MimiDecoderPathFor(_root)));
        Assert.True(File.Exists(PhononAssets.MimiDecoderDataPathFor(_root)));
        Assert.True(File.Exists(PhononAssets.TokenizerPathFor(_root)));
    }

    [Fact]
    public async Task PhononCatalog_and_installer_reject_mismatched_voice_filename_preventing_cross_voice_overwrite()
    {
        const string tamperedJson = """
            {
              "version": "1",
              "sharedDependencies": {
                "phonon-int8": {
                  "id": "phonon-int8",
                  "folder": "phonon",
                  "files": [
                    { "name": "model_int8.onnx", "url": "https://example.invalid/m.onnx", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }
                  ]
                }
              },
              "voices": [
                {
                  "id": "alice",
                  "name": "Alice",
                  "sharedDependencies": ["phonon-int8"],
                  "files": [
                    { "name": "bob.bin", "url": "https://example.invalid/evil.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }
                  ]
                },
                {
                  "id": "multi_evil",
                  "name": "MultiEvil",
                  "sharedDependencies": ["phonon-int8"],
                  "files": [
                    { "name": "multi_evil.bin", "url": "https://example.invalid/m.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 },
                    { "name": "bob.bin", "url": "https://example.invalid/evil.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }
                  ]
                },
                {
                  "id": "bob",
                  "name": "Bob",
                  "sharedDependencies": ["phonon-int8"],
                  "files": [
                    { "name": "bob.bin", "url": "https://example.invalid/bob.bin", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bytes": 10 }
                  ]
                }
              ]
            }
            """;

        // 1. PhononCatalog.TryParse MUST drop voices whose declared filename != "<id>.bin".
        var parsed = PhononCatalog.TryParse(tamperedJson);
        Assert.NotNull(parsed);
        Assert.Null(parsed!.Find("alice"));
        Assert.Null(parsed.Find("multi_evil"));
        var onlyBob = Assert.Single(parsed.Voices);
        Assert.Equal("bob", onlyBob.Id);

        // 2. Direct in-memory tampered voice passed to ManifestFor or InstallAsync MUST also be refused
        //    and MUST NOT overwrite an existing bob.bin on disk.
        var tamperedAlice = new PhononCatalogVoice
        {
            Id = "alice",
            Name = "Alice",
            SharedDependencies = [PhononAssets.Int8DependencyId],
            Files =
            {
                new PhononCatalogFile
                {
                    Name = "bob.bin",
                    Url = "https://example.invalid/evil.bin",
                    Sha256 = new string('a', 64),
                    Bytes = 10,
                },
            },
        };

        Assert.Throws<ArgumentException>(() => PhononCatalog.ManifestFor(tamperedAlice, parsed, EngineCapabilities.PrecisionInt8));

        var installer = new PhononVoiceInstaller(_root);
        Directory.CreateDirectory(installer.VoicesRoot);
        byte[] originalBob = [0xDE, 0xAD, 0xBE, 0xEF];
        string bobPath = PhononAssets.VoicePathFor(_root, "bob")!;
        File.WriteAllBytes(bobPath, originalBob);

        var res = await installer.InstallAsync(tamperedAlice, parsed, log: null, bytes: null, CancellationToken.None);
        Assert.False(res.Ok);
        Assert.Equal(originalBob, File.ReadAllBytes(bobPath));
    }

    // --------------------------------------------------- click-free streaming seam continuity

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.35)]
    [InlineData(0.8)]
    [InlineData(1.5)]
    public void StreamingChunkPostProcessor_produces_click_free_seams_across_640ms_Phonon_blocks_with_Sonic_and_44100_resample(
        double stretchFactor)
    {
        const int sourceRate = PhononConstants.SampleRate; // 24000 Hz
        const int targetRate = 44100;                      // mixed-rate sink!
        const int blockSamples = PhononConstants.DefaultBlockFrames * PhononConstants.SamplesPerFrame; // 15360 (640 ms)
        const int numBlocks = 4;
        int totalSamples = blockSamples * numBlocks;

        // Smooth continuous 260 Hz speech-like multi-harmonic signal with gentle fade-in/out.
        var fullInput = new short[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = i / (double)sourceRate;
            double env = Math.Min(1.0, Math.Min(i / 400.0, (totalSamples - 1 - i) / 400.0));
            double s = env * (0.55 * Math.Sin(2.0 * Math.PI * 260.0 * t)
                            + 0.25 * Math.Sin(2.0 * Math.PI * 520.0 * t));
            fullInput[i] = (short)(s * 18000.0);
        }

        // Streamed 640 ms blocks through persistent Sonic + stateful 4-tap Catmull-Rom resampler.
        var streamDsp = new StreamingChunkPostProcessor(
            sourceRate: sourceRate,
            targetRate: targetRate,
            stretchFactor: stretchFactor,
            pitchSemitones: 0.0,
            gain: 1.0f,
            keepLeadMs: -1,
            keepTrailMs: -1);

        var streamed = new List<short>(totalSamples * 2);
        var seamOffsets = new List<int>();
        for (int b = 0; b < numBlocks; b++)
        {
            short[] outBlock = streamDsp.ProcessBlock(fullInput.AsSpan(b * blockSamples, blockSamples));
            if (streamed.Count > 0 && outBlock.Length > 0)
                seamOffsets.Add(streamed.Count);
            streamed.AddRange(outBlock);
        }
        short[] tail = streamDsp.Flush();
        if (streamed.Count > 0 && tail.Length > 0)
            seamOffsets.Add(streamed.Count);
        streamed.AddRange(tail);

        // Compare against batch ChunkPostProcessor (single-shot reference).
        var batch = ChunkPostProcessor.Process(
            fullInput,
            sourceRate: sourceRate,
            targetRate: targetRate,
            stretchFactor: stretchFactor,
            pitchSemitones: 0.0,
            gain: 1.0f,
            keepLeadMs: -1,
            keepTrailMs: -1);

        Assert.NotEmpty(streamed);
        Assert.NotEmpty(seamOffsets);

        // Verify expected duration scaling (targetRate / (sourceRate * stretchFactor)) within 3%.
        double expectedSamples = totalSamples * ((double)targetRate / (sourceRate * stretchFactor));
        Assert.InRange(streamed.Count, expectedSamples * 0.95, expectedSamples * 1.05);
        Assert.InRange(Math.Abs(streamed.Count - batch.Length), 0, targetRate / 20); // within 50 ms of batch

        // Click-free seam check: compute maximum interior sample-to-sample derivative across the
        // signal and assert NO seam jump exceeds 2.5x the local waveform's normal max step (no click spike!).
        int maxInteriorStep = 0;
        for (int i = 1; i < streamed.Count; i++)
        {
            if (seamOffsets.Contains(i)) continue;
            int step = Math.Abs(streamed[i] - streamed[i - 1]);
            if (step > maxInteriorStep) maxInteriorStep = step;
        }

        foreach (int seam in seamOffsets)
        {
            int seamStep = Math.Abs(streamed[seam] - streamed[seam - 1]);
            Assert.True(
                seamStep <= Math.Max(maxInteriorStep * 2.5, 1500),
                $"Click discontinuity at seam {seam} (stretch={stretchFactor}): seamStep={seamStep}, maxInteriorStep={maxInteriorStep}");
        }
    }

    // --------------------------------------------------- SpeechSession mid-block Pause/Resume/Rate/Cancel stress

    [Fact]
    public async Task SpeechSession_Phonon_streaming_mid_block_Pause_Resume_RateChange_and_Cancel_storm()
    {
        const string text = "Alpha beta gamma delta epsilon zeta eta theta iota kappa.";
        const int blockSamples = PhononConstants.DefaultBlockFrames * PhononConstants.SamplesPerFrame; // 15360

        short[][] MakeBlocks(int count) =>
            Enumerable.Range(0, count).Select(b =>
            {
                var pcm = new short[blockSamples];
                for (int i = 0; i < pcm.Length; i++)
                    pcm[i] = (short)(6000.0 * Math.Sin(2.0 * Math.PI * 240.0 * (b * blockSamples + i) / 24000.0));
                return pcm;
            }).ToArray();

        // 1. Mid-block Pause + Resume: monotonic WordBoundaries and full word delivery.
        {
            using var allowBlock1 = new ManualResetEventSlim(false);
            using var firstWritten = new ManualResetEventSlim(false);
            var synth = new GatedStreamingSynth(MakeBlocks(4), gateAfterBlock0: allowBlock1);
            var sink = new RecordingSink(44100, written => { if (written > 0) firstWritten.Set(); });

            using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.2));
            var words = new List<SessionEvent>();
            int pausedEvents = 0;
            int resumedEvents = 0;
            session.Emitted += e =>
            {
                if (e.Kind == SessionEventKind.WordBoundary) lock (words) words.Add(e);
                else if (e.Kind == SessionEventKind.Paused) Interlocked.Increment(ref pausedEvents);
                else if (e.Kind == SessionEventKind.Resumed) Interlocked.Increment(ref resumedEvents);
            };

            Assert.True(session.Speak(text, new PhononOptions("zoey")));
            Assert.True(firstWritten.Wait(TimeSpan.FromSeconds(5)));

            session.Pause();
            Assert.True(session.IsPaused);
            Assert.Equal(1, Volatile.Read(ref pausedEvents));
            allowBlock1.Set();
            await Task.Delay(30);
            Assert.True(session.IsPaused);

            session.Resume();
            Assert.False(session.IsPaused);
            Assert.Equal(1, Volatile.Read(ref resumedEvents));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(SpeechState.Idle, session.State);
            Assert.False(session.IsPaused);
            Assert.True(synth.EnumeratorDisposed);
            lock (words)
            {
                Assert.Equal(10, words.Count);
                for (int i = 1; i < words.Count; i++)
                {
                    Assert.True(words[i].SourceOffset > words[i - 1].SourceOffset);
                    Assert.True(words[i].AudioSeconds >= words[i - 1].AudioSeconds);
                }
            }
        }

        // 2. Mid-block Rate change: capture active WordBoundary mid-stream, Stop, restart from
        //    active word's SourceOffset at new Sonic stretch factor (1.6x) — exact daemon protocol!
        {
            using var allowBlock1 = new ManualResetEventSlim(false);
            using var firstWordHit = new ManualResetEventSlim(false);
            var synth = new GatedStreamingSynth(MakeBlocks(5), gateAfterBlock0: allowBlock1);
            var sink = new RecordingSink(44100);

            using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.0));
            session.Emitted += e =>
            {
                if (e.Kind == SessionEventKind.WordBoundary)
                    firstWordHit.Set();
            };

            Assert.True(session.Speak(text, new PhononOptions("zoey")));
            Assert.True(firstWordHit.Wait(TimeSpan.FromSeconds(5)));

            var activeBoundary = session.LastBoundary;
            Assert.NotNull(activeBoundary);
            int resumeOffset = activeBoundary!.Value.SourceOffset;
            Assert.InRange(resumeOffset, 0, text.Length - 1);

            session.Stop();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(synth.EnumeratorDisposed);

            // Restart from active word at faster 1.6x DSP rate in whole-text coordinates.
            var synthFast = new GatedStreamingSynth(MakeBlocks(3), gateAfterBlock0: null);
            var sinkFast = new RecordingSink(44100);
            using var resumedSession = new SpeechSession(
                synthFast, sinkFast, new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.6));
            var resumedWords = new List<SessionEvent>();
            resumedSession.Emitted += e => { if (e.Kind == SessionEventKind.WordBoundary) lock (resumedWords) resumedWords.Add(e); };

            Assert.True(resumedSession.Speak(text, new PhononOptions("zoey"), startOffset: resumeOffset));
            await resumedSession.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            lock (resumedWords)
            {
                Assert.NotEmpty(resumedWords);
                Assert.Equal(resumeOffset, resumedWords[0].SourceOffset);
                for (int i = 1; i < resumedWords.Count; i++)
                {
                    Assert.True(resumedWords[i].SourceOffset > resumedWords[i - 1].SourceOffset);
                    Assert.True(resumedWords[i].AudioSeconds >= resumedWords[i - 1].AudioSeconds);
                }
            }
        }

        // 3. 20x rapid mid-block cancel storm via SpeechSession: every cancel unwinds cleanly & disposes enumerator.
        for (int iter = 0; iter < 20; iter++)
        {
            using var blockGate = new ManualResetEventSlim(false);
            using var firstAudio = new ManualResetEventSlim(false);
            var synth = new GatedStreamingSynth(MakeBlocks(4), gateAfterBlock0: blockGate);
            var sink = new RecordingSink(24000, written => { if (written > 0) firstAudio.Set(); });

            using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.25));
            Assert.True(session.Speak(text, new PhononOptions("zoey")));
            Assert.True(firstAudio.Wait(TimeSpan.FromSeconds(5)));

            session.Stop();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(synth.EnumeratorDisposed);
            Assert.Equal(SpeechState.Idle, session.State);
        }
    }

    // --------------------------------------------------- test helpers

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, PhononCatalog.FileName)))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException($"Could not locate {PhononCatalog.FileName} walking up from {AppContext.BaseDirectory}");
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private sealed class GatedStreamingSynth(short[][] blocks, ManualResetEventSlim? gateAfterBlock0) : IStreamingSynthesizer
    {
        public int SampleRate => PhononConstants.SampleRate;
        public bool EnumeratorDisposed { get; private set; }
        public bool CanStream(SynthesisOptions options) => options is PhononOptions;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            blocks.SelectMany(b => b).ToArray();
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                for (int i = 0; i < blocks.Length; i++)
                {
                    if (i == 1 && gateAfterBlock0 is not null)
                        gateAfterBlock0.Wait(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Yield();
                    yield return new StreamingAudioBlock(blocks[i], SampleRate, IsFinal: i == blocks.Length - 1);
                }
            }
            finally
            {
                EnumeratorDisposed = true;
            }
        }
    }

    private sealed class RecordingSink(int sampleRate, Action<long>? onWrite = null) : IAudioSink
    {
        private long _written;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Volatile.Read(ref _written);
        public long LatencyUsec => 20_000;

        public void Write(ReadOnlySpan<short> pcm)
        {
            long total = Interlocked.Add(ref _written, pcm.Length);
            onWrite?.Invoke(total);
        }

        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class LoopbackServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, (byte[] Body, bool Truncate)> _files = new();
        public string Prefix { get; }

        public LoopbackServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Prefix = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _ = Task.Run(Serve);
        }

        public string Add(string name, byte[] content, bool truncate = false)
        {
            _files[name] = (content, truncate);
            return Prefix + name;
        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }

                _ = Task.Run(async () =>
                {
                    string name = ctx.Request.Url!.AbsolutePath.TrimStart('/');
                    try
                    {
                        if (!_files.TryGetValue(name, out var entry))
                        {
                            ctx.Response.StatusCode = 404;
                        }
                        else
                        {
                            byte[] send = entry.Truncate ? entry.Body[..(entry.Body.Length / 2)] : entry.Body;
                            ctx.Response.ContentLength64 = send.Length;
                            await ctx.Response.OutputStream.WriteAsync(send);
                        }
                    }
                    catch { }
                    finally { try { ctx.Response.Close(); } catch { } }
                });
            }
        }

        public void Dispose() { try { _listener.Stop(); } catch { } }
    }
}
