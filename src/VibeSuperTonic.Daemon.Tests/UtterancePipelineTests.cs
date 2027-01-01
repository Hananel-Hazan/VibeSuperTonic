using System.Collections.Concurrent;
using System.Net.Sockets;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class UtterancePipelineTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-up-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-up-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public UtterancePipelineTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void WriteSettings(string json, int bumpSeconds = 0)
    {
        string path = Path.Combine(Data, "settings.json");
        File.WriteAllText(path, json);
        if (bumpSeconds > 0)
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(bumpSeconds));
    }

    private HostConfig LoadedConfig()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        return config;
    }

    private void InstallPiperVoice(string id, int sampleRate = 22050)
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".onnx"), "not a graph");
        File.WriteAllText(Path.Combine(dir, id + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": {{sampleRate}}, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
    }

    private sealed class BlockingWriteSink : IAudioSink
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _release = new();
        public volatile bool Alive = true;
        public int SampleRate => 24000;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public bool IsAlive => Alive;

        public void WaitEntered() =>
            Assert.True(_entered.Wait(TimeSpan.FromSeconds(5)), "Write did not enter sink in time");

        public void Write(ReadOnlySpan<short> pcm)
        {
            Alive = false;
            _entered.Set();
            _release.Wait(TimeSpan.FromSeconds(10));
        }

        public void Flush() { }
        public void RequestFlush() => _release.Set();
        public void Drain() { }
        public void Dispose() => _release.Set();
    }

    private sealed class NoDevice : IAudioSink
    {
        public int SampleRate => 24000;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class ImmediateSamplesSynth(int sampleRate = 24000) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            new short[2400];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class BlockingSynth : ISynthesizer
    {
        public int SampleRate => 24000;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            ct.ThrowIfCancellationRequested();
            return [];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class TaggedEngine(int sampleRate, bool piper) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            if (piper) options.Require<PiperOptions>("Piper");
            else options.Require<SupertonicOptions>("Supertonic");
            Thread.Sleep(2);
            return new short[64];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class StaticSelection(string text) : ISelectionSource
    {
        public SelectionResult Capture(string? display = null) => SelectionResult.Captured(text);
    }

    // ------------------------------------------------------------------ #112

    [Fact]
    public async Task Read_and_Seek_stop_active_session_before_TryOpen_reopens_lost_device()
    {
        var config = LoadedConfig();
        int openCount = 0;
        BlockingWriteSink? firstSink = null;
        using var lazy = new LazyAudioSink(24000, _ =>
        {
            int n = Interlocked.Increment(ref openCount);
            if (n == 1)
            {
                firstSink = new BlockingWriteSink();
                return firstSink;
            }
            return new NoDevice();
        });

        var synth = new ImmediateSamplesSynth(24000);
        using var session = new SpeechSession(synth, lazy, new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, synth, session,
            new StaticSelection("Second sentence."), lazy);

        Assert.True(server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "First sentence." }).Ok);
        firstSink!.WaitEntered();

        var read = server.Invoke(new Request { Verb = RequestVerb.Read });
        Assert.True(read.Ok, read.Error);
        Assert.Equal(1, lazy.Reconnects);
        Assert.Equal(2, openCount);
        session.Stop();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        // Repeat the same check for Seek while Write is in flight.
        openCount = 0;
        using var lazy2 = new LazyAudioSink(24000, _ =>
        {
            int n = Interlocked.Increment(ref openCount);
            if (n == 1)
            {
                firstSink = new BlockingWriteSink();
                return firstSink;
            }
            return new NoDevice();
        });
        using var session2 = new SpeechSession(synth, lazy2, new SpeechSessionOptions(PrimeMs: 10));
        using var server2 = new DaemonServer(
            new DaemonOptions(Version: "test"), config, synth, session2, sink: lazy2);

        Assert.True(server2.Invoke(new Request { Verb = RequestVerb.Speak, Text = "One is first. Two is second." }).Ok);
        firstSink!.WaitEntered();

        var seek = server2.Invoke(new Request { Verb = RequestVerb.Seek, Offset = 14 });
        Assert.True(seek.Ok, seek.Error);
        Assert.Equal(1, lazy2.Reconnects);
        Assert.Equal(2, openCount);
        session2.Stop();
        await session2.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ------------------------------------------------------------------ #114

    private (EngineRegistry Registry, EngineExecutionCoordinator Coord, List<(int Threads, string Provider)> Builds) BuildRegistryForSwitchTest(
        HostConfig config, Func<SpeechStateProbe> sessionIdle, Func<ISynthesizer> innerFactory)
    {
        var builds = new List<(int, string)>();
        var coord = new EngineExecutionCoordinator(
            config, gpuProvider: "", startupGpuUnavailable: "no gpu in tests", log: _ => { });
        bool initialConsumed = false;
        var sup = new SupertonicEngineProvider(
            () => coord.BuildWithFallback(
                VoiceEngine.Supertonic,
                null,
                (provider, threads, io) =>
                {
                    if (!initialConsumed) initialConsumed = true;
                    else builds.Add((io, provider));
                    return innerFactory();
                },
                sessionIdle),
            modelsRoot: Models,
            resolveExecution: p => coord.Decide(VoiceEngine.Supertonic, p),
            resolveInterOp: () => coord.InterOpThreads);
        var piper = new PiperEngineProvider(config.PiperVoices, _ => new BlockingSynth());
        var reg = new EngineRegistry(sessionIdle, _ => { }, startIdleTimer: false, providers: [sup, piper]);
        return (reg, coord, builds);
    }

    [Fact]
    public async Task Read_Seek_and_Rate_reevaluate_provider_before_restarting()
    {
        WriteSettings("""{ "OnnxInterOpThreads": 1 }""");
        var config = LoadedConfig();
        SpeechSession? sessionRef = null;
        var (engines, _, builds) = BuildRegistryForSwitchTest(
            config,
            () => sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy,
            () => new BlockingSynth());
        using var _eng = engines;
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session,
            new StaticSelection("Second sentence. Third sentence."),
            engines: engines);

        Assert.True(server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "First sentence. Another one." }).Ok);
        Assert.Empty(builds);

        WriteSettings("""{ "OnnxInterOpThreads": 3 }""", bumpSeconds: 2);
        var read = server.Invoke(new Request { Verb = RequestVerb.Read, Text = "First is here. Second is there." });
        Assert.True(read.Ok, read.Error);
        Assert.Single(builds);
        Assert.Equal(3, engines.ResolveExecutionFor(VoiceEngine.Supertonic).InterOpThreads);

        WriteSettings("""{ "OnnxInterOpThreads": 2 }""", bumpSeconds: 4);
        var seek = server.Invoke(new Request { Verb = RequestVerb.Seek, Offset = 15 });
        Assert.True(seek.Ok, seek.Error);
        Assert.Equal(2, builds.Count);
        Assert.Equal(2, engines.ResolveExecutionFor(VoiceEngine.Supertonic).InterOpThreads);

        // Seek set CurrentStartOffset = 15 while State == Preparing.
        WriteSettings("""{ "OnnxInterOpThreads": 4 }""", bumpSeconds: 6);
        var rate = server.Invoke(new Request { Verb = RequestVerb.Rate, RateSteps = 1 });
        Assert.True(rate.Ok, rate.Error);
        Assert.Equal(3, builds.Count);
        Assert.Equal(4, engines.ResolveExecutionFor(VoiceEngine.Supertonic).InterOpThreads);

        session.Stop();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Render_over_socket_reevaluates_provider_when_idle()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        WriteSettings("""{ "OnnxInterOpThreads": 1 }""");
        var config = LoadedConfig();

        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        var (engines, _, builds) = BuildRegistryForSwitchTest(
            config, idle, () => new ImmediateSamplesSynth(44100));
        using var _eng = engines;
        engines.SelectAtStartup("M1");
        using var session = sessionRef = new SpeechSession(engines, new NoDevice());
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session,
            engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serving = server.RunAsync(cts.Token);

        WriteSettings("""{ "OnnxInterOpThreads": 3 }""", bumpSeconds: 2);

        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
        await using var stream = new NetworkStream(client, ownsSocket: false);
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        using var reader = new StreamReader(stream);

        await writer.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Render, Text = "Hello world." }));
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            var resp = Protocol.TryDecode<Response>(line);
            Assert.NotNull(resp);
            Assert.True(resp.Ok, resp.Error);
            if (resp.Audio?.Final == true) break;
        }

        Assert.Single(builds);
        Assert.Equal(3, engines.ResolveExecutionFor(VoiceEngine.Supertonic).InterOpThreads);

        cts.Cancel();
        try { await serving; } catch (OperationCanceledException) { }
    }

    // ------------------------------------------------------------------ #129

    [Fact]
    public async Task Concurrent_Render_and_Speak_across_engines_never_mismatch_options()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice);
        var config = LoadedConfig();

        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        using var engines = TestRegistryFactory.Create(
            new TaggedEngine(44100, piper: false),
            config.PiperVoices,
            _ => new TaggedEngine(22050, piper: true),
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        var errors = new ConcurrentQueue<string>();
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.Error) errors.Enqueue(e.Message ?? "error");
        };
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session,
            new StaticSelection("Selection text."), engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serving = server.RunAsync(cts.Token);

        var renderTask = Task.Run(async () =>
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
            await using var stream = new NetworkStream(client, ownsSocket: false);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            using var reader = new StreamReader(stream);

            for (int i = 0; i < 40; i++)
            {
                await writer.WriteLineAsync(Protocol.Encode(new Request
                {
                    Verb = RequestVerb.Render,
                    Voice = $"piper:{piperVoice}",
                    Text = "Render chunk.",
                }));
                while (await reader.ReadLineAsync(cts.Token) is { } line)
                {
                    var resp = Protocol.TryDecode<Response>(line);
                    Assert.NotNull(resp);
                    if (!resp.Ok) break; // expected if session busy
                    if (resp.Audio?.Final == true) break;
                }
            }
        }, cts.Token);

        using var speakStop = new CancellationTokenSource();
        var speakTask = Task.Run(async () =>
        {
            while (!speakStop.IsCancellationRequested)
            {
                var r = server.Invoke(new Request { Verb = RequestVerb.Speak, Voice = "M1", Text = "Speak this." });
                if (r.Ok)
                {
                    try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
                else
                {
                    Thread.Yield();
                }
            }
        });

        await renderTask.WaitAsync(TimeSpan.FromSeconds(20));
        speakStop.Cancel();
        await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        session.Stop();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await serving; } catch (OperationCanceledException) { }

        Assert.True(errors.IsEmpty, $"Unexpected synthesis errors: {string.Join(" | ", errors)}");
    }

    [Fact]
    public async Task Concurrent_RefreshConfig_does_not_clobber_Speak_session_options()
    {
        WriteSettings("""
            {
              "MaxChunkChars": 400,
              "MinChunkChars": 200,
              "PerVoice": {
                "M4": { "MaxChunkChars": 80, "MinChunkChars": 20 }
              }
            }
            """);
        var config = LoadedConfig();
        var chunks = new ConcurrentQueue<string>();
        var synth = new RecordingSynth(chunks);
        using var session = new SpeechSession(synth, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);

        using var stop = new CancellationTokenSource();
        var reloader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                server.Invoke(new Request { Verb = RequestVerb.Reload });
        });

        const string text =
            "Alpha beta gamma delta epsilon zeta. " +
            "Iota kappa lambda mu nu xi omicron pi. " +
            "Rho sigma tau upsilon phi chi psi omega. " +
            "Three four five six seven eight nine ten.";

        for (int i = 0; i < 30; i++)
        {
            var res = server.Invoke(new Request
            {
                Verb = RequestVerb.Speak,
                Voice = "M4",
                Text = text,
            });
            if (res.Ok)
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        stop.Cancel();
        await reloader;

        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.True(c.Length <= 80, $"Chunk '{c}' exceeded MaxChunkChars 80 (len {c.Length})"));
    }

    private sealed class RecordingSynth(ConcurrentQueue<string> chunks) : ISynthesizer
    {
        public int SampleRate => 24000;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            chunks.Enqueue(text);
            return new short[240];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    // ------------------------------------------------------------------ #135

    [Fact]
    public void Snapshots_apply_VoiceOverride_and_LanguageOverride()
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice);
        WriteSettings("""
            {
              "VoiceId": "M1",
              "TotalStep": 8,
              "PerVoice": {
                "M4": { "TotalStep": 4 }
              }
            }
            """);

        var config = LoadedConfig();
        var benchMachine = MachineFacts.Current(Models, 8, "M1", "en");
        var profile = new BenchmarkProfile(
            Threads: 2, Provider: ExecutionProviders.Cpu, MeasuredUtc: "2026-11-30T00:00:00Z",
            Machine: benchMachine,
            Table: [new BenchmarkRow("cpu-2", 2, ExecutionProviders.Cpu, 100, 0.1, 2, 0.2)],
            NotVaried: [], SampleSeconds: 1);
        Assert.True(BenchmarkStore.TrySave(LinuxDataPaths.BenchmarkFile(Data), profile, out var err), err);

        var synth = new ImmediateSamplesSynth(44100);
        using var engines = TestRegistryFactory.Create(
            synth, config.PiperVoices, _ => new ImmediateSamplesSynth(22050), () => SpeechStateProbe.Idle, _ => { });

        using (var session1 = new SpeechSession(engines, new NoDevice()))
        using (var server1 = new DaemonServer(
            new DaemonOptions(VoiceOverride: $"piper:{piperVoice}", LanguageOverride: "de", Version: "test"),
            config, engines, session1, engines: engines))
        {
            var status = server1.Invoke(new Request { Verb = RequestVerb.Status }).Status!;
            Assert.Equal("piper", status.Engine);

            var cfg = server1.Invoke(new Request { Verb = RequestVerb.Config }).Config!;
            Assert.Contains(cfg.Notes, n => n.Contains("speaking through piper", StringComparison.OrdinalIgnoreCase));
        }

        using (var session2 = new SpeechSession(engines, new NoDevice()))
        using (var server2 = new DaemonServer(
            new DaemonOptions(VoiceOverride: "M4", LanguageOverride: "fr", Version: "test"),
            config, engines, session2, engines: engines))
        {
            var diag = server2.Invoke(new Request { Verb = RequestVerb.Diagnostics }).Diagnostics!;
            Assert.Equal(4, diag.TotalStep);
        }
    }

    [Fact]
    public async Task RunStartupSelection_does_not_block_concurrent_Speak_and_is_preempted()
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice);
        WriteSettings($$"""{ "VoiceId": "piper:{{piperVoice}}" }""");
        var config = LoadedConfig();

        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        using var engines = TestRegistryFactory.Create(
            new ImmediateSamplesSynth(44100),
            config.PiperVoices,
            _ =>
            {
                entered.Set();
                proceed.Wait(TimeSpan.FromSeconds(10));
                return new ImmediateSamplesSynth(22050);
            },
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, engines: engines);

        var startup = Task.Run(() => server.RunStartupSelection());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        var speak = Task.Run(() => server.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Voice = "M1",
            Text = "Hi.",
        }));

        // Phase 2 §2.2: RunStartupSelection runs outside _utteranceGate, so Speak(M1)
        // completes promptly without blocking behind Piper's cold load and preempts it.
        var reply = await speak.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(reply.Ok, reply.Error);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("supertonic", engines.Engine);

        proceed.Set();
        await startup.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("supertonic", engines.Engine);

        // Once an utterance has started, a late RunStartupSelection must not switch engines back to Piper.
        server.RunStartupSelection();
        Assert.Equal("supertonic", engines.Engine);
    }

    // ------------------------------------------------------------------ Iteration 2 proofs

    [Fact]
    public async Task Concurrent_Reload_and_Status_Config_Diagnostics_with_PerVoice_never_throws()
    {
        WriteSettings("""
            {
              "VoiceId": "M1",
              "TotalStep": 8,
              "PerVoice": {
                "M1": { "TotalStep": 6, "MaxChunkChars": 120 },
                "M4": { "TotalStep": 4, "MaxChunkChars": 80 }
              }
            }
            """);
        var config = LoadedConfig();
        var synth = new ImmediateSamplesSynth(44100);
        using var engines = TestRegistryFactory.Create(
            synth, config.PiperVoices, _ => new ImmediateSamplesSynth(22050), () => SpeechStateProbe.Idle, _ => { });
        using var session = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(VoiceOverride: "M4", LanguageOverride: "fr", Version: "test"),
            config, engines, session, engines: engines);

        var errors = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource();

        var reloader = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 4000 && !stop.IsCancellationRequested; i++)
                    server.Invoke(new Request { Verb = RequestVerb.Reload });
            }
            catch (Exception ex)
            {
                errors.Enqueue($"Reload: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                stop.Cancel();
            }
        });

        var readers = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 4000 && !stop.IsCancellationRequested; i++)
                {
                    var verb = (i % 3) switch
                    {
                        0 => RequestVerb.Status,
                        1 => RequestVerb.Config,
                        _ => RequestVerb.Diagnostics,
                    };
                    var resp = server.Invoke(new Request { Verb = verb });
                    if (!resp.Ok)
                        errors.Enqueue($"Reader {worker} ({verb}): {resp.Error}");
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue($"Reader {worker}: {ex.GetType().Name}: {ex.Message}");
            }
        })).ToArray();

        await Task.WhenAll(readers.Prepend(reloader)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(errors.IsEmpty, $"Concurrent Reload + Status/Config/Diagnostics threw: {string.Join(" | ", errors)}");
    }

    [Fact]
    public async Task Concurrent_Reload_and_Render_over_socket_with_PerVoice_never_drops_or_fails()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        WriteSettings("""
            {
              "VoiceId": "M1",
              "TotalStep": 8,
              "PerVoice": {
                "M1": { "TotalStep": 6, "MaxChunkChars": 120 },
                "M4": { "TotalStep": 4, "MaxChunkChars": 80 }
              }
            }
            """);
        var config = LoadedConfig();
        var synth = new ImmediateSamplesSynth(44100);
        using var engines = TestRegistryFactory.Create(
            synth, config.PiperVoices, _ => new ImmediateSamplesSynth(22050), () => SpeechStateProbe.Idle, _ => { });
        using var session = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(VoiceOverride: "M4", LanguageOverride: "fr", Version: "test"),
            config, engines, session, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.RunAsync(cts.Token);

        string ssml = string.Concat(Enumerable.Repeat("<s xml:lang=\"en\">Hello.</s><s xml:lang=\"fr\">Bonjour.</s>", 10));
        var errors = new ConcurrentQueue<string>();
        using var clientsDone = new CancellationTokenSource();

        int reloadCount = 0;
        var reloaders = Enumerable.Range(0, 2).Select(r => Task.Run(async () =>
        {
            try
            {
                while (!clientsDone.IsCancellationRequested && !cts.IsCancellationRequested)
                {
                    server.Invoke(new Request { Verb = RequestVerb.Reload });
                    Interlocked.Increment(ref reloadCount);
                    // Brief pause so two reloaders hammer _utteranceGate/_configGate
                    // throughout the render run without starving 2-4 core CI runners.
                    await Task.Delay(1, clientsDone.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                errors.Enqueue($"Reload {r}: {ex.GetType().Name}: {ex.Message}");
            }
        })).ToArray();

        var clients = Enumerable.Range(0, 4).Select(c => Task.Run(async () =>
        {
            try
            {
                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                client.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
                await using var stream = new NetworkStream(client, ownsSocket: false);
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                using var reader = new StreamReader(stream);

                for (int i = 0; i < 250; i++)
                {
                    await writer.WriteLineAsync(Protocol.Encode(new Request
                    {
                        Verb = RequestVerb.Render,
                        Voice = "M4",
                        Text = ssml,
                    }));

                    bool gotFinal = false;
                    while (await reader.ReadLineAsync(cts.Token) is { } line)
                    {
                        var resp = Protocol.TryDecode<Response>(line);
                        if (resp is null)
                        {
                            errors.Enqueue($"Client {c} iter {i}: unparseable line");
                            break;
                        }
                        if (!resp.Ok)
                        {
                            errors.Enqueue($"Client {c} iter {i}: Ok=false ({resp.Error})");
                            break;
                        }
                        if (resp.Audio?.Final == true)
                        {
                            gotFinal = true;
                            break;
                        }
                    }

                    if (!gotFinal)
                    {
                        errors.Enqueue($"Client {c} iter {i}: dropped before Audio.Final");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue($"Client {c}: {ex.GetType().Name}: {ex.Message}");
            }
        }, cts.Token)).ToArray();

        await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(30));
        clientsDone.Cancel();
        await Task.WhenAll(reloaders).WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await serving; } catch (OperationCanceledException) { }

        Assert.True(Volatile.Read(ref reloadCount) > 0, "Expected concurrent Reload calls while clients rendered.");
        Assert.True(errors.IsEmpty, $"Concurrent Reload + Render failed: {string.Join(" | ", errors.Take(10))}");
    }

    [Fact]
    public async Task Concurrent_Subscribe_Reload_and_Read_never_deadlocks()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        WriteSettings("""
            {
              "VoiceId": "M1",
              "TotalStep": 8,
              "PerVoice": {
                "M4": { "TotalStep": 4, "MaxChunkChars": 80 }
              }
            }
            """);
        var config = LoadedConfig();
        var synth = new ImmediateSamplesSynth(44100);
        using var engines = TestRegistryFactory.Create(
            synth, config.PiperVoices, _ => new ImmediateSamplesSynth(22050), () => SpeechStateProbe.Idle, _ => { });
        using var session = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(VoiceOverride: "M4", LanguageOverride: "fr", Version: "test"),
            config, engines, session, new StaticSelection("Selection text."), engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serving = server.RunAsync(cts.Token);

        var errors = new ConcurrentQueue<string>();
        using var workStop = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

        var reloader = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 400 && !workStop.IsCancellationRequested; i++)
                    server.Invoke(new Request { Verb = RequestVerb.Reload });
            }
            catch (Exception ex)
            {
                errors.Enqueue($"Reload: {ex.GetType().Name}: {ex.Message}");
            }
        });

        var reader = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 200 && !workStop.IsCancellationRequested; i++)
                {
                    var resp = server.Invoke(new Request
                    {
                        Verb = RequestVerb.Read,
                        Text = "First sentence. Second sentence.",
                    });
                    if (!resp.Ok)
                        errors.Enqueue($"Read {i}: {resp.Error}");
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue($"Read: {ex.GetType().Name}: {ex.Message}");
            }
        });

        var subscribers = Enumerable.Range(0, 2).Select(s => Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 80 && !workStop.IsCancellationRequested; i++)
                {
                    using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    client.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
                    await using var stream = new NetworkStream(client, ownsSocket: false);
                    using var writer = new StreamWriter(stream) { AutoFlush = true };
                    using var rdr = new StreamReader(stream);

                    await writer.WriteLineAsync(Protocol.Encode(new Request
                    {
                        Verb = RequestVerb.Subscribe,
                        ClientKind = Request.ClientKindUi,
                        ClientPid = 1000 + s,
                    }));
                    string? line = await rdr.ReadLineAsync(cts.Token);
                    var resp = line is null ? null : Protocol.TryDecode<Response>(line);
                    if (resp is null || !resp.Ok || resp.Status is null)
                        errors.Enqueue($"Sub {s} iter {i}: invalid initial snapshot");
                }
            }
            catch (OperationCanceledException) when (workStop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                errors.Enqueue($"Sub {s}: {ex.GetType().Name}: {ex.Message}");
            }
        }, cts.Token)).ToArray();

        await Task.WhenAll(subscribers.Append(reloader).Append(reader)).WaitAsync(TimeSpan.FromSeconds(10));
        workStop.Cancel();
        session.Stop();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await serving; } catch (OperationCanceledException) { }

        Assert.True(errors.IsEmpty, $"Concurrent Subscribe + Reload + Read failed: {string.Join(" | ", errors.Take(10))}");
    }

    // ------------------------------------------------------------------ Iteration 4 proofs

    private sealed class RateValidatingSink(int sampleRate, ConcurrentQueue<string> errors) : IAudioSink
    {
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm)
        {
            if (pcm.IsEmpty)
                errors.Enqueue("Empty PCM write");
        }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class MultiEngineTaggedSynth(
        int sampleRate,
        bool piper,
        ConcurrentQueue<(bool Piper, string VoiceId, string Language, int SinkRate)> calls,
        Func<int> sinkRate,
        Func<string, bool>? recordPredicate = null) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            bool record = recordPredicate is null || recordPredicate(text);
            if (piper)
            {
                var po = options.Require<PiperOptions>("Piper");
                if (record)
                    calls.Enqueue((true, po.VoiceId, "", sinkRate()));
            }
            else
            {
                var so = options.Require<SupertonicOptions>("Supertonic");
                if (record)
                    calls.Enqueue((false, so.VoiceId, so.Language, sinkRate()));
            }
            return new short[64];
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task Piper_utterance_Seek_and_StepRate_under_concurrent_idle_finish_never_switches_to_Supertonic()
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice, 22050);
        WriteSettings("""{ "VoiceId": "M1" }""");
        var config = LoadedConfig();

        var calls = new ConcurrentQueue<(bool Piper, string VoiceId, string Language, int SinkRate)>();
        var errors = new ConcurrentQueue<string>();

        LazyAudioSink? lazyRef = null;
        using var lazy = lazyRef = new LazyAudioSink(44100, rate => new RateValidatingSink(rate, errors));

        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        Func<string, bool> isSpokenChunk =
            t => t.Contains("Piper_s", StringComparison.Ordinal) || t.Contains("Back to", StringComparison.Ordinal);
        var supertonic = new MultiEngineTaggedSynth(44100, piper: false, calls, () => lazyRef!.SampleRate, isSpokenChunk);
        using var engines = TestRegistryFactory.Create(
            supertonic,
            config.PiperVoices,
            _ => new MultiEngineTaggedSynth(22050, piper: true, calls, () => lazyRef!.SampleRate, isSpokenChunk),
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, lazy, new SpeechSessionOptions(PrimeMs: 10));
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.Error)
                errors.Enqueue(e.Message ?? "error");
        };
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session,
            new StaticSelection("Selection."), lazy, engines: engines);

        string text = string.Join(" ", Enumerable.Range(1, 60).Select(i => $"Piper_s{i} word."));

        using var stop = new CancellationTokenSource();
        int seeks = 0, rates = 0;

        var seeker = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var r = server.Invoke(new Request { Verb = RequestVerb.Seek, Sentences = 0 });
                    if (!r.Ok &&
                        r.Error != "the reading has finished" &&
                        r.Error != "nothing has been read yet, so there is no sentence to skip to" &&
                        r.Error?.StartsWith("busy", StringComparison.Ordinal) != true)
                    {
                        errors.Enqueue($"Seek unexpected error: {r.Error}");
                    }
                    Interlocked.Increment(ref seeks);
                    await Task.Delay(1, stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                errors.Enqueue($"Seek threw: {ex.GetType().Name}: {ex.Message}");
            }
        });

        var rater = Task.Run(async () =>
        {
            try
            {
                int step = 1;
                while (!stop.IsCancellationRequested)
                {
                    var r = server.Invoke(new Request { Verb = RequestVerb.Rate, RateSteps = step });
                    if (!r.Ok && r.Error?.StartsWith("busy", StringComparison.Ordinal) != true)
                        errors.Enqueue($"Rate unexpected error: {r.Error}");
                    step = -step;
                    Interlocked.Increment(ref rates);
                    await Task.Delay(1, stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                errors.Enqueue($"Rate threw: {ex.GetType().Name}: {ex.Message}");
            }
        });

        for (int i = 0;
             i < 300 || (i < 2000 && (Volatile.Read(ref seeks) < 25 || Volatile.Read(ref rates) < 25 || calls.Count < 25));
             i++)
        {
            var speak = server.Invoke(new Request
            {
                Verb = RequestVerb.Speak,
                Text = text,
                Voice = $"piper:{piperVoice}",
            });
            try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (!speak.Ok) await Task.Delay(1);
        }

        stop.Cancel();
        await seeker.WaitAsync(TimeSpan.FromSeconds(5));
        await rater.WaitAsync(TimeSpan.FromSeconds(5));
        session.Stop();
        try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

        Assert.True(errors.IsEmpty, string.Join(" | ", errors));
        Assert.True(calls.Count >= 20, $"Expected >= 20 synthesis calls, got {calls.Count} (seeks={seeks}, rates={rates})");
        Assert.True(seeks >= 20, $"Expected >= 20 concurrent seek calls, got {seeks}");
        Assert.True(rates >= 20, $"Expected >= 20 concurrent rate calls, got {rates}");
        Assert.DoesNotContain(calls, c => !c.Piper || c.VoiceId != piperVoice || c.SinkRate != 22050);

        calls.Clear();
        var back = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Back to Supertonic." });
        Assert.True(back.Ok, back.Error);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(calls, c => !c.Piper && c.VoiceId == "M1" && c.Language == "en" && c.SinkRate == 44100);
    }

    [Fact]
    public async Task Render_with_null_voice_when_ConfiguredVoice_is_Piper_uses_Piper_engine()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice, 22050);
        WriteSettings($$"""{ "VoiceId": "piper:{{piperVoice}}" }""");
        var config = LoadedConfig();

        var calls = new ConcurrentQueue<(bool Piper, string VoiceId, string Language, int SinkRate)>();
        using var engines = TestRegistryFactory.Create(
            new MultiEngineTaggedSynth(44100, piper: false, calls, () => 44100),
            config.PiperVoices,
            _ => new MultiEngineTaggedSynth(22050, piper: true, calls, () => 22050),
            () => SpeechStateProbe.Idle,
            _ => { });
        using var session = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serving = server.RunAsync(cts.Token);

        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
        await using var stream = new NetworkStream(client, ownsSocket: false);
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        using var reader = new StreamReader(stream);

        await writer.WriteLineAsync(Protocol.Encode(new Request
        {
            Verb = RequestVerb.Render,
            Voice = null,
            Text = "Hello Piper render.",
        }));

        int? audioRate = null;
        bool gotFinal = false;
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            var resp = Protocol.TryDecode<Response>(line);
            Assert.NotNull(resp);
            Assert.True(resp.Ok, resp.Error);
            if (resp.Audio is { } chunk)
            {
                audioRate ??= chunk.SampleRate;
                if (chunk.Final)
                {
                    gotFinal = true;
                    break;
                }
            }
        }

        cts.Cancel();
        try { await serving; } catch (OperationCanceledException) { }

        Assert.True(gotFinal);
        Assert.Equal(22050, audioRate);
        Assert.NotEmpty(calls);
        Assert.All(calls, c =>
        {
            Assert.True(c.Piper);
            Assert.Equal(piperVoice, c.VoiceId);
        });
    }

    [Fact]
    public async Task Concurrent_VoiceRemove_and_Speak_never_mismatches_engine()
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice, 22050);
        WriteSettings("""{ "VoiceId": "M1" }""");
        var config = LoadedConfig();

        var errors = new ConcurrentQueue<string>();
        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        var calls = new ConcurrentQueue<(bool Piper, string VoiceId, string Language, int SinkRate)>();
        using var engines = TestRegistryFactory.Create(
            new MultiEngineTaggedSynth(44100, piper: false, calls, () => 44100),
            config.PiperVoices,
            _ => new MultiEngineTaggedSynth(22050, piper: true, calls, () => 22050),
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.Error)
                errors.Enqueue(e.Message ?? "error");
        };
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, engines: engines);

        int removeOk = 0;
        int speakOk = 0;

        for (int i = 0; i < 150; i++)
        {
            InstallPiperVoice(piperVoice, 22050);
            config.PiperVoices.Invalidate();
            config.PiperVoices.Config(piperVoice);
            engines.InvalidateStores();

            using var start = new Barrier(2);

            var speakTask = Task.Run(() =>
            {
                start.SignalAndWait();
                return server.Invoke(new Request
                {
                    Verb = RequestVerb.Speak,
                    Voice = $"piper:{piperVoice}",
                    Text = "Hello Piper.",
                });
            });

            var removeTask = Task.Run(() =>
            {
                start.SignalAndWait();
                return server.Invoke(new Request
                {
                    Verb = RequestVerb.VoiceRemove,
                    Voice = piperVoice,
                });
            });

            var speak = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
            var remove = await removeTask.WaitAsync(TimeSpan.FromSeconds(5));

            if (speak.Ok)
            {
                speakOk++;
                try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            else if (speak.Error?.Contains("not installed", StringComparison.Ordinal) != true &&
                     speak.Error?.Contains("could not be loaded", StringComparison.Ordinal) != true &&
                     speak.Error?.StartsWith("busy", StringComparison.Ordinal) != true &&
                     speak.Error?.Contains("not ready", StringComparison.Ordinal) != true)
            {
                errors.Enqueue($"Iter {i} Speak unexpected error: {speak.Error}");
            }

            if (remove.Ok)
            {
                removeOk++;
                // Immediately after VoiceRemove succeeds, a Speak on the removed id must never
                // plan PiperOptions and route them to Supertonic.
                var postRemoveSpeak = server.Invoke(new Request
                {
                    Verb = RequestVerb.Speak,
                    Voice = $"piper:{piperVoice}",
                    Text = "After remove.",
                });
                if (postRemoveSpeak.Ok)
                {
                    try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
            }
            else if (remove.Error?.Contains("not installed", StringComparison.Ordinal) != true &&
                     remove.Error?.Contains("is speaking right now", StringComparison.Ordinal) != true)
            {
                errors.Enqueue($"Iter {i} VoiceRemove unexpected error: {remove.Error}");
            }
        }

        session.Stop();
        try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

        Assert.True(speakOk > 0 || removeOk > 0);
        Assert.True(errors.IsEmpty, $"Concurrent VoiceRemove + Speak mismatched or errored: {string.Join(" | ", errors.Take(10))}");
    }

    // ------------------------------------------------------------------ Iteration 5 proofs

    [Fact]
    public async Task Render_and_Speak_with_whitespace_Voice_fall_back_to_ConfiguredVoice()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice, 22050);
        WriteSettings($$"""{ "VoiceId": "piper:{{piperVoice}}" }""");
        var config = LoadedConfig();

        var calls = new ConcurrentQueue<(bool Piper, string VoiceId, string Language, int SinkRate)>();
        var errors = new ConcurrentQueue<string>();

        LazyAudioSink? lazyRef = null;
        using var lazy = lazyRef = new LazyAudioSink(44100, rate => new RateValidatingSink(rate, errors));

        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        using var engines = TestRegistryFactory.Create(
            new MultiEngineTaggedSynth(44100, piper: false, calls, () => lazyRef!.SampleRate),
            config.PiperVoices,
            _ => new MultiEngineTaggedSynth(22050, piper: true, calls, () => lazyRef!.SampleRate),
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, lazy, new SpeechSessionOptions(PrimeMs: 10));
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.Error)
                errors.Enqueue(e.Message ?? "error");
        };
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session,
            new StaticSelection("Selected text."), lazy, engines: engines);

        server.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serving = server.RunAsync(cts.Token);

        var failures = new List<string>();

        foreach (string blankVoice in new[] { "  ", "" })
        {
            calls.Clear();
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
            await using var stream = new NetworkStream(client, ownsSocket: false);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            using var reader = new StreamReader(stream);

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                Voice = blankVoice,
                Language = "  ",
                Text = "Hello Piper render.",
            }));

            int? audioRate = null;
            bool gotFinal = false;
            int lineCount = 0;
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                lineCount++;
                var resp = Protocol.TryDecode<Response>(line);
                if (resp is null || !resp.Ok)
                {
                    failures.Add($"Render(Voice='{blankVoice}') bad response: {resp?.Error ?? line}");
                    break;
                }
                if (resp.Audio is { } chunk)
                {
                    audioRate ??= chunk.SampleRate;
                    if (chunk.Final)
                    {
                        gotFinal = true;
                        break;
                    }
                }
            }

            if (!gotFinal)
                failures.Add($"Render(Voice='{blankVoice}') closed with {lineCount} lines (EOF before Audio.Final)");
            else if (audioRate != 22050)
                failures.Add($"Render(Voice='{blankVoice}') rate={audioRate}, expected 22050");
            else if (calls.IsEmpty || calls.Any(c => !c.Piper || c.VoiceId != piperVoice))
                failures.Add($"Render(Voice='{blankVoice}') did not invoke Piper '{piperVoice}'");
        }

        // (b) Speak(Voice = "  "), Read(Voice = "  "), Seek(Offset = 0, Voice = "  ")
        try
        {
            calls.Clear();
            var speak = server.Invoke(new Request { Verb = RequestVerb.Speak, Voice = "  ", Language = "  ", Text = "Hello." });
            if (!speak.Ok) failures.Add($"Speak failed: {speak.Error}");
            else
            {
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                if (calls.IsEmpty || calls.Any(c => !c.Piper || c.VoiceId != piperVoice || c.SinkRate != 22050))
                    failures.Add("Speak did not invoke Piper with 22050 Hz");
            }
        }
        catch (Exception ex)
        {
            failures.Add($"Speak threw {ex.GetType().Name}: {ex.Message}");
        }

        bool readOk = false;
        try
        {
            calls.Clear();
            var read = server.Invoke(new Request { Verb = RequestVerb.Read, Voice = "  ", Language = "  " });
            if (!read.Ok) failures.Add($"Read failed: {read.Error}");
            else
            {
                readOk = true;
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                if (calls.IsEmpty || calls.Any(c => !c.Piper || c.VoiceId != piperVoice || c.SinkRate != 22050))
                    failures.Add("Read did not invoke Piper with 22050 Hz");
            }
        }
        catch (Exception ex)
        {
            failures.Add($"Read threw {ex.GetType().Name}: {ex.Message}");
        }

        if (!readOk)
        {
            server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Seed text." });
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        try
        {
            calls.Clear();
            var seek = server.Invoke(new Request { Verb = RequestVerb.Seek, Offset = 0, Voice = "  ", Language = "  " });
            if (!seek.Ok) failures.Add($"Seek failed: {seek.Error}");
            else
            {
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                if (calls.IsEmpty || calls.Any(c => !c.Piper || c.VoiceId != piperVoice || c.SinkRate != 22050))
                    failures.Add("Seek did not invoke Piper with 22050 Hz");
            }
        }
        catch (Exception ex)
        {
            failures.Add($"Seek threw {ex.GetType().Name}: {ex.Message}");
        }

        cts.Cancel();
        try { await serving; } catch (OperationCanceledException) { }

        Assert.True(failures.Count == 0, string.Join(" | ", failures));
        Assert.True(errors.IsEmpty, string.Join(" | ", errors));
    }

    [Fact]
    public async Task Seek_with_new_text_does_not_inherit_interrupted_voice_or_language()
    {
        // #154: Seek with explicit Text starts a brand-new utterance (used by UI
        // Read/History/Drop/Save&Test after #120) and must use the configured default
        // voice/language rather than inheriting the interrupted utterance's overrides.
        WriteSettings("""{ "DefaultVoice": "M1", "Language": "en" }""");
        var config = LoadedConfig();

        var enteredFirst = new ManualResetEventSlim();
        var recorded = new ConcurrentQueue<(string Text, string Voice, string Lang)>();
        int callIndex = 0;

        var synth = new DelegateSynth((text, opts, ct) =>
        {
            var st = Assert.IsType<SupertonicOptions>(opts);
            recorded.Enqueue((text, st.VoiceId, st.Language));
            if (Interlocked.Increment(ref callIndex) == 1)
            {
                enteredFirst.Set();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                ct.ThrowIfCancellationRequested();
            }
            return new short[2400];
        });

        using var lazy = new LazyAudioSink(24000, _ => new NoDevice());
        using var session = new SpeechSession(synth, lazy);
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, synth, session, sink: lazy);

        // Start a sampled utterance with explicit non-default voice + language.
        var sample = server.Invoke(new Request
        {
            Verb = RequestVerb.Seek,
            Offset = 0,
            Text = "First German sample.",
            Voice = "F2",
            Language = "de",
        });
        Assert.True(sample.Ok, sample.Error);
        Assert.True(enteredFirst.Wait(TimeSpan.FromSeconds(5)));

        // Interrupt it with a brand-new document (no Voice/Language specified).
        var readNew = server.Invoke(new Request
        {
            Verb = RequestVerb.Seek,
            Offset = 0,
            Text = "Brand new English document.",
        });
        Assert.True(readNew.Ok, readNew.Error);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        var second = Assert.Single(recorded, c => c.Text.Contains("Brand new English"));
        Assert.Equal("M1", second.Voice);
        Assert.Equal("en", second.Lang);

        // Contrast: in-place Seek (Text == null) while F2/de is active MUST keep F2/de.
        var enteredSecond = new ManualResetEventSlim();
        callIndex = 0;
        var synth2 = new DelegateSynth((text, opts, ct) =>
        {
            var st = Assert.IsType<SupertonicOptions>(opts);
            recorded.Enqueue((text, st.VoiceId, st.Language));
            if (Interlocked.Increment(ref callIndex) == 1)
            {
                enteredSecond.Set();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                ct.ThrowIfCancellationRequested();
            }
            return new short[2400];
        });
        recorded.Clear();
        using var lazy2 = new LazyAudioSink(24000, _ => new NoDevice());
        using var session2 = new SpeechSession(synth2, lazy2);
        using var server2 = new DaemonServer(
            new DaemonOptions(Version: "test"), config, synth2, session2, sink: lazy2);

        Assert.True(server2.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Text = "Erster Satz. Zweiter Satz.",
            Voice = "F2",
            Language = "de",
        }).Ok);
        Assert.True(enteredSecond.Wait(TimeSpan.FromSeconds(5)));

        var inPlace = server2.Invoke(new Request { Verb = RequestVerb.Seek, Offset = 13 });
        Assert.True(inPlace.Ok, inPlace.Error);
        await session2.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        var resumed = Assert.Single(recorded, c => c.Text == "Zweiter Satz.");
        Assert.Equal("F2", resumed.Voice);
        Assert.Equal("de", resumed.Lang);
    }

    private sealed class DelegateSynth(Func<string, SynthesisOptions, CancellationToken, short[]> fn) : ISynthesizer
    {
        public int SampleRate => 24000;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => fn(text, options, ct);
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
