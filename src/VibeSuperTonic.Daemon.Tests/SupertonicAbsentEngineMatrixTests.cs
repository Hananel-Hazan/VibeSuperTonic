using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class SupertonicAbsentEngineMatrixTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-5e-d-{Guid.NewGuid():N}"[..20]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-5e-daemon-{Guid.NewGuid():N}");
    private readonly string? _prevRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string DataDir => Path.Combine(_root, "data");
    private string ModelsRoot => Path.Combine(_root, "models");
    private string StatePath => Path.Combine(DataDir, MeasurementStateStore.FileName);
    private string BenchPath => Path.Combine(DataDir, BenchmarkStore.FileName);

    public SupertonicAbsentEngineMatrixTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ModelsRoot);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        LinuxDataPaths.InvalidateWritableCacheForTest();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _prevRuntime);
        LinuxDataPaths.InvalidateWritableCacheForTest();
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class NullAudioSink : IAudioSink
    {
        public int SampleRate => 24000;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Drain() { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Dispose() { }
    }

    private sealed class RecordingSynth(
        string engineKey,
        int sampleRate,
        Action<string, SynthesisOptions, CancellationToken>? onSynth = null,
        Action? verifyAssets = null) : ISynthesizer
    {
        public int SampleRate
        {
            get
            {
                verifyAssets?.Invoke();
                return sampleRate;
            }
        }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken token = default)
        {
            verifyAssets?.Invoke();
            onSynth?.Invoke(engineKey, options, token);
            token.ThrowIfCancellationRequested();
            var pcm = new short[sampleRate / 10];
            for (int i = 0; i < pcm.Length; i++)
                pcm[i] = (short)(4000 * Math.Sin(2 * Math.PI * 440.0 * i / sampleRate));
            return pcm;
        }

        public Task PreloadAsync(CancellationToken token = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static void AssertNoSupertonicAssets(string modelsRoot)
    {
        Assert.False(Directory.Exists(Path.Combine(modelsRoot, "onnx")),
            "models/onnx must not exist in Supertonic-absent matrix fixtures.");
        Assert.False(Directory.Exists(Path.Combine(modelsRoot, "voice_styles")),
            "models/voice_styles must not exist in Supertonic-absent matrix fixtures.");
    }

    private void SeedPiperVoice(string id, bool phonikud = false)
    {
        string dir = Path.Combine(ModelsRoot, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, id + ".onnx"), [1, 2, 3, 4]);
        string extra = phonikud
            ? "\"phoneme_type\": \"phonikud\", \"lang_code\": \"he-IL\","
            : "\"espeak\": { \"voice\": \"en-us\" }, \"language\": { \"code\": \"en_US\" },";
        File.WriteAllText(Path.Combine(dir, id + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              {{extra}}
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        Assert.True(new PiperRateCalibration(
            [new PiperRatePoint(1.5f, 0.67), new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 2.0)],
            "probe",
            DateTimeOffset.UtcNow).TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _));
    }

    private void SeedKokoroVoice(string id)
    {
        string dir = KokoroAssets.DirectoryFor(ModelsRoot);
        string voicesDir = KokoroAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(Path.Combine(dir, KokoroAssets.Int8ModelFileName), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(voicesDir, id + ".bin"), new byte[64]);
    }

    private void SeedPhononVoice(string id)
    {
        string voicesDir = PhononAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllText(PhononAssets.Int8ModelPathFor(ModelsRoot), "fake-phonon-lm");
        File.WriteAllText(PhononAssets.Int8ModelDataPathFor(ModelsRoot), "fake-phonon-lm-data");
        File.WriteAllText(PhononAssets.MimiDecoderPathFor(ModelsRoot), "fake-mimi");
        File.WriteAllText(PhononAssets.MimiDecoderDataPathFor(ModelsRoot), "fake-mimi-data");
        File.WriteAllText(PhononAssets.TokenizerPathFor(ModelsRoot), "{}");
        File.WriteAllBytes(Path.Combine(voicesDir, id + ".bin"), new byte[64]);
    }

    private void SeedBlueTtsVoice(string id)
    {
        string dir = BlueTtsAssets.DirectoryFor(ModelsRoot);
        string voicesDir = BlueTtsAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        foreach (string req in BlueTtsAssets.SharedCoreFiles)
            File.WriteAllText(Path.Combine(dir, req), "{}");
        File.WriteAllBytes(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), [1, 2, 3, 4]);
        string renikudDir = BlueTtsAssets.RenikudDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(renikudDir);
        File.WriteAllBytes(BlueTtsAssets.RenikudModelPathFor(ModelsRoot), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(voicesDir, id + ".json"), "{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[0]]]}}");
    }

    private void SeedEngineVoice(string engineKey, int ordinal)
    {
        switch (engineKey)
        {
            case "piper":
                SeedPiperVoice(ordinal switch
                {
                    1 => "en_US-lessac-medium",
                    2 => "en_GB-alan-medium",
                    _ => "de_DE-thorsten-medium",
                });
                break;
            case "kokoro":
                SeedKokoroVoice(ordinal switch
                {
                    1 => "af_heart",
                    2 => "bf_emma",
                    _ => "am_michael",
                });
                break;
            case "phonon":
                SeedPhononVoice(ordinal switch
                {
                    1 => "alba",
                    2 => "marius",
                    _ => "fantine",
                });
                break;
            case "bluetts":
                SeedBlueTtsVoice(ordinal switch
                {
                    1 => "adam",
                    2 => "eva",
                    _ => "noa",
                });
                break;
            case "empty":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(engineKey), engineKey);
        }
    }

    private static (string Voice1, string Voice2, string Voice3, int ExpectedSampleRate, Type ExpectedOptionsType) MatrixSpec(string engineKey) =>
        engineKey switch
        {
            "piper" => ("piper:en_US-lessac-medium", "piper:en_GB-alan-medium", "piper:de_DE-thorsten-medium", 22050, typeof(PiperOptions)),
            "kokoro" => ("kokoro:af_heart", "kokoro:bf_emma", "kokoro:am_michael", KokoroVocab.SampleRate, typeof(KokoroOptions)),
            "phonon" => ("phonon:alba", "phonon:marius", "phonon:fantine", PhononConstants.SampleRate, typeof(PhononOptions)),
            "bluetts" => ("bluetts:adam", "bluetts:eva", "bluetts:noa", BlueTtsAssets.SampleRate, typeof(BlueTtsOptions)),
            "empty" => ("", "", "", 0, typeof(object)),
            _ => throw new ArgumentOutOfRangeException(nameof(engineKey), engineKey),
        };

    private static void ConfigureCatalogsWithoutSupertonic(DaemonServer server)
    {
        server.SetSupertonicManifestForTest(new Manifest
        {
            Files =
            [
                new ManifestEntry { Path = "models/onnx/tts.json", Url = "https://example.invalid/tts.json", Sha256 = "00", Bytes = 10 },
            ],
        });
        server.SetCatalogForTest(new PiperCatalog
        {
            Voices =
            [
                new PiperCatalogVoice
                {
                    Id = "fr_FR-siwis-medium",
                    Name = "siwis",
                    Quality = "medium",
                    SampleRate = 22050,
                    Language = new PiperCatalogLanguage("fr_FR", "French", "Français", "France"),
                    Licence = new PiperLicence("MIT", "mit", "https://example.invalid/mit"),
                    Files = [new PiperCatalogFile { Name = "fr_FR-siwis-medium.onnx", Url = "https://example.invalid/siwis.onnx", Sha256 = "00", Bytes = 10 }],
                },
            ],
        });
        server.SetKokoroCatalogForTest(new KokoroCatalog
        {
            Models = new Dictionary<string, KokoroCatalogModel>(StringComparer.OrdinalIgnoreCase)
            {
                [EngineCapabilities.PrecisionFp32] = new()
                {
                    Id = EngineCapabilities.PrecisionFp32,
                    Name = "Kokoro FP32",
                    FileName = KokoroAssets.Fp32ModelFileName,
                    Url = "https://example.invalid/kokoro.onnx",
                    Sha256 = "00",
                    Bytes = 10,
                    EstimatedRamMb = 710,
                },
                [EngineCapabilities.PrecisionInt8] = new()
                {
                    Id = EngineCapabilities.PrecisionInt8,
                    Name = "Kokoro INT8",
                    FileName = KokoroAssets.Int8ModelFileName,
                    Url = "https://example.invalid/kokoro_int8.onnx",
                    Sha256 = "00",
                    Bytes = 10,
                    EstimatedRamMb = 220,
                },
            },
            Voices =
            [
                new KokoroCatalogVoice
                {
                    Id = "zf_xiaobei",
                    Name = "Xiaobei",
                    Gender = "Female",
                    Language = new KokoroCatalogLanguage("zh", "z", "Chinese", "中文", "China"),
                    Licence = new PiperLicence("Apache-2.0", "apache", "https://example.invalid/apache"),
                    File = new PiperCatalogFile { Name = "zf_xiaobei.bin", Url = "https://example.invalid/zf_xiaobei.bin", Sha256 = "00", Bytes = 10 },
                },
            ],
        });
        server.SetPhononCatalogForTest(new PhononCatalog
        {
            SharedDependencies = new Dictionary<string, PhononSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [PhononAssets.Int8DependencyId] = new()
                {
                    Id = PhononAssets.Int8DependencyId,
                    Name = "Phonon INT8",
                    Precision = EngineCapabilities.PrecisionInt8,
                    EstimatedRamMb = 150,
                    Files = [new PhononCatalogFile { Name = PhononAssets.Int8ModelFileName, Url = "https://example.invalid/phonon.onnx", Sha256 = "00", Bytes = 10 }],
                },
            },
            Voices =
            [
                new PhononCatalogVoice
                {
                    Id = "cosette",
                    Name = "Cosette",
                    Gender = "Female",
                    SharedDependencies = [PhononAssets.Int8DependencyId],
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/apache"),
                    Files = [new PhononCatalogFile { Name = "cosette.bin", Url = "https://example.invalid/cosette.bin", Sha256 = "00", Bytes = 10 }],
                },
            ],
        });
        server.SetBlueTtsCatalogForTest(new BlueTtsCatalog
        {
            SharedDependencies = new Dictionary<string, BlueTtsSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [BlueTtsCatalog.Int8DependencyId] = new()
                {
                    Id = BlueTtsCatalog.Int8DependencyId,
                    Name = "BlueTTS INT8",
                    Precision = BlueTtsAssets.PrecisionInt8,
                    EstimatedRamMb = 475,
                    Files = [new BlueTtsCatalogFile { Name = BlueTtsAssets.VectorEstimatorInt8FileName, Url = "https://example.invalid/bluetts.onnx", Sha256 = "00", Bytes = 10 }],
                },
            },
            Voices =
            [
                new BlueTtsCatalogVoice
                {
                    Id = "sara",
                    Name = "Sara",
                    Gender = "Female",
                    SharedDependencies = [BlueTtsCatalog.Int8DependencyId],
                    Licence = new BlueTtsLicence("OpenRAIL-M", "openrail-m", "https://example.invalid/openrail"),
                    Files = [new BlueTtsCatalogFile { Name = "sara.json", Url = "https://example.invalid/sara.json", Sha256 = "00", Bytes = 10 }],
                },
            ],
        });
    }

    private sealed class DaemonHarness : IDisposable
    {
        public HostConfig Config { get; }
        public EngineRegistry Engines { get; }
        public SpeechSession Session { get; }
        public DiagnosticsTracker Diagnostics { get; }
        public DaemonServer Server { get; }

        public int SupertonicCreateCount => Volatile.Read(ref _supertonicCreateCount);
        private int _supertonicCreateCount;

        public DaemonHarness(
            string dataDir,
            string modelsRoot,
            Action<string, SynthesisOptions, CancellationToken>? onSynth = null,
            Action<string, SynthesisOptions, CancellationToken>? onBenchSynth = null)
        {
            Config = new HostConfig(dataDir, modelsRoot);
            Config.Reload(force: true);
            Diagnostics = new DiagnosticsTracker();

            void VerifySupertonicAssets()
            {
                if (!Directory.Exists(Path.Combine(modelsRoot, "onnx"))
                    || !Directory.Exists(Path.Combine(modelsRoot, "voice_styles")))
                {
                    throw new DirectoryNotFoundException($"Supertonic models are not installed under '{modelsRoot}'.");
                }
            }

            var providers = new IEngineProvider[]
            {
                new SupertonicEngineProvider(
                    () =>
                    {
                        Interlocked.Increment(ref _supertonicCreateCount);
                        return new RecordingSynth("supertonic", 44100, onSynth, VerifySupertonicAssets);
                    },
                    modelsRoot: modelsRoot,
                    buildForBenchmark: (_, _) =>
                    {
                        Interlocked.Increment(ref _supertonicCreateCount);
                        return new RecordingSynth("supertonic", 44100, onBenchSynth, VerifySupertonicAssets);
                    }),
                new PiperEngineProvider(
                    Config.PiperVoices,
                    _ => new RecordingSynth("piper", 22050, onSynth),
                    _ => { },
                    buildPiperForBenchmark: (_, _, _, _) => new RecordingSynth("piper", 22050, onBenchSynth)),
                new KokoroEngineProvider(
                    Config.KokoroVoices,
                    (_, _) => new RecordingSynth("kokoro", KokoroVocab.SampleRate, onSynth),
                    buildKokoroForBenchmark: (_, _, _, _, _) => new RecordingSynth("kokoro", KokoroVocab.SampleRate, onBenchSynth)),
                new PhononEngineProvider(
                    Config.PhononVoices,
                    _ => new RecordingSynth("phonon", PhononConstants.SampleRate, onSynth),
                    buildPhononForBenchmark: (_, _, _, _) => new RecordingSynth("phonon", PhononConstants.SampleRate, onBenchSynth)),
                new BlueTtsEngineProvider(
                    Config.BlueTtsVoices,
                    _ => new RecordingSynth("bluetts", BlueTtsAssets.SampleRate, onSynth),
                    buildBlueTtsForBenchmark: (_, _, _, _) => new RecordingSynth("bluetts", BlueTtsAssets.SampleRate, onBenchSynth)),
            };

            Engines = new EngineRegistry(
                () => SpeechStateProbe.Idle,
                _ => { },
                precisionForVoice: v => Config.PrecisionFor(v),
                startIdleTimer: false,
                providers: providers);

            Session = new SpeechSession(
                new DiagnosticSynthesizer(Engines, Diagnostics),
                new NullAudioSink(),
                Config.SessionOptions with { PrimeMs = 0 });

            Server = new DaemonServer(
                new DaemonOptions(Version: "0.4.0-test"),
                Config,
                Engines,
                Session,
                engines: Engines,
                diagnostics: Diagnostics);

            ConfigureCatalogsWithoutSupertonic(Server);
        }

        public void Dispose()
        {
            Server.Dispose();
            Session.Dispose();
            Engines.Dispose();
        }
    }

    private static async Task WaitForSocketAsync(string socketPath, CancellationToken token)
    {
        for (int i = 0; i < 150 && !File.Exists(socketPath); i++)
            await Task.Delay(20, token);
        Assert.True(File.Exists(socketPath), $"Daemon socket did not appear at {socketPath}.");
    }

    private static async Task<Response> SendLineRequestAsync(string socketPath, Request request, CancellationToken ct)
    {
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
        await using var ns = new NetworkStream(sock, ownsSocket: false);
        using var reader = new StreamReader(ns, Encoding.UTF8);
        await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

        await writer.WriteLineAsync(Protocol.Encode(request));
        string? line = await reader.ReadLineAsync(ct);
        Assert.NotNull(line);
        var resp = Protocol.TryDecode<Response>(line!);
        Assert.NotNull(resp);
        return resp!;
    }

    private static async Task<Response> SendStreamAndReadFinalAsync(
        StreamWriter writer,
        StreamReader reader,
        Request req,
        List<Response>? intermediates = null,
        CancellationToken ct = default)
    {
        await writer.WriteLineAsync(Protocol.Encode(req));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var r = Protocol.TryDecode<Response>(line);
            Assert.NotNull(r);
            if (r!.Progress is not null || r.VoiceProgress is not null || r.BenchmarkStep is not null)
            {
                intermediates?.Add(r);
                continue;
            }
            return r;
        }
        throw new EndOfStreamException("Connection closed before final response.");
    }

    private static async Task WaitForBenchmarkIdleAsync(string socketPath, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 80; attempt++)
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            await using var ns = new NetworkStream(sock, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
            var resp = await SendStreamAndReadFinalAsync(
                writer,
                reader,
                new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:nonexistent_probe" },
                ct: ct);
            if (resp.Error?.Contains("is not installed", StringComparison.OrdinalIgnoreCase) == true
                || resp.Error?.Contains("nothing to measure", StringComparison.OrdinalIgnoreCase) == true)
                return;
            await Task.Delay(25, ct);
        }
        throw new TimeoutException("Benchmark lock did not release within expected window.");
    }

    [Theory]
    [InlineData("piper")]
    [InlineData("kokoro")]
    [InlineData("phonon")]
    [InlineData("bluetts")]
    [InlineData("empty")]
    public async Task Supertonic_absent_matrix_end_to_end_lifecycle(string engineKey)
    {
        SeedEngineVoice(engineKey, 1);
        AssertNoSupertonicAssets(ModelsRoot);

        var (voice1, voice2, voice3, expectedRate, expectedOptsType) = MatrixSpec(engineKey);

        var observedSynthCalls = new List<(string Engine, SynthesisOptions Options)>();
        var callGate = new object();
        using var voice2Entered = new ManualResetEventSlim(false);
        using var voice2Cancelled = new ManualResetEventSlim(false);
        int blockOnVoice2 = 0;

        void OnSynth(string eng, SynthesisOptions opts, CancellationToken _)
        {
            lock (callGate) observedSynthCalls.Add((eng, opts));
        }

        void OnBenchSynth(string eng, SynthesisOptions opts, CancellationToken ct)
        {
            if (Volatile.Read(ref blockOnVoice2) != 0)
            {
                voice2Entered.Set();
                try
                {
                    Task.Delay(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    voice2Cancelled.Set();
                    throw;
                }
            }
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Phase A: boot real DaemonServer + UDS socket, startup selection, Voices, Activation, Render, Tuning, Benchmark, Removal, Cancel.
        using (var h1 = new DaemonHarness(DataDir, ModelsRoot, OnSynth, OnBenchSynth))
        {
            // 1. SelectAtStartup & RunStartupSelection must never throw or synthesize Supertonic.
            var startupSel = h1.Engines.SelectAtStartup(EngineRegistry.StartupVoice(null, h1.Config));
            Assert.Null(startupSel.Error);
            if (engineKey != "empty")
            {
                Assert.Equal(engineKey, h1.Engines.Engine);
                Assert.Equal(0, h1.SupertonicCreateCount);
            }
            h1.Server.RunStartupSelection();
            AssertNoSupertonicAssets(ModelsRoot);

            h1.Server.Bind();
            var serveTask = h1.Server.RunAsync(cts.Token);
            string sockPath = Protocol.SocketPath();
            try
            {
                await WaitForSocketAsync(sockPath, cts.Token);

                // 2. Voices lists ONLY the installed engine (0 for empty, 0 Supertonic);
                //    installed starts as needs_measurement; available catalog entries are NEVER queued.
                var voicesResp = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Voices }, cts.Token);
                Assert.True(voicesResp.Ok, voicesResp.Error);
                Assert.NotNull(voicesResp.Voices);
                Assert.DoesNotContain(voicesResp.Voices!.Installed, v => v.Engine == "supertonic");
                Assert.NotEmpty(voicesResp.Voices.Available);
                Assert.All(voicesResp.Voices.Available, av => Assert.Null(av.MeasurementStatus));

                if (engineKey == "empty")
                {
                    Assert.Empty(voicesResp.Voices.Installed);
                    Assert.False(File.Exists(StatePath) && MeasurementStateStore.Load(StatePath).Voices.Count > 0);
                }
                else
                {
                    var only = Assert.Single(voicesResp.Voices.Installed);
                    Assert.Equal(voice1, only.Id);
                    Assert.Equal(engineKey, only.Engine);
                    Assert.Equal("needs_measurement", only.MeasurementStatus);

                    var stateDoc = MeasurementStateStore.Load(StatePath);
                    Assert.Single(stateDoc.Voices);
                    Assert.True(stateDoc.Voices.ContainsKey(voice1));
                    Assert.Equal(MeasurementStatus.NeedsMeasurement, stateDoc.Voices[voice1].Status);
                    foreach (var avail in voicesResp.Voices.Available)
                        Assert.False(stateDoc.Voices.ContainsKey(avail.Id));
                }

                // 3. Activation (SettingsDocument.SetVoice + Reload) + Status + Diagnostics + Render.
                if (engineKey != "empty")
                {
                    var settingsJson = SettingsDocument.Read(h1.Config.SettingsPath);
                    SettingsDocument.SetVoice(settingsJson, voice1);
                    SettingsDocument.Write(h1.Config.SettingsPath, settingsJson);
                    var reloadResp = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Reload }, cts.Token);
                    Assert.True(reloadResp.Ok, reloadResp.Error);

                    var statusResp = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Status }, cts.Token);
                    Assert.True(statusResp.Ok, statusResp.Error);
                    Assert.Equal(voice1, statusResp.Status!.Voice);
                    Assert.Equal(engineKey, statusResp.Status.Engine);

                    // Line JSON Render over UDS
                    int jsonSamples = 0;
                    using (var cJson = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                    {
                        await cJson.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
                        await using var ns = new NetworkStream(cJson, ownsSocket: false);
                        using var r = new StreamReader(ns, Encoding.UTF8);
                        await using var w = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
                        await w.WriteLineAsync(Protocol.Encode(new Request
                        {
                            Verb = RequestVerb.Render,
                            Text = "Hello world.",
                            Voice = voice1,
                            BinaryAudio = false,
                        }));
                        while (true)
                        {
                            var chunk = Protocol.TryDecode<Response>((await r.ReadLineAsync(cts.Token))!);
                            Assert.NotNull(chunk);
                            Assert.True(chunk!.Ok, chunk.Error);
                            if (chunk.Audio!.Pcm is { } b64)
                            {
                                Assert.Equal(expectedRate, chunk.Audio.SampleRate);
                                jsonSamples += Convert.FromBase64String(b64).Length / 2;
                            }
                            if (chunk.Audio.Final) break;
                        }
                    }
                    Assert.True(jsonSamples > 0);

                    // Binary Render over UDS
                    int binSamples = 0;
                    using (var cBin = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                    {
                        await cBin.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
                        await using var ns = new NetworkStream(cBin, ownsSocket: false);
                        await using var w = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
                        await w.WriteLineAsync(Protocol.Encode(new Request
                        {
                            Verb = RequestVerb.Render,
                            Text = "Hello world.",
                            Voice = voice1,
                            BinaryAudio = true,
                        }));
                        while (true)
                        {
                            var frame = await RenderBinaryProtocol.ReadFrameAsync(ns, cts.Token);
                            Assert.NotNull(frame);
                            if (frame.Value.Kind == RenderFrameKind.Pcm16)
                                binSamples += frame.Value.Payload.Length / 2;
                            else if (frame.Value.Kind == RenderFrameKind.FinalJson)
                                break;
                        }
                    }
                    Assert.Equal(jsonSamples, binSamples);

                    lock (callGate)
                    {
                        Assert.NotEmpty(observedSynthCalls);
                        Assert.All(observedSynthCalls, c =>
                        {
                            Assert.Equal(engineKey, c.Engine);
                            Assert.IsType(expectedOptsType, c.Options);
                        });
                    }

                    // Diagnostics cleanly reports status
                    var diagResp = await SendLineRequestAsync(
                        sockPath,
                        new Request { Verb = RequestVerb.Diagnostics, Text = Protocol.DiagnosticsSnippet },
                        cts.Token);
                    Assert.True(diagResp.Ok, diagResp.Error);
                    Assert.NotNull(diagResp.Diagnostics);
                    Assert.Equal("", diagResp.Diagnostics!.LastError);
                }
                else
                {
                    // Empty install: Status & Diagnostics succeed, Render refuses cleanly without touching Supertonic.
                    var statusResp = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Status }, cts.Token);
                    Assert.True(statusResp.Ok, statusResp.Error);
                    var diagResp = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Diagnostics }, cts.Token);
                    Assert.True(diagResp.Ok, diagResp.Error);

                    using var cEmpty = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await cEmpty.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
                    await using var ns = new NetworkStream(cEmpty, ownsSocket: false);
                    using var r = new StreamReader(ns, Encoding.UTF8);
                    await using var w = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
                    await w.WriteLineAsync(Protocol.Encode(new Request
                    {
                        Verb = RequestVerb.Render,
                        Text = "Hello world.",
                        BinaryAudio = false,
                    }));
                    var refused = Protocol.TryDecode<Response>((await r.ReadLineAsync(cts.Token))!);
                    Assert.NotNull(refused);
                    Assert.False(refused!.Ok);
                    Assert.Empty(observedSynthCalls);
                    return; // Non-empty cases continue to tuning, benchmark, multi-voice, removal, cancel, and restart recovery.
                }

                // 4. Tuning filtering under "All", PerEngine, and PerVoice.
                var desc = EngineCapabilities.For(engineKey);
                var tuningJson = new JsonObject
                {
                    ["SchemaVersion"] = 10,
                    ["VoiceId"] = voice1,
                    ["TotalStep"] = 8,
                    ["CfgScale"] = 4.0,
                    ["RateClampCeiling"] = 1.5,
                    ["EngineSpeed"] = 1.0,
                    ["DspRate"] = 1.0,
                    ["VolumeTrimDb"] = 0.0,
                    ["PerEngine"] = new JsonObject
                    {
                        [engineKey] = new JsonObject
                        {
                            ["TotalStep"] = 14,
                            ["CfgScale"] = 5.5,
                            ["RateClampCeiling"] = 2.0,
                            ["DspRate"] = 1.2,
                            ["VolumeTrimDb"] = -2.0,
                        },
                    },
                    ["PerVoice"] = new JsonObject
                    {
                        [voice1] = new JsonObject
                        {
                            ["TotalStep"] = 12,
                            ["CfgScale"] = 3.2,
                            ["RateClampCeiling"] = 1.8,
                            ["DspRate"] = 1.35,
                        },
                    },
                };
                SettingsDocument.Write(h1.Config.SettingsPath, tuningJson);
                var reloadTune = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Reload }, cts.Token);
                Assert.True(reloadTune.Ok, reloadTune.Error);

                // "All" (no overrides resolved) vs PerEngine (voice2) vs PerVoice (voice1)
                var allResolved = ScopedSettingsResolver.ResolveFor(tuningJson, voice: null);
                Assert.Equal(8, allResolved["TotalStep"]!.GetValue<int>());
                Assert.Equal(1.0, allResolved["DspRate"]!.GetValue<double>(), 3);

                var engineScoped = h1.Config.SettingsFor(voice2);
                var voiceScoped = h1.Config.SettingsFor(voice1);
                Assert.Equal(1.2f, engineScoped.DspRate, 3);
                Assert.Equal(-2.0f, engineScoped.VolumeTrimDb, 3);
                Assert.Equal(1.35f, voiceScoped.DspRate, 3);
                Assert.Equal(-2.0f, voiceScoped.VolumeTrimDb, 3);

                // RateClampCeiling never applies to non-Supertonic engines.
                Assert.False(desc.SupportsSettingKey("RateClampCeiling"));
                Assert.Equal(1.5f, engineScoped.RateClampCeiling, 3);
                Assert.Equal(1.5f, voiceScoped.RateClampCeiling, 3);

                if (desc.SupportsDiffusionSteps)
                {
                    Assert.Equal(14, engineScoped.TotalStep);
                    Assert.Equal(12, voiceScoped.TotalStep);
                }
                else
                {
                    Assert.Equal(8, engineScoped.TotalStep);
                    Assert.Equal(8, voiceScoped.TotalStep);
                }

                if (desc.SupportsCfgScale)
                {
                    Assert.Equal(5.5f, engineScoped.CfgScale, 2);
                    Assert.Equal(3.2f, voiceScoped.CfgScale, 2);
                }
                else
                {
                    Assert.Equal(4.0f, engineScoped.CfgScale, 2);
                    Assert.Equal(4.0f, voiceScoped.CfgScale, 2);
                }

                // 5. Benchmark { StreamSteps = true } emits BenchmarkStepEvent + persists Measured.
                using (var cBench = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                {
                    await cBench.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
                    await using var ns = new NetworkStream(cBench, ownsSocket: false);
                    using var r = new StreamReader(ns, Encoding.UTF8);
                    await using var w = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

                    var intermediates = new List<Response>();
                    var benchResp = await SendStreamAndReadFinalAsync(
                        w,
                        r,
                        new Request
                        {
                            Verb = RequestVerb.Benchmark,
                            Voice = voice1,
                            Force = true,
                            StreamSteps = true,
                        },
                        intermediates,
                        cts.Token);
                    Assert.True(benchResp.Ok, benchResp.Error);
                    Assert.NotNull(benchResp.Benchmark);
                    Assert.True(benchResp.Benchmark!.Saved);

                    var stepEvents = intermediates.Where(i => i.BenchmarkStep is not null).Select(i => i.BenchmarkStep!).ToList();
                    Assert.Contains(stepEvents, s => s.Stage == "checking_load" && s.VoiceId == voice1);
                    Assert.Contains(stepEvents, s => s.Stage == "warming_up" && s.VoiceId == voice1);
                    Assert.Contains(stepEvents, s => s.Stage == "measuring_row" && s.VoiceId == voice1);
                    Assert.Contains(stepEvents, s => s.Stage == "completed" && s.VoiceId == voice1);
                }

                var afterBenchVoices = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Voices }, cts.Token);
                Assert.Equal("measured", afterBenchVoices.Voices!.Installed.Single(v => v.Id == voice1).MeasurementStatus);
                Assert.Equal(MeasurementStatus.Measured, MeasurementStateStore.Load(StatePath).Voices[voice1].Status);
                Assert.NotNull(BenchmarkStore.Load(BenchPath));

                // 6. Second downloaded voice -> needs_measurement ONLY on the new voice.
                SeedEngineVoice(engineKey, 2);
                h1.Engines.InvalidateStores();
                var afterSecondVoices = await SendLineRequestAsync(sockPath, new Request { Verb = RequestVerb.Voices }, cts.Token);
                var installed2 = afterSecondVoices.Voices!.Installed.ToDictionary(v => v.Id, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(2, installed2.Count);
                Assert.Equal("measured", installed2[voice1].MeasurementStatus);
                Assert.Equal("needs_measurement", installed2[voice2].MeasurementStatus);

                // 7. Voice removal clears stale state for voice2 while keeping voice1 measured.
                var removeResp = await SendLineRequestAsync(
                    sockPath,
                    new Request { Verb = RequestVerb.VoiceRemove, Voice = voice2 },
                    cts.Token);
                Assert.True(removeResp.Ok, removeResp.Error);
                var stateAfterRemove = MeasurementStateStore.Load(StatePath);
                Assert.False(stateAfterRemove.Voices.ContainsKey(voice2));
                Assert.Equal(MeasurementStatus.Measured, stateAfterRemove.Voices[voice1].Status);

                // 8. Mid-batch cancel: re-install voice2, start Benchmark on voice2, disconnect socket mid-sweep.
                SeedEngineVoice(engineKey, 2);
                h1.Engines.InvalidateStores();
                Volatile.Write(ref blockOnVoice2, 1);

                using (var cCancel = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                {
                    await cCancel.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
                    await using var nsCancel = new NetworkStream(cCancel, ownsSocket: false);
                    await using var wCancel = new StreamWriter(nsCancel, new UTF8Encoding(false)) { AutoFlush = true };

                    await wCancel.WriteLineAsync(Protocol.Encode(new Request
                    {
                        Verb = RequestVerb.Benchmark,
                        Voice = voice2,
                        Force = true,
                        StreamSteps = true,
                    }));

                    Assert.True(voice2Entered.Wait(TimeSpan.FromSeconds(10)));
                }

                Assert.True(voice2Cancelled.Wait(TimeSpan.FromSeconds(10)));
                Volatile.Write(ref blockOnVoice2, 0);
                await WaitForBenchmarkIdleAsync(sockPath, cts.Token);

                var stateAfterCancel = MeasurementStateStore.Load(StatePath);
                Assert.Equal(MeasurementStatus.Measured, stateAfterCancel.Voices[voice1].Status);
                Assert.Equal(MeasurementStatus.Cancelled, stateAfterCancel.Voices[voice2].Status);

                // Seed voice3 and simulate a crashed in_progress state on disk before restarting daemon.
                SeedEngineVoice(engineKey, 3);
                MeasurementStateStore.TryMarkInProgress(StatePath, voice3, engineKey, h1.Config.PrecisionFor(voice3), out _);
                Assert.Equal(0, h1.SupertonicCreateCount);
                AssertNoSupertonicAssets(ModelsRoot);
            }
            finally
            {
                cts.Cancel();
                try { await serveTask; } catch (OperationCanceledException) { }
            }
        }

        // Phase B: Daemon restart recovery on the same DataDir + ModelsRoot!
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var h2 = new DaemonHarness(DataDir, ModelsRoot, OnSynth, OnBenchSynth);
        Assert.Null(h2.Engines.SelectAtStartup(EngineRegistry.StartupVoice(null, h2.Config)).Error);
        h2.Server.Bind();
        var serveTask2 = h2.Server.RunAsync(cts2.Token);
        try
        {
            string sockPath2 = Protocol.SocketPath();
            await WaitForSocketAsync(sockPath2, cts2.Token);

            var restartedVoices = await SendLineRequestAsync(sockPath2, new Request { Verb = RequestVerb.Voices }, cts2.Token);
            Assert.True(restartedVoices.Ok, restartedVoices.Error);
            var byId = restartedVoices.Voices!.Installed.ToDictionary(v => v.Id, StringComparer.OrdinalIgnoreCase);

            Assert.Equal("measured", byId[voice1].MeasurementStatus);
            Assert.Equal("cancelled", byId[voice2].MeasurementStatus);
            Assert.Equal("needs_measurement", byId[voice3].MeasurementStatus);

            var diskAfterRestart = MeasurementStateStore.Load(StatePath);
            Assert.Equal(MeasurementStatus.Measured, diskAfterRestart.Voices[voice1].Status);
            Assert.Equal(MeasurementStatus.Cancelled, diskAfterRestart.Voices[voice2].Status);
            Assert.Equal(MeasurementStatus.NeedsMeasurement, diskAfterRestart.Voices[voice3].Status);
            Assert.Equal(0, h2.SupertonicCreateCount);
            AssertNoSupertonicAssets(ModelsRoot);
        }
        finally
        {
            cts2.Cancel();
            try { await serveTask2; } catch (OperationCanceledException) { }
        }
    }
}
