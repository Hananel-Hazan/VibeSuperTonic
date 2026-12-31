using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon.Interop;
using VibeSuperTonic.Onnx.Ort;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class Batch1DaemonFixesTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-b1-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-b1-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public Batch1DaemonFixesTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class CountingSink(int sampleRate, Action<int>? onOpen = null) : IAudioSink
    {
        private long _written;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Volatile.Read(ref _written);
        public long LatencyUsec => 0;
        public int AliveChecks { get; private set; }
        public bool IsAlive { get { AliveChecks++; return true; } }
        public void Write(ReadOnlySpan<short> pcm) => Interlocked.Add(ref _written, pcm.Length);
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() => onOpen?.Invoke(-1);
        public void Dispose() { }
    }

    private sealed class BlockingSynth : ISynthesizer
    {
        public ManualResetEventSlim Entered { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);
        public string? LastVoiceId { get; private set; }
        public string? LastLanguage { get; private set; }
        public int SampleRate => 44100;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            if (options is SupertonicOptions st)
            {
                LastVoiceId = st.VoiceId;
                LastLanguage = st.Language;
            }
            Entered.Set();
            if (!Release.IsSet)
                WaitHandle.WaitAny([Release.WaitHandle, ct.WaitHandle], TimeSpan.FromSeconds(5));
            ct.ThrowIfCancellationRequested();
            return new short[882];
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    // --------------------------------------------------- #159 StartSpeaking, Retune->TryOpen, engineNote, RenderAsync

    [Fact]
    public async Task StartSpeaking_while_busy_checks_idle_before_probing_audio_sink()
    {
        var opens = new List<int>();
        CountingSink? activeSink = null;
        using var sink = new LazyAudioSink(44100, rate =>
        {
            opens.Add(rate);
            return activeSink = new CountingSink(rate);
        });
        var synth = new BlockingSynth();
        var config = new HostConfig(Data, Models);
        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(), config, synth, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink);

        var first = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "First sentence." });
        Assert.True(first.Ok);
        Assert.True(synth.Entered.Wait(TimeSpan.FromSeconds(5)));

        int checksBeforeSecond = activeSink!.AliveChecks;
        var second = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Second while busy." });
        Assert.False(second.Ok);
        Assert.Contains("busy", second.Error);
        Assert.Equal(checksBeforeSecond, activeSink.AliveChecks);

        synth.Release.Set();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Switching_to_Piper_voice_retunes_before_TryOpen_without_opening_44100_first()
    {
        string piperId = "en_US-test-medium";
        WriteInstalledPiperVoice(piperId, 22050);

        var openedRates = new List<int>();
        using var sink = new LazyAudioSink(44100, rate =>
        {
            lock (openedRates) openedRates.Add(rate);
            return new CountingSink(rate);
        });
        var supertonic = new BlockingSynth();
        supertonic.Release.Set();
        var config = new HostConfig(Data, Models);
        using var engines = TestRegistryFactory.Create(
            supertonic,
            config.PiperVoices,
            _ => new FixedRateSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { });
        using var session = new SpeechSession(engines, sink, new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(), config, engines, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink,
            engines: engines);

        var resp = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Hello Piper.", Voice = piperId });
        Assert.True(resp.Ok);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        lock (openedRates)
        {
            Assert.Equal([22050], openedRates);
        }
    }

    [Fact]
    public async Task Seek_and_StepRate_propagate_uncalibrated_Piper_engine_notice()
    {
        string piperId = "en_US-uncal-medium";
        WriteInstalledPiperVoice(piperId, 22050);
        File.WriteAllText(Path.Combine(Data, "settings.json"),
            """{"VoiceId":"piper:en_US-uncal-medium","DspRate":1.4}""");

        using var sink = new LazyAudioSink(44100, rate => new CountingSink(rate));
        var supertonic = new BlockingSynth();
        supertonic.Release.Set();
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        using var engines = TestRegistryFactory.Create(
            supertonic,
            config.PiperVoices,
            _ => new FixedRateSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { });
        using var session = new SpeechSession(engines, sink, config.SessionOptions);
        using var server = new DaemonServer(new DaemonOptions(), config, engines, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink,
            engines: engines);

        var seekResp = server.Invoke(new Request { Verb = RequestVerb.Seek, Offset = 0, Text = "Hello world. Second sentence." });
        Assert.True(seekResp.Ok);
        Assert.NotNull(seekResp.Notice);
        Assert.Contains("has not been measured yet", seekResp.Notice);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RenderAsync_falls_back_to_daemon_VoiceOverride_and_LanguageOverride()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);

        var supertonic = new BlockingSynth();
        supertonic.Release.Set();
        var config = new HostConfig(Data, Models);
        using var engines = TestRegistryFactory.Create(
            supertonic,
            config.PiperVoices,
            _ => new FixedRateSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { });
        using var sink = new LazyAudioSink(44100, rate => new CountingSink(rate));
        using var session = new SpeechSession(engines, sink, config.SessionOptions);
        using var server = new DaemonServer(
            new DaemonOptions(VoiceOverride: "F4", LanguageOverride: "fr"),
            config, engines, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink,
            engines: engines);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = server.RunAsync(cts.Token);
        await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);

        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Render, Text = "Bonjour." }));
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                var r = Protocol.TryDecode<Response>(line);
                if (r?.Audio?.Final == true || r?.Ok == false) break;
            }
        }

        Assert.Equal("F4", supertonic.LastVoiceId);
        Assert.Equal("fr", supertonic.LastLanguage);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    // --------------------------------------------------- #160 HostConfig race & VoiceRemove calibration cancel

    [Fact]
    public async Task Concurrent_HostConfig_Reload_and_SettingsFor_never_drops_scoped_override()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "TotalStep": 6,
              "PerVoice": {
                "F2": { "TotalStep": 12 }
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        Assert.Equal(12, config.SettingsFor("supertonic:F2").TotalStep);

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var reloader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                config.Reload(force: true);
        });

        var sawWrongStep = new List<int>();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                int step = config.SettingsFor("supertonic:F2").TotalStep;
                if (step != 12)
                {
                    lock (sawWrongStep) sawWrongStep.Add(step);
                    break;
                }
            }
        })).ToArray();

        await Task.WhenAll([reloader, .. readers]);
        Assert.Empty(sawWrongStep);
    }

    [Fact]
    public async Task VoiceRemove_cancels_background_calibration_and_does_not_recreate_voice_directory()
    {
        const string voiceId = "xx_XX-calremove-low";
        string voiceDir = Path.Combine(Models, "piper", voiceId);
        Directory.CreateDirectory(voiceDir);
        string modelPath = Path.Combine(voiceDir, voiceId + ".onnx");
        File.WriteAllBytes(modelPath, [1, 2, 3, 4]);
        File.WriteAllText(modelPath + ".json", """
            {
              "audio": { "sample_rate": 16000, "quality": "low" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2], "a": [3] },
              "num_speakers": 1
            }
            """);

        using var calEntered = new ManualResetEventSlim(false);
        using var calRelease = new ManualResetEventSlim(false);

        var calLogs = new List<string>();
        var config = new HostConfig(Data, Models);
        var supertonic = new BlockingSynth();
        supertonic.Release.Set();
        var (engines, piper) = TestRegistryFactory.CreateWithPiper(
            supertonic,
            config.PiperVoices,
            _ => new VaryingPiperSynth(calEntered, calRelease),
            () => SpeechStateProbe.Idle,
            msg => { lock (calLogs) calLogs.Add(msg); });
        using var _ = engines;
        using var sink = new LazyAudioSink(44100, r => new CountingSink(r));
        using var session = new SpeechSession(engines, sink, config.SessionOptions);
        using var server = new DaemonServer(new DaemonOptions(), config, engines, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink,
            engines: engines);

        Assert.True(piper.Calibration.StartCalibration(voiceId));
        Assert.True(calEntered.Wait(TimeSpan.FromSeconds(5)));

        var remove = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = voiceId, Force = true });
        Assert.True(remove.Ok);
        Assert.False(Directory.Exists(voiceDir));

        calRelease.Set();
        await WaitUntilAsync(() => { lock (calLogs) return calLogs.Any(l => l.Contains("cancelled")); }, TimeSpan.FromSeconds(2));
        await Task.Delay(100);

        Assert.False(Directory.Exists(voiceDir));
    }

    // --------------------------------------------------- #137 InstallWatch, WaylandNative EINTR

    [Theory]
    [InlineData("\"/opt/My Apps/VibeSuperTonic/vst-ctl\" read", "/opt/My Apps/VibeSuperTonic/vst-ctl")]
    [InlineData("'/home/user/Vibe SuperTonic/vst-ctl' toggle", "/home/user/Vibe SuperTonic/vst-ctl")]
    [InlineData("/opt/vst/vst-ctl read", "/opt/vst/vst-ctl")]
    public void InstallWatch_ExtractExecProgram_handles_quoted_paths_with_spaces(string execLine, string expected)
    {
        Assert.Equal(expected, InstallWatch.ExtractExecProgram(execLine));
    }

    [Fact]
    public void WaylandNative_PollWithRetry_retries_on_EINTR()
    {
        int calls = 0;
        int ready = WaylandNative.PollWithRetry(_ =>
        {
            calls++;
            return calls < 3 ? (-1, 4 /* EINTR */) : (1, 0);
        }, allowedMs: 500);

        Assert.Equal(1, ready);
        Assert.Equal(3, calls);
    }

    // --------------------------------------------------- #59 IPC request line cap & #42 Notice log & #44/#110 subscriber focus

    [Fact]
    public async Task Oversized_IPC_request_line_is_refused_without_breaking_next_request()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);

        var synth = new BlockingSynth();
        synth.Release.Set();
        var config = new HostConfig(Data, Models);
        using var sink = new LazyAudioSink(44100, r => new CountingSink(r));
        using var session = new SpeechSession(synth, sink, config.SessionOptions);
        using var server = new DaemonServer(new DaemonOptions(), config, synth, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink)
        {
            MaxRequestChars = 2048,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = server.RunAsync(cts.Token);
        await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);

        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            string huge = "{\"verb\":\"speak\",\"text\":\"" + new string('x', 8192) + "\"}";
            await writer.WriteLineAsync(huge);
            var rejected = Protocol.TryDecode<Response>((await reader.ReadLineAsync(cts.Token))!);
            Assert.NotNull(rejected);
            Assert.False(rejected!.Ok);
            Assert.Contains("too large", rejected.Error ?? "", StringComparison.OrdinalIgnoreCase);

            await writer.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Status }));
            var ok = Protocol.TryDecode<Response>((await reader.ReadLineAsync(cts.Token))!);
            Assert.NotNull(ok);
            Assert.True(ok!.Ok);
        }

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task Session_Notice_event_is_written_to_DaemonLog()
    {
        DaemonLog.Initialize(Data);
        string logPath = Path.Combine(Data, "logs", "daemon.log");

        var synth = new BlockingSynth();
        synth.Release.Set();
        var config = new HostConfig(Data, Models);
        using var sink = new LazyAudioSink(44100, r => new CountingSink(r));
        using var session = new SpeechSession(synth, sink, config.SessionOptions);
        using var server = new DaemonServer(new DaemonOptions(), config, synth, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink);

        // Zero-width space sanitizes to nothing, emitting SessionEventKind.Notice (#42).
        var resp = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "\u200B\u200C" });
        Assert.True(resp.Ok);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        DaemonLog.Flush();

        string logText = File.ReadAllText(logPath);
        Assert.Contains("no speakable characters", logText);
    }

    [Fact]
    public async Task Ui_subscriber_focus_updates_DaemonServer_UiFocused_and_clears_on_disconnect()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);

        var synth = new BlockingSynth();
        synth.Release.Set();
        var config = new HostConfig(Data, Models);
        using var sink = new LazyAudioSink(44100, r => new CountingSink(r));
        using var session = new SpeechSession(synth, sink, config.SessionOptions);
        using var server = new DaemonServer(new DaemonOptions(), config, synth, session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)), sink);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = server.RunAsync(cts.Token);
        await WaitForSocketAsync(Protocol.SocketPath(), cts.Token);

        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(Protocol.SocketPath()), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Subscribe,
                ClientKind = Request.ClientKindUi,
                ClientPid = Environment.ProcessId,
                UiFocused = true,
            }));
            _ = await reader.ReadLineAsync(cts.Token);

            Assert.True(server.UiFocused);

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Subscribe,
                UiFocused = false,
            }));
            await WaitUntilAsync(() => !server.UiFocused, TimeSpan.FromSeconds(2));
            Assert.False(server.UiFocused);

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Subscribe,
                UiFocused = true,
            }));
            await WaitUntilAsync(() => server.UiFocused, TimeSpan.FromSeconds(2));
            Assert.True(server.UiFocused);
        }

        await WaitUntilAsync(() => !server.UiFocused, TimeSpan.FromSeconds(2));
        Assert.False(server.UiFocused);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    // --------------------------------------------------- helpers

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate()) return;
            await Task.Delay(15);
        }
    }

    private static async Task WaitForSocketAsync(string path, CancellationToken ct)
    {
        while (!File.Exists(path))
            await Task.Delay(15, ct);
    }

    private void WriteInstalledPiperVoice(string id, int sampleRate)
    {
        string dir = Path.Combine(Models, "piper", id);
        Directory.CreateDirectory(dir);
        string onnx = Path.Combine(dir, id + ".onnx");
        File.WriteAllBytes(onnx, [1, 2, 3, 4]);
        File.WriteAllText(onnx + ".json", $$"""
            {
              "audio": { "sample_rate": {{sampleRate}}, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
    }

    private sealed class FixedRateSynth(int sampleRate) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[SampleRate / 20];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class VaryingPiperSynth(ManualResetEventSlim entered, ManualResetEventSlim release) : ISynthesizer
    {
        private int _calls;
        public int SampleRate => 16000;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 2)
            {
                entered.Set();
                // Deliberately ignore ct inside this wait so even an uncancelled synthesis
                // completing AFTER VoiceRemove hits MaySaveCalibration and cannot recreate the dir!
                release.Wait(TimeSpan.FromSeconds(5));
            }
            var piper = options.Require<PiperOptions>("Piper");
            int len = Math.Max(160, (int)Math.Round(16000 * Math.Max(0.25f, piper.LengthScale)));
            return new short[len];
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
