using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class SupertonicAbsentUiMatrixTests
{
    private sealed record EngineMatrixSpec(
        string MatrixKey,
        string EngineKey,
        string PrimaryVoiceId,
        string PrimaryVoiceName,
        string SecondaryVoiceId,
        string SecondaryVoiceName,
        string LanguageCode,
        string LanguageDisplay,
        int SampleRate,
        string Quality);

    private static readonly IReadOnlyDictionary<string, EngineMatrixSpec> Specs =
        new Dictionary<string, EngineMatrixSpec>(StringComparer.Ordinal)
        {
            ["piper"] = new(
                "piper", "piper",
                "piper:en_US-joe-medium", "en_US-joe-medium",
                "piper:de_DE-thorsten-high", "de_DE-thorsten-high",
                "en_US", "English (United States)", 22050, "medium"),
            ["kokoro"] = new(
                "kokoro", "kokoro",
                "kokoro:af_heart", "af_heart",
                "kokoro:bf_emma", "bf_emma",
                "en_US", "English (United States)", 24000, "int8"),
            ["phonon"] = new(
                "phonon", "phonon",
                "phonon:default", "default",
                "phonon:alba", "alba",
                "en", "English", 24000, "int8"),
            ["bluetts"] = new(
                "bluetts", "bluetts",
                "bluetts:adam", "adam",
                "bluetts:eva", "eva",
                "en", "Multilingual (EN/HE/ES/IT/DE/RU)", 44100, "int8"),
            ["empty"] = new(
                "empty", "",
                "", "",
                "", "",
                "en", "", 0, ""),
        };

    public static IEnumerable<object[]> MatrixKeys() =>
    [
        ["piper"],
        ["kokoro"],
        ["phonon"],
        ["bluetts"],
        ["empty"],
    ];

    public static IEnumerable<object[]> NonEmptyMatrixKeys() =>
    [
        ["piper"],
        ["kokoro"],
        ["phonon"],
        ["bluetts"],
    ];

    private static void SeedModelsRoot(string modelsRoot, string engineKey, string bareVoiceId)
    {
        Directory.CreateDirectory(modelsRoot);

        switch (engineKey)
        {
            case "":
                break;

            case "piper":
            {
                string voiceDir = Path.Combine(modelsRoot, PiperVoiceInstaller.StoreFolderName, bareVoiceId);
                Directory.CreateDirectory(voiceDir);
                File.WriteAllBytes(Path.Combine(voiceDir, bareVoiceId + ".onnx"), [1, 2, 3, 4]);
                File.WriteAllText(Path.Combine(voiceDir, bareVoiceId + ".onnx.json"), """{"audio":{"sample_rate":22050}}""");
                break;
            }

            case "kokoro":
            {
                Directory.CreateDirectory(KokoroAssets.DirectoryFor(modelsRoot));
                Directory.CreateDirectory(KokoroAssets.VoicesDirectoryFor(modelsRoot));
                File.WriteAllBytes(KokoroAssets.ModelPathFor(modelsRoot, EngineCapabilities.PrecisionInt8), [1, 2, 3, 4]);
                string voicePath = KokoroAssets.VoicePathFor(modelsRoot, bareVoiceId)
                    ?? throw new InvalidOperationException($"Invalid kokoro test voice '{bareVoiceId}'.");
                File.WriteAllBytes(voicePath, new byte[1024]);
                break;
            }

            case "phonon":
            {
                Directory.CreateDirectory(PhononAssets.DirectoryFor(modelsRoot));
                Directory.CreateDirectory(PhononAssets.VoicesDirectoryFor(modelsRoot));
                File.WriteAllBytes(PhononAssets.Int8ModelPathFor(modelsRoot), [1, 2, 3, 4]);
                File.WriteAllBytes(PhononAssets.Int8ModelDataPathFor(modelsRoot), [1, 2, 3, 4]);
                File.WriteAllBytes(PhononAssets.MimiDecoderPathFor(modelsRoot), [1, 2, 3, 4]);
                File.WriteAllBytes(PhononAssets.MimiDecoderDataPathFor(modelsRoot), [1, 2, 3, 4]);
                File.WriteAllText(PhononAssets.TokenizerPathFor(modelsRoot), "{}");
                string voicePath = PhononAssets.VoicePathFor(modelsRoot, bareVoiceId)
                    ?? throw new InvalidOperationException($"Invalid phonon test voice '{bareVoiceId}'.");
                File.WriteAllBytes(voicePath, new byte[1024]);
                break;
            }

            case "bluetts":
            {
                string dir = BlueTtsAssets.DirectoryFor(modelsRoot);
                Directory.CreateDirectory(dir);
                Directory.CreateDirectory(BlueTtsAssets.VoicesDirectoryFor(modelsRoot));
                foreach (string shared in BlueTtsAssets.SharedCoreFiles)
                    File.WriteAllBytes(Path.Combine(dir, shared), [1, 2, 3, 4]);
                File.WriteAllBytes(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), [1, 2, 3, 4]);
                File.WriteAllText(BlueTtsAssets.VoicePathFor(modelsRoot, bareVoiceId), "{}");
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(engineKey), engineKey, "Unsupported matrix engine.");
        }
    }

    private static List<VoiceEntry> BuildCatalogAvailable(string excludeVoiceId)
    {
        var all = new List<VoiceEntry>
        {
            TestHelpers.MakeVoice("piper:en_US-joe-medium", "piper", "en_US-joe-medium", installed: false,
                languageCode: "en_US", language: "English (United States)", quality: "medium", sampleRate: 22050, licence: "MIT", licenceClass: "mit"),
            TestHelpers.MakeVoice("piper:de_DE-thorsten-high", "piper", "de_DE-thorsten-high", installed: false,
                languageCode: "de_DE", language: "German (Germany)", quality: "high", sampleRate: 22050, licence: "MIT", licenceClass: "mit"),
            TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", installed: false,
                languageCode: "en_US", language: "English (United States)", quality: "int8", sampleRate: 24000, licence: "Apache-2.0", licenceClass: "apache"),
            TestHelpers.MakeVoice("kokoro:bf_emma", "kokoro", "bf_emma", installed: false,
                languageCode: "en_GB", language: "English (United Kingdom)", quality: "int8", sampleRate: 24000, licence: "Apache-2.0", licenceClass: "apache"),
            TestHelpers.MakeVoice("phonon:default", "phonon", "default", installed: false,
                languageCode: "en", language: "English", quality: "int8", sampleRate: 24000, licence: "Apache-2.0", licenceClass: "apache"),
            TestHelpers.MakeVoice("phonon:alba", "phonon", "alba", installed: false,
                languageCode: "en", language: "English", quality: "int8", sampleRate: 24000, licence: "Apache-2.0", licenceClass: "apache"),
            TestHelpers.MakeVoice("bluetts:adam", "bluetts", "adam", installed: false,
                languageCode: "en", language: "Multilingual (EN/HE/ES/IT/DE/RU)", quality: "int8", sampleRate: 44100, licence: "CC BY 4.0", licenceClass: "by"),
            TestHelpers.MakeVoice("bluetts:eva", "bluetts", "eva", installed: false,
                languageCode: "en", language: "Multilingual (EN/HE/ES/IT/DE/RU)", quality: "int8", sampleRate: 44100, licence: "CC BY 4.0", licenceClass: "by"),
        };

        return all.Where(v => !string.Equals(v.Id, excludeVoiceId, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static string InstalledTextSnapshot(StackPanel panel) =>
        string.Join("\n", TestHelpers.Descendants<TextBlock>(panel).Select(t => t.Text ?? ""));

    private static async Task WaitUntilAsync(Func<bool> condition, int maxIterations = 80)
    {
        for (int i = 0; i < maxIterations && !condition(); i++)
        {
            await TestHelpers.FlushAsync(3);
            await Task.Delay(10);
        }
        await TestHelpers.FlushAsync(4);
    }

    [AvaloniaTheory]
    [MemberData(nameof(MatrixKeys))]
    public async Task Matrix_MainWindow_and_all_tabs_operate_without_supertonic_or_onnx_models(string matrixKey)
    {
        var spec = Specs[matrixKey];
        bool isEmpty = spec.MatrixKey == "empty";

        using var tmp = new TempDirectory();
        string dataDir = Path.Combine(tmp.Path, "data");
        string modelsDir = Path.Combine(tmp.Path, "models");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(modelsDir);

        if (!isEmpty)
            SeedModelsRoot(modelsDir, spec.EngineKey, spec.PrimaryVoiceName);

        Assert.False(Directory.Exists(Path.Combine(modelsDir, "onnx")));
        Assert.False(Directory.Exists(Path.Combine(modelsDir, "voice_styles")));
        Assert.Equal(!isEmpty, MainWindow.HasAnyInstalledEngine(modelsDir));

        SettingsFile.Write(Path.Combine(dataDir, "settings.json"), isEmpty
            ? new JsonObject()
            : new JsonObject { ["Voice"] = spec.PrimaryVoiceId });

        var installedList = isEmpty
            ? new List<VoiceEntry>()
            : new List<VoiceEntry>
            {
                TestHelpers.MakeVoice(
                    spec.PrimaryVoiceId,
                    spec.EngineKey,
                    spec.PrimaryVoiceName,
                    installed: true,
                    isDefault: true,
                    languageCode: spec.LanguageCode,
                    language: spec.LanguageDisplay,
                    quality: spec.Quality,
                    sampleRate: spec.SampleRate) with
                {
                    MeasurementStatus = MeasurementStatusExtensions.NeedsMeasurementString,
                },
            };

        var availableList = BuildCatalogAvailable(spec.PrimaryVoiceId);

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Config => new Response
                {
                    Ok = true,
                    Config = TestHelpers.MakeConfig(dataDir, "cpu", 4, "test") with
                    {
                        BaseDir = tmp.Path,
                        StoreRoot = tmp.Path,
                        ModelsRoot = modelsDir,
                        Voice = spec.PrimaryVoiceId,
                        Language = spec.LanguageCode,
                        SettingsFound = true,
                    },
                },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(installedList, availableList, modelsDir),
                },
                RequestVerb.Status => new Response
                {
                    Ok = true,
                    Status = TestHelpers.MakeStatus(
                        SpeechState.Idle,
                        voice: spec.PrimaryVoiceId,
                        language: spec.LanguageCode,
                        version: "0.4.0") with
                    {
                        Engine = isEmpty ? null : spec.EngineKey,
                    },
                },
                _ => new Response { Ok = true },
            }));

        var window = new MainWindow(client);
        try
        {
            window.Show();
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            client.RaiseConnectedChanged(true);
            client.RaiseSnapshotted(TestHelpers.MakeStatus(
                SpeechState.Idle,
                voice: spec.PrimaryVoiceId,
                language: spec.LanguageCode,
                version: "0.4.0") with
            {
                Engine = isEmpty ? null : spec.EngineKey,
            });
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            if (isEmpty)
            {
                var firstRun = TestHelpers.Descendants<FirstRunView>(window).SingleOrDefault();
                Assert.NotNull(firstRun);
                Assert.True(firstRun!.IsEffectivelyVisible);

                var choices = Assert.IsAssignableFrom<IReadOnlyList<FirstRunView.StarterVoiceChoice>>(
                    firstRun.EnginePickerForTest.ItemsSource);
                Assert.Equal(5, choices.Count);
                Assert.Contains(choices, c => c.EngineKey == "kokoro");
                Assert.Contains(choices, c => c.EngineKey == "phonon");
                Assert.Contains(choices, c => c.EngineKey == "piper");
                Assert.Contains(choices, c => c.EngineKey == "bluetts");
                Assert.Contains(choices, c => c.EngineKey == "supertonic");

                // Skip onboarding into main shell (opens VoicesTab at index 1)
                TestHelpers.Click(firstRun.SkipToVoicesButtonForTest);
                await TestHelpers.FlushAsync(6);
                window.UpdateLayout();
                Assert.Equal(1, window.TabsForTest.SelectedIndex);
            }
            else
            {
                Assert.Empty(TestHelpers.Descendants<FirstRunView>(window));
                Assert.True(window.TabsForTest.IsEffectivelyVisible);
            }

            // 1. VoicesTab verification
            window.TabsForTest.SelectedIndex = 1;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            var voicesTab = TestHelpers.Descendants<VoicesTab>(window).Single();
            string installedText = InstalledTextSnapshot(voicesTab.InstalledPanelForTest);
            Assert.DoesNotContain("supertonic", installedText, StringComparison.OrdinalIgnoreCase);

            if (isEmpty)
            {
                Assert.Empty(voicesTab.InstalledPanelForTest.Children);
            }
            else
            {
                Assert.NotNull(TestHelpers.FindByName<Button>(voicesTab.InstalledPanelForTest, $"Use {spec.PrimaryVoiceId}"));
                Assert.NotNull(TestHelpers.FindByName<Button>(voicesTab.InstalledPanelForTest, $"Sample {spec.PrimaryVoiceId}"));
                Assert.NotNull(TestHelpers.FindByName<Button>(voicesTab.InstalledPanelForTest, $"Remove {spec.PrimaryVoiceId}"));
                Assert.Contains("Needs measurement", installedText, StringComparison.Ordinal);
                Assert.Contains(spec.PrimaryVoiceId, installedText, StringComparison.Ordinal);
            }

            // 2. TuneTab verification
            window.TabsForTest.SelectedIndex = 2;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            var tuneTab = window.TuneTabForTest;
            var dashboard = tuneTab.LayoutForTest.Dashboard;
            var engineRows = Assert.IsAssignableFrom<IReadOnlyList<PickerRow>>(tuneTab.LayoutForTest.Engine.ItemsSource);
            var voiceRows = Assert.IsAssignableFrom<IReadOnlyList<PickerRow>>(tuneTab.LayoutForTest.Voice.ItemsSource);
            var scopeRows = Assert.IsAssignableFrom<IReadOnlyList<PickerRow>>(tuneTab.LayoutForTest.Scope.ItemsSource);

            Assert.DoesNotContain(engineRows, r => string.Equals(r.Value, "supertonic", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(voiceRows, r => r.Value.Contains("supertonic", StringComparison.OrdinalIgnoreCase));

            if (isEmpty)
            {
                Assert.Empty(engineRows);
                Assert.Empty(voiceRows);
                Assert.Single(scopeRows);
                Assert.Equal(nameof(SettingsScopeKind.All), scopeRows[0].Value);
                Assert.Empty(dashboard.Coordinator.AllInstalled);
                Assert.Equal("Measure Pending (0)", dashboard.MeasurePendingButtonForTest.Content?.ToString());
                Assert.False(dashboard.MeasurePendingButtonForTest.IsEnabled);
                Assert.Contains("No downloaded voices detected yet.", InstalledTextSnapshot(dashboard.PendingListForTest));
            }
            else
            {
                var desc = EngineCapabilities.For(spec.EngineKey);
                var selectedEngine = Assert.IsType<PickerRow>(tuneTab.LayoutForTest.Engine.SelectedItem);
                var selectedVoice = Assert.IsType<PickerRow>(tuneTab.LayoutForTest.Voice.SelectedItem);
                Assert.Equal(spec.EngineKey, selectedEngine.Value);
                Assert.Equal(spec.PrimaryVoiceId, selectedVoice.Value);
                Assert.Single(engineRows);
                Assert.Single(voiceRows);

                Assert.Equal(
                    [nameof(SettingsScopeKind.All), nameof(SettingsScopeKind.Engine), nameof(SettingsScopeKind.Voice)],
                    scopeRows.Select(r => r.Value).ToArray());

                Assert.Single(dashboard.Coordinator.AllInstalled);
                Assert.Equal(spec.PrimaryVoiceId, dashboard.Coordinator.AllInstalled[0].VoiceId);
                Assert.Equal("Measure Pending (1)", dashboard.MeasurePendingButtonForTest.Content?.ToString());
                Assert.True(dashboard.MeasurePendingButtonForTest.IsEnabled);
                Assert.Contains(spec.PrimaryVoiceId, InstalledTextSnapshot(dashboard.PendingListForTest));
                Assert.Contains("No downloaded voices measured yet.", InstalledTextSnapshot(dashboard.MeasuredListForTest));

                // Verify TotalStep / CfgScale gating per EngineDescriptor under Engine scope
                tuneTab.LayoutForTest.Scope.SelectedItem = scopeRows.First(r => r.Value == nameof(SettingsScopeKind.Engine));
                await TestHelpers.FlushAsync(3);
                Assert.Equal(desc.SupportsDiffusionSteps, tuneTab.FieldsForTest["TotalStep"].IsEnabled);
                Assert.Equal(desc.SupportsCfgScale, tuneTab.FieldsForTest["CfgScale"].IsEnabled);
                Assert.Equal(desc.SupportsPerUtteranceLanguage, tuneTab.FieldsForTest["Language"].IsEnabled);
                Assert.Equal(desc.SupportsPrecisionOverride, tuneTab.LayoutForTest.Precision.IsEnabled);
            }

            // 3. StatusTab verification
            window.TabsForTest.SelectedIndex = 6;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            string statusBody = window.StatusTabForTest.BodyForTest.Text ?? "";
            Assert.DoesNotContain("supertonic:M1", statusBody, StringComparison.OrdinalIgnoreCase);
            if (isEmpty)
            {
                Assert.Contains("unknown", statusBody, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains(spec.PrimaryVoiceId, statusBody, StringComparison.Ordinal);
                Assert.Contains($"{spec.SampleRate} Hz", statusBody, StringComparison.Ordinal);
            }

            // 4. ExportTab verification
            window.TabsForTest.SelectedIndex = 4;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            var exportTab = TestHelpers.Descendants<ExportTab>(window).Single();
            var exportEngineCombo = TestHelpers.FindByName<ComboBox>(exportTab, "Filter voices by engine");
            var exportVoiceCombo = TestHelpers.FindByName<ComboBox>(exportTab, "Voice");

            var exportEngines = Assert.IsAssignableFrom<IReadOnlyList<string>>(exportEngineCombo.ItemsSource);
            var exportVoices = Assert.IsAssignableFrom<IReadOnlyList<string>>(exportVoiceCombo.ItemsSource);
            Assert.DoesNotContain(exportEngines, e => string.Equals(e, "supertonic", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(exportVoices, v => v.Contains("supertonic", StringComparison.OrdinalIgnoreCase));

            if (isEmpty)
            {
                Assert.Equal(["all engines"], exportEngines);
                Assert.Equal([ExportViewModel.DefaultVoiceLabel], exportVoices);
            }
            else
            {
                Assert.Equal(["all engines", spec.EngineKey], exportEngines);
                Assert.Equal([ExportViewModel.DefaultVoiceLabel, spec.PrimaryVoiceId], exportVoices);
                exportVoiceCombo.SelectedItem = spec.PrimaryVoiceId;
                await TestHelpers.FlushAsync(2);

                string formatted = ExportViewModel.FormatVoiceLabel(installedList, spec.PrimaryVoiceId);
                Assert.Contains(spec.PrimaryVoiceId, formatted, StringComparison.Ordinal);
                Assert.Contains($"{spec.SampleRate / 1000} kHz", formatted, StringComparison.Ordinal);
                Assert.Equal(spec.SampleRate, ExportTab.ResolveFallbackSampleRate(installedList[0], spec.PrimaryVoiceId));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(NonEmptyMatrixKeys))]
    public async Task Live_measurement_responsiveness_new_voice_flagging_and_removal_cleanup_work_across_tabs(string matrixKey)
    {
        var spec = Specs[matrixKey];
        using var tmp = new TempDirectory();
        string dataDir = Path.Combine(tmp.Path, "data");
        string modelsDir = Path.Combine(tmp.Path, "models");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(modelsDir);

        SeedModelsRoot(modelsDir, spec.EngineKey, spec.PrimaryVoiceName);
        SettingsFile.Write(Path.Combine(dataDir, "settings.json"), new JsonObject { ["Voice"] = spec.PrimaryVoiceId });

        var stateMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [spec.PrimaryVoiceId] = MeasurementStatusExtensions.NeedsMeasurementString,
        };
        var summaryMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var installedEntries = new List<VoiceEntry>
        {
            TestHelpers.MakeVoice(
                spec.PrimaryVoiceId,
                spec.EngineKey,
                spec.PrimaryVoiceName,
                installed: true,
                isDefault: true,
                languageCode: spec.LanguageCode,
                language: spec.LanguageDisplay,
                quality: spec.Quality,
                sampleRate: spec.SampleRate),
        };

        var secondaryCatalogEntry = TestHelpers.MakeVoice(
            spec.SecondaryVoiceId,
            spec.EngineKey,
            spec.SecondaryVoiceName,
            installed: false,
            languageCode: spec.LanguageCode,
            language: spec.LanguageDisplay,
            quality: spec.Quality,
            sampleRate: spec.SampleRate,
            licence: "MIT",
            licenceClass: "mit");

        var availableEntries = new List<VoiceEntry> { secondaryCatalogEntry };

        VoicesPayload BuildVoicesPayload()
        {
            var snapshotInstalled = installedEntries
                .Select(v => v with
                {
                    MeasurementStatus = stateMap.GetValueOrDefault(v.Id, MeasurementStatusExtensions.NeedsMeasurementString),
                    MeasurementSummary = summaryMap.GetValueOrDefault(v.Id),
                    MeasuredUtc = summaryMap.ContainsKey(v.Id) ? "2026-12-31T21:00:00Z" : null,
                })
                .ToList();
            return new VoicesPayload(snapshotInstalled, availableEntries.ToList(), modelsDir);
        }

        var sweepEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweepRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) =>
            {
                if (req.Verb == RequestVerb.Config)
                {
                    return Task.FromResult<Response?>(new Response
                    {
                        Ok = true,
                        Config = TestHelpers.MakeConfig(dataDir, "cpu", 4, "test") with
                        {
                            BaseDir = tmp.Path,
                            StoreRoot = tmp.Path,
                            ModelsRoot = modelsDir,
                            Voice = spec.PrimaryVoiceId,
                            Language = spec.LanguageCode,
                            SettingsFound = true,
                        },
                    });
                }

                if (req.Verb == RequestVerb.Voices)
                {
                    return Task.FromResult<Response?>(new Response { Ok = true, Voices = BuildVoicesPayload() });
                }

                if (req.Verb == RequestVerb.Status)
                {
                    return Task.FromResult<Response?>(new Response
                    {
                        Ok = true,
                        Status = TestHelpers.MakeStatus(
                            SpeechState.Idle,
                            voice: spec.PrimaryVoiceId,
                            language: spec.LanguageCode,
                            version: "0.4.0") with
                        {
                            Engine = spec.EngineKey,
                        },
                    });
                }

                if (req.Verb == RequestVerb.VoiceRemove)
                {
                    string idToRemove = req.Voice ?? "";
                    installedEntries.RemoveAll(v => string.Equals(v.Id, idToRemove, StringComparison.OrdinalIgnoreCase));
                    stateMap.Remove(idToRemove);
                    summaryMap.Remove(idToRemove);
                    if (!availableEntries.Any(v => string.Equals(v.Id, idToRemove, StringComparison.OrdinalIgnoreCase)))
                        availableEntries.Add(secondaryCatalogEntry);

                    return Task.FromResult<Response?>(new Response
                    {
                        Ok = true,
                        Voice = new VoiceActionPayload(idToRemove, Installed: false, Message: $"{idToRemove} removed."),
                    });
                }

                return Task.FromResult<Response?>(new Response { Ok = true });
            },
            async (req, onReply, ct) =>
            {
                if (req.Verb == RequestVerb.Benchmark)
                {
                    string targetVoice = req.Voice ?? spec.PrimaryVoiceId;
                    var row = new BenchmarkRow("cpu, 4 threads", 4, "cpu", 105.0, 0.24, 2.0, 0.12);

                    onReply(new Response
                    {
                        Ok = true,
                        BenchmarkStep = new BenchmarkStepEvent(targetVoice, spec.EngineKey, "checking_load", 0, 2, "Checking CPU load", "cpu"),
                    });
                    onReply(new Response
                    {
                        Ok = true,
                        Progress = new BenchmarkProgress(1, 2, row),
                        BenchmarkStep = new BenchmarkStepEvent(targetVoice, spec.EngineKey, "measuring_row", 1, 2, "cpu, 4 threads", "cpu", 105.0, 0.24),
                    });

                    sweepEntered.TrySetResult(true);
                    await sweepRelease.Task.WaitAsync(ct);

                    stateMap[targetVoice] = MeasurementStatusExtensions.MeasuredString;
                    summaryMap[targetVoice] = "cpu, 4 threads, 105 ms, 0.24x RTF";

                    var machine = new BenchmarkMachine("m1", "TestCPU", 8, "fp1", 8, targetVoice, spec.LanguageCode, "ac", 1.0, spec.EngineKey, spec.Quality);
                    var profile = new BenchmarkProfile(4, "cpu", "2026-12-31T21:00:00Z", machine, [row], [], 2.0);
                    return new Response
                    {
                        Ok = true,
                        Benchmark = new BenchmarkPayload(profile, true, Path.Combine(dataDir, "benchmark.json"), true, []),
                    };
                }

                if (req.Verb == RequestVerb.VoiceInstall)
                {
                    string installId = req.Voice ?? spec.SecondaryVoiceId;
                    onReply(new Response
                    {
                        Ok = true,
                        VoiceProgress = new VoiceProgress(installId, "voice.bin", 512, 1024, $"Downloading {installId}…"),
                    });

                    SeedModelsRoot(modelsDir, spec.EngineKey, spec.SecondaryVoiceName);
                    if (!installedEntries.Any(v => string.Equals(v.Id, installId, StringComparison.OrdinalIgnoreCase)))
                    {
                        installedEntries.Add(TestHelpers.MakeVoice(
                            installId,
                            spec.EngineKey,
                            spec.SecondaryVoiceName,
                            installed: true,
                            isDefault: false,
                            languageCode: spec.LanguageCode,
                            language: spec.LanguageDisplay,
                            quality: spec.Quality,
                            sampleRate: spec.SampleRate));
                    }
                    availableEntries.RemoveAll(v => string.Equals(v.Id, installId, StringComparison.OrdinalIgnoreCase));
                    stateMap[installId] = MeasurementStatusExtensions.NeedsMeasurementString;

                    return new Response
                    {
                        Ok = true,
                        Voice = new VoiceActionPayload(installId, Installed: true, Path: modelsDir, Message: $"Installed {installId}."),
                    };
                }

                return new Response { Ok = true };
            });

        var window = new MainWindow(client);
        try
        {
            window.Show();
            await TestHelpers.FlushAsync(6);
            client.RaiseConnectedChanged(true);
            client.RaiseSnapshotted(TestHelpers.MakeStatus(SpeechState.Idle, voice: spec.PrimaryVoiceId, language: spec.LanguageCode, version: "0.4.0") with
            {
                Engine = spec.EngineKey,
            });
            await TestHelpers.FlushAsync(6);

            // (a) Start gated Benchmark sweep on TuneTab and verify live responsiveness across tab switches
            window.TabsForTest.SelectedIndex = 2;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            var tuneTab = window.TuneTabForTest;
            var dashboard = tuneTab.LayoutForTest.Dashboard;
            Assert.Equal("Measure Pending (1)", dashboard.MeasurePendingButtonForTest.Content?.ToString());

            TestHelpers.Click(dashboard.MeasurePendingButtonForTest);
            await sweepEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await TestHelpers.FlushAsync(6);

            Assert.True(dashboard.Coordinator.IsRunning);
            Assert.True(dashboard.ProgressBarForTest.IsVisible);
            Assert.Contains(spec.PrimaryVoiceId, dashboard.ActiveHeadlineForTest.Text ?? "", StringComparison.Ordinal);
            Assert.True(dashboard.ActiveStepsListForTest.Children.Count >= 1);
            Assert.True(dashboard.CancelButtonForTest.IsEnabled);

            // Switch to VoicesTab while benchmark is in-flight -> UI stays responsive and shows live Measuring… badge
            window.TabsForTest.SelectedIndex = 1;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            var voicesTab = TestHelpers.Descendants<VoicesTab>(window).Single();
            Assert.Contains("Measuring…", InstalledTextSnapshot(voicesTab.InstalledPanelForTest), StringComparison.Ordinal);
            Assert.True(dashboard.Coordinator.IsRunning);

            // Switch to StatusTab while benchmark is in-flight -> UI remains responsive
            window.TabsForTest.SelectedIndex = 6;
            await TestHelpers.FlushAsync(6);
            Assert.Contains(spec.PrimaryVoiceId, window.StatusTabForTest.BodyForTest.Text ?? "", StringComparison.Ordinal);

            // Switch back to TuneTab -> live active progress is still visible
            window.TabsForTest.SelectedIndex = 2;
            await TestHelpers.FlushAsync(6);
            Assert.True(dashboard.ProgressBarForTest.IsVisible);
            Assert.True(dashboard.ActiveStepsListForTest.Children.Count >= 1);

            // Complete the sweep
            sweepRelease.TrySetResult(true);
            await WaitUntilAsync(() => !dashboard.Coordinator.IsRunning);

            Assert.Contains(spec.PrimaryVoiceId, InstalledTextSnapshot(dashboard.MeasuredListForTest), StringComparison.Ordinal);
            Assert.Contains("All downloaded voices are measured.", InstalledTextSnapshot(dashboard.PendingListForTest), StringComparison.Ordinal);
            Assert.Equal("Measure Pending (0)", dashboard.MeasurePendingButtonForTest.Content?.ToString());
            Assert.False(dashboard.MeasurePendingButtonForTest.IsEnabled);

            // (b) Simulate downloading a second voice on the already-measured engine
            window.TabsForTest.SelectedIndex = 1;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            voicesTab = TestHelpers.Descendants<VoicesTab>(window).Single();
            voicesTab.ConfirmLicenceForTest = _ => Task.FromResult(true);
            var downloadBtn = TestHelpers.FindByName<Button>(voicesTab.AvailableListForTest, $"Download {spec.SecondaryVoiceId}");
            TestHelpers.Click(downloadBtn);

            await WaitUntilAsync(() =>
                installedEntries.Any(v => string.Equals(v.Id, spec.SecondaryVoiceId, StringComparison.OrdinalIgnoreCase))
                && !voicesTab.TrackerForTest.IsActive);

            // Only the newly downloaded voice shows Needs measurement; voice 1 stays Measured
            string voicesAfterInstall = InstalledTextSnapshot(voicesTab.InstalledPanelForTest);
            Assert.Contains("Measured (", voicesAfterInstall, StringComparison.Ordinal);
            Assert.Contains("Needs measurement", voicesAfterInstall, StringComparison.Ordinal);
            var measuredVoice = Assert.Single(dashboard.Coordinator.MeasuredVoices);
            Assert.Equal(spec.PrimaryVoiceId, measuredVoice.VoiceId);
            var pendingVoice = Assert.Single(dashboard.Coordinator.PendingVoices);
            Assert.Equal(spec.SecondaryVoiceId, pendingVoice.VoiceId);

            // Verify MeasurementDashboardPanel reflects ONLY the new voice as pending
            window.TabsForTest.SelectedIndex = 2;
            await TestHelpers.FlushAsync(6);
            Assert.Equal("Measure Pending (1)", dashboard.MeasurePendingButtonForTest.Content?.ToString());
            Assert.True(dashboard.MeasurePendingButtonForTest.IsEnabled);
            string pendingTextAfterInstall = InstalledTextSnapshot(dashboard.PendingListForTest);
            string measuredTextAfterInstall = InstalledTextSnapshot(dashboard.MeasuredListForTest);
            Assert.Contains(spec.SecondaryVoiceId, pendingTextAfterInstall, StringComparison.Ordinal);
            Assert.DoesNotContain(spec.PrimaryVoiceId, pendingTextAfterInstall, StringComparison.Ordinal);
            Assert.Contains(spec.PrimaryVoiceId, measuredTextAfterInstall, StringComparison.Ordinal);
            Assert.DoesNotContain(spec.SecondaryVoiceId, measuredTextAfterInstall, StringComparison.Ordinal);

            // (c) Remove the newly added voice and verify both VoicesTab and MeasurementDashboardPanel clean up
            window.TabsForTest.SelectedIndex = 1;
            await TestHelpers.FlushAsync(6);
            window.UpdateLayout();

            voicesTab = TestHelpers.Descendants<VoicesTab>(window).Single();
            var removeBtn = TestHelpers.FindByName<Button>(voicesTab.InstalledPanelForTest, $"Remove {spec.SecondaryVoiceId}");
            TestHelpers.Click(removeBtn);

            await WaitUntilAsync(() =>
                !installedEntries.Any(v => string.Equals(v.Id, spec.SecondaryVoiceId, StringComparison.OrdinalIgnoreCase))
                && TestHelpers.TryFindByName<Button>(voicesTab.InstalledPanelForTest, $"Remove {spec.SecondaryVoiceId}") is null);

            string voicesAfterRemove = InstalledTextSnapshot(voicesTab.InstalledPanelForTest);
            Assert.DoesNotContain(spec.SecondaryVoiceId, voicesAfterRemove, StringComparison.Ordinal);
            Assert.DoesNotContain("Needs measurement", voicesAfterRemove, StringComparison.Ordinal);
            Assert.Contains(spec.PrimaryVoiceId, voicesAfterRemove, StringComparison.Ordinal);

            window.TabsForTest.SelectedIndex = 2;
            await TestHelpers.FlushAsync(6);
            Assert.Empty(dashboard.Coordinator.PendingVoices);
            Assert.Single(dashboard.Coordinator.AllInstalled);
            Assert.Equal(1, dashboard.VoiceSelectorForTest.ItemCount);
            Assert.Equal("Measure Pending (0)", dashboard.MeasurePendingButtonForTest.Content?.ToString());
            Assert.False(dashboard.MeasurePendingButtonForTest.IsEnabled);
            Assert.Contains("All downloaded voices are measured.", InstalledTextSnapshot(dashboard.PendingListForTest), StringComparison.Ordinal);
            Assert.Contains(spec.PrimaryVoiceId, InstalledTextSnapshot(dashboard.MeasuredListForTest), StringComparison.Ordinal);
        }
        finally
        {
            sweepRelease.TrySetResult(true);
            MeasurementCoordinator.For(client).Cancel();
            window.Close();
        }
    }
}
