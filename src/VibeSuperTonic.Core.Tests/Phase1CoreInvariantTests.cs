using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EngineCapabilitiesRegistryCollection
{
    public const string Name = "engine-capabilities-registry";
}

/// <summary>
/// Milestone 1A acceptance &amp; invariant tests for <c>VibeSuperTonic.Core</c>:
/// extensible <see cref="EngineCapabilities"/> descriptors, unified
/// <see cref="EngineExecutionPolicy"/> without Supertonic cross-engine fallbacks,
/// <see cref="SettingsScope"/> / <see cref="SettingsDocument"/> /
/// <see cref="ScopedSettingsResolver"/>, <see cref="CatalogBase{TVoice}"/> /
/// <see cref="VoiceInstallerBase"/>, <see cref="StampCachedVoiceStore"/>,
/// <see cref="EngineInstallState"/>, and descriptor-driven <see cref="ModelSet"/>.
/// </summary>
[Collection(EngineCapabilitiesRegistryCollection.Name)]
public sealed class Phase1CoreInvariantTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-phase1-core-{Guid.NewGuid():N}");

    public Phase1CoreInvariantTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private static EngineDescriptor CreateMock6Descriptor(
        IReadOnlySet<string>? supportedSettingKeys = null,
        VoiceStoreLayout storeLayout = VoiceStoreLayout.VoicesSubdir,
        IReadOnlyList<string>? requiredOnnxAssets = null) =>
        new()
        {
            Engine = (VoiceEngine)99,
            Key = "mock6",
            DisplayName = "Mock 6th Engine",
            DefaultSampleRate = 24000,
            BareSettingsKey = false,
            HasLanguageLevel = false,
            ExpandsStylesAsVoices = false,
            SupportsPerUtteranceLanguage = false,
            SupportsDiffusionSteps = false,
            SupportsRateClampCeiling = false,
            SpeedMode = EngineSpeedMode.NativeSpeed,
            SupportsCfgScale = false,
            SupportsPrecisionOverride = true,
            SupportsStreaming = true,
            SupportsWordTimings = false,
            SupportsSpeakers = false,
            SupportsInlineCodeSwitch = false,
            DefaultPrecision64Bit = EngineCapabilities.PrecisionFp32,
            DefaultPrecision32Bit = EngineCapabilities.PrecisionInt8,
            EstimatedRamMbFp32 = 180,
            EstimatedRamMbInt8 = 90,
            StoreLayout = storeLayout,
            StoreFolderName = "mock6",
            OnnxFolderName = "mock6",
            OptCacheOwnerPrefix = "mock6",
            VoiceFilePatterns = ["*.bin"],
            RequiredOnnxAssets = requiredOnnxAssets ?? ["mock6.onnx"],
            SupportedSettingKeys = supportedSettingKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "EngineSpeed",
                "DspRate",
                "VolumeTrimDb",
                "Precision",
            },
            SupportedLanguages = ["en"],
            NativeLicenceName = "MIT",
            NativeLicenceClass = "mit",
            SupportsGpuFp32 = true,
            SupportsGpuInt8 = false,
        };

    private static BenchmarkMachine MachineFor(EngineDescriptor desc, string precision = EngineCapabilities.PrecisionFp32) => new(
        MachineId: "machine-1",
        Cpu: "Test CPU",
        LogicalProcessors: 20,
        ModelSet: "fp-test",
        TotalStep: 8,
        Voice: "alice",
        Language: "en",
        PowerState: PowerStates.Ac,
        IdleCpuPercent: 1.0,
        Engine: desc.Key,
        Precision: precision);

    private static BenchmarkProfile SupertonicGpuProfile(int threads = 2) => new(
        Threads: threads,
        Provider: ExecutionProviders.Cuda,
        MeasuredUtc: "2026-09-01T12:00:00Z",
        Machine: MachineFor(EngineCapabilities.Supertonic),
        Table:
        [
            new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 800, 0.30, 4.0, 1.5),
            new BenchmarkRow($"cuda ({threads})", threads, ExecutionProviders.Cuda, 120, 0.04, 1.0, 0.1),
        ],
        NotVaried: ["inter-op=1"],
        SampleSeconds: 4.0);

    // =========================================================================
    // 1. EngineCapabilities & VoiceId
    // =========================================================================

    [Fact]
    public void EngineCapabilities_exposes_five_builtins_strict_lookup_and_dynamic_RegisterForTest()
    {
        Assert.Equal(
            ["supertonic", "piper", "kokoro", "phonon", "bluetts"],
            EngineCapabilities.All.Select(d => d.Key));

        Assert.False(EngineCapabilities.TryGet("nope", out var missing));
        Assert.Null(missing);
        Assert.False(EngineCapabilities.TryGet(null, out var blank));
        Assert.Null(blank);

        Assert.Null(EngineCapabilities.ForOrNull("nope"));
        Assert.Null(EngineCapabilities.ForOrNull(VoiceEngine.Unspecified));

        Assert.Throws<ArgumentOutOfRangeException>(() => EngineCapabilities.For("nope"));
        Assert.Throws<ArgumentOutOfRangeException>(() => EngineCapabilities.For(VoiceEngine.Unspecified));
        Assert.False(EngineCapabilities.TryParseEngine("nope", out var parsedMissing));
        Assert.Equal(VoiceEngine.Unspecified, parsedMissing);

        var mock6 = CreateMock6Descriptor();
        using (EngineCapabilities.RegisterForTest(mock6))
        {
            Assert.Equal(6, EngineCapabilities.All.Count);
            Assert.True(EngineCapabilities.TryGet("MOCK6", out var resolved));
            Assert.Same(mock6, resolved);
            Assert.Same(mock6, EngineCapabilities.For((VoiceEngine)99));
            Assert.Same(mock6, EngineCapabilities.For("mock6"));
            Assert.True(EngineCapabilities.TryParseEngine("mock6", out var mockEngine));
            Assert.Equal((VoiceEngine)99, mockEngine);
            Assert.Equal("mock6", EngineCapabilities.KeyFor((VoiceEngine)99));

            // Duplicate key or duplicate VoiceEngine must be rejected.
            Assert.Throws<ArgumentException>(() => EngineCapabilities.RegisterForTest(CreateMock6Descriptor()));
            Assert.Throws<ArgumentException>(() => EngineCapabilities.RegisterForTest(mock6 with { Key = "mock6_dup" }));
            Assert.Throws<ArgumentException>(() => EngineCapabilities.RegisterForTest(mock6 with { Engine = (VoiceEngine)100 }));
            Assert.Throws<ArgumentException>(() => EngineCapabilities.RegisterForTest(mock6 with { Engine = VoiceEngine.Unspecified, Key = "u" }));
            Assert.Throws<ArgumentException>(() => EngineCapabilities.RegisterForTest(mock6 with { Engine = (VoiceEngine)101, Key = " " }));

            var qualified = VoiceId.Parse("mock6:alice");
            Assert.True(qualified.IsQualified);
            Assert.Equal((VoiceEngine)99, qualified.Engine);
            Assert.Equal("alice", qualified.Bare);
            Assert.Equal("mock6:alice", qualified.ToString());

            var withSpeaker = VoiceId.Parse("mock6:alice#3");
            Assert.True(withSpeaker.IsQualified);
            Assert.Equal(3, withSpeaker.Speaker);
            Assert.Equal("mock6:alice#3", withSpeaker.ToString());

            var unknown = VoiceId.Parse("pipper:x");
            Assert.False(unknown.IsQualified);
            Assert.Equal(VoiceEngine.Unspecified, unknown.Engine);
            Assert.Equal("pipper:x", unknown.Bare);
        }

        // Deregistered cleanly on Dispose().
        Assert.Equal(5, EngineCapabilities.All.Count);
        Assert.False(EngineCapabilities.TryGet("mock6", out var afterDispose));
        Assert.Null(afterDispose);
        Assert.Throws<ArgumentOutOfRangeException>(() => EngineCapabilities.For("mock6"));
        var unregVoice = VoiceId.Parse("mock6:alice");
        Assert.False(unregVoice.IsQualified);
        Assert.Equal(VoiceEngine.Unspecified, unregVoice.Engine);
    }

    // =========================================================================
    // 2. EngineExecutionPolicy (Unified DecideForEngine & IsGpuEligible)
    // =========================================================================

    [Fact]
    public void EngineExecutionPolicy_DecideForEngine_is_descriptor_driven_and_ignores_Supertonic_profile()
    {
        var mock6 = CreateMock6Descriptor();
        using var reg = EngineCapabilities.RegisterForTest(mock6);

        // IsGpuEligible works for mock6 without any hardcoded switch.
        Assert.True(EngineExecutionPolicy.IsGpuEligible(mock6.Engine, EngineCapabilities.PrecisionFp32, ExecutionProviders.Cuda));
        Assert.False(EngineExecutionPolicy.IsGpuEligible(mock6.Engine, EngineCapabilities.PrecisionInt8, ExecutionProviders.Cuda));
        Assert.False(EngineExecutionPolicy.IsGpuEligible(mock6.Engine, EngineCapabilities.PrecisionFp32, ExecutionProviders.Cpu));

        // Kokoro ignores any Supertonic benchmark profile (even if passed) and uses WorkerIntraOpThreads.
        var supertonicProfile = SupertonicGpuProfile(threads: 2);
        var kokoroDecision = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Kokoro),
            EngineCapabilities.PrecisionFp32,
            engineProfile: supertonicProfile,
            engineMachineNow: MachineFor(EngineCapabilities.Kokoro),
            maxCpuPercent: CpuBudget.DefaultMaxCpuPercent,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cuda, kokoroDecision.Provider);
        Assert.Equal(CpuBudget.WorkerIntraOpThreads(CpuBudget.DefaultMaxCpuPercent, 20), kokoroDecision.Threads);
        Assert.False(kokoroDecision.FromProfile);

        // Unified DecideForEngine(descriptor, ...) returns WorkerIntraOpThreads when unbenchmarked.
        var mock6Unbenchmarked = EngineExecutionPolicy.DecideForEngine(
            mock6,
            EngineCapabilities.PrecisionFp32,
            engineProfile: null,
            engineMachineNow: null,
            maxCpuPercent: CpuBudget.DefaultMaxCpuPercent,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cuda, mock6Unbenchmarked.Provider);
        Assert.Equal(4, mock6Unbenchmarked.Threads);
        Assert.False(mock6Unbenchmarked.FromProfile);

        // Explicit MaxCpuPercent override flows through WorkerIntraOpThreads.
        var mock6ExplicitPercent = EngineExecutionPolicy.DecideForEngine(
            mock6,
            EngineCapabilities.PrecisionInt8,
            engineProfile: null,
            engineMachineNow: null,
            maxCpuPercent: 50,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cpu, mock6ExplicitPercent.Provider);
        Assert.Equal(10, mock6ExplicitPercent.Threads);
        Assert.False(mock6ExplicitPercent.FromProfile);

        // mock6 honors its OWN benchmark profile cleanly.
        var mock6Machine = MachineFor(mock6);
        var mock6Profile = new BenchmarkProfile(
            Threads: 3,
            Provider: ExecutionProviders.Cuda,
            MeasuredUtc: "2026-09-02T12:00:00Z",
            Machine: mock6Machine,
            Table:
            [
                new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 500, 0.20, 4.0, 1.5),
                new BenchmarkRow("cuda (3)", 3, ExecutionProviders.Cuda, 110, 0.04, 1.0, 0.1),
            ],
            NotVaried: ["inter-op=1"],
            SampleSeconds: 4.0);

        var mock6Benchmarked = EngineExecutionPolicy.DecideForEngine(
            mock6,
            EngineCapabilities.PrecisionFp32,
            engineProfile: mock6Profile,
            engineMachineNow: mock6Machine,
            maxCpuPercent: CpuBudget.DefaultMaxCpuPercent,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cuda, mock6Benchmarked.Provider);
        Assert.Equal(3, mock6Benchmarked.Threads);
        Assert.True(mock6Benchmarked.FromProfile);
    }

    // =========================================================================
    // 3. SettingsScope
    // =========================================================================

    [Fact]
    public void SettingsScope_rejects_unknown_engines_and_respects_mock6_SupportedSettingKeys()
    {
        foreach (string key in SettingsScope.Keys)
        {
            Assert.False(SettingsScope.AppliesTo(key, "unknown_engine"));
            Assert.False(SettingsScope.AppliesTo(key, ""));
        }

        var mock6 = CreateMock6Descriptor(
            supportedSettingKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "EngineSpeed",
                "Precision",
            });
        using var reg = EngineCapabilities.RegisterForTest(mock6);

        Assert.True(SettingsScope.AppliesTo("EngineSpeed", "mock6"));
        Assert.True(SettingsScope.AppliesTo("precision", "MOCK6"));
        Assert.False(SettingsScope.AppliesTo("TotalStep", "mock6"));
        Assert.False(SettingsScope.AppliesTo("CfgScale", "mock6"));
        Assert.False(SettingsScope.AppliesTo("Language", "mock6"));
        Assert.False(SettingsScope.AppliesTo("VolumeTrimDb", "mock6"));

        var root = SettingsDocument.Parse("""
            {
              "EngineSpeed": 1.0,
              "TotalStep": 8,
              "Precision": "auto",
              "PerEngine": {
                "unknown_engine": { "EngineSpeed": 1.9, "TotalStep": 2 },
                "mock6": { "EngineSpeed": 1.25, "TotalStep": 4, "CfgScale": 2.0, "Precision": "int8" }
              }
            }
            """);

        var unknownMerged = SettingsScope.Merge(root, "unknown_engine", "unknown_engine:v1");
        Assert.Equal(1.0, (double)unknownMerged["EngineSpeed"]!);
        Assert.Equal(8, (int)unknownMerged["TotalStep"]!);

        var mock6Merged = SettingsScope.Merge(root, "mock6", "mock6:alice");
        Assert.Equal(1.25, (double)mock6Merged["EngineSpeed"]!);
        Assert.Equal("int8", (string)mock6Merged["Precision"]!);
        Assert.Equal(8, (int)mock6Merged["TotalStep"]!);
        Assert.Null(mock6Merged["CfgScale"]);
    }

    // =========================================================================
    // 4. CatalogBase & VoiceInstallerBase
    // =========================================================================

    [Fact]
    public void CatalogBase_helpers_sanitize_urls_lookup_case_insensitively_and_sum_missing_bytes()
    {
        const string json = """
            {
              "version": "1",
              "voices": [
                {
                  "id": "en_US-lessac-high",
                  "name": "lessac",
                  "language": { "code": "en_US", "english": "English", "native": "English", "country": "United States" },
                  "quality": "high",
                  "sampleRate": 22050,
                  "espeakVoice": "en-us",
                  "licence": { "name": "MIT", "class": "mit", "url": "https://example.org/mit" },
                  "files": [
                    {
                      "name": "en_US-lessac-high.onnx",
                      "url": "https://example.org/lessac.onnx",
                      "mirrors": ["ftp://bad.example/a", "http://mirror.example/lessac.onnx", "file:///etc/passwd"],
                      "sha256": "0000",
                      "bytes": 100
                    },
                    {
                      "name": "en_US-lessac-high.onnx.json",
                      "url": "https://example.org/lessac.onnx.json",
                      "sha256": "1111",
                      "bytes": 25
                    }
                  ]
                }
              ]
            }
            """;

        var catalog = PiperCatalog.TryParse(json);
        Assert.NotNull(catalog);
        Assert.Null(catalog!.Find(null));
        Assert.Null(catalog.Find("missing"));

        var found = catalog.Find("  EN_US-LESSAC-HIGH ");
        Assert.NotNull(found);
        Assert.Equal("en_US-lessac-high", found!.Id);
        Assert.Equal(["http://mirror.example/lessac.onnx"], found.Files[0].Mirrors);

        Assert.True(CatalogBase<PiperCatalogVoice>.IsHttpOrHttpsUrl("https://example.org/a"));
        Assert.True(CatalogBase<PiperCatalogVoice>.IsHttpOrHttpsUrl("http://example.org/a"));
        Assert.False(CatalogBase<PiperCatalogVoice>.IsHttpOrHttpsUrl("file:///tmp/a"));
        Assert.False(CatalogBase<PiperCatalogVoice>.IsHttpOrHttpsUrl("not-a-url"));

        string modelsRoot = Path.Combine(_root, "catalog-bytes");
        Directory.CreateDirectory(Path.Combine(modelsRoot, "piper", "en_US-lessac-high"));
        // Matching size file -> skipped; missing or mismatched file -> counted.
        File.WriteAllBytes(Path.Combine(modelsRoot, "piper", "en_US-lessac-high", "en_US-lessac-high.onnx.json"), new byte[25]);

        var manifest = PiperCatalog.ManifestFor(found, "piper");
        Assert.Equal(100, CatalogBase<PiperCatalogVoice>.SumMissingBytes(manifest.Files, modelsRoot));
        Assert.Equal(100, CatalogBase<PiperCatalogVoice>.SumMissingFileBytes("piper/en_US-lessac-high", found.Files, modelsRoot));

        // Mismatched size on disk must still be counted as missing.
        File.WriteAllBytes(Path.Combine(modelsRoot, "piper", "en_US-lessac-high", "en_US-lessac-high.onnx"), new byte[50]);
        Assert.Equal(100, CatalogBase<PiperCatalogVoice>.SumMissingBytes(manifest.Files, modelsRoot));
    }

    private sealed class TestInstallerProbe(
        string modelsRoot,
        Func<Manifest, ModelDownloader>? downloaders = null)
        : VoiceInstallerBase(modelsRoot, downloaders)
    {
        public bool Prepare(Manifest manifest, string voiceId, string label, out string? error) =>
            PrepareManifestDirectories(manifest, voiceId, label, out error);

        public Task<bool> DownloadWithPruneAsync(
            Manifest manifest, Func<Task> pruneAsync, CancellationToken ct = default) =>
            RunDownloadWithPruneAsync(manifest, log: null, bytes: null, ct, pruneAsync);

        public Task<(bool AllSharedVerified, bool VoiceVerified)> VerifyAndDeleteCorruptAsync(
            Manifest manifest, string storePrefix, string voicePath, CancellationToken ct = default) =>
            VerifyAndDeleteCorruptUnderStoreAsync(manifest, storePrefix, voicePath, ct);

        public long DeleteDirectoryIfUnder(string dir, string storeRoot) =>
            TryDeleteDirectoryIfUnder(dir, storeRoot);
    }

    [Fact]
    public async Task VoiceInstallerBase_enforces_path_safety_temp_cleanup_and_corrupt_pruning()
    {
        string modelsRoot = Path.Combine(_root, "installer-base");
        Directory.CreateDirectory(modelsRoot);
        var probe = new TestInstallerProbe(modelsRoot);

        // 1. Traversal manifest entry must be refused before creating directories.
        var badManifest = new Manifest
        {
            Files = [new ManifestEntry { Path = "../escape/evil.onnx", Url = "https://example.org/x" }],
        };
        Assert.False(probe.Prepare(badManifest, "evil", "mock6", out string? prepErr));
        Assert.Contains("escaping", prepErr);

        // 2. VerifyAndDeleteCorruptUnderStoreAsync deletes hash-mismatched files while keeping verified ones.
        string storeDir = Path.Combine(modelsRoot, "mock6");
        string voicesDir = Path.Combine(storeDir, "voices");
        Directory.CreateDirectory(voicesDir);
        string sharedPath = Path.Combine(storeDir, "shared.onnx");
        string voicePath = Path.Combine(voicesDir, "alice.bin");
        byte[] goodBytes = Encoding.UTF8.GetBytes("good-shared");
        byte[] badBytes = Encoding.UTF8.GetBytes("corrupt-voice");
        await File.WriteAllBytesAsync(sharedPath, goodBytes);
        await File.WriteAllBytesAsync(voicePath, badBytes);

        var verifyManifest = new Manifest
        {
            Files =
            [
                new ManifestEntry
                {
                    Path = "mock6/shared.onnx",
                    Url = "https://example.org/shared.onnx",
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(goodBytes)),
                    Bytes = goodBytes.Length,
                },
                new ManifestEntry
                {
                    Path = "mock6/voices/alice.bin",
                    Url = "https://example.org/alice.bin",
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("expected-voice"))),
                    Bytes = 14,
                },
            ],
        };
        string storePrefix = Path.GetFullPath(storeDir) + Path.DirectorySeparatorChar;
        var (allShared, voiceOk) = await probe.VerifyAndDeleteCorruptAsync(verifyManifest, storePrefix, voicePath);
        Assert.True(allShared);
        Assert.False(voiceOk);
        Assert.True(File.Exists(sharedPath));
        Assert.False(File.Exists(voicePath));

        // 3. RunDownloadWithPruneAsync runs prune on cancellation and on download failure.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool prunedOnCancel = false;
        var singleEntryManifest = new Manifest
        {
            Files = [new ManifestEntry { Path = "mock6/voices/alice.bin", Url = "http://127.0.0.1:1/x", Sha256 = "00" }],
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            probe.DownloadWithPruneAsync(
                singleEntryManifest,
                () => { prunedOnCancel = true; return Task.CompletedTask; },
                cts.Token));
        Assert.True(prunedOnCancel);

        bool prunedOnFailure = false;
        var escapingManifest = new Manifest
        {
            Files = [new ManifestEntry { Path = "../escape.bin", Url = "http://127.0.0.1:1/x", Sha256 = "00" }],
        };
        bool downloadOk = await probe.DownloadWithPruneAsync(
            escapingManifest,
            () => { prunedOnFailure = true; return Task.CompletedTask; },
            CancellationToken.None);
        Assert.False(downloadOk);
        Assert.True(prunedOnFailure);

        // 4. TryDeleteDirectoryIfUnder refuses directories outside storeRoot.
        string outsideDir = Path.Combine(_root, "outside-store");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllBytes(Path.Combine(outsideDir, "keep.txt"), [1, 2, 3]);
        Assert.Equal(0, probe.DeleteDirectoryIfUnder(outsideDir, storeDir));
        Assert.True(Directory.Exists(outsideDir));
    }

    // =========================================================================
    // 5. StampCachedVoiceStore & EngineInstallState
    // =========================================================================

    [Fact]
    public void StampCachedVoiceStore_stamp_is_order_independent_and_bumps_generation_on_mutation()
    {
        var mock6 = CreateMock6Descriptor();
        using var reg = EngineCapabilities.RegisterForTest(mock6);

        string rootA = Path.Combine(_root, "store-a");
        string rootB = Path.Combine(_root, "store-b");
        DateTime fixedUtc = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

        static void SeedStore(string modelsRoot, string[] voiceIds, DateTime mtimeUtc)
        {
            string onnxDir = Path.Combine(modelsRoot, "mock6");
            string voicesDir = Path.Combine(onnxDir, "voices");
            Directory.CreateDirectory(voicesDir);

            string onnxFile = Path.Combine(onnxDir, "mock6.onnx");
            File.WriteAllBytes(onnxFile, [1, 2, 3, 4]);
            File.SetLastWriteTimeUtc(onnxFile, mtimeUtc);

            foreach (string id in voiceIds)
            {
                string path = Path.Combine(voicesDir, id + ".bin");
                File.WriteAllBytes(path, Encoding.UTF8.GetBytes($"voice-{id}"));
                File.SetLastWriteTimeUtc(path, mtimeUtc);
            }

            Directory.SetLastWriteTimeUtc(voicesDir, mtimeUtc);
            Directory.SetLastWriteTimeUtc(onnxDir, mtimeUtc);
        }

        SeedStore(rootA, ["alice", "bob", "carol"], fixedUtc);
        SeedStore(rootB, ["carol", "bob", "alice"], fixedUtc);

        var storeA = new StampCachedVoiceStore(rootA, mock6);
        var storeB = new StampCachedVoiceStore(rootB, mock6);

        var snapA1 = storeA.Snapshot();
        var snapB1 = storeB.Snapshot();
        Assert.Equal(snapA1.StampHash, snapB1.StampHash);
        Assert.Equal(["alice", "bob", "carol"], snapA1.InstalledVoices);
        Assert.Equal(1, storeA.ScanCount);
        Assert.Equal(1, snapA1.Generation);

        // Repeated Snapshot() without filesystem mutation does NOT bump Generation or ScanCount.
        var snapA2 = storeA.Snapshot();
        Assert.Equal(snapA1.Generation, snapA2.Generation);
        Assert.Equal(1, storeA.ScanCount);

        // Adding a new voice file bumps Generation and ScanCount.
        string davePath = Path.Combine(rootA, "mock6", "voices", "dave.bin");
        File.WriteAllBytes(davePath, Encoding.UTF8.GetBytes("voice-dave"));
        var snapA3 = storeA.Snapshot();
        Assert.True(snapA3.Generation > snapA2.Generation);
        Assert.Equal(2, storeA.ScanCount);
        Assert.Equal(["alice", "bob", "carol", "dave"], snapA3.InstalledVoices);

        // Modifying an existing voice file bumps Generation.
        File.WriteAllBytes(davePath, Encoding.UTF8.GetBytes("voice-dave-updated-bytes"));
        var snapA4 = storeA.Snapshot();
        Assert.True(snapA4.Generation > snapA3.Generation);
        Assert.Equal(3, storeA.ScanCount);

        // Unsafe voice IDs are rejected on query and ignored during scan.
        File.WriteAllBytes(Path.Combine(rootA, "mock6", "voices", " leading.bin"), [1]);
        File.WriteAllBytes(Path.Combine(rootA, "mock6", "voices", "..bin"), [1]);
        Assert.Null(storeA.VoicePath("../escape"));
        Assert.Null(storeA.VoicePath("a/b"));
        Assert.False(storeA.HasVoice(".."));
        Assert.False(storeA.HasVoice(" leading"));
        var snapA5 = storeA.Snapshot();
        Assert.Equal(["alice", "bob", "carol", "dave"], snapA5.InstalledVoices);
    }

    [Fact]
    public void EngineInstallState_gates_incomplete_markers_across_builtin_and_registered_engines()
    {
        var mock6 = CreateMock6Descriptor();
        using var reg = EngineCapabilities.RegisterForTest(mock6);

        string modelsRoot = Path.Combine(_root, "install-state");
        Directory.CreateDirectory(modelsRoot);

        // Empty modelsRoot -> nothing installed.
        Assert.False(EngineInstallState.HasAnyInstalledEngine(modelsRoot));
        Assert.Empty(EngineInstallState.DiscoverInstalled(modelsRoot));

        // Incomplete Supertonic (missing vocoder.onnx) + style JSON -> NOT installed.
        string stOnnx = Path.Combine(modelsRoot, "onnx");
        string stStyles = Path.Combine(modelsRoot, "voice_styles");
        Directory.CreateDirectory(stOnnx);
        Directory.CreateDirectory(stStyles);
        foreach (string req in SupertonicVoiceInstaller.RequiredOnnxFiles.Take(SupertonicVoiceInstaller.RequiredOnnxFiles.Count - 1))
            File.WriteAllBytes(Path.Combine(stOnnx, req), [1]);
        File.WriteAllText(Path.Combine(stStyles, "M1.json"), "{}");

        // Incomplete Piper (.onnx without .onnx.json) -> NOT installed.
        string piperVoiceDir = Path.Combine(modelsRoot, "piper", "en_US-lessac-high");
        Directory.CreateDirectory(piperVoiceDir);
        File.WriteAllBytes(Path.Combine(piperVoiceDir, "en_US-lessac-high.onnx"), [1]);

        // Incomplete mock6 (voice .bin without mock6.onnx) -> NOT installed.
        string mock6Voices = Path.Combine(modelsRoot, "mock6", "voices");
        Directory.CreateDirectory(mock6Voices);
        File.WriteAllBytes(Path.Combine(mock6Voices, "alice.bin"), [1]);

        Assert.False(EngineInstallState.HasAnyInstalledEngine(modelsRoot));
        Assert.Empty(EngineInstallState.DiscoverInstalled(modelsRoot));

        // Completing mock6's required asset makes mock6 discoverable.
        File.WriteAllBytes(Path.Combine(modelsRoot, "mock6", "mock6.onnx"), [1]);
        Assert.True(EngineInstallState.HasAnyInstalledEngine(modelsRoot));
        var discovered = EngineInstallState.DiscoverInstalled(modelsRoot);
        var info = Assert.Single(discovered);
        Assert.Equal("mock6", info.Descriptor.Key);
        Assert.Equal(["alice"], info.Snapshot.InstalledVoices);
    }

    // =========================================================================
    // 6. SettingsDocument & ScopedSettingsResolver
    // =========================================================================

    [Fact]
    public void SettingsDocument_reads_leniently_stamps_v10_and_syncs_DefaultVoice_only_for_Supertonic()
    {
        string path = Path.Combine(_root, "settings.json");

        // Missing file -> empty object.
        Assert.Empty(SettingsDocument.Read(path));

        // Lenient read (comments + trailing commas).
        File.WriteAllText(path, """
            {
              // user comment
              "defaultVoice": "M1",
              "TotalStep": 8,
            }
            """);
        var loaded = SettingsDocument.Read(path);
        Assert.Equal("M1", SettingsDocument.GetEffectiveVoice(loaded));

        // Malformed or non-object JSON must throw rather than silently wiping settings.
        string arrayPath = Path.Combine(_root, "array.json");
        File.WriteAllText(arrayPath, "[1, 2, 3]");
        Assert.Throws<InvalidDataException>(() => SettingsDocument.Read(arrayPath));

        string corruptPath = Path.Combine(_root, "corrupt.json");
        File.WriteAllText(corruptPath, "{ invalid json");
        Assert.ThrowsAny<JsonException>(() => SettingsDocument.Read(corruptPath));

        // SetVoice for Supertonic updates both VoiceId and DefaultVoice.
        SettingsDocument.SetVoice(loaded, "supertonic:F2");
        Assert.Equal("supertonic:F2", SettingsDocument.GetString(loaded, "VoiceId"));
        Assert.Equal("F2", SettingsDocument.GetString(loaded, "DefaultVoice"));
        Assert.Equal("supertonic:F2", SettingsDocument.GetEffectiveVoice(loaded));

        // SetVoice for Kokoro updates VoiceId but preserves existing DefaultVoice.
        SettingsDocument.SetVoice(loaded, "kokoro:af_alloy");
        Assert.Equal("kokoro:af_alloy", SettingsDocument.GetString(loaded, "VoiceId"));
        Assert.Equal("F2", SettingsDocument.GetString(loaded, "DefaultVoice"));
        Assert.Equal("kokoro:af_alloy", SettingsDocument.GetEffectiveVoice(loaded));

        // Write stamps SchemaVersion = 10 and appends trailing newline.
        SettingsDocument.Write(path, loaded);
        string written = File.ReadAllText(path);
        Assert.EndsWith("\n", written);
        Assert.Equal(10, SettingsSchema.EffectiveFileSchemaVersion(SettingsDocument.Read(path)));

        // Never downgrades higher SchemaVersion.
        loaded["SchemaVersion"] = 12;
        SettingsDocument.Write(path, loaded);
        Assert.Equal(12, SettingsSchema.EffectiveFileSchemaVersion(SettingsDocument.Read(path)));
    }

    [Fact]
    public void ScopedSettingsResolver_merges_Global_PerEngine_PerVoice_with_engine_filtering()
    {
        var mock6 = CreateMock6Descriptor(
            supportedSettingKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "EngineSpeed",
                "Precision",
            });
        using var reg = EngineCapabilities.RegisterForTest(mock6);

        var root = SettingsDocument.Parse("""
            {
              "EngineSpeed": 1.0,
              "TotalStep": 8,
              "Language": "en",
              "Provider": "auto",
              "PerEngine": {
                "Supertonic": { "TotalStep": 10, "Provider": "cpu" },
                "mock6": { "EngineSpeed": 1.2, "TotalStep": 99, "Precision": "int8" }
              },
              "PerVoice": {
                "M4": { "EngineSpeed": 1.35 },
                "mock6:alice": { "EngineSpeed": 1.5, "Language": "fr" }
              }
            }
            """);

        // Supertonic bare PerVoice + PerEngine merge; unscoped Provider is blocked.
        var st = ScopedSettingsResolver.ResolveFor(root, "supertonic:M4");
        Assert.Equal(1.35, (double)st["EngineSpeed"]!);
        Assert.Equal(10, (int)st["TotalStep"]!);
        Assert.Equal("auto", (string)st["Provider"]!);
        Assert.Null(st[SettingsScope.PerEngine]);
        Assert.Null(st[SettingsScope.PerVoice]);

        // Unqualified bare voice with bareResolver targeting mock6 resolves mock6 scopes + filtering.
        var m6 = ScopedSettingsResolver.ResolveFor(root, "alice", _ => mock6.Engine);
        Assert.Equal(1.5, (double)m6["EngineSpeed"]!);
        Assert.Equal("int8", (string)m6["Precision"]!);
        Assert.Equal(8, (int)m6["TotalStep"]!);   // TotalStep filtered out of mock6 PerEngine
        Assert.Equal("en", (string)m6["Language"]!); // Language filtered out of mock6 PerVoice
    }

    // =========================================================================
    // 7. ModelSet
    // =========================================================================

    [Fact]
    public void ModelSet_Fingerprint_is_bit_exact_for_Supertonic_and_FingerprintFor_is_descriptor_driven()
    {
        var mock6 = CreateMock6Descriptor(storeLayout: VoiceStoreLayout.VoicesSubdir);
        using var reg = EngineCapabilities.RegisterForTest(mock6);

        string modelsRoot = Path.Combine(_root, "modelset");
        Directory.CreateDirectory(Path.Combine(modelsRoot, "onnx"));
        File.WriteAllBytes(Path.Combine(modelsRoot, "onnx", "vocoder.onnx"), new byte[120]);
        File.WriteAllBytes(Path.Combine(modelsRoot, "onnx", "text_encoder.onnx"), new byte[240]);

        string baseline = ModelSet.Fingerprint(modelsRoot);
        Assert.NotEqual("none", baseline);

        // Adding ONNX files for other engines (including mock6) must NOT perturb Supertonic Fingerprint().
        Directory.CreateDirectory(Path.Combine(modelsRoot, "kokoro"));
        Directory.CreateDirectory(Path.Combine(modelsRoot, "piper", "en_US-lessac-high"));
        Directory.CreateDirectory(Path.Combine(modelsRoot, "mock6"));
        File.WriteAllBytes(Path.Combine(modelsRoot, "kokoro", "model.onnx"), new byte[500]);
        File.WriteAllBytes(Path.Combine(modelsRoot, "piper", "en_US-lessac-high", "en_US-lessac-high.onnx"), new byte[300]);
        File.WriteAllBytes(Path.Combine(modelsRoot, "mock6", "mock6.onnx"), new byte[700]);
        // Optimized cache copies must also be ignored.
        File.WriteAllBytes(Path.Combine(modelsRoot, "mock6", "mock6.optimized-cpu.onnx"), new byte[999]);

        Assert.Equal(baseline, ModelSet.Fingerprint(modelsRoot));

        string mock6Fp1 = ModelSet.FingerprintFor(modelsRoot, mock6);
        Assert.NotEqual("none", mock6Fp1);
        Assert.NotEqual(baseline, mock6Fp1);

        // Replacing mock6.onnx size changes mock6 fingerprint, while changing optimized copy does not.
        File.WriteAllBytes(Path.Combine(modelsRoot, "mock6", "mock6.optimized-cpu.onnx"), new byte[1234]);
        Assert.Equal(mock6Fp1, ModelSet.FingerprintFor(modelsRoot, mock6));

        File.WriteAllBytes(Path.Combine(modelsRoot, "mock6", "mock6.onnx"), new byte[701]);
        Assert.NotEqual(mock6Fp1, ModelSet.FingerprintFor(modelsRoot, mock6));
    }

    // =========================================================================
    // 8. Gate 2 Regression Tests (Core Edge Cases)
    // =========================================================================

    [Fact]
    public void StampCachedVoiceStore_handles_null_and_overlapping_patterns_missing_dir_and_broken_symlinks()
    {
        // 1. Null VoiceFilePatterns must not poison stamp with long.MinValue or fail scan.
        var nullPatternDesc = CreateMock6Descriptor() with
        {
            Engine = (VoiceEngine)102,
            Key = "mocknullpat",
            StoreFolderName = "mocknullpat",
            OnnxFolderName = "mocknullpat",
            VoiceFilePatterns = null!,
            RequiredOnnxAssets = [],
        };
        string nullRoot = Path.Combine(_root, "g2-null-pat");
        string nullVoices = Path.Combine(nullRoot, "mocknullpat", "voices");
        Directory.CreateDirectory(nullVoices);
        File.WriteAllBytes(Path.Combine(nullVoices, "alice.bin"), [1, 2, 3]);

        var nullStore = new StampCachedVoiceStore(nullRoot, nullPatternDesc);
        var snap1 = nullStore.Snapshot();
        Assert.True(snap1.HasModel);
        Assert.NotEqual(long.MinValue, snap1.StampHash);
        Assert.Equal(["alice"], snap1.InstalledVoices);
        Assert.Equal(1, nullStore.ScanCount);
        _ = nullStore.Snapshot();
        Assert.Equal(1, nullStore.ScanCount);

        // 2. Missing OnnxRoot or VoicesRoot -> HasModel == false.
        string missingRoot = Path.Combine(_root, "g2-missing");
        Directory.CreateDirectory(missingRoot);
        var missingOnnxStore = new StampCachedVoiceStore(missingRoot, nullPatternDesc);
        Assert.False(missingOnnxStore.Snapshot().HasModel);

        var noOnnxFolderDesc = nullPatternDesc with { OnnxFolderName = "" };
        var missingVoicesStore = new StampCachedVoiceStore(missingRoot, noOnnxFolderDesc);
        Assert.False(missingVoicesStore.Snapshot().HasModel);

        // 3. Broken symlinks on Linux must be excluded from InstalledVoices.
        string brokenLink = Path.Combine(nullVoices, "broken.bin");
        File.CreateSymbolicLink(brokenLink, Path.Combine(_root, "does-not-exist.bin"));
        var snapAfterLink = nullStore.Snapshot();
        Assert.Equal(["alice"], snapAfterLink.InstalledVoices);

        // 4. Overlapping VoiceFilePatterns (["*.bin", "*.bin"]) must NOT cancel _xor!
        var overlapDesc = CreateMock6Descriptor() with
        {
            Engine = (VoiceEngine)103,
            Key = "mockoverlap",
            StoreFolderName = "mockoverlap",
            OnnxFolderName = "mockoverlap",
            VoiceFilePatterns = ["*.bin", "*.bin"],
            RequiredOnnxAssets = [],
        };
        string overlapRoot = Path.Combine(_root, "g2-overlap");
        string overlapVoices = Path.Combine(overlapRoot, "mockoverlap", "voices");
        Directory.CreateDirectory(overlapVoices);
        string overlapAlice = Path.Combine(overlapVoices, "alice.bin");
        File.WriteAllBytes(overlapAlice, [1, 2, 3]);

        var overlapStore = new StampCachedVoiceStore(overlapRoot, overlapDesc);
        var ov1 = overlapStore.Snapshot();
        Assert.Equal(["alice"], ov1.InstalledVoices);

        // Mutating alice.bin must change StampHash and bump Generation even with duplicate patterns!
        File.WriteAllBytes(overlapAlice, [1, 2, 3, 4, 5, 6]);
        var ov2 = overlapStore.Snapshot();
        Assert.NotEqual(ov1.StampHash, ov2.StampHash);
        Assert.True(ov2.Generation > ov1.Generation);
    }

    [Fact]
    public void EngineDescriptor_SupportsSettingKey_rejects_bogus_keys_even_before_SupportedSettingKeys_is_read()
    {
        var fresh = new EngineDescriptor
        {
            SupportsDiffusionSteps = false,
            SupportsCfgScale = false,
            SupportsPerUtteranceLanguage = false,
        };

        // Call SupportsSettingKey BEFORE accessing .SupportedSettingKeys.
        Assert.False(fresh.SupportsSettingKey("BogusKey"));
        Assert.False(fresh.SupportsSettingKey(""));
        Assert.False(fresh.SupportsSettingKey("TotalStep"));
        Assert.False(fresh.SupportsSettingKey("totalstep"));
        Assert.True(fresh.SupportsSettingKey("engineSpeed"));
        Assert.True(fresh.SupportsSettingKey("EngineSpeed"));
    }

    [Fact]
    public void SettingsDocument_SetVoice_and_ScopedSettingsResolver_remove_case_variant_duplicates()
    {
        var doc = SettingsDocument.Parse("""
            {
              "voiceId": "kokoro:af_heart",
              "defaultVoice": "M1",
              "engineSpeed": 1.0,
              "PerEngine": {
                "kokoro": { "EngineSpeed": 1.4 }
              }
            }
            """);

        SettingsDocument.SetVoice(doc, "supertonic:F3");
        Assert.Equal("supertonic:F3", doc["VoiceId"]?.GetValue<string>());
        Assert.Equal("F3", doc["DefaultVoice"]?.GetValue<string>());
        Assert.False(doc.ContainsKey("voiceId"));
        Assert.False(doc.ContainsKey("defaultVoice"));

        var resolved = ScopedSettingsResolver.ResolveFor(doc, "kokoro:af_heart");
        Assert.Equal(1.4, resolved["EngineSpeed"]?.GetValue<double>());
        Assert.False(resolved.ContainsKey("engineSpeed"));
    }

    // =========================================================================
    // 9. Milestone 1E Static Source Guardrails
    // =========================================================================

    [Fact]
    public void Core_and_OnnxShared_contain_zero_removed_Phase1_shims_or_layer_violations()
    {
        string repoRoot = FindRepoRoot();

        string coreDir = Path.Combine(repoRoot, "src", "VibeSuperTonic.Core");
        Assert.Empty(Directory.GetFiles(coreDir, "Polyg2pLibrary.cs", SearchOption.AllDirectories));

        string[] coreForbidden =
        [
            "SupertonicOnlyKeys",
            "bool isPiper",
            "NonSupertonicIntraOpThreads",
            "storedSupertonicProfile",
            "MayBePiper",
            "ForStrict",
            "VoicePicker.Locate(",
            "Polyg2pLibrary",
            "NativeLibrary",
            "DllImport",
            "LibraryImport",
        ];

        foreach (string file in EnumerateSourceFiles(coreDir))
        {
            string code = StripLineComments(File.ReadAllText(file));
            foreach (string token in coreForbidden)
                Assert.DoesNotContain(token, code, StringComparison.Ordinal);
        }

        string sharedDir = Path.Combine(repoRoot, "src", "VibeSuperTonic.Onnx.Shared");
        foreach (string file in EnumerateSourceFiles(sharedDir))
        {
            string code = StripLineComments(File.ReadAllText(file));
            Assert.DoesNotMatch(new Regex(@"(?:DllImport|LibraryImport)\s*\(\s*""libc""", RegexOptions.IgnoreCase), code);
            Assert.DoesNotContain("VibeSuperTonic.Piper", code, StringComparison.Ordinal);
            Assert.DoesNotContain("EspeakPhonemizer", code, StringComparison.Ordinal);
            Assert.DoesNotContain("EspeakLibrary", code, StringComparison.Ordinal);
            Assert.DoesNotContain("libespeak", code, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root) =>
        Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(p =>
            {
                string norm = p.Replace('\\', '/');
                return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                       && !norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
            });

    private static string StripLineComments(string source) =>
        Regex.Replace(source, @"//.*$", "", RegexOptions.Multiline);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing VibeSuperTonic.linux.slnx.");
    }
}
