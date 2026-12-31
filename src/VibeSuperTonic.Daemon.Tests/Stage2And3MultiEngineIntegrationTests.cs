using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Shared;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Coordinator integration tests verifying all 5 engines (Supertonic 44.1 kHz, Piper espeak
/// 22.05 kHz, Piper Phonikud 22.05 kHz, Kokoro 24 kHz exact WordTiming, Phonon 24 kHz streaming)
/// wired together through <see cref="HostConfig"/>, <see cref="EngineRegistry"/>,
/// <see cref="DiagnosticSynthesizer"/>, <see cref="SpeechSession"/>, and <see cref="DaemonServer"/>
/// (including loopback-HTTP IPC <c>voices</c> / <c>voice install</c> / <c>voice remove</c>).
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class Stage2And3MultiEngineIntegrationTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-s23-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-s23-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public Stage2And3MultiEngineIntegrationTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Models);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private void InstallFakeSupertonic()
    {
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
        Directory.CreateDirectory(Path.Combine(Models, "voice_styles"));
        File.WriteAllText(Path.Combine(Models, "voice_styles", "M1.json"), "{}");
    }

    private void InstallFakePiperVoice(string id, int sampleRate, bool phonikud)
    {
        string dir = Path.Combine(Models, "piper", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".onnx"), "fake-onnx");
        string phonemeType = phonikud ? "phonikud" : "espeak";
        string langCode = phonikud ? "he_IL" : id.Split('-')[0];
        File.WriteAllText(Path.Combine(dir, id + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": {{sampleRate}}, "quality": "medium" },
              "espeak": { "voice": "{{langCode}}" },
              "language": { "code": "{{langCode}}" },
              "phoneme_type": "{{phonemeType}}",
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        // Seed calibration so background calibration probe calls don't interleave into utterance call assertions.
        Assert.True(new PiperRateCalibration(
            [new PiperRatePoint(1.5f, 0.67), new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 2.0)],
            "probe",
            DateTimeOffset.UtcNow).TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _));
    }

    private void InstallFakeKokoroVoice(string id)
    {
        string dir = KokoroAssets.DirectoryFor(Models);
        string voicesDir = KokoroAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllText(Path.Combine(dir, KokoroAssets.Fp32ModelFileName), "fake-kokoro-fp32");
        File.WriteAllBytes(Path.Combine(voicesDir, id + ".bin"), new byte[1024]);
    }

    private void InstallFakePhononVoice(string id)
    {
        string dir = PhononAssets.DirectoryFor(Models);
        string voicesDir = PhononAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllText(PhononAssets.Int8ModelPathFor(Models), "fake-phonon-lm");
        File.WriteAllText(PhononAssets.Int8ModelDataPathFor(Models), "fake-phonon-lm-data");
        File.WriteAllText(PhononAssets.MimiDecoderPathFor(Models), "fake-mimi");
        File.WriteAllText(PhononAssets.MimiDecoderDataPathFor(Models), "fake-mimi-data");
        File.WriteAllText(PhononAssets.TokenizerPathFor(Models), "{}");
        File.WriteAllBytes(Path.Combine(voicesDir, id + ".bin"), new byte[1024]);
    }

    private sealed class RecordingSink(int sampleRate) : IAudioSink
    {
        private long _writtenFrames;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Interlocked.Read(ref _writtenFrames);
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) => Interlocked.Add(ref _writtenFrames, pcm.Length);
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class SyntheticEngineSynth(
        string engineTag,
        int sampleRate,
        Action<string, string> onSynthesize,
        bool emitWordTimings = false) : ISynthesizer
    {
        public int SampleRate => sampleRate;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            SynthesizeDetailed(text, options, ct).Pcm;

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            onSynthesize(engineTag, text);

            // 120 ms clean sine wave at native sample rate.
            int samplesCount = (int)(sampleRate * 0.12);
            var pcm = new short[samplesCount];
            for (int i = 0; i < samplesCount; i++)
                pcm[i] = (short)(8000 * Math.Sin(2 * Math.PI * 440.0 * i / sampleRate));

            if (!emitWordTimings)
                return new SynthesisResult(pcm, sampleRate, null);

            // Emit exact per-word timings across the chunk text.
            var timings = new List<WordTiming>();
            int pos = 0;
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int sliceLen = Math.Max(1, samplesCount / Math.Max(1, words.Length));
            int curSample = 0;
            foreach (string w in words)
            {
                int idx = text.IndexOf(w, pos, StringComparison.Ordinal);
                if (idx < 0) continue;
                int endSample = Math.Min(samplesCount, curSample + sliceLen);
                timings.Add(new WordTiming(idx, w.Length, curSample, endSample));
                curSample = endSample;
                pos = idx + w.Length;
            }
            return new SynthesisResult(pcm, sampleRate, timings);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class SyntheticStreamingPhononSynth(
        Action<string, string> onSynthesize,
        Action onBlockYielded) : IStreamingSynthesizer
    {
        public int SampleRate => PhononConstants.SampleRate;
        public bool CanStream(SynthesisOptions options) => options is PhononOptions;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            onSynthesize("phonon-batch", text);
            return new short[SampleRate / 10];
        }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            onSynthesize("phonon-stream", text);
            const int blocks = 3;
            int blockSamples = SampleRate / 10; // 100 ms each
            for (int b = 0; b < blocks; b++)
            {
                ct.ThrowIfCancellationRequested();
                var pcm = new short[blockSamples];
                for (int i = 0; i < blockSamples; i++)
                    pcm[i] = (short)(6000 * Math.Sin(2 * Math.PI * 520.0 * (b * blockSamples + i) / SampleRate));
                onBlockYielded();
                await Task.Yield();
                yield return new StreamingAudioBlock(pcm, SampleRate, IsFinal: b == blocks - 1, WordTimings: null);
            }
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task FiveEngine_MixedRun_Utterance_Routes_Resamples_Streams_And_Highlights_Cleanly()
    {
        InstallFakeSupertonic();
        InstallFakePiperVoice("el_GR-rapunzelina-low", sampleRate: 22050, phonikud: false);
        InstallFakePiperVoice("he_IL-shaul-phonikud", sampleRate: 22050, phonikud: true);
        InstallFakeKokoroVoice("jf_alpha");
        InstallFakePhononVoice("ada");

        // Route 5 distinct scripts across all 5 engines in ONE utterance:
        //   Cyrl (ru) -> Supertonic (44.1 kHz)
        //   Grek (el) -> Piper espeak (22.05 kHz)
        //   Hebr (he) -> Piper Phonikud (22.05 kHz)
        //   Jpan (ja) -> Kokoro (24 kHz exact WordTiming)
        //   Latn (en) -> Phonon (24 kHz streaming)
        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "DefaultVoice": "M1",
              "VoiceId": "supertonic:M1",
              "AutoDetectLanguage": true,
              "EngineSpeed": 1.0,
              "DspRate": 1.15,
              "LanguageVoices": {
                "ru": "supertonic:M1",
                "el": "piper:el_GR-rapunzelina-low",
                "he": "piper:he_IL-shaul-phonikud",
                "ja": "kokoro:jf_alpha",
                "en": "phonon:ada"
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        var observedCalls = new List<(string Engine, string Text)>();
        var callGate = new object();
        void Record(string eng, string txt) { lock (callGate) observedCalls.Add((eng, txt)); }
        int streamedBlocks = 0;

        var supertonicSynth = new SyntheticEngineSynth("supertonic", 44100, Record);
        using var engines = TestRegistryFactory.Create(
            supertonicSynth,
            config.PiperVoices,
            modelPath =>
            {
                bool isPhonikud = modelPath.Contains("phonikud", StringComparison.OrdinalIgnoreCase);
                return new SyntheticEngineSynth(isPhonikud ? "phonikud" : "piper", 22050, Record);
            },
            () => SpeechStateProbe.Idle,
            _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);

        engines.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, _) => new SyntheticEngineSynth("kokoro", KokoroVocab.SampleRate, Record, emitWordTimings: true)));

        engines.RegisterProvider(new PhononEngineProvider(
            config.PhononVoices,
            _ => new SyntheticStreamingPhononSynth(Record, () => Interlocked.Increment(ref streamedBlocks))));

        var diagnostics = new DiagnosticsTracker();
        var sink = new RecordingSink(44100);
        using var session = new SpeechSession(
            new DiagnosticSynthesizer(engines, diagnostics),
            sink,
            config.SessionOptions with { PrimeMs = 0 });
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"),
            config,
            engines,
            session,
            engines: engines,
            diagnostics: diagnostics);

        var boundaries = new List<(int Offset, int Length, double AudioSeconds)>();
        var idleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Emitted += ev =>
        {
            if (ev.Kind == SessionEventKind.WordBoundary && ev.SourceOffset is { } off && ev.SourceLength is { } len)
                lock (boundaries) boundaries.Add((off, len, ev.AudioSeconds ?? 0));
            else if (ev.Kind == SessionEventKind.Finished)
                idleTcs.TrySetResult(true);
            else if (ev.Kind == SessionEventKind.Error)
                idleTcs.TrySetException(new InvalidOperationException($"Session error: {ev.Message}"));
        };

        string mixedText = "Привет мир. Καλημέρα κόσμε. שלום עולם. こんにちは 世界. Hello streaming world.";
        var speakReply = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = mixedText });
        Assert.True(speakReply.Ok, $"Mixed 5-engine Speak refused: {speakReply.Error}");

        await idleTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 1. All 5 engines ran in the single utterance in exact script order.
        var engineOrder = observedCalls.Select(c => c.Engine).ToList();
        Assert.Equal(["supertonic", "piper", "phonikud", "kokoro", "phonon-stream"], engineOrder);

        // 2. Phonon streamed incrementally (3 blocks, not batch fallback).
        Assert.Equal(3, Volatile.Read(ref streamedBlocks));

        // 3. Sink received resampled PCM across all 5 runs without collapsing.
        Assert.True(sink.WrittenFrames > 15_000, $"Expected substantial resampled audio, got {sink.WrittenFrames} frames.");

        // 4. Word boundaries across all 5 engines are non-empty and monotonically non-decreasing in offset.
        Assert.NotEmpty(boundaries);
        int prevOffset = -1;
        foreach (var wb in boundaries)
        {
            Assert.True(wb.Offset >= prevOffset,
                $"Non-monotonic WordBoundary: {wb.Offset} < {prevOffset}");
            Assert.True(wb.Offset + wb.Length <= mixedText.Length);
            prevOffset = wb.Offset;
        }
        // Kokoro's Japanese words were highlighted at their exact UTF-16 offsets inside mixedText.
        int jaStart = mixedText.IndexOf("こんにちは", StringComparison.Ordinal);
        Assert.Contains(boundaries, b => b.Offset == jaStart);

        // 5. Diagnostics captured renders cleanly without error.
        var snap = diagnostics.Snapshot(includeSnippet: false);
        Assert.True(snap.LastRtf > 0, $"Expected positive LastRtf from DiagnosticSynthesizer, got {snap.LastRtf}");
        Assert.Equal("", snap.LastError);
    }

    [Fact]
    public async Task Voices_Install_And_Remove_Over_IPC_Work_EndToEnd_For_Kokoro_And_Phonon()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);

        byte[] kokoroModelBytes = Encoding.UTF8.GetBytes("FAKE-KOKORO-FP32-ONNX");
        byte[] kokoroVoiceBytes = new byte[512];
        Random.Shared.NextBytes(kokoroVoiceBytes);

        byte[] phononLmData = Encoding.UTF8.GetBytes("FAKE-PHONON-INT8-DATA-PAYLOAD");
        byte[] phononLmOnnx = Encoding.UTF8.GetBytes("FAKE-PHONON-INT8-ONNX");
        byte[] mimiData = Encoding.UTF8.GetBytes("FAKE-MIMI-DATA-PAYLOAD");
        byte[] mimiOnnx = Encoding.UTF8.GetBytes("FAKE-MIMI-ONNX");
        byte[] tokJson = Encoding.UTF8.GetBytes("{\"model\":{\"vocab\":[]}}");
        byte[] phononVoiceBytes = new byte[512];
        Random.Shared.NextBytes(phononVoiceBytes);

        var routes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/kokoro/model.onnx"] = kokoroModelBytes,
            ["/kokoro/af_heart.bin"] = kokoroVoiceBytes,
            ["/phonon/model_int8.onnx_data"] = phononLmData,
            ["/phonon/model_int8.onnx"] = phononLmOnnx,
            ["/phonon/mimi_decoder.onnx_data"] = mimiData,
            ["/phonon/mimi_decoder.onnx"] = mimiOnnx,
            ["/phonon/tokenizer.json"] = tokJson,
            ["/phonon/ada.bin"] = phononVoiceBytes,
        };

        using var http = new TcpListener(IPAddress.Loopback, 0);
        http.Start();
        int port = ((IPEndPoint)http.LocalEndpoint).Port;
        using var httpCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var httpServe = Task.Run(async () =>
        {
            while (!httpCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await http.AcceptTcpClientAsync(httpCts.Token); }
                catch (OperationCanceledException) { break; }

                _ = Task.Run(async () =>
                {
                    using var _ = client;
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string? requestLine = await reader.ReadLineAsync(httpCts.Token);
                    while (await reader.ReadLineAsync(httpCts.Token) is { Length: > 0 }) { }

                    string path = requestLine?.Split(' ').ElementAtOrDefault(1) ?? "/";
                    if (routes.TryGetValue(path, out var body))
                    {
                        string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), httpCts.Token);
                        await stream.WriteAsync(body, httpCts.Token);
                    }
                    else
                    {
                        string hdr = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), httpCts.Token);
                    }
                    await stream.FlushAsync(httpCts.Token);
                }, httpCts.Token);
            }
        });

        string baseUrl = $"http://127.0.0.1:{port}";
        var kokoroCatalog = new KokoroCatalog
        {
            Models = new(StringComparer.OrdinalIgnoreCase)
            {
                ["fp32"] = new KokoroCatalogModel
                {
                    Id = "fp32",
                    Name = "Kokoro FP32",
                    FileName = KokoroAssets.Fp32ModelFileName,
                    Url = $"{baseUrl}/kokoro/model.onnx",
                    Sha256 = Sha256Hex(kokoroModelBytes),
                    Bytes = kokoroModelBytes.Length,
                    EstimatedRamMb = 710,
                    Licence = new PiperLicence("Apache-2.0", "apache", "https://example.invalid/apache"),
                },
            },
            Voices =
            [
                new KokoroCatalogVoice
                {
                    Id = "af_heart",
                    Name = "Heart",
                    Gender = "female",
                    Language = new KokoroCatalogLanguage("en_US", "en-us", "English", "English", "US"),
                    Phonemizer = KokoroCatalogVoice.EspeakPhonemizer,
                    EspeakVoice = "en-us",
                    Grade = "A",
                    SampleRate = 24000,
                    Licence = new PiperLicence("Apache-2.0", "apache", "https://example.invalid/apache"),
                    File = new PiperCatalogFile
                    {
                        Name = "af_heart.bin",
                        Url = $"{baseUrl}/kokoro/af_heart.bin",
                        Sha256 = Sha256Hex(kokoroVoiceBytes),
                        Bytes = kokoroVoiceBytes.Length,
                    },
                },
            ],
        };

        var phononCatalog = new PhononCatalog
        {
            SharedDependencies = new(StringComparer.OrdinalIgnoreCase)
            {
                [PhononAssets.Int8DependencyId] = new PhononSharedDependency
                {
                    Id = PhononAssets.Int8DependencyId,
                    Name = "Phonon INT8",
                    Folder = PhononAssets.FolderName,
                    Precision = EngineCapabilities.PrecisionInt8,
                    EstimatedRamMb = 150,
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/apache"),
                    Files =
                    [
                        new PhononCatalogFile { Name = "model_int8.onnx_data", Url = $"{baseUrl}/phonon/model_int8.onnx_data", Sha256 = Sha256Hex(phononLmData), Bytes = phononLmData.Length },
                        new PhononCatalogFile { Name = "model_int8.onnx", Url = $"{baseUrl}/phonon/model_int8.onnx", Sha256 = Sha256Hex(phononLmOnnx), Bytes = phononLmOnnx.Length },
                        new PhononCatalogFile { Name = "mimi_decoder.onnx_data", Url = $"{baseUrl}/phonon/mimi_decoder.onnx_data", Sha256 = Sha256Hex(mimiData), Bytes = mimiData.Length },
                        new PhononCatalogFile { Name = "mimi_decoder.onnx", Url = $"{baseUrl}/phonon/mimi_decoder.onnx", Sha256 = Sha256Hex(mimiOnnx), Bytes = mimiOnnx.Length },
                        new PhononCatalogFile { Name = "tokenizer.json", Url = $"{baseUrl}/phonon/tokenizer.json", Sha256 = Sha256Hex(tokJson), Bytes = tokJson.Length },
                    ],
                },
            },
            Voices =
            [
                new PhononCatalogVoice
                {
                    Id = "ada",
                    Name = "Ada",
                    SampleRate = 24000,
                    SharedDependencies = [PhononAssets.Int8DependencyId],
                    Licence = new PhononLicence("Apache-2.0", "apache", "https://example.invalid/apache"),
                    Files =
                    [
                        new PhononCatalogFile { Name = "ada.bin", Url = $"{baseUrl}/phonon/ada.bin", Sha256 = Sha256Hex(phononVoiceBytes), Bytes = phononVoiceBytes.Length },
                    ],
                },
            ],
        };

        InstallFakeSupertonic();
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var engines = TestRegistryFactory.Create(
            new SyntheticEngineSynth("supertonic", 44100, (_, _) => { }),
            config.PiperVoices,
            _ => new SyntheticEngineSynth("piper", 22050, (_, _) => { }),
            () => SpeechStateProbe.Idle,
            _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);
        engines.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices, (_, _) => new SyntheticEngineSynth("kokoro", 24000, (_, _) => { })));
        engines.RegisterProvider(new PhononEngineProvider(
            config.PhononVoices, _ => new SyntheticStreamingPhononSynth((_, _) => { }, () => { })));

        using var session = new SpeechSession(engines, new RecordingSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, engines, session, engines: engines);
        server.SetCatalogForTest(new PiperCatalog());
        server.SetKokoroCatalogForTest(kokoroCatalog);
        server.SetPhononCatalogForTest(phononCatalog);

        server.Bind();
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serving = server.RunAsync(serverCts.Token);

        try
        {
            // 1. Voices lists both kokoro:af_heart and phonon:ada in Available with accurate metadata.
            var before = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(before.Ok);
            var availKokoro = Assert.Single(before.Voices!.Available, v => v.Id == "kokoro:af_heart");
            Assert.Equal("kokoro", availKokoro.Engine);
            Assert.Equal(24000, availKokoro.SampleRate);
            Assert.Equal(kokoroModelBytes.Length + kokoroVoiceBytes.Length, availKokoro.Bytes);
            var availPhonon = Assert.Single(before.Voices.Available, v => v.Id == "phonon:ada");
            Assert.Equal("phonon", availPhonon.Engine);
            Assert.Equal(24000, availPhonon.SampleRate);
            Assert.Equal(150, availPhonon.EstimatedRamMb);

            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
            await using var stream = new NetworkStream(sock, ownsSocket: false);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            using var reader = new StreamReader(stream);

            async Task<Response> SendStreamAndReadFinalAsync(Request req)
            {
                await writer.WriteLineAsync(Protocol.Encode(req));
                while (true)
                {
                    string? line = await reader.ReadLineAsync(serverCts.Token);
                    Assert.NotNull(line);
                    var r = Protocol.TryDecode<Response>(line!);
                    Assert.NotNull(r);
                    if (r!.VoiceProgress is null)
                        return r;
                }
            }

            // 2. Licence refusal when AcceptLicence is missing.
            var kRefused = await SendStreamAndReadFinalAsync(new Request { Verb = RequestVerb.VoiceInstall, Voice = "kokoro:af_heart" });
            Assert.False(kRefused.Ok);
            Assert.Contains("acceptLicence", kRefused.Error ?? "", StringComparison.OrdinalIgnoreCase);

            var pRefused = await SendStreamAndReadFinalAsync(new Request { Verb = RequestVerb.VoiceInstall, Voice = "phonon:ada" });
            Assert.False(pRefused.Ok);
            Assert.Contains("acceptLicence", pRefused.Error ?? "", StringComparison.OrdinalIgnoreCase);

            // 3. Install kokoro:af_heart + phonon:ada with AcceptLicence = true.
            var kInstalled = await SendStreamAndReadFinalAsync(new Request { Verb = RequestVerb.VoiceInstall, Voice = "kokoro:af_heart", AcceptLicence = true });
            Assert.True(kInstalled.Ok, kInstalled.Error);
            Assert.True(config.IsVoiceInstalled("kokoro:af_heart"));

            var pInstalled = await SendStreamAndReadFinalAsync(new Request { Verb = RequestVerb.VoiceInstall, Voice = "phonon:ada", AcceptLicence = true });
            Assert.True(pInstalled.Ok, pInstalled.Error);
            Assert.True(config.IsVoiceInstalled("phonon:ada"));

            // 4. Voices now shows both in Installed and neither in Available.
            var after = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(after.Ok);
            Assert.Contains(after.Voices!.Installed, v => v.Id == "kokoro:af_heart" && v.Name == "Heart");
            Assert.Contains(after.Voices.Installed, v => v.Id == "phonon:ada" && v.Name == "Ada");
            Assert.DoesNotContain(after.Voices.Available, v => v.Id == "kokoro:af_heart");
            Assert.DoesNotContain(after.Voices.Available, v => v.Id == "phonon:ada");

            // 5. Plant real-format Kokoro + Supertonic .optcache entries, then remove both voices -> shared weights reclaimed + optcache purged!
            string optCacheDir = OptCacheManager.CacheDirectoryFor(Models);
            Directory.CreateDirectory(optCacheDir);
            string kokoroOpt = OptCacheManager.PathFor(
                KokoroAssets.ModelPathFor(Models, EngineCapabilities.PrecisionFp32), optCacheDir, "model", "kokoro-fp32");
            string supertonicOpt = Path.Combine(optCacheDir, "supertonic__vocoder.optimized-x64-0123456789abcdef.onnx");
            File.WriteAllText(kokoroOpt, "cached-kokoro");
            File.WriteAllText(supertonicOpt, "cached-supertonic");

            var rmKokoro = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:af_heart" });
            Assert.True(rmKokoro.Ok, rmKokoro.Error);
            Assert.False(config.IsVoiceInstalled("kokoro:af_heart"));
            Assert.False(File.Exists(kokoroOpt), "Kokoro .optcache entry should be purged on last voice removal");
            Assert.True(File.Exists(supertonicOpt), "Supertonic .optcache entry must remain untouched");
            Assert.False(File.Exists(KokoroAssets.ModelPathFor(Models, EngineCapabilities.PrecisionFp32)));

            var rmPhonon = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "phonon:ada" });
            Assert.True(rmPhonon.Ok, rmPhonon.Error);
            Assert.False(config.IsVoiceInstalled("phonon:ada"));
            Assert.False(Directory.Exists(PhononAssets.DirectoryFor(Models)));
        }
        finally
        {
            httpCts.Cancel();
            http.Stop();
            try { await httpServe; } catch { }
            serverCts.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void Partial_Real_Phonon_Install_Without_Mimi_Or_Tokenizer_Is_Not_Reported_As_Installed()
    {
        // Only model_int8.onnx + voices/broken.bin on disk (missing mimi_decoder.onnx, .onnx_data, tokenizer.json).
        Directory.CreateDirectory(PhononAssets.VoicesDirectoryFor(Models));
        File.WriteAllText(PhononAssets.Int8ModelPathFor(Models), "partial-lm");
        File.WriteAllBytes(Path.Combine(PhononAssets.VoicesDirectoryFor(Models), "broken.bin"), new byte[128]);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        Assert.False(config.IsVoiceInstalled("phonon:broken"));
        Assert.False(config.HasAnyInstalledEngine());

        var synth = new SyntheticEngineSynth("supertonic", 44100, (_, _) => { });
        using var session = new SpeechSession(synth, new RecordingSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);
        server.SetCatalogForTest(new PiperCatalog());
        server.SetKokoroCatalogForTest(new KokoroCatalog());
        server.SetPhononCatalogForTest(new PhononCatalog());

        var voices = server.Invoke(new Request { Verb = RequestVerb.Voices });
        Assert.True(voices.Ok);
        Assert.DoesNotContain(voices.Voices!.Installed, v => v.Id == "phonon:broken");
    }

    private sealed class DisposableTrackedSynth(int sampleRate) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public bool Disposed { get; private set; }
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[sampleRate / 10];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void H1_SharedSlot_ActiveVoice_IsRendering_And_VoiceRemove_Track_PerVoice_And_Preserve_Warm_Slot()
    {
        InstallFakeKokoroVoice("af_heart");
        InstallFakeKokoroVoice("am_michael");
        InstallFakePhononVoice("ada");
        InstallFakePhononVoice("ben");

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        DisposableTrackedSynth? kokoroSlotSynth = null;
        DisposableTrackedSynth? phononSlotSynth = null;
        int kokoroCreates = 0;
        int phononCreates = 0;

        using var engines = TestRegistryFactory.Create(
            new DisposableTrackedSynth(44100),
            config.PiperVoices,
            _ => new DisposableTrackedSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);

        engines.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, _) => { kokoroCreates++; return kokoroSlotSynth = new DisposableTrackedSynth(24000); }));
        engines.RegisterProvider(new PhononEngineProvider(
            config.PhononVoices,
            _ => { phononCreates++; return phononSlotSynth = new DisposableTrackedSynth(24000); }));

        using var session = new SpeechSession(engines, new RecordingSink(24000), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, engines, session, engines: engines);

        // Warm Kokoro shared slot with v1 (af_heart), then release its lease.
        var sel1 = engines.Select("kokoro:af_heart", out var lease1);
        Assert.Null(sel1.Error);
        Assert.Equal("af_heart", engines.ActiveVoice);
        Assert.True(engines.IsRendering("kokoro:af_heart"));
        lease1!.Dispose();
        Assert.False(engines.IsRendering("kokoro:af_heart"));

        // Select v2 (am_michael) on the ALREADY-WARM Kokoro slot: ActiveVoice and IsRendering MUST track am_michael, NOT af_heart!
        var sel2 = engines.Select("kokoro:am_michael", out var lease2);
        Assert.Null(sel2.Error);
        Assert.Equal(1, kokoroCreates);
        Assert.Equal("am_michael", engines.ActiveVoice);
        Assert.True(engines.IsRendering("kokoro:am_michael"), "v2 must be marked rendering while its lease is held");
        Assert.False(engines.IsRendering("kokoro:af_heart"), "v1 must NOT be falsely marked rendering while v2 is active");

        // Removing v2 while v2 holds an active render lease MUST refuse!
        var rmV2Busy = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:am_michael", Force = true });
        Assert.False(rmV2Busy.Ok, "VoiceRemove must refuse while v2 is actively rendering");
        Assert.True(File.Exists(KokoroAssets.VoicePathFor(Models, "am_michael")!));

        // Removing IDLE v1 while v2 is rendering MUST succeed and MUST NOT evict/dispose the warm shared slot!
        var rmV1Idle = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:af_heart", Force = true });
        Assert.True(rmV1Idle.Ok, rmV1Idle.Error);
        Assert.False(kokoroSlotSynth!.Disposed, "Removing non-last Kokoro voice must NOT evict warm shared slot");
        Assert.True(File.Exists(KokoroAssets.ModelPathFor(Models, EngineCapabilities.PrecisionFp32)));

        // Now v2 is the LAST Kokoro voice AND is still rendering -> VoiceRemove MUST refuse and keep shared model.onnx intact!
        var rmLastBusy = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:am_michael", Force = true });
        Assert.False(rmLastBusy.Ok, "VoiceRemove of last Kokoro voice must refuse while rendering");
        Assert.True(File.Exists(KokoroAssets.ModelPathFor(Models, EngineCapabilities.PrecisionFp32)));

        // Release v2's lease -> removing last Kokoro voice now succeeds, reclaims model.onnx, and disposes shared slot.
        lease2!.Dispose();
        var rmLastIdle = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:am_michael", Force = true });
        Assert.True(rmLastIdle.Ok, rmLastIdle.Error);
        Assert.False(File.Exists(KokoroAssets.ModelPathFor(Models, EngineCapabilities.PrecisionFp32)));
        Assert.True(SpinWait.SpinUntil(() => kokoroSlotSynth.Disposed, TimeSpan.FromSeconds(5)));

        // Repeat exact shared-slot pin check for Phonon auxiliary PinVoice on warm slot (v1=ada -> v2=ben).
        using (var ph1 = engines.PinVoice("phonon:ada", out string? e1))
        {
            Assert.Null(e1);
            Assert.NotNull(ph1);
            Assert.True(engines.IsRendering("phonon:ada"));
        }
        using (var ph2 = engines.PinVoice("phonon:ben", out string? e2))
        {
            Assert.Null(e2);
            Assert.NotNull(ph2);
            Assert.Equal(1, phononCreates);
            Assert.True(engines.IsRendering("phonon:ben"), "PinVoice on warm Phonon slot must pin ben, not ada");
            Assert.False(engines.IsRendering("phonon:ada"));

            // Removing idle ada while ben is pinned must preserve shared Phonon slot & weights.
            var rmAda = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "phonon:ada", Force = true });
            Assert.True(rmAda.Ok, rmAda.Error);
            Assert.False(phononSlotSynth!.Disposed, "Removing non-last Phonon voice must NOT evict warm shared slot");

            // Removing last Phonon voice ben while pinned must refuse and keep shared weights intact.
            var rmBenBusy = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "phonon:ben", Force = true });
            Assert.False(rmBenBusy.Ok);
            Assert.True(File.Exists(PhononAssets.Int8ModelPathFor(Models)));
        }
        var rmBenIdle = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "phonon:ben", Force = true });
        Assert.True(rmBenIdle.Ok, rmBenIdle.Error);
        Assert.False(Directory.Exists(PhononAssets.DirectoryFor(Models)));
        Assert.True(SpinWait.SpinUntil(() => phononSlotSynth!.Disposed, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void M1_HostConfig_Kokoro_British_Voice_Preserves_EnGb_Under_AutoDetectLanguage_And_Explicit_En()
    {
        InstallFakeKokoroVoice("bf_emma");
        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "VoiceId": "kokoro:bf_emma",
              "AutoDetectLanguage": true
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        var runs = config.ResolveScriptRuns("Hello from London.", null, null, 1.0, out _);
        Assert.Single(runs);
        var opts = Assert.IsType<KokoroOptions>(runs[0].Plan.Synthesis);
        Assert.Equal("en-gb", KokoroVocab.NormalizeLanguage(opts.Language, opts.VoiceId));
        Assert.Equal("en-GB", opts.Language);

        // Even explicit --language en must not override British voice bf_emma to en-us.
        var explicitPlan = config.Utterance("kokoro:bf_emma", "en");
        var explicitOpts = Assert.IsType<KokoroOptions>(explicitPlan.Synthesis);
        Assert.Equal("en-GB", explicitOpts.Language);
        Assert.Equal("en-gb", KokoroVocab.NormalizeLanguage(explicitOpts.Language, explicitOpts.VoiceId));
    }

    [Fact]
    public void M2_HostConfig_HasAnyInstalledEngine_Rejects_ZeroVoice_Kokoro_And_Partial_Phonon()
    {
        // Kokoro model.onnx with 0 voice .bin files must NOT count as installed!
        Directory.CreateDirectory(KokoroAssets.DirectoryFor(Models));
        File.WriteAllText(KokoroAssets.ModelPathFor(Models, EngineCapabilities.PrecisionFp32), "model-only");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        Assert.False(config.HasAnyInstalledEngine());

        // Adding a voice .bin makes it installed!
        Directory.CreateDirectory(KokoroAssets.VoicesDirectoryFor(Models));
        File.WriteAllBytes(Path.Combine(KokoroAssets.VoicesDirectoryFor(Models), "af_heart.bin"), new byte[64]);
        config.KokoroVoices.Invalidate();
        Assert.True(config.HasAnyInstalledEngine());
    }

    [Fact]
    public void L4_Voices_LicenceClass_Is_Consistent_Across_Catalog_And_Fallback_Entries()
    {
        InstallFakeKokoroVoice("af_heart");
        InstallFakePhononVoice("ada");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        var synth = new DisposableTrackedSynth(44100);
        using var session = new SpeechSession(synth, new RecordingSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);
        server.SetCatalogForTest(new PiperCatalog());
        server.SetKokoroCatalogForTest(null);
        server.SetPhononCatalogForTest(null);

        var voices = server.Invoke(new Request { Verb = RequestVerb.Voices });
        Assert.True(voices.Ok);
        var kk = Assert.Single(voices.Voices!.Installed, v => v.Id == "kokoro:af_heart");
        var ph = Assert.Single(voices.Voices.Installed, v => v.Id == "phonon:ada");
        Assert.Equal("apache", kk.LicenceClass);
        Assert.Equal("apache", ph.LicenceClass);
    }

    [Fact]
    public void M3_L1_Workflows_And_Windows_Packer_Cover_Kokoro_And_Phonon_Catalogs_And_OnnxData()
    {
        string repoRoot = FindRepoRoot();
        string buildYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "build.yml"));
        var espeakKeyLines = buildYml.Split('\n').Where(l => l.Contains("key: espeak-", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, espeakKeyLines.Count);
        foreach (string line in espeakKeyLines)
            Assert.Contains("kokoro-voices.json", line, StringComparison.Ordinal);

        string flathubYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "flathub.yml"));
        Assert.Contains("kokoro-voices.json", flathubYml, StringComparison.Ordinal);
        Assert.Contains("phonon-voices.json", flathubYml, StringComparison.Ordinal);
        Assert.Contains("catalogs.txt", flathubYml, StringComparison.Ordinal);
        Assert.Contains("LICENSE-MODELS.txt", flathubYml, StringComparison.Ordinal);

        string catalogsTxt = File.ReadAllText(Path.Combine(repoRoot, "build", "catalogs.txt"));
        Assert.Contains("kokoro-voices.json", catalogsTxt, StringComparison.Ordinal);
        Assert.Contains("phonon-voices.json", catalogsTxt, StringComparison.Ordinal);

        string licenseModels = File.ReadAllText(Path.Combine(repoRoot, "build", "LICENSE-MODELS.txt"));
        Assert.Contains("Kokoro", licenseModels, StringComparison.Ordinal);
        Assert.Contains("Phonon", licenseModels, StringComparison.Ordinal);
        Assert.Contains("Apache-2.0", licenseModels, StringComparison.Ordinal);

        string packZip = File.ReadAllText(Path.Combine(repoRoot, "build", "pack-zip.ps1"));
        Assert.Contains("catalogs.txt", packZip, StringComparison.Ordinal);
        Assert.Contains("LICENSE-MODELS.txt", packZip, StringComparison.Ordinal);

        string checkZip = File.ReadAllText(Path.Combine(repoRoot, "build", "check-zip-tree.ps1"));
        Assert.Contains(".onnx_data", checkZip, StringComparison.Ordinal);
        Assert.Contains("catalogs.txt", checkZip, StringComparison.Ordinal);
        Assert.Contains("LICENSE-MODELS.txt", checkZip, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "VibeSuperTonic.linux.slnx")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate repository root from AppContext.BaseDirectory.");
    }
}
