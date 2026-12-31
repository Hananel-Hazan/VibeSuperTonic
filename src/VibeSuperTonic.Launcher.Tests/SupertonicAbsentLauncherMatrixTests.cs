using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Launcher;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Windows.Common;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class SupertonicAbsentLauncherMatrixTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-5e-launcher-{Guid.NewGuid():N}");

    private string BaseDir => _root;
    private string ModelsRoot => Path.Combine(_root, "models");
    private string DataDir => Path.Combine(_root, "data");

    public SupertonicAbsentLauncherMatrixTests()
    {
        Directory.CreateDirectory(BaseDir);
        Directory.CreateDirectory(ModelsRoot);
        Directory.CreateDirectory(DataDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static void AssertNoSupertonicAssets(string modelsRoot)
    {
        Assert.False(Directory.Exists(Path.Combine(modelsRoot, "onnx")),
            "models/onnx must not exist in Supertonic-absent Launcher matrix fixtures.");
        Assert.False(Directory.Exists(Path.Combine(modelsRoot, "voice_styles")),
            "models/voice_styles must not exist in Supertonic-absent Launcher matrix fixtures.");
    }

    private static Registration.State MakeState(string baseDir, int expectedVoiceCount) => new(
        BaseDir: baseDir,
        X64ComHostPath: Path.Combine(baseDir, "engine", "x64", "VibeSuperTonic.Engine.comhost.dll"),
        X86ComHostPath: Path.Combine(baseDir, "engine", "x86", "VibeSuperTonic.Engine.comhost.dll"),
        X86ComHostExists: false,
        X64RuntimeInstalled: true,
        X86RuntimeInstalled: false,
        X86Available: false,
        TokensComplete: true,
        ClsidX64Correct: true,
        ClsidX86Correct: true,
        BaseDirRecorded: true,
        X86TokensPresent: false,
        ClsidX86Registered: false,
        ExpectedVoiceCount: expectedVoiceCount);

    private void SeedPhonikudAssets()
    {
        Directory.CreateDirectory(PhonikudAssets.DirectoryFor(ModelsRoot));
        File.WriteAllBytes(PhonikudAssets.ModelPathFor(ModelsRoot), [1, 2, 3, 4]);
        File.WriteAllText(PhonikudAssets.TokenizerPathFor(ModelsRoot), "{}");
    }

    private void SeedPhonikudPiperVoice(string bareId)
    {
        SeedPhonikudAssets();
        string dir = Path.Combine(ModelsRoot, "piper", bareId);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, bareId + ".onnx"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(dir, bareId + ".onnx.json"),
            """{"audio":{"sample_rate":22050},"phoneme_type":"phonikud","lang_code":"he-IL","phoneme_id_map":{"_":[0],"^":[1],"$":[2]}}""");
    }

    private void SeedEspeakPiperVoice(string bareId)
    {
        string dir = Path.Combine(ModelsRoot, "piper", bareId);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, bareId + ".onnx"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(dir, bareId + ".onnx.json"),
            """{"audio":{"sample_rate":22050},"espeak":{"voice":"en-us"},"phoneme_type":"espeak","phoneme_id_map":{"_":[0],"^":[1],"$":[2]}}""");
    }

    private void SeedKokoroVoice(string bareId)
    {
        Directory.CreateDirectory(KokoroAssets.VoicesDirectoryFor(ModelsRoot));
        File.WriteAllBytes(Path.Combine(KokoroAssets.DirectoryFor(ModelsRoot), KokoroAssets.Int8ModelFileName), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(KokoroAssets.VoicesDirectoryFor(ModelsRoot), bareId + ".bin"), [1, 2, 3, 4]);
    }

    private void SeedPhononVoice(string bareId)
    {
        Directory.CreateDirectory(PhononAssets.VoicesDirectoryFor(ModelsRoot));
        File.WriteAllBytes(PhononAssets.Int8ModelPathFor(ModelsRoot), [1]);
        File.WriteAllBytes(PhononAssets.Int8ModelDataPathFor(ModelsRoot), [1]);
        File.WriteAllBytes(PhononAssets.MimiDecoderPathFor(ModelsRoot), [1]);
        File.WriteAllBytes(PhononAssets.MimiDecoderDataPathFor(ModelsRoot), [1]);
        File.WriteAllText(PhononAssets.TokenizerPathFor(ModelsRoot), "{}");
        File.WriteAllBytes(Path.Combine(PhononAssets.VoicesDirectoryFor(ModelsRoot), bareId + ".bin"), [1, 2, 3, 4]);
    }

    private void SeedBlueTtsVoice(string bareId)
    {
        string dir = BlueTtsAssets.DirectoryFor(ModelsRoot);
        Directory.CreateDirectory(BlueTtsAssets.VoicesDirectoryFor(ModelsRoot));
        Directory.CreateDirectory(BlueTtsAssets.Polyg2pDataDirectoryFor(ModelsRoot));
        Directory.CreateDirectory(BlueTtsAssets.RenikudDirectoryFor(ModelsRoot));
        foreach (string req in BlueTtsAssets.SharedCoreFiles)
            File.WriteAllText(Path.Combine(dir, req), "{}");
        File.WriteAllBytes(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), [1, 2, 3, 4]);
        foreach (string dataFile in BlueTtsAssets.Polyg2pNolexFiles)
            File.WriteAllBytes(Path.Combine(BlueTtsAssets.Polyg2pDataDirectoryFor(ModelsRoot), dataFile), [1]);
        File.WriteAllBytes(BlueTtsAssets.RenikudModelPathFor(ModelsRoot), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(BlueTtsAssets.VoicesDirectoryFor(ModelsRoot), bareId + ".json"), "{}");
    }

    private void SeedEngine(string matrixKey)
    {
        switch (matrixKey)
        {
            case "piper_phonikud":
                SeedPhonikudPiperVoice("he_IL-shaul-phonikud");
                // Also drop an espeak-backed Piper voice to prove Windows discovery strictly excludes it!
                SeedEspeakPiperVoice("en_US-lessac-medium");
                break;
            case "kokoro":
                SeedKokoroVoice("af_heart");
                break;
            case "phonon":
                SeedPhononVoice("alba");
                break;
            case "bluetts":
                SeedBlueTtsVoice("en_us_female_1");
                break;
            case "empty":
                File.WriteAllText(Path.Combine(BaseDir, "models-manifest.json"), """
                    {
                      "version": "1",
                      "files": [
                        { "path": "models/onnx/tts.json", "url": "https://example.invalid/tts.json", "sha256": "0", "bytes": 10 }
                      ]
                    }
                    """);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(matrixKey), matrixKey);
        }
    }

    private static (VoiceEngine Engine, string Voice1, string Voice2, int SampleRate, string Precision) SpecFor(string matrixKey) =>
        matrixKey switch
        {
            "piper_phonikud" => (VoiceEngine.Piper, "piper:he_IL-shaul-phonikud", "piper:he_IL-dan-phonikud", 22050, EngineCapabilities.PrecisionFp32),
            "kokoro" => (VoiceEngine.Kokoro, "kokoro:af_heart", "kokoro:bf_emma", KokoroVocab.SampleRate, EngineCapabilities.PrecisionInt8),
            "phonon" => (VoiceEngine.Phonon, "phonon:alba", "phonon:marius", PhononConstants.SampleRate, EngineCapabilities.PrecisionInt8),
            "bluetts" => (VoiceEngine.BlueTts, "bluetts:en_us_female_1", "bluetts:adam", BlueTtsAssets.SampleRate, BlueTtsAssets.PrecisionInt8),
            "empty" => (VoiceEngine.Unspecified, "", "", 0, EngineCapabilities.PrecisionFp32),
            _ => throw new ArgumentOutOfRangeException(nameof(matrixKey), matrixKey),
        };

    private static BenchmarkMachine FactsFor(string modelsRoot, string voiceId, string precision)
    {
        var parsed = VoiceId.Parse(voiceId);
        var engine = parsed.Engine == VoiceEngine.Unspecified ? VoiceEngine.Supertonic : parsed.Engine;
        var desc = EngineCapabilities.For(engine);
        return new BenchmarkMachine(
            MachineId: "m-launcher-5e",
            Cpu: "TestCPU",
            LogicalProcessors: 8,
            ModelSet: ModelSet.FingerprintFor(modelsRoot, desc, voiceId),
            TotalStep: 6,
            Voice: voiceId,
            Language: "en",
            PowerState: PowerStates.Ac,
            IdleCpuPercent: 2.0,
            Engine: desc.Key,
            Precision: desc.ResolvePrecision(precision));
    }

    private static BenchmarkProfile MakeProfile(string modelsRoot, string voiceId, string precision, int threads = 4)
    {
        var machine = FactsFor(modelsRoot, voiceId, precision);
        var row = new BenchmarkRow($"{threads}", threads, ExecutionProviders.Cpu, 180.0, 0.18, 2.5, 0.45, Spread: 0.04);
        return new BenchmarkProfile(
            Threads: threads,
            Provider: ExecutionProviders.Cpu,
            MeasuredUtc: "2026-12-31T12:00:00Z",
            Machine: machine,
            Table: [row],
            NotVaried: ["inter-op threads"],
            SampleSeconds: 1.0,
            TieBand: 0.08);
    }

    [Theory]
    [InlineData("piper_phonikud")]
    [InlineData("kokoro")]
    [InlineData("phonon")]
    [InlineData("bluetts")]
    [InlineData("empty")]
    public async Task Launcher_matrix_operates_cleanly_without_Supertonic(string matrixKey)
    {
        SeedEngine(matrixKey);
        AssertNoSupertonicAssets(ModelsRoot);

        var (engine, voice1, voice2, expectedRate, precision) = SpecFor(matrixKey);

        // 1. Voices.DiscoverInstalled: pure-C# Phonikud included, espeak Piper excluded, 0 Supertonic.
        var discovered = Voices.DiscoverInstalled(BaseDir);
        Assert.DoesNotContain(discovered, v => v.Engine == VoiceEngine.Supertonic);
        Assert.DoesNotContain(discovered, v => v.Id == "en_US-lessac-medium");

        if (matrixKey == "empty")
        {
            Assert.Empty(discovered);
        }
        else
        {
            var only = Assert.Single(discovered);
            Assert.Equal(engine, only.Engine);
            Assert.Equal(voice1, only.QualifiedId);
            Assert.Equal(expectedRate, only.SampleRate);
            if (matrixKey == "piper_phonikud")
                Assert.Equal("40D", only.PrimaryHexLcid);
        }

        // 2. Checks.ModelsCheck & Checks.VoiceStylesCheck without models/onnx.
        var state = MakeState(BaseDir, discovered.Count);
        var modelsCheck = Checks.ModelsCheck(state);
        var stylesCheck = Checks.VoiceStylesCheck(state);

        if (matrixKey == "empty")
        {
            Assert.False(modelsCheck.Ok);
            Assert.True(modelsCheck.NeedsConsent);
            Assert.Contains("Kokoro", modelsCheck.FixHint ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Phonikud", modelsCheck.FixHint ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.True(stylesCheck.Ok);
            AssertNoSupertonicAssets(ModelsRoot);
        }
        else
        {
            Assert.True(modelsCheck.Ok, modelsCheck.Detail);
            Assert.True(stylesCheck.Ok, stylesCheck.Detail);
        }

        // 3. MeasurementCoordinator: downloaded-only, second-voice NeedsMeasurement, cancel, removal.
        string statePath = Path.Combine(DataDir, MeasurementStateStore.FileName);
        string benchPath = Path.Combine(DataDir, BenchmarkStore.FileName);

        var coordinator = new MeasurementCoordinator(
            statePath,
            benchPath,
            () => Voices.ForRegistration(BaseDir),
            vid => FactsFor(ModelsRoot, vid, precision),
            runSweepAsync: (vid, _, _, _, onRow, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var prof = MakeProfile(ModelsRoot, vid, precision);
                onRow?.Report(new BenchmarkProgress(1, 1, prof.Table[0]));
                return Task.FromResult(new SweepOutcome(prof, ["ok"]));
            });

        var initialSnap = await coordinator.RefreshAsync();
        if (matrixKey == "empty")
        {
            Assert.Empty(initialSnap.Voices);
            Assert.Empty(initialSnap.Pending);
            var emptyRes = await coordinator.MeasurePendingAsync();
            Assert.Equal(0, emptyRes.Attempted);
            AssertNoSupertonicAssets(ModelsRoot);
            return;
        }

        var pendingRec = Assert.Single(initialSnap.Pending);
        Assert.Equal(voice1, pendingRec.VoiceId);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, pendingRec.Status);

        var batch1 = await coordinator.MeasurePendingAsync();
        Assert.Equal(1, batch1.MeasuredCount);
        Assert.False(batch1.Cancelled);

        // Add second voice on disk: ONLY the new voice is NeedsMeasurement!
        switch (matrixKey)
        {
            case "piper_phonikud": SeedPhonikudPiperVoice("he_IL-dan-phonikud"); break;
            case "kokoro": SeedKokoroVoice("bf_emma"); break;
            case "phonon": SeedPhononVoice("marius"); break;
            case "bluetts": SeedBlueTtsVoice("adam"); break;
        }

        var afterSecond = await coordinator.MarkNeedsMeasurementAsync(voice2, "downloaded");
        Assert.Equal(2, afterSecond.Voices.Count);
        Assert.Single(afterSecond.Measured, m => m.VoiceId == voice1);
        Assert.Single(afterSecond.Pending, p => p.VoiceId == voice2 && p.Status == MeasurementStatus.NeedsMeasurement);

        // Mid-batch cancel while measuring voice2 preserves Measured on voice1 and marks voice2 Cancelled.
        using (var cancelCts = new CancellationTokenSource())
        {
            var cancelCoord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => Voices.ForRegistration(BaseDir),
                vid => FactsFor(ModelsRoot, vid, precision),
                runSweepAsync: (vid, _, _, _, _, ct) =>
                {
                    if (string.Equals(vid, voice2, StringComparison.OrdinalIgnoreCase))
                    {
                        cancelCts.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    return Task.FromResult(new SweepOutcome(MakeProfile(ModelsRoot, vid, precision), ["ok"]));
                });

            var cancelBatch = await cancelCoord.MeasurePendingAsync(ct: cancelCts.Token);
            Assert.True(cancelBatch.Cancelled);
            var afterCancel = MeasurementStateStore.Load(statePath);
            Assert.Equal(MeasurementStatus.Measured, afterCancel.Voices[voice1].Status);
            Assert.Equal(MeasurementStatus.Cancelled, afterCancel.Voices[voice2].Status);
        }

        // Remove voice2 from disk -> RemoveVoiceAsync prunes it cleanly while keeping voice1 Measured.
        switch (matrixKey)
        {
            case "piper_phonikud":
                Directory.Delete(Path.Combine(ModelsRoot, "piper", "he_IL-dan-phonikud"), recursive: true);
                break;
            case "kokoro":
                File.Delete(Path.Combine(KokoroAssets.VoicesDirectoryFor(ModelsRoot), "bf_emma.bin"));
                break;
            case "phonon":
                File.Delete(Path.Combine(PhononAssets.VoicesDirectoryFor(ModelsRoot), "marius.bin"));
                break;
            case "bluetts":
                File.Delete(Path.Combine(BlueTtsAssets.VoicesDirectoryFor(ModelsRoot), "adam.json"));
                break;
        }
        var afterRemove = await coordinator.RemoveVoiceAsync(voice2);
        var remaining = Assert.Single(afterRemove.Voices);
        Assert.Equal(voice1, remaining.VoiceId);
        Assert.Equal(MeasurementStatus.Measured, remaining.Status);

        // 4. EngineSettings.ResolveFor capability filtering per engine.
        var desc = EngineCapabilities.For(engine);
        var settings = new EngineSettings
        {
            TotalStep = 8,
            DspRate = 1.0f,
            EngineSpeed = 1.0f,
            CfgScale = 4.0f,
            RateClampCeiling = 1.5f,
            Precision = EngineCapabilities.PrecisionFp32,
            PerEngine =
            {
                [desc.Key] = new VoiceOverride
                {
                    TotalStep = 14,
                    CfgScale = 5.2f,
                    RateClampCeiling = 2.0f,
                    DspRate = 1.15f,
                    Precision = EngineCapabilities.PrecisionInt8,
                },
            },
            PerVoice =
            {
                [voice1] = new VoiceOverride
                {
                    TotalStep = 12,
                    CfgScale = 3.5f,
                    DspRate = 1.25f,
                    VolumeTrimDb = -2.5f,
                },
            },
        };

        var resolved = settings.ResolveFor(voice1);
        Assert.Equal(1.25f, resolved.DspRate, 3);
        Assert.Equal(-2.5f, resolved.VolumeTrimDb, 3);
        Assert.Equal(1.5f, resolved.RateClampCeiling, 3); // inapplicable outside Supertonic
        Assert.Equal(desc.SupportsDiffusionSteps ? 12 : 8, resolved.TotalStep);
        Assert.Equal(desc.SupportsCfgScale ? 3.5f : 4.0f, resolved.CfgScale ?? 4.0f, 2);
        Assert.Equal(
            desc.SupportsPrecisionOverride ? EngineCapabilities.PrecisionInt8 : EngineCapabilities.PrecisionFp32,
            resolved.Precision);

        // 5. BenchmarkStore.TrySaveFor / LoadFor + EngineExecutionPolicy.DecideForEngine without Supertonic.
        var explicitProfile = MakeProfile(ModelsRoot, voice1, precision, threads: 2);
        Assert.True(BenchmarkStore.TrySaveFor(benchPath, explicitProfile, out string? saveError), saveError);
        var storedProfile = BenchmarkStore.LoadFor(benchPath, FactsFor(ModelsRoot, voice1, precision));
        Assert.NotNull(storedProfile);
        Assert.Equal(2, storedProfile!.Threads);
        Assert.Equal(desc.Key, storedProfile.Machine.Engine);

        // 5a. Stored CPU benchmark profile must be honored by EngineExecutionPolicy for every engine.
        var decisionFromCpuProfile = EngineExecutionPolicy.DecideForEngine(
            desc,
            precision,
            storedProfile,
            FactsFor(ModelsRoot, voice1, precision),
            maxCpuPercent: CpuBudget.DefaultMaxCpuPercent,
            processorCount: 8,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false,
            gpuProvider: ExecutionProviders.DirectMl);

        Assert.Equal(ExecutionProviders.Cpu, decisionFromCpuProfile.Provider);
        Assert.Equal(2, decisionFromCpuProfile.Threads);
        Assert.True(decisionFromCpuProfile.FromProfile);

        // 5b. Unbenchmarked Auto + DirectML selects DirectML iff the engine/precision is DirectML-eligible.
        var decisionUnbenchmarked = EngineExecutionPolicy.DecideForEngine(
            desc,
            precision,
            engineProfile: null,
            FactsFor(ModelsRoot, voice1, precision),
            maxCpuPercent: CpuBudget.DefaultMaxCpuPercent,
            processorCount: 8,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false,
            gpuProvider: ExecutionProviders.DirectMl);

        if (desc.IsGpuEligible(precision, ExecutionProviders.DirectMl))
            Assert.Equal(ExecutionProviders.DirectMl, decisionUnbenchmarked.Provider);
        else
            Assert.Equal(ExecutionProviders.Cpu, decisionUnbenchmarked.Provider);

        AssertNoSupertonicAssets(ModelsRoot);
    }
}
