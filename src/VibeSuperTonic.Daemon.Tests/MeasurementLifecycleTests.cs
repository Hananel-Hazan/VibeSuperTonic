using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class MeasurementLifecycleTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-ml-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-ml-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string DataDir => Path.Combine(_root, "data");
    private string ModelsRoot => Path.Combine(_root, "models");
    private string StatePath => Path.Combine(DataDir, MeasurementStateStore.FileName);
    private string BenchPath => Path.Combine(DataDir, BenchmarkStore.FileName);

    public MeasurementLifecycleTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ModelsRoot);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private HostConfig LoadedConfig(string? settingsJson = null)
    {
        if (settingsJson is not null)
            File.WriteAllText(Path.Combine(DataDir, "settings.json"), settingsJson);
        var config = new HostConfig(DataDir, ModelsRoot);
        config.Reload(force: true);
        return config;
    }

    private void InstallKokoro(string voice = "af_heart")
    {
        string dir = KokoroAssets.DirectoryFor(ModelsRoot);
        string voicesDir = KokoroAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(Path.Combine(dir, KokoroAssets.Int8ModelFileName), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(voicesDir, voice + ".bin"), new byte[64]);
    }

    private void InstallBlueTtsCoreAndVoice(string voice = "adam", bool includeCloner = false)
    {
        string dir = BlueTtsAssets.DirectoryFor(ModelsRoot);
        string voicesDir = BlueTtsAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        foreach (string req in BlueTtsAssets.SharedCoreFiles)
            File.WriteAllText(Path.Combine(dir, req), "{}");
        File.WriteAllBytes(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), [1, 2, 3, 4]);
        if (includeCloner)
            File.WriteAllText(BlueTtsAssets.ReferenceEncoderPathFor(ModelsRoot), "fake-ref-enc");
        File.WriteAllText(Path.Combine(voicesDir, voice + ".json"), "{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[0]]]}}");
    }

    private void InstallPiperVoice(string voice = "en_US-lessac-medium", bool calibrated = false)
    {
        string dir = Path.Combine(ModelsRoot, PiperVoiceStore.FolderName, voice);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, voice + ".onnx"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(dir, voice + ".onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        if (calibrated)
        {
            new PiperRateCalibration(
                [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)],
                "probe",
                DateTimeOffset.UtcNow).TrySave(
                Path.Combine(dir, PiperVoiceInstaller.CalibrationFileName), out _);
        }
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

    private sealed class FastBenchSynth(int sampleRate, Action<SynthesisOptions, CancellationToken>? onSynth = null) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            onSynth?.Invoke(options, ct);
            return new short[sampleRate / 4];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static TcpListener StartStaticServer(
        Dictionary<string, byte[]> files,
        CancellationToken token,
        out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(token); }
                catch (OperationCanceledException) { break; }

                _ = Task.Run(async () =>
                {
                    using var _ = client;
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string? requestLine = await reader.ReadLineAsync(token);
                    while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }

                    string path = "/";
                    if (!string.IsNullOrWhiteSpace(requestLine))
                    {
                        var parts = requestLine.Split(' ');
                        if (parts.Length >= 2) path = parts[1];
                    }

                    if (files.TryGetValue(path, out var body))
                    {
                        string header = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
                        await stream.WriteAsync(body, token);
                    }
                    else
                    {
                        string header = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
                    }
                    await stream.FlushAsync(token);
                }, token);
            }
        }, token);

        return listener;
    }

    private static void WriteValidWav(string path, int sampleRate = 16000, double seconds = 2.0)
    {
        int samples = (int)(sampleRate * seconds);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + samples * 2);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(samples * 2);
        for (int i = 0; i < samples; i++)
            bw.Write((short)0);
    }

    private static async Task WaitForSocketAsync(string socketPath, CancellationToken token)
    {
        for (int i = 0; i < 100 && !File.Exists(socketPath); i++)
            await Task.Delay(20, token);
    }

    private static async Task<Response> SendStreamAndReadFinalAsync(
        StreamWriter writer, StreamReader reader, Request req,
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

    [Fact]
    public async Task VoiceInstall_and_VoiceClone_mark_NeedsMeasurement_while_BlueTts_shared_packs_do_not()
    {
        byte[] renikudBytes = Encoding.UTF8.GetBytes("fake-renikud-onnx");
        byte[] fp32Bytes = Encoding.UTF8.GetBytes("fake-fp32-estimator");
        byte[] voiceBytes = Encoding.UTF8.GetBytes("{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[0]]]}}");
        byte[] sharedCoreBytes = Encoding.UTF8.GetBytes("{}");
        byte[] int8Bytes = [1, 2, 3, 4];

        using var httpCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var staticFiles = new Dictionary<string, byte[]>
        {
            ["/renikud.onnx"] = renikudBytes,
            ["/fp32.onnx"] = fp32Bytes,
            ["/eva.json"] = voiceBytes,
            ["/int8.onnx"] = int8Bytes,
            ["/core.json"] = sharedCoreBytes,
        };
        using var http = StartStaticServer(staticFiles, httpCts.Token, out int port);

        InstallBlueTtsCoreAndVoice("adam", includeCloner: true);
        var config = LoadedConfig("""{ "VoiceId": "bluetts:adam" }""");

        // Pre-mark bluetts:adam as Measured.
        var adamMachine = MachineFacts.Current(
            ModelsRoot, config.TotalStepFor("bluetts:adam"), "bluetts:adam", "en",
            engine: "bluetts", precision: "int8");
        var adamProfile = new BenchmarkProfile(
            4, ExecutionProviders.Cpu, "2026-12-31T10:00:00Z", adamMachine,
            [new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 100, 0.2, 4.0, 0.4)],
            BenchmarkSweep.NotVaried, 4.0, 0.15);
        Assert.True(BenchmarkStore.TrySaveFor(BenchPath, adamProfile, out _));
        MeasurementStateStore.MarkMeasured(StatePath, "bluetts:adam", adamProfile);

        var int8PackFiles = BlueTtsAssets.SharedCoreFiles
            .Select(f => new BlueTtsCatalogFile
            {
                Name = f,
                Url = $"http://127.0.0.1:{port}/core.json",
                Sha256 = Sha256Hex(sharedCoreBytes),
                Bytes = sharedCoreBytes.Length,
            })
            .Append(new BlueTtsCatalogFile
            {
                Name = BlueTtsAssets.VectorEstimatorInt8FileName,
                Url = $"http://127.0.0.1:{port}/int8.onnx",
                Sha256 = Sha256Hex(int8Bytes),
                Bytes = int8Bytes.Length,
            })
            .ToList();

        var catalog = new BlueTtsCatalog
        {
            SharedDependencies = new Dictionary<string, BlueTtsSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [BlueTtsCatalog.Int8DependencyId] = new()
                {
                    Id = BlueTtsCatalog.Int8DependencyId,
                    Name = "BlueTTS INT8 Core",
                    Precision = BlueTtsAssets.PrecisionInt8,
                    Licence = new BlueTtsLicence("MIT", "mit", "https://example.invalid/mit"),
                    Files = int8PackFiles,
                },
                [BlueTtsCatalog.HebrewDependencyId] = new()
                {
                    Id = BlueTtsCatalog.HebrewDependencyId,
                    Name = "Hebrew G2P Pack",
                    Licence = new BlueTtsLicence("MIT", "mit", "https://example.invalid/mit"),
                    Files =
                    [
                        new BlueTtsCatalogFile
                        {
                            Name = $"{BlueTtsAssets.RenikudFolderName}/{BlueTtsAssets.RenikudInt8FileName}",
                            Url = $"http://127.0.0.1:{port}/renikud.onnx",
                            Sha256 = Sha256Hex(renikudBytes),
                            Bytes = renikudBytes.Length,
                        },
                    ],
                },
                [BlueTtsCatalog.Fp32DependencyId] = new()
                {
                    Id = BlueTtsCatalog.Fp32DependencyId,
                    Name = "BlueTTS FP32 Pack",
                    Licence = new BlueTtsLicence("MIT", "mit", "https://example.invalid/mit"),
                    Files =
                    [
                        new BlueTtsCatalogFile
                        {
                            Name = BlueTtsAssets.VectorEstimatorFp32FileName,
                            Url = $"http://127.0.0.1:{port}/fp32.onnx",
                            Sha256 = Sha256Hex(fp32Bytes),
                            Bytes = fp32Bytes.Length,
                        },
                    ],
                },
            },
            Voices =
            [
                new BlueTtsCatalogVoice
                {
                    Id = "eva",
                    Name = "Eva",
                    SharedDependencies = [BlueTtsCatalog.Int8DependencyId],
                    Licence = new BlueTtsLicence("MIT", "mit", "https://example.invalid/mit"),
                    Files =
                    [
                        new BlueTtsCatalogFile
                        {
                            Name = "eva.json",
                            Url = $"http://127.0.0.1:{port}/eva.json",
                            Sha256 = Sha256Hex(voiceBytes),
                            Bytes = voiceBytes.Length,
                        },
                    ],
                },
            ],
        };

        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            providers: [new BlueTtsEngineProvider(config.BlueTtsVoices, _ => new FastBenchSynth(44100))]);
        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), config, engines, session, engines: engines);
        server.SetBlueTtsCatalogForTest(catalog);
        server.VoiceCloneRunner = (modelsRoot, wavPath, bare, prov, threads, ct) =>
        {
            string outPath = Path.Combine(BlueTtsAssets.VoicesDirectoryFor(modelsRoot), bare + ".json");
            File.WriteAllText(outPath, "{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[0]]]},\"metadata\":{\"cloned\":true}}");
            return new BlueTtsVoiceCloner.CloneResult(bare, outPath, 2.0, 16000);
        };

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serveTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            await using var ns = new NetworkStream(sock, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            // 1. Install BlueTTS shared dependency packs (bluetts:hebrew, bluetts:fp32):
            //    must NOT create measurement entries for shared packs!
            var hebrewReply = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request { Verb = RequestVerb.VoiceInstall, Voice = "bluetts:hebrew", AcceptLicence = true },
                ct: cts.Token);
            Assert.True(hebrewReply.Ok, hebrewReply.Error);

            var fp32Reply = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request { Verb = RequestVerb.VoiceInstall, Voice = "bluetts:fp32", AcceptLicence = true },
                ct: cts.Token);
            Assert.True(fp32Reply.Ok, fp32Reply.Error);

            var stateAfterPack = MeasurementStateStore.Load(StatePath);
            Assert.False(stateAfterPack.Voices.ContainsKey("bluetts:hebrew"));
            Assert.False(stateAfterPack.Voices.ContainsKey("bluetts:fp32"));

            // 2. Install real BlueTTS voice (bluetts:eva): MUST mark bluetts:eva NeedsMeasurement!
            var evaReply = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request { Verb = RequestVerb.VoiceInstall, Voice = "bluetts:eva", AcceptLicence = true },
                ct: cts.Token);
            Assert.True(evaReply.Ok, evaReply.Error);

            // 3. Clone a BlueTTS voice (bluetts:my_clone): MUST mark bluetts:my_clone NeedsMeasurement!
            string wavPath = Path.Combine(_root, "ref.wav");
            WriteValidWav(wavPath);
            var cloneReply = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request { Verb = RequestVerb.VoiceClone, Voice = "bluetts:my_clone", Text = wavPath, AcceptLicence = true },
                ct: cts.Token);
            Assert.True(cloneReply.Ok, cloneReply.Error);

            // 4. `voices` reconciles and populates MeasurementStatus on Installed only (Available stays null).
            // Also, installing bluetts:hebrew changed BlueTTS model fingerprint -> bluetts:adam transitions to needs_measurement!
            var voicesReply = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(voicesReply.Ok);
            var installedMap = voicesReply.Voices!.Installed.ToDictionary(v => v.Id, StringComparer.OrdinalIgnoreCase);

            Assert.False(installedMap.ContainsKey("bluetts:hebrew"));
            Assert.Equal("needs_measurement", installedMap["bluetts:eva"].MeasurementStatus);
            Assert.Equal("needs_measurement", installedMap["bluetts:my_clone"].MeasurementStatus);
            Assert.Equal("needs_measurement", installedMap["bluetts:adam"].MeasurementStatus);

            // Remove cloned voice -> clears measurement-state.json entry.
            var removeReply = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "bluetts:my_clone" });
            Assert.True(removeReply.Ok, removeReply.Error);
            var stateAfterRemove = MeasurementStateStore.Load(StatePath);
            Assert.False(stateAfterRemove.Voices.ContainsKey("bluetts:my_clone"));
        }
        finally
        {
            cts.Cancel();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Benchmark_StreamSteps_streams_steps_drains_Piper_calibration_and_preserves_legacy_stream()
    {
        InstallPiperVoice("en_US-lessac-medium", calibrated: false);
        InstallKokoro("af_heart");
        var config = LoadedConfig("""{ "VoiceId": "piper:en_US-lessac-medium" }""");

        using var calibrationEntered = new ManualResetEventSlim();
        using var allowCalibrationFinish = new ManualResetEventSlim();

        var piperProvider = new PiperEngineProvider(
            config.PiperVoices,
            _ => new FastBenchSynth(22050, onSynth: (_, _) =>
            {
                calibrationEntered.Set();
                allowCalibrationFinish.Wait(TimeSpan.FromSeconds(5));
            }),
            buildPiperForBenchmark: (_, _, _, _) => new FastBenchSynth(22050));

        var kokoroProvider = new KokoroEngineProvider(
            config.KokoroVoices,
            (_, _) => new FastBenchSynth(24000),
            buildKokoroForBenchmark: (_, _, _, _, _) => new FastBenchSynth(24000));

        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            providers: [piperProvider, kokoroProvider]);
        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), config, engines, session, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serveTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);

            // Start Piper background calibration and verify it is active before benchmark starts.
            Assert.True(piperProvider.Calibration.StartCalibration("en_US-lessac-medium"));
            Assert.True(calibrationEntered.Wait(TimeSpan.FromSeconds(5)));

            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            await using var ns = new NetworkStream(sock, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            // Release calibration shortly after benchmark begins so we observe "calibrating" step and clean drain.
            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                allowCalibrationFinish.Set();
            });

            var stepIntermediates = new List<Response>();
            var streamReply = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request
                {
                    Verb = RequestVerb.Benchmark,
                    Voice = "piper:en_US-lessac-medium",
                    Force = true,
                    StreamSteps = true,
                },
                stepIntermediates,
                cts.Token);

            Assert.True(streamReply.Ok, streamReply.Error);
            Assert.False(piperProvider.Calibration.HasActiveCalibration());
            var steps = stepIntermediates.Where(r => r.BenchmarkStep is not null).Select(r => r.BenchmarkStep!).ToList();
            Assert.Contains(steps, s => s.Stage == "calibrating");
            Assert.Contains(steps, s => s.Stage == "checking_load");
            Assert.Contains(steps, s => s.Stage == "warming_up");
            Assert.Contains(steps, s => s.Stage == "measuring_row" && s.MedianWallMs is > 0);
            Assert.Contains(steps, s => s.Stage == "completed");

            // Legacy call (StreamSteps omitted) must emit ZERO BenchmarkStep events and only Progress rows.
            var legacyIntermediates = new List<Response>();
            var legacyReply = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request
                {
                    Verb = RequestVerb.Benchmark,
                    Voice = "kokoro:af_heart",
                    Force = true,
                },
                legacyIntermediates,
                cts.Token);

            Assert.True(legacyReply.Ok, legacyReply.Error);
            Assert.NotEmpty(legacyIntermediates);
            Assert.All(legacyIntermediates, r =>
            {
                Assert.NotNull(r.Progress);
                Assert.Null(r.BenchmarkStep);
            });

            var voices = server.Invoke(new Request { Verb = RequestVerb.Voices }).Voices!.Installed;
            Assert.Equal("measured", voices.Single(v => v.Id == "piper:en_US-lessac-medium").MeasurementStatus);
            Assert.Equal("measured", voices.Single(v => v.Id == "kokoro:af_heart").MeasurementStatus);
        }
        finally
        {
            allowCalibrationFinish.Set();
            cts.Cancel();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Client_disconnect_cancels_Benchmark_persists_Cancelled_before_unlock_and_refuses_VoiceRemove_while_active()
    {
        InstallKokoro("af_heart");
        InstallKokoro("bf_emma");
        var config = LoadedConfig("""{ "VoiceId": "kokoro:af_heart" }""");

        using var secondVoiceEntered = new ManualResetEventSlim();
        using var secondVoiceCancelled = new ManualResetEventSlim();
        int callCount = 0;

        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            providers:
            [
                new KokoroEngineProvider(
                    config.KokoroVoices,
                    (_, _) => new FastBenchSynth(24000),
                    buildKokoroForBenchmark: (_, _, _, _, _) => new FastBenchSynth(24000, onSynth: (opts, ct) =>
                    {
                        if (string.Equals(opts.VoiceId, "bf_emma", StringComparison.OrdinalIgnoreCase))
                        {
                            if (Interlocked.Increment(ref callCount) >= 1)
                                secondVoiceEntered.Set();
                            try
                            {
                                Task.Delay(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
                            }
                            catch (OperationCanceledException)
                            {
                                secondVoiceCancelled.Set();
                                throw;
                            }
                        }
                    })),
            ]);
        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), config, engines, session, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serveTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);

            // 1. Measure voice 1 (kokoro:af_heart) cleanly first -> persisted in both benchmark.json & measurement-state.json.
            using (var c1 = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await c1.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
                await using var ns1 = new NetworkStream(c1, ownsSocket: false);
                using var r1 = new StreamReader(ns1, Encoding.UTF8);
                await using var w1 = new StreamWriter(ns1, new UTF8Encoding(false)) { AutoFlush = true };
                var done1 = await SendStreamAndReadFinalAsync(
                    w1, r1,
                    new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:af_heart", Force = true, StreamSteps = true },
                    ct: cts.Token);
                Assert.True(done1.Ok, done1.Error);
            }

            // 2. Start benchmarking voice 2 (kokoro:bf_emma) and disconnect socket mid-sweep!
            var c2 = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await c2.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            var ns2 = new NetworkStream(c2, ownsSocket: false);
            var w2 = new StreamWriter(ns2, new UTF8Encoding(false)) { AutoFlush = true };
            await w2.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Benchmark,
                Voice = "kokoro:bf_emma",
                Force = true,
                StreamSteps = true,
            }));

            Assert.True(secondVoiceEntered.Wait(TimeSpan.FromSeconds(5)));

            // While bf_emma is actively benchmarking, VoiceRemove MUST refuse with explicit message!
            var removeBusy = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:bf_emma" });
            Assert.False(removeBusy.Ok);
            Assert.Contains("benchmarked", removeBusy.Error ?? "", StringComparison.OrdinalIgnoreCase);

            // Also verify Voices() sees in_progress while active!
            var voicesMid = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.Equal("in_progress",
                voicesMid.Voices!.Installed.Single(v => v.Id == "kokoro:bf_emma").MeasurementStatus);

            // Disconnect client socket!
            w2.Dispose();
            ns2.Dispose();
            c2.Dispose();

            // Benchmark cancellation must trigger promptly!
            Assert.True(secondVoiceCancelled.Wait(TimeSpan.FromSeconds(5)));

            // Wait until _benchmarking is released by confirming an immediate follow-up Benchmark on af_heart
            // or polling Voices until bf_emma is no longer in_progress; because Cancelled is persisted BEFORE
            // clearing _benchmarking, the first non-already-running response guarantees Cancelled is already on disk!
            Response? followUp = null;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                using var c3 = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await c3.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
                await using var ns3 = new NetworkStream(c3, ownsSocket: false);
                using var r3 = new StreamReader(ns3, Encoding.UTF8);
                await using var w3 = new StreamWriter(ns3, new UTF8Encoding(false)) { AutoFlush = true };
                var resp = await SendStreamAndReadFinalAsync(
                    w3, r3,
                    new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:af_heart", Force = true },
                    ct: cts.Token);
                if (resp.Ok)
                {
                    followUp = resp;
                    break;
                }
                await Task.Delay(25, cts.Token);
            }
            Assert.NotNull(followUp);

            // Voice 1 stayed Measured in both stores, and Voice 2 persisted as Cancelled across Load/Voices!
            var doc = MeasurementStateStore.Load(StatePath);
            Assert.Equal(MeasurementStatus.Measured, doc.Voices["kokoro:af_heart"].Status);
            Assert.Equal(MeasurementStatus.Cancelled, doc.Voices["kokoro:bf_emma"].Status);
            Assert.NotNull(BenchmarkStore.Load(BenchPath));

            var voicesAfter = server.Invoke(new Request { Verb = RequestVerb.Voices }).Voices!.Installed;
            Assert.Equal("measured", voicesAfter.Single(v => v.Id == "kokoro:af_heart").MeasurementStatus);
            Assert.Equal("cancelled", voicesAfter.Single(v => v.Id == "kokoro:bf_emma").MeasurementStatus);
        }
        finally
        {
            cts.Cancel();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Benchmark_does_not_save_Measured_if_target_voice_disappears_mid_sweep()
    {
        InstallKokoro("ephemeral");
        var config = LoadedConfig("""{ "VoiceId": "kokoro:ephemeral" }""");
        int deleted = 0;

        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            providers:
            [
                new KokoroEngineProvider(
                    config.KokoroVoices,
                    (_, _) => new FastBenchSynth(24000),
                    buildKokoroForBenchmark: (_, _, _, _, _) => new FastBenchSynth(24000, onSynth: (opts, _) =>
                    {
                        if (Interlocked.Exchange(ref deleted, 1) == 0)
                        {
                            string path = Path.Combine(KokoroAssets.VoicesDirectoryFor(ModelsRoot), "ephemeral.bin");
                            if (File.Exists(path)) File.Delete(path);
                        }
                    })),
            ]);
        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), config, engines, session, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serveTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            await using var ns = new NetworkStream(sock, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            var reply = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:ephemeral", Force = true },
                ct: cts.Token);
            Assert.False(reply.Ok);
            Assert.Contains("removed", reply.Error ?? "", StringComparison.OrdinalIgnoreCase);

            var doc = MeasurementStateStore.Load(StatePath);
            Assert.False(doc.Voices.ContainsKey("kokoro:ephemeral"));
        }
        finally
        {
            cts.Cancel();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
    }

    private static async Task WaitForBenchmarkIdleAsync(CancellationToken ct)
    {
        for (int attempt = 0; attempt < 80; attempt++)
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), ct);
            await using var ns = new NetworkStream(sock, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
            var resp = await SendStreamAndReadFinalAsync(
                writer, reader,
                new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:nonexistent" },
                ct: ct);
            if (resp.Error?.Contains("is not installed", StringComparison.OrdinalIgnoreCase) == true)
                return;
            await Task.Delay(25, ct);
        }
        throw new TimeoutException("Benchmark lock did not release within expected window.");
    }

    [Fact]
    public async Task Voices_during_pre_sweep_calibration_wait_preserves_Measured_when_benchmark_aborts_before_sweep()
    {
        InstallKokoro("af_heart");
        InstallPiperVoice("en_US-lessac-medium", calibrated: false);
        var config = LoadedConfig("""{ "VoiceId": "kokoro:af_heart" }""");

        using var calibrationEntered = new ManualResetEventSlim();
        using var allowCalibrationFinish = new ManualResetEventSlim();

        var piperProvider = new PiperEngineProvider(
            config.PiperVoices,
            _ => new FastBenchSynth(22050, onSynth: (_, _) =>
            {
                calibrationEntered.Set();
                allowCalibrationFinish.Wait(TimeSpan.FromSeconds(10));
            }),
            buildPiperForBenchmark: (_, _, _, _) => new FastBenchSynth(22050));

        var kokoroProvider = new KokoroEngineProvider(
            config.KokoroVoices,
            (_, _) => new FastBenchSynth(24000),
            buildKokoroForBenchmark: (_, _, _, _, _) => new FastBenchSynth(24000));

        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            providers: [piperProvider, kokoroProvider]);
        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), config, engines, session, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serveTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);

            // 1. Measure kokoro:af_heart cleanly first so both stores hold Measured.
            using (var c1 = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await c1.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
                await using var ns1 = new NetworkStream(c1, ownsSocket: false);
                using var r1 = new StreamReader(ns1, Encoding.UTF8);
                await using var w1 = new StreamWriter(ns1, new UTF8Encoding(false)) { AutoFlush = true };
                var done1 = await SendStreamAndReadFinalAsync(
                    w1, r1,
                    new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:af_heart", Force = true },
                    ct: cts.Token);
                Assert.True(done1.Ok, done1.Error);
            }

            var initialVoices = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(initialVoices.Ok, initialVoices.Error);
            Assert.Equal("measured",
                initialVoices.Voices!.Installed.Single(v => v.Id == "kokoro:af_heart").MeasurementStatus);

            // 2. Hold Piper calibration open so a re-benchmark pauses before Load Guard and before startedSweep.
            Assert.True(piperProvider.Calibration.StartCalibration("en_US-lessac-medium"));
            Assert.True(calibrationEntered.Wait(TimeSpan.FromSeconds(5)));

            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            var ns = new NetworkStream(sock, ownsSocket: false);
            var reader = new StreamReader(ns, Encoding.UTF8);
            var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Benchmark,
                Voice = "kokoro:af_heart",
                Force = false,
                StreamSteps = true,
            }));

            // Wait until BenchmarkAsync emits "calibrating" (after setting _activeBenchmarkVoice, before Load Guard).
            bool sawCalibrating = false;
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                var stepResp = Protocol.TryDecode<Response>(line);
                if (stepResp?.BenchmarkStep?.Stage == "calibrating")
                {
                    sawCalibrating = true;
                    break;
                }
            }
            Assert.True(sawCalibrating);

            // VoiceRemove exclusion must still protect the targeted voice while BenchmarkAsync is pre-sweep.
            var removeBusy = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:af_heart", Force = true });
            Assert.False(removeBusy.Ok);
            Assert.Contains("benchmarked", removeBusy.Error ?? "", StringComparison.OrdinalIgnoreCase);

            // Voices() while paused pre-sweep must NOT overwrite Measured -> InProgress.
            var midVoices = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(midVoices.Ok, midVoices.Error);
            Assert.Equal("measured",
                midVoices.Voices!.Installed.Single(v => v.Id == "kokoro:af_heart").MeasurementStatus);
            Assert.Equal(MeasurementStatus.Measured, MeasurementStateStore.Load(StatePath).Voices["kokoro:af_heart"].Status);

            // Disconnect before Load Guard / sweep starts (same pre-sweep exit as a Load Guard refusal),
            // then unblock calibration and wait for _benchmarking to release.
            writer.Dispose();
            reader.Dispose();
            ns.Dispose();
            sock.Dispose();
            allowCalibrationFinish.Set();

            await WaitForBenchmarkIdleAsync(cts.Token);

            // Post-abort Voices() must STILL report Measured (must NOT have flipped InProgress -> NeedsMeasurement).
            var afterVoices = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(afterVoices.Ok, afterVoices.Error);
            Assert.Equal("measured",
                afterVoices.Voices!.Installed.Single(v => v.Id == "kokoro:af_heart").MeasurementStatus);
            Assert.Equal(MeasurementStatus.Measured, MeasurementStateStore.Load(StatePath).Voices["kokoro:af_heart"].Status);
        }
        finally
        {
            allowCalibrationFinish.Set();
            cts.Cancel();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Client_disconnect_after_TryMarkMeasured_preserves_Measured_status()
    {
        InstallKokoro("af_heart");
        var config = LoadedConfig("""{ "VoiceId": "kokoro:af_heart" }""");

        int pauseAfterMeasured = 1;
        using var afterMeasuredEntered = new ManualResetEventSlim();
        using var allowAfterMeasuredProceed = new ManualResetEventSlim();

        using var engines = new EngineRegistry(
            () =>
            {
                if (Volatile.Read(ref pauseAfterMeasured) != 0
                    && MeasurementStateStore.Load(StatePath).Voices.TryGetValue("kokoro:af_heart", out var rec)
                    && rec.Status == MeasurementStatus.Measured)
                {
                    Volatile.Write(ref pauseAfterMeasured, 0);
                    afterMeasuredEntered.Set();
                    allowAfterMeasuredProceed.Wait(TimeSpan.FromSeconds(10));
                }
                return SpeechStateProbe.Idle;
            },
            _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            providers:
            [
                new KokoroEngineProvider(
                    config.KokoroVoices,
                    (_, _) => new FastBenchSynth(24000),
                    buildKokoroForBenchmark: (_, _, _, _, _) => new FastBenchSynth(24000)),
            ]);
        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "0.4.0"), config, engines, session, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serveTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);

            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            var ns = new NetworkStream(sock, ownsSocket: false);
            var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Benchmark,
                Voice = "kokoro:af_heart",
                Force = true,
                StreamSteps = true,
            }));

            // Wait until TryMarkMeasured has completed and BenchmarkAsync is inside RetireStaleSlotsWhenIdle
            // (strictly between TryMarkMeasured and the final WriteAsync).
            Assert.True(afterMeasuredEntered.Wait(TimeSpan.FromSeconds(10)));

            // Disconnect client socket and give MonitorClientDisconnectAsync time to observe EOF.
            writer.Dispose();
            ns.Dispose();
            sock.Dispose();
            await Task.Delay(150, cts.Token);

            // Resume BenchmarkAsync so final WriteAsync hits IOException on the closed socket.
            allowAfterMeasuredProceed.Set();

            await WaitForBenchmarkIdleAsync(cts.Token);

            var doc = MeasurementStateStore.Load(StatePath);
            Assert.Equal(MeasurementStatus.Measured, doc.Voices["kokoro:af_heart"].Status);
            Assert.NotNull(BenchmarkStore.Load(BenchPath));

            var voicesAfter = server.Invoke(new Request { Verb = RequestVerb.Voices }).Voices!.Installed;
            Assert.Equal("measured", voicesAfter.Single(v => v.Id == "kokoro:af_heart").MeasurementStatus);
        }
        finally
        {
            allowAfterMeasuredProceed.Set();
            cts.Cancel();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
    }
}
