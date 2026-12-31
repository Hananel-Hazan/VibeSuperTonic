using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class Stage4BlueTtsDaemonTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-s4-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-s4-daemon-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public Stage4BlueTtsDaemonTests()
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

    private void InstallFakeBlueTtsCore(bool includeInt8 = true, bool includeFp32 = false, bool includeHebrew = false, bool includeCloner = false)
    {
        string dir = BlueTtsAssets.DirectoryFor(Models);
        Directory.CreateDirectory(BlueTtsAssets.VoicesDirectoryFor(Models));
        foreach (string req in BlueTtsAssets.SharedCoreFiles)
            File.WriteAllText(Path.Combine(dir, req), "{}");
        if (includeInt8)
            File.WriteAllText(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), "fake-int8");
        if (includeFp32)
            File.WriteAllText(Path.Combine(dir, BlueTtsAssets.VectorEstimatorFp32FileName), "fake-fp32");
        if (includeHebrew)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BlueTtsAssets.RenikudModelPathFor(Models))!);
            File.WriteAllText(BlueTtsAssets.RenikudModelPathFor(Models), "fake-renikud");
        }
        if (includeCloner)
            File.WriteAllText(BlueTtsAssets.ReferenceEncoderPathFor(Models), "fake-ref-enc");
    }

    private void WriteFakeBlueTtsVoice(string bareId, bool cloned = false)
    {
        string dir = BlueTtsAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(dir);
        string body = cloned
            ? "{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[0]]]},\"metadata\":{\"cloned\":true}}"
            : "{\"style_ttl\":{\"dims\":[1,1,1],\"data\":[[[0]]]}}";
        File.WriteAllText(Path.Combine(dir, bareId + ".json"), body);
    }

    // --------------------------------------------------- BlueTtsVoiceCloner WAV reader, Kaiser sinc resampler & guards

    [Fact]
    public void BlueTtsVoiceCloner_reads_16_24_32_PCM_and_float32_WAVs_and_averages_stereo()
    {
        // 16-bit stereo: L=+0.5, R=-0.25 -> mono=+0.125
        string w16 = Path.Combine(_root, "s16_stereo.wav");
        WriteWav(w16, sampleRate: 24000, channels: 2, bits: 16, format: 1, writer =>
        {
            for (int i = 0; i < 100; i++)
            {
                writer.Write((short)16384);  // +0.5
                writer.Write((short)-8192);  // -0.25
            }
        });
        var (m16, sr16) = BlueTtsVoiceCloner.ReadWavMonoFloat32(w16);
        Assert.Equal(24000, sr16);
        Assert.Equal(100, m16.Length);
        Assert.InRange(m16[0], 0.124f, 0.126f);

        // 24-bit mono: +0.5 = 4194304 (0x400000)
        string w24 = Path.Combine(_root, "m24.wav");
        WriteWav(w24, sampleRate: 44100, channels: 1, bits: 24, format: 1, writer =>
        {
            for (int i = 0; i < 64; i++)
            {
                writer.Write((byte)0x00);
                writer.Write((byte)0x00);
                writer.Write((byte)0x40);
            }
        });
        var (m24, sr24) = BlueTtsVoiceCloner.ReadWavMonoFloat32(w24);
        Assert.Equal(44100, sr24);
        Assert.InRange(m24[0], 0.499f, 0.501f);

        // 32-bit IEEE float mono
        string wf32 = Path.Combine(_root, "mf32.wav");
        WriteWav(wf32, sampleRate: 16000, channels: 1, bits: 32, format: 3, writer =>
        {
            for (int i = 0; i < 32; i++) writer.Write(-0.375f);
        });
        var (mf32, srf32) = BlueTtsVoiceCloner.ReadWavMonoFloat32(wf32);
        Assert.Equal(16000, srf32);
        Assert.Equal(-0.375f, mf32[0], precision: 5);

        // Non-WAV file rejected cleanly.
        string bad = Path.Combine(_root, "not_a_wav.wav");
        File.WriteAllBytes(bad, new byte[64]);
        Assert.Throws<InvalidDataException>(() => BlueTtsVoiceCloner.ReadWavMonoFloat32(bad));
    }

    [Fact]
    public void BlueTtsVoiceCloner_Kaiser_sinc_resampler_preserves_DC_and_pads_to_3072()
    {
        var dc = new float[2400];
        Array.Fill(dc, 0.5f);
        float[] resampled = BlueTtsVoiceCloner.ResampleTraining(dc, 24000, 44100);
        Assert.Equal((int)Math.Ceiling(44100.0 * dc.Length / 24000.0), resampled.Length);
        Assert.InRange(resampled[resampled.Length / 2], 0.499f, 0.501f);

        float[] prepared = BlueTtsVoiceCloner.PrepareReferenceWaveform(dc, 24000);
        Assert.Equal(0, prepared.Length % BlueTtsVoiceCloner.PadMultiple);
        Assert.True(prepared.Length >= resampled.Length);
    }

    [Fact]
    public void BlueTtsVoiceCloner_enforces_duration_and_safe_id_guards_with_clean_messages()
    {
        InstallFakeBlueTtsCore(includeCloner: true);

        string shortWav = Path.Combine(_root, "short.wav");
        WriteWav(shortWav, sampleRate: 16000, channels: 1, bits: 16, format: 1, writer =>
        {
            for (int i = 0; i < 8000; i++) writer.Write((short)0);
        });
        var exShort = Assert.Throws<ArgumentException>(() =>
            BlueTtsVoiceCloner.CloneFromWav(Models, shortWav, "custom_voice"));
        Assert.Contains("0.50 s", exShort.Message);

        string longWav = Path.Combine(_root, "long.wav");
        WriteWav(longWav, sampleRate: 8000, channels: 1, bits: 16, format: 1, writer =>
        {
            for (int i = 0; i < 8000 * 65; i++) writer.Write((short)0);
        });
        var exLong = Assert.Throws<ArgumentException>(() =>
            BlueTtsVoiceCloner.CloneFromWav(Models, longWav, "custom_voice"));
        Assert.Contains("65.0 s", exLong.Message);

        Assert.Throws<ArgumentException>(() =>
            BlueTtsVoiceCloner.CloneFromWav(Models, shortWav, "../escape"));
    }

    // --------------------------------------------------- RenikudPlus pure logic & lazy lifecycle

    [Fact]
    public void RenikudPlusPhonemizer_is_zero_cost_on_construction_and_parses_niqqud_and_windows_losslessly()
    {
        using var renikud = RenikudPlusPhonemizer.FromModelsRoot(Models);
        Assert.False(renikud.IsLoaded);
        Assert.Equal(0, renikud.ResidentRamMb);
        Assert.False(renikud.TryUnloadWhenIdle());

        string norm = RenikudPlusPhonemizer.NormalizeGraphemes("ג׳אז וצה״ל");
        Assert.Equal("ג'אז וצה\"ל", norm);

        string pointed = "שָׁלוֹם בְּבַיִת".Normalize(NormalizationForm.FormD);
        var (bare, constraints) = RenikudPlusPhonemizer.ParseNiqqud(pointed);
        Assert.Equal("שלום בבית", bare);
        Assert.True(constraints.ContainsKey(0));
        Assert.Equal(["ʃ"], constraints[0].Consonants!);

        string big = string.Join(" ", Enumerable.Repeat("שלום עולם, זוהי בדיקה ארוכה.", 120));
        var windows = RenikudPlusPhonemizer.SplitForDecode(big, limit: 200);
        Assert.True(windows.Count > 5);
        Assert.All(windows, w => Assert.True(w.Length <= 200));
        Assert.Equal(big, string.Concat(windows));
    }

    // --------------------------------------------------- BlueTtsVoiceStore & BlueTtsEngineProvider

    [Fact]
    public void BlueTtsVoiceStore_caches_stamp_gates_partial_core_and_detects_cloned_voices()
    {
        var store = new BlueTtsVoiceStore(Models);
        Assert.False(store.HasAnyModel);
        Assert.Empty(store.Voices);

        string dir = BlueTtsAssets.DirectoryFor(Models);
        Directory.CreateDirectory(BlueTtsAssets.VoicesDirectoryFor(Models));
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.DurationPredictorFileName), "x");
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.TextEncoderFileName), "x");
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), "x");
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.VocoderFileName), "x");
        WriteFakeBlueTtsVoice("adam");
        Assert.False(store.HasAnyModel);
        Assert.Empty(store.Voices);

        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.TtsConfigFileName), "{}");
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.VocabFileName), "{}");
        Assert.True(store.HasInt8Model);
        Assert.False(store.HasFp32Model);
        Assert.Equal(["adam"], store.Voices);
        Assert.False(store.IsClonedVoice("adam"));
        int scans = store.ScanCount;
        Assert.Equal(["adam"], store.Voices);
        Assert.Equal(scans, store.ScanCount);

        WriteFakeBlueTtsVoice("my_clone", cloned: true);
        Assert.True(store.IsClonedVoice("bluetts:my_clone"));
        Assert.Equal(["adam", "my_clone"], store.Voices);
    }

    [Fact]
    public void BlueTtsEngineProvider_tracks_precision_slots_and_external_RenikudPlus_LRU()
    {
        InstallFakeBlueTtsCore(includeInt8: true, includeFp32: true, includeHebrew: false);
        WriteFakeBlueTtsVoice("adam");

        var fakeRenikud = new FakeHebrewPhonemizer();
        var store = new BlueTtsVoiceStore(Models);
        var provider = new BlueTtsEngineProvider(store, _ => new DummySynth(44100), fakeRenikud);

        Assert.True(provider.OwnsVoice(VoiceId.ForBlueTts("adam")));
        Assert.Equal("bluetts:int8", provider.SlotKey(VoiceId.ForBlueTts("adam"), null));
        Assert.Equal("bluetts:fp32", provider.SlotKey(VoiceId.ForBlueTts("adam"), "fp32"));
        Assert.Equal(475, provider.EstimatedRamMb(VoiceId.ForBlueTts("adam"), "int8"));
        Assert.Equal(720, provider.EstimatedRamMb(VoiceId.ForBlueTts("adam"), "fp32"));

        Assert.False(provider.UsesExternalResource(VoiceId.ForBlueTts("adam")));
        Assert.Equal(0, provider.ExternalResidentRamMb);

        fakeRenikud.Loaded = true;
        Assert.True(provider.IsExternalResident());
        Assert.Equal(BlueTtsAssets.RenikudEstimatedRamMb, provider.ExternalResidentRamMb);
        Assert.True(provider.UsesExternalResource(VoiceId.ForBlueTts("adam")));
        Assert.True(provider.TryUnloadExternal());
        Assert.False(provider.IsExternalResident());
    }

    // --------------------------------------------------- DaemonServer IPC: voices, voice clone, voice remove

    [Fact]
    public async Task DaemonServer_handles_BlueTTS_voices_clone_guards_and_remove_optcache_purge()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        InstallFakeBlueTtsCore(includeInt8: true, includeHebrew: true, includeCloner: false);
        WriteFakeBlueTtsVoice("adam");

        // Plant real-format .optcache entries for BlueTTS INT8 + RenikudPlus + untouched Supertonic.
        string optCacheDir = OptCacheManager.CacheDirectoryFor(Models);
        Directory.CreateDirectory(optCacheDir);
        string blueOpt = OptCacheManager.PathFor(
            Path.Combine(BlueTtsAssets.DirectoryFor(Models), BlueTtsAssets.VectorEstimatorInt8FileName),
            optCacheDir, "vector_estimator.int8", "bluetts-int8");
        string renikudOpt = OptCacheManager.PathFor(
            BlueTtsAssets.RenikudModelPathFor(Models),
            optCacheDir, "model_int8", "bluetts-renikud");
        string supertonicOpt = Path.Combine(optCacheDir, "supertonic__vocoder.optimized-x64-0123456789abcdef.onnx");
        File.WriteAllText(blueOpt, "cached-blue");
        File.WriteAllText(renikudOpt, "cached-renikud");
        File.WriteAllText(supertonicOpt, "cached-supertonic");

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var engines = TestRegistryFactory.Create(
            new DummySynth(44100),
            config.PiperVoices,
            _ => new DummySynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);
        engines.RegisterProvider(new BlueTtsEngineProvider(config.BlueTtsVoices, _ => new DummySynth(44100)));

        using var session = new SpeechSession(engines, new RecordingSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, engines, session, engines: engines);
        server.SetCatalogForTest(new PiperCatalog());
        var blueCat = new BlueTtsCatalog
        {
            SharedDependencies = new Dictionary<string, BlueTtsSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [BlueTtsCatalog.ClonerDependencyId] = new()
                {
                    Id = BlueTtsCatalog.ClonerDependencyId,
                    Name = "BlueTTS Voice Cloner (reference_encoder)",
                    Folder = "bluetts",
                    Licence = new("MIT", "permissive", "https://example.invalid/mit"),
                    Files = [new BlueTtsCatalogFile { Name = "reference_encoder.onnx", Bytes = 1024 }],
                },
            },
        };
        server.SetBlueTtsCatalogForTest(blueCat);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serving = server.RunAsync(cts.Token);

        try
        {
            // 1. `voices` reports installed bluetts:adam and pack flags.
            var voicesResp = server.Invoke(new Request { Verb = RequestVerb.Voices });
            Assert.True(voicesResp.Ok);
            Assert.NotNull(voicesResp.Voices);
            Assert.True(voicesResp.Voices!.BlueTtsHebrewInstalled);
            Assert.False(voicesResp.Voices.BlueTtsClonerInstalled);
            Assert.Contains(voicesResp.Voices.Installed, v => v.Id == "bluetts:adam" && v.SampleRate == 44100);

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
                    string? line = await reader.ReadLineAsync(cts.Token);
                    Assert.NotNull(line);
                    var r = Protocol.TryDecode<Response>(line!);
                    Assert.NotNull(r);
                    if (r!.VoiceProgress is null)
                        return r;
                }
            }

            // 2. `voice clone` refuses without AcceptLicence (when real WAV exists & cloner pack missing), refuses unsafe name, refuses missing WAV.
            string existingWav = Path.Combine(_root, "exists.wav");
            File.WriteAllBytes(existingWav, new byte[64]);
            var noLic = await SendStreamAndReadFinalAsync(new Request
            {
                Verb = RequestVerb.VoiceClone,
                Voice = "my_voice",
                Text = existingWav,
                AcceptLicence = false,
            });
            Assert.False(noLic.Ok);
            Assert.Contains("acceptLicence", noLic.Error ?? "", StringComparison.OrdinalIgnoreCase);

            var badName = await SendStreamAndReadFinalAsync(new Request
            {
                Verb = RequestVerb.VoiceClone,
                Voice = "../evil",
                Text = "/tmp/does_not_exist.wav",
                AcceptLicence = true,
            });
            Assert.False(badName.Ok);

            var missingWav = await SendStreamAndReadFinalAsync(new Request
            {
                Verb = RequestVerb.VoiceClone,
                Voice = "my_voice",
                Text = Path.Combine(_root, "nonexistent.wav"),
                AcceptLicence = true,
            });
            Assert.False(missingWav.Ok);
            Assert.Contains("not found", missingWav.Error ?? "", StringComparison.OrdinalIgnoreCase);

            // 3. `voice remove bluetts:adam` removes last voice, reclaims shared weights, and purges BlueTTS .optcache!
            var rm = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "bluetts:adam" });
            Assert.True(rm.Ok, rm.Error);
            Assert.False(Directory.Exists(BlueTtsAssets.DirectoryFor(Models)));
            Assert.False(File.Exists(blueOpt));
            Assert.False(File.Exists(renikudOpt));
            Assert.True(File.Exists(supertonicOpt));
        }
        finally
        {
            cts.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
    }

    // --------------------------------------------------- Mixed sample rate multi-run utterance (22.05 / 24 / 44.1 kHz)

    [Fact]
    public async Task Mixed_sample_rate_utterance_alternates_22050_Piper_24000_Kokoro_and_44100_BlueTTS()
    {
        string pDir = Path.Combine(Models, "piper", "el_GR-rapunzelina-low");
        Directory.CreateDirectory(pDir);
        File.WriteAllText(Path.Combine(pDir, "el_GR-rapunzelina-low.onnx"), "x");
        File.WriteAllText(Path.Combine(pDir, "el_GR-rapunzelina-low.onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "low" },
              "espeak": { "voice": "el" },
              "language": { "code": "el_GR" },
              "phoneme_type": "espeak",
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        Assert.True(new PiperRateCalibration(
            [new PiperRatePoint(1.5f, 0.67), new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 2.0)],
            "probe", DateTimeOffset.UtcNow).TrySave(Path.Combine(pDir, PiperVoiceStore.CalibrationFileName), out _));

        Directory.CreateDirectory(KokoroAssets.VoicesDirectoryFor(Models));
        File.WriteAllText(Path.Combine(KokoroAssets.DirectoryFor(Models), KokoroAssets.Fp32ModelFileName), "x");
        File.WriteAllBytes(Path.Combine(KokoroAssets.VoicesDirectoryFor(Models), "af_heart.bin"), new byte[64]);

        InstallFakeBlueTtsCore(includeInt8: true, includeHebrew: true);
        WriteFakeBlueTtsVoice("noa");

        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "VoiceId": "kokoro:af_heart",
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "en": "kokoro:af_heart",
                "he": "bluetts:noa",
                "el": "piper:el_GR-rapunzelina-low"
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        var called = new List<(string Tag, int SampleRate, bool CodeSwitch)>();
        var gate = new object();
        void Rec(string tag, int sr, bool cs) { lock (gate) called.Add((tag, sr, cs)); }

        using var engines = TestRegistryFactory.Create(
            new DummySynth(44100),
            config.PiperVoices,
            _ => new TrackingSynth("piper", 22050, Rec),
            () => SpeechStateProbe.Idle,
            _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);
        engines.RegisterProvider(new KokoroEngineProvider(config.KokoroVoices, (_, _) => new TrackingSynth("kokoro", 24000, Rec)));
        engines.RegisterProvider(new BlueTtsEngineProvider(config.BlueTtsVoices, _ => new TrackingSynth("bluetts", 44100, Rec)));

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

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Emitted += ev =>
        {
            if (ev.Kind == SessionEventKind.Finished) done.TrySetResult(true);
            else if (ev.Kind == SessionEventKind.Error) done.TrySetException(new InvalidOperationException(ev.Text ?? ev.ToString()));
        };

        // One utterance alternating Greek (22.05 kHz Piper), English (24 kHz Kokoro), and Hebrew (44.1 kHz BlueTTS with code-switch)!
        var speakResp = server.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Text = "Γεια σας κόσμε. Hello from Kokoro. שלום עולם מהמנוע החדש.",
        });
        Assert.True(speakResp.Ok, speakResp.Error);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(called, c => c.Tag == "piper" && c.SampleRate == 22050);
        Assert.Contains(called, c => c.Tag == "kokoro" && c.SampleRate == 24000);
        Assert.Contains(called, c => c.Tag == "bluetts" && c.SampleRate == 44100 && c.CodeSwitch);
        Assert.True(sink.WrittenFrames > 0);
    }

    // --------------------------------------------------- Audit regressions (H1, H2, H4, M2, M6, M8)

    [Fact]
    public async Task H1_BlueTtsVoiceCloner_and_DaemonServer_reject_FIFO_device_and_NaN_float_WAVs_without_blocking()
    {
        // 1. Real Linux FIFO (named pipe) with NO writer must reject immediately, NEVER blocking open(2)!
        string fifoPath = Path.Combine(_root, "evil_fifo.wav");
        using (var proc = System.Diagnostics.Process.Start("mkfifo", fifoPath)!)
            await proc.WaitForExitAsync();
        Assert.True(File.Exists(fifoPath));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<InvalidDataException>(() => BlueTtsVoiceCloner.ValidateReferenceFile(fifoPath));
        Assert.Throws<InvalidDataException>(() => BlueTtsVoiceCloner.ReadWavMonoFloat32(fifoPath));
        Assert.Throws<InvalidDataException>(() => BlueTtsVoiceCloner.ValidateReferenceFile("/dev/zero"));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"FIFO/device check blocked for {sw.ElapsedMilliseconds} ms");

        // 2. IEEE float32 WAV containing NaN rejected cleanly; 8-bit 0-frame PCM rejected before allocation (L-R4).
        string nanWav = Path.Combine(_root, "nan.wav");
        WriteWav(nanWav, sampleRate: 44100, channels: 1, bits: 32, format: 3, writer =>
        {
            writer.Write(0.1f);
            writer.Write(float.NaN);
            writer.Write(0.2f);
        });
        Assert.Throws<InvalidDataException>(() => BlueTtsVoiceCloner.ReadWavMonoFloat32(nanWav));

        string eightBitEmpty = Path.Combine(_root, "pcm8_empty.wav");
        WriteWav(eightBitEmpty, sampleRate: 16000, channels: 1, bits: 8, format: 1, _ => { });
        Assert.Throws<InvalidDataException>(() => BlueTtsVoiceCloner.ReadWavMonoFloat32(eightBitEmpty));
    }

    [Fact]
    public void H2_BlueTtsVoiceCloner_ResampleTraining_handles_coprime_44101_without_overflow_or_OOM()
    {
        // Coprime rate 44101 -> 44100 previously tried to allocate 7.8 GB (or overflowed int).
        var dc = new float[400];
        Array.Fill(dc, 0.5f);
        float[] resampled = BlueTtsVoiceCloner.ResampleTraining(dc, 44101, 44100);
        Assert.Equal((int)Math.Ceiling(44100.0 * dc.Length / 44101.0), resampled.Length);
        Assert.InRange(resampled[resampled.Length / 2], 0.499f, 0.501f);

        // Out-of-range sample rate in WAV header rejected cleanly before resampling.
        string badSrWav = Path.Combine(_root, "badsr.wav");
        WriteWav(badSrWav, sampleRate: 500000, channels: 1, bits: 16, format: 1, writer =>
        {
            for (int i = 0; i < 64; i++) writer.Write((short)0);
        });
        Assert.Throws<InvalidDataException>(() => BlueTtsVoiceCloner.ReadWavMonoFloat32(badSrWav));
    }

    [Fact]
    public void H4_BlueTtsSynthesizer_rejects_invalid_tts_json_dims_and_overflowing_style_dims()
    {
        InstallFakeBlueTtsCore(includeInt8: true);
        string dir = BlueTtsAssets.DirectoryFor(Models);

        // 1. Invalid tts.json with sample_rate = 0 throws InvalidDataException cleanly (no DivideByZero).
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.TtsConfigFileName), """{"ae":{"sample_rate":0,"base_chunk_size":512}}""");
        Assert.Throws<InvalidDataException>(() =>
            new BlueTtsSynthesizer(dir, BlueTtsAssets.VoicesDirectoryFor(Models), new DummyNonHebrewPhonemizer()));

        // 2. Restore valid tts.json + vocab.json, plant voice JSON with overflowing style dims -> InvalidDataException!
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.TtsConfigFileName), """{"ae":{"sample_rate":44100,"base_chunk_size":512},"ttl":{"chunk_compress_factor":6,"latent_dim":24}}""");
        File.WriteAllText(Path.Combine(dir, BlueTtsAssets.VocabFileName), """{"pad_id":0,"lang_tag":{"open":"<","close":">","slash":"/"},"char_to_id":{"a":1}}""");
        File.WriteAllText(Path.Combine(BlueTtsAssets.VoicesDirectoryFor(Models), "bomb.json"),
            """{"style_ttl":{"dims":[1000000,1000000],"data":[]},"style_dp":{"dims":[1,1,1],"data":[[[0]]]}}""");

        using var synth = new BlueTtsSynthesizer(dir, BlueTtsAssets.VoicesDirectoryFor(Models), new DummyNonHebrewPhonemizer());
        Assert.Throws<InvalidDataException>(() =>
            synth.Synthesize("hello", new BlueTtsOptions("bomb", "en")));
    }

    [Fact]
    public void M2_HostConfig_ChooseUnmappedVoice_routes_Hebrew_away_from_EN_only_BlueTTS_to_Piper_Hebrew()
    {
        // BlueTTS installed WITHOUT Hebrew pack + Piper Phonikud Hebrew installed.
        InstallFakeBlueTtsCore(includeInt8: true, includeHebrew: false);
        WriteFakeBlueTtsVoice("adam");

        string pDir = Path.Combine(Models, "piper", "he_IL-shaul-phonikud");
        Directory.CreateDirectory(pDir);
        File.WriteAllText(Path.Combine(pDir, "he_IL-shaul-phonikud.onnx"), "x");
        File.WriteAllText(Path.Combine(pDir, "he_IL-shaul-phonikud.onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "phonikud" },
              "language": { "code": "he_IL" },
              "phoneme_type": "phonikud",
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        // M-R1: Must route Hebrew away from EN-only BlueTTS even when Settings.Language is "" OR "he"!
        foreach (string langSetting in new[] { "", "he" })
        {
            File.WriteAllText(Path.Combine(Data, "settings.json"), $$"""
                {
                  "VoiceId": "bluetts:adam",
                  "Language": "{{langSetting}}",
                  "AutoDetectLanguage": true
                }
                """);

            var config = new HostConfig(Data, Models);
            config.Reload(force: true);
            var runs = config.ResolveScriptRuns("שלום עולם.", explicitVoice: null, explicitLanguage: null, rateScale: 1.0, out _);
            Assert.Contains(runs, r => r.Voice == "piper:he_IL-shaul-phonikud");
            Assert.DoesNotContain(runs, r => r.Voice == "bluetts:adam");
        }
    }

    [Fact]
    public void M6_EngineRegistry_InvalidateStores_refreshes_UsesExternalResource_on_warm_BlueTTS_slot()
    {
        InstallFakeBlueTtsCore(includeInt8: true, includeHebrew: false);
        WriteFakeBlueTtsVoice("adam");

        var fakeRenikud = new FakeHebrewPhonemizer();
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        long nowMs = 1_000_000;
        using var engines = TestRegistryFactory.Create(
            new DummySynth(44100),
            config.PiperVoices,
            _ => new DummySynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            nowMs: () => nowMs,
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);
        engines.RegisterProvider(new BlueTtsEngineProvider(config.BlueTtsVoices, _ => new DummySynth(44100), fakeRenikud));

        // 1. Warm bluetts:int8 BEFORE Hebrew pack exists (UsesExternalResource == false).
        using (var lease1 = engines.PinVoice("bluetts:adam"))
        {
            Assert.NotNull(lease1);
            Assert.Equal(44100, lease1!.SampleRate);
        }

        // 2. Install Hebrew pack on disk and load RenikudPlus while slot is still warm.
        Directory.CreateDirectory(Path.GetDirectoryName(BlueTtsAssets.RenikudModelPathFor(Models))!);
        File.WriteAllText(BlueTtsAssets.RenikudModelPathFor(Models), "fake-renikud");
        fakeRenikud.Loaded = true;
        engines.InvalidateStores();

        // 3. While a new lease is active on the warm slot (even far past idle timeout), sweep MUST NOT unload RenikudPlus!
        using (var lease2 = engines.PinVoice("bluetts:adam"))
        {
            Assert.NotNull(lease2);
            nowMs += 30 * 60 * 1000; // advance 30 minutes past idle threshold
            engines.SweepIdleNow();
            Assert.True(fakeRenikud.IsLoaded, "RenikudPlus must stay protected while warm BlueTTS slot holds an active lease after InvalidateStores()");
        }
    }

    [Fact]
    public async Task M8_DaemonServer_VoiceClone_refuses_built_in_catalog_voice_name_and_pack_aliases()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        InstallFakeBlueTtsCore(includeInt8: true, includeCloner: true);
        WriteFakeBlueTtsVoice("adam");

        string wav = Path.Combine(_root, "valid.wav");
        WriteWav(wav, sampleRate: 44100, channels: 1, bits: 16, format: 1, w =>
        {
            for (int i = 0; i < 44100; i++) w.Write((short)0);
        });

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        using var engines = TestRegistryFactory.Create(
            new DummySynth(44100), config.PiperVoices, _ => new DummySynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        engines.RegisterProvider(new BlueTtsEngineProvider(config.BlueTtsVoices, _ => new DummySynth(44100)));
        using var session = new SpeechSession(engines, new RecordingSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, engines, session, engines: engines);
        server.SetCatalogForTest(new PiperCatalog());
        server.SetBlueTtsCatalogForTest(new BlueTtsCatalog
        {
            Voices = [new BlueTtsCatalogVoice { Id = "adam", Name = "Adam" }],
        });

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serving = server.RunAsync(cts.Token);
        try
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
            await using var stream = new NetworkStream(sock, ownsSocket: false);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            using var reader = new StreamReader(stream);

            async Task<Response> SendAsync(Request req)
            {
                await writer.WriteLineAsync(Protocol.Encode(req));
                string? line = await reader.ReadLineAsync(cts.Token);
                return Protocol.TryDecode<Response>(line!)!;
            }

            // Built-in catalog voice "adam" must NOT be overwritten by voice clone!
            var overwrite = await SendAsync(new Request { Verb = RequestVerb.VoiceClone, Voice = "adam", Text = wav, AcceptLicence = true });
            Assert.False(overwrite.Ok);
            Assert.Contains("built-in", overwrite.Error ?? "", StringComparison.OrdinalIgnoreCase);

            // Pack alias "bluetts-hebrew" must be rejected!
            var alias = await SendAsync(new Request { Verb = RequestVerb.VoiceClone, Voice = "bluetts-hebrew", Text = wav, AcceptLicence = true });
            Assert.False(alias.Ok);
        }
        finally
        {
            cts.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
    }

    private sealed class DummyNonHebrewPhonemizer : IBlueTtsNonHebrewPhonemizer
    {
        public string Phonemize(string text, string lang) => text;
        public void Dispose() { }
    }

    // --------------------------------------------------- helpers

    private static void WriteWav(string path, int sampleRate, short channels, short bits, short format, Action<BinaryWriter> writeSamples)
    {
        using var dataMs = new MemoryStream();
        using (var sw = new BinaryWriter(dataMs, Encoding.ASCII, leaveOpen: true))
            writeSamples(sw);
        byte[] data = dataMs.ToArray();

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write("RIFF"u8);
        bw.Write(36 + data.Length);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write(format);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bits / 8));
        bw.Write((short)(channels * (bits / 8)));
        bw.Write(bits);
        bw.Write("data"u8);
        bw.Write(data.Length);
        bw.Write(data);
    }

    [Fact]
    public void BlueTtsSynthesizer_JoinRenderedChunks_preserves_single_chunk_and_trims_only_inner_seam_silence()
    {
        const int sr = 44100;
        const int ms10 = sr / 100; // 441 samples

        // Single chunk returns the exact same buffer reference untouched.
        var single = new float[100 * ms10];
        Assert.Same(single, BlueTtsSynthesizer.JoinRenderedChunks([single], sr, joinSilenceSec: 0.3f));

        // Two chunks with generous outer + inner silence (500 ms lead, 200 ms tone, 500 ms trail each).
        float[] MakeChunk()
        {
            var buf = new float[120 * ms10];
            for (int i = 50 * ms10; i < 70 * ms10; i++)
                buf[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / sr);
            return buf;
        }

        float[] a = MakeChunk();
        float[] b = MakeChunk();
        float[] joined = BlueTtsSynthesizer.JoinRenderedChunks([a, b], sr, joinSilenceSec: 0.1f);

        // Expected length:
        //   chunk A: 500 ms outer lead (untouched) + 200 ms speech + 100 ms inner trail = 800 ms
        //   join gap: 100 ms
        //   chunk B: 100 ms inner lead + 200 ms speech + 500 ms outer trail (untouched) = 800 ms
        //   Total: 1700 ms (vs 2500 ms without inner trimming — saves 800 ms of redundant dead air!).
        int expected = 170 * ms10;
        Assert.InRange(joined.Length, expected - 2 * ms10, expected + 2 * ms10);

        // Verify outer leading 500 ms and outer trailing 500 ms stayed intact.
        Assert.Equal(0f, joined[0]);
        Assert.Equal(0f, joined[^1]);
        // Speech tone of chunk A starts at ~500 ms.
        float toneEnergyA = 0f;
        for (int i = 55 * ms10; i < 65 * ms10; i++) toneEnergyA += MathF.Abs(joined[i]);
        Assert.True(toneEnergyA > 100f);
    }

    [Fact]
    public void BlueTtsSynthesizer_DeclickSilPadTail_suppresses_wall_burst_and_preserves_clean_sibilants()
    {
        const int sr = 44100;
        const int f10 = sr / 100; // 441 samples

        // Case 1: Clean speech + low-freq DC wander valley + 20 ms high-freq scratch burst right at SIL_PAD wall.
        var burstWav = new float[100 * f10]; // 1.0 s total; 600 ms active + 400 ms SIL_PAD
        int endNZ = 60 * f10 - 1;
        // Normal voiced speech (0..540 ms)
        for (int i = 0; i < 54 * f10; i++)
            burstWav[i] = 0.25f * MathF.Sin(2f * MathF.PI * 220f * i / sr);
        // Low-derivative DC wander valley (540..580 ms, mimics tok_150 seed=16)
        for (int i = 54 * f10; i < 58 * f10; i++)
            burstWav[i] = 0.04f;
        // 20 ms high-frequency scratch impulse right before exact-zero SIL_PAD (580..600 ms)
        for (int i = 58 * f10; i <= endNZ; i++)
            burstWav[i] = ((i % 3) == 0 ? 0.4f : -0.35f);

        bool suppressed = BlueTtsSynthesizer.DeclickSilPadTail(burstWav, sr);
        Assert.True(suppressed);
        // Entire burst region (580..600 ms) must now be zero, and the preceding sample cleanly tapered.
        for (int i = 58 * f10; i <= endNZ; i++)
            Assert.Equal(0f, burstWav[i]);
        Assert.True(MathF.Abs(burstWav[58 * f10 - 1]) < 0.005f);
        // Earlier speech (300 ms) untouched.
        Assert.True(MathF.Abs(burstWav[30 * f10 + 10]) > 0.05f);

        // Case 2: Clean continuous trailing sibilant ('s'/'sh') decaying into SIL_PAD must NOT trigger suppression.
        var sibilantWav = new float[100 * f10];
        for (int i = 0; i < 52 * f10; i++)
            sibilantWav[i] = 0.2f * MathF.Sin(2f * MathF.PI * 220f * i / sr);
        // 120 ms continuous sibilant (440..560 ms) followed by 40 ms clean decay (560..600 ms)
        for (int i = 44 * f10; i < 56 * f10; i++)
            sibilantWav[i] = ((i % 3) == 0 ? 0.25f : -0.25f);
        for (int i = 56 * f10; i <= endNZ; i++)
            sibilantWav[i] = 0.02f * (1f - (float)(i - 56 * f10) / (4 * f10));

        bool falseTrigger = BlueTtsSynthesizer.DeclickSilPadTail(sibilantWav, sr);
        Assert.False(falseTrigger);
        // Clean boundary step tapered cleanly to 0 at endNZ.
        Assert.True(MathF.Abs(sibilantWav[endNZ]) < 1e-4f);
    }

    [Fact]
    public void BlueTtsSynthesizer_NormalizePauseColonsForInference_replaces_ascii_colon_and_keeps_ipa_length_mark()
    {
        string ipa = "maɪ ɹˌɛkəməndˈeɪʃən: jˈɛs, ˈɔːlwˌeɪz, bᵻkˈɔːz.";
        string norm = BlueTtsSynthesizer.NormalizePauseColonsForInference(ipa);
        Assert.DoesNotContain(":", norm);
        Assert.Contains("ɹˌɛkəməndˈeɪʃən, jˈɛs,", norm);
        // IPA long-vowel U+02D0 ('ː') MUST stay untouched!
        Assert.Contains("ˈɔːlwˌeɪz", norm);
        Assert.Contains("bᵻkˈɔːz", norm);
    }

    [Fact]
    public void BlueTtsSynthesizer_LimitPeakInPlace_handles_negative_peaks_symmetrically()
    {
        // TensorPrimitives.MaxMagnitude returns signed -1.9f here; negative peaks must
        // be attenuated symmetrically rather than silently skipped.
        float[] wav = [0.38f, -1.90f, 0.76f, -0.57f];
        BlueTtsSynthesizer.LimitPeakInPlace(wav, 0.95f);
        Assert.Equal(0.19f, wav[0], 4);
        Assert.Equal(-0.95f, wav[1], 4);
        Assert.Equal(0.38f, wav[2], 4);
        Assert.Equal(-0.285f, wav[3], 4);
    }

    [Fact]
    public void BlueTtsSynthesizer_SoftLimitPeakInPlace_keeps_chunk_loudness_steady_despite_transient_spikes()
    {
        // Normal speech body (|x| <= 0.35) plus brief positive/negative vocoder spikes and non-finite values.
        float[] wav = [0.30f, -0.35f, 2.0f, -2.2f, 0.75f, float.NaN, float.PositiveInfinity, -0.50f];
        BlueTtsSynthesizer.SoftLimitPeakInPlace(wav, 0.95f);

        // Samples below the knee (0.84 * 0.95 = 0.798) stay bit-exact — zero whole-chunk attenuation!
        Assert.Equal(0.30f, wav[0]);
        Assert.Equal(-0.35f, wav[1]);
        Assert.Equal(0.75f, wav[4]);
        Assert.Equal(-0.50f, wav[7]);

        // Brief spikes are smoothly bounded within [-0.95, +0.95] with sign preserved.
        Assert.InRange(wav[2], 0.90f, 0.95f);
        Assert.InRange(wav[3], -0.95f, -0.90f);

        // Non-finite samples are safely zeroed.
        Assert.Equal(0f, wav[5]);
        Assert.Equal(0f, wav[6]);
    }

    private sealed class FakeHebrewPhonemizer : IBlueTtsHebrewPhonemizer
    {
        public bool Loaded { get; set; }
        public bool IsLoaded => Loaded;
        public int ResidentRamMb => Loaded ? BlueTtsAssets.RenikudEstimatedRamMb : 0;
        public string Phonemize(string text, CancellationToken cancellationToken = default) { Loaded = true; return "ʃalˈom"; }
        public bool TryUnloadWhenIdle(Func<bool>? canUnload = null)
        {
            if (!Loaded) return false;
            if (canUnload is not null && !canUnload()) return false;
            Loaded = false;
            return true;
        }
        public void Dispose() => Loaded = false;
    }

    private sealed class DummySynth(int sampleRate) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[sampleRate / 10];
        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default) =>
            new(new short[sampleRate / 10], sampleRate, null);
        public void Dispose() { }
    }

    private sealed class TrackingSynth(string tag, int sampleRate, Action<string, int, bool> onCall) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            SynthesizeDetailed(text, options, ct).Pcm;
        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            bool cs = options is BlueTtsOptions b && b.AllowInlineCodeSwitch;
            onCall(tag, sampleRate, cs);
            return new SynthesisResult(new short[sampleRate / 10], sampleRate, null);
        }
        public void Dispose() { }
    }

    private sealed class RecordingSink(int sampleRate) : IAudioSink
    {
        private long _written;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Interlocked.Read(ref _written);
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) => Interlocked.Add(ref _written, pcm.Length);
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task DaemonServer_VoiceClone_uses_auxiliaryCpuThreads_instead_of_Supertonic_Execution_Threads()
    {
        InstallFakeBlueTtsCore(includeInt8: true, includeCloner: true);
        var cfg = new HostConfig(Data, Models);
        cfg.Reload(force: true);

        // Create a valid 1.5s 16kHz mono PCM WAV file.
        string wavPath = Path.Combine(_root, "ref.wav");
        using (var fs = File.Create(wavPath))
        {
            RenderWav.WriteHeader(fs, 16000, 1);
            fs.Write(new byte[16000 * 2 * 3 / 2]);
        }

        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);

        // Supertonic switcher intentionally reports Threads == 2 while auxiliaryCpuThreads returns 4.
        var supertonicDecision = new ExecutionDecision(2, ExecutionProviders.Cpu, "test", FromProfile: false);
        using var switcher = new ResilientSynthesizer(
            "supertonic",
            supertonicDecision,
            interOpThreads: 1,
            (_, _, _) => new DummySynth(44100),
            cpuFallbackDecision: () => supertonicDecision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: new DummySynth(44100));
        using var session = new SpeechSession(switcher, new RecordingSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"),
            cfg,
            switcher,
            session,
            auxiliaryCpuThreads: () => 4);

        int capturedThreads = -1;
        server.VoiceCloneRunner = (modelsRoot, wav, bare, provider, intraOpThreads, _) =>
        {
            capturedThreads = intraOpThreads;
            string outPath = BlueTtsAssets.VoicePathFor(modelsRoot, bare);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, "{}");
            return new BlueTtsVoiceCloner.CloneResult(bare, outPath, 1.5, 16000);
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        server.Bind();
        var run = server.RunAsync(cts.Token);
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.VoiceClone,
                Voice = "cloned_aux_test",
                Text = wavPath,
                AcceptLicence = true,
            }));

            Response? final = null;
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                var r = Protocol.TryDecode<Response>(line);
                if (r?.VoiceProgress is not null) continue;
                final = r;
                break;
            }

            Assert.NotNull(final);
            Assert.True(final!.Ok, final.Error);
            Assert.Equal(4, capturedThreads);
        }
        finally
        {
            cts.Cancel();
            try { await run; } catch { }
        }
    }

    // --------------------------------------------------- polyg2p SafeHandle concurrency, fuzz & dispose-race (moved from Core.Tests)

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
}
