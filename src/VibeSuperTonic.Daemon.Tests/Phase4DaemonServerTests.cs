using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class Phase4DaemonServerTests : IDisposable
{
    private readonly string _root = Path.Combine("/tmp", $"vst-m2-{Guid.NewGuid():N}"[..20]);
    private readonly string? _prevRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
    private readonly string? _prevTmp = Environment.GetEnvironmentVariable("TMPDIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public Phase4DaemonServerTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
        Directory.CreateDirectory(Path.Combine(Models, "voice_styles"));
        File.WriteAllText(Path.Combine(Models, "voice_styles", "M1.json"), "{}");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _prevRuntime);
        Environment.SetEnvironmentVariable("TMPDIR", _prevTmp);
        LinuxDataPaths.InvalidateWritableCacheForTest();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class StubSynth(
        int sampleRate = 22050,
        Action<CancellationToken>? onSynth = null) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken token = default)
        {
            onSynth?.Invoke(token);
            return new short[sampleRate / 20];
        }
        public Task PreloadAsync(CancellationToken token = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class StubSink : IAudioSink
    {
        public int SampleRate => 22050;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class BlockingColdProvider(
        ManualResetEventSlim entered,
        ManualResetEventSlim release,
        Action onAborted) : IEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Supertonic;
        public bool DeferSampleRateOnStartup => false;
        public bool OwnsInstances => true;
        public bool OwnsVoice(VoiceId voice) => voice.Engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified;
        public string SlotKey(VoiceId voice, string? precision) => $"supertonic:{voice.Bare}";
        public int EstimatedRamMb(VoiceId voice, string? precision) => 120;
        public ISynthesizer Create(VoiceId voice, string? precision)
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5)))
                onAborted();
            return new StubSynth(44100);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void Phase4_M2_source_guardrails_LOC_and_partial_files_deleted()
    {
        string daemonDir = Path.Combine(FindRepoRoot(), "src", "VibeSuperTonic.Daemon");

        Assert.False(File.Exists(Path.Combine(daemonDir, "DaemonServer.Voices.cs")),
            "DaemonServer.Voices.cs must be deleted after M2 decomposition.");
        Assert.False(File.Exists(Path.Combine(daemonDir, "DaemonServer.Render.cs")),
            "DaemonServer.Render.cs must be deleted after M2 decomposition.");

        var limits = new (string File, int MaxLoc)[]
        {
            ("IpcListener.cs", 600),
            ("EventBroadcaster.cs", 600),
            ("UtteranceCoordinator.cs", 600),
            ("RenderService.cs", 600),
            ("VoiceCatalogService.cs", 600),
            ("BenchmarkService.cs", 600),
            ("DaemonStatusService.cs", 600),
            ("DaemonServer.cs", 500),
        };

        foreach (var (file, maxLoc) in limits)
        {
            string full = Path.Combine(daemonDir, file);
            Assert.True(File.Exists(full), $"Expected M2 file '{file}' to exist.");
            int loc = File.ReadAllLines(full).Length;
            Assert.True(loc <= maxLoc, $"M2 file '{file}' has {loc} LOC, exceeding budget {maxLoc}.");
        }

        string serverSrc = File.ReadAllText(Path.Combine(daemonDir, "DaemonServer.cs"));
        Assert.Contains("public sealed class DaemonServer", serverSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("partial class DaemonServer", serverSrc, StringComparison.Ordinal);

        string statusSrc = File.ReadAllText(Path.Combine(daemonDir, "DaemonStatusService.cs"));
        Assert.Contains("new InlineProgress<UpdateProgress>", statusSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("new Progress<", statusSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IpcListener_Bind_sets_0700_dir_and_0600_socket_and_enforces_line_cap()
    {
        string sockRoot = Path.Combine(_root, "sock");
        Directory.CreateDirectory(sockRoot);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", sockRoot);

        var events = new EventBroadcaster(_ => { });
        using var ipc = new IpcListener(
            events,
            req => new Response { Ok = true, Notice = $"echo:{req.Text}" },
            (_, _, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            (_, _) => Task.FromResult(Response.Success()),
            (_, _, _) => Task.CompletedTask,
            () => null,
            () => new StatusPayload(SpeechState.Idle, false, false, "M1", "en", "test", null, null, null),
            () => null,
            () => { },
            _ => { })
        {
            MaxRequestChars = 128,
        };

        ipc.Bind();
        string sockPath = Protocol.SocketPath();
        string sockDir = Path.GetDirectoryName(sockPath)!;
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(sockDir));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(sockPath));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = ipc.RunAsync(cts.Token);

        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync("{\"verb\":\"speak\",\"text\":\"" + new string('a', 256) + "\"}");
            var tooBig = Protocol.TryDecode<Response>((await reader.ReadLineAsync(cts.Token))!);
            Assert.NotNull(tooBig);
            Assert.False(tooBig!.Ok);
            Assert.Contains("too large", tooBig.Error ?? "", StringComparison.OrdinalIgnoreCase);

            await writer.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Status, Text = "ok" }));
            var valid = Protocol.TryDecode<Response>((await reader.ReadLineAsync(cts.Token))!);
            Assert.NotNull(valid);
            Assert.True(valid!.Ok);
            Assert.Equal("echo:ok", valid.Notice);
        }

        cts.Cancel();
        await runTask;
    }

    [Fact]
    public async Task EventBroadcaster_tracks_UiFocused_and_clears_on_disconnect_and_drops_slow_subscriber()
    {
        var logs = new ConcurrentQueue<string>();
        var events = new EventBroadcaster(msg => logs.Enqueue(msg));
        int attachChanges = 0;
        events.UiAttachedChanged += () => Interlocked.Increment(ref attachChanges);

        string sockRoot = Path.Combine(_root, "evsock");
        Directory.CreateDirectory(sockRoot);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", sockRoot);

        using var ipc = new IpcListener(
            events,
            _ => Response.Success(),
            (_, _, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            (_, _) => Task.FromResult(Response.Success()),
            (_, _, _) => Task.CompletedTask,
            () => null,
            () => new StatusPayload(SpeechState.Idle, false, false, "M1", "en", "test", null, null, null),
            () => null,
            () => { },
            _ => { });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = ipc.RunAsync(cts.Token);
        string sockPath = Protocol.SocketPath();
        while (!File.Exists(sockPath)) await Task.Delay(10, cts.Token);

        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var r = new StreamReader(ns, Encoding.UTF8);
            await using var w = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await w.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Subscribe,
                ClientKind = Request.ClientKindUi,
                ClientPid = 98765,
                UiFocused = true,
            }));
            var snapLine = await r.ReadLineAsync(cts.Token);
            Assert.NotNull(snapLine);
            Assert.True(events.UiAttached);
            Assert.True(events.IsOwnUiPid(98765));
            Assert.True(events.UiFocused);

            events.RaiseWindow();
            var winLine = await r.ReadLineAsync(cts.Token);
            Assert.Contains("windowRequested", winLine ?? "", StringComparison.OrdinalIgnoreCase);

            await w.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Subscribe, UiFocused = false }));
            Assert.True(SpinWait.SpinUntil(() => !events.UiFocused, TimeSpan.FromSeconds(2)));
        }

        Assert.True(SpinWait.SpinUntil(
            () => !events.UiAttached && !events.UiFocused && !events.IsOwnUiPid(98765) && Volatile.Read(ref attachChanges) >= 2,
            TimeSpan.FromSeconds(3)));

        cts.Cancel();
        await runTask;

        // Slow subscriber whose writer blocks (unable to drain the 1024-line queue) is evicted and aborted.
        using var slowStream = new BlockingEventStream();
        using var slowReader = new StreamReader(slowStream, Encoding.UTF8, leaveOpen: true);
        var slowBounded = new IpcListener.BoundedLineReader(slowReader);
        await using var slowWriter = new StreamWriter(slowStream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var slowSubCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var slowServeTask = events.ServeSubscriberAsync(
            Guid.NewGuid(),
            slowWriter,
            slowBounded,
            IpcListener.MaxSubscriberLineChars,
            new Request
            {
                Verb = RequestVerb.Subscribe,
                ClientKind = Request.ClientKindUi,
                ClientPid = 54321,
                UiFocused = true,
            },
            () => new StatusPayload(SpeechState.Idle, false, false, "M1", "en", "test", null, null, null),
            slowSubCts.Token);

        await slowStream.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(events.UiAttached);
        Assert.True(events.UiFocused);
        Assert.True(events.IsOwnUiPid(54321));

        for (int i = 0; i < 1100; i++)
            events.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.WordBoundary, SourceOffset = i });

        Assert.False(events.UiAttached);
        Assert.False(events.UiFocused);
        Assert.False(events.IsOwnUiPid(54321));
        await slowServeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(slowStream.WriteTokenCancelled);
        Assert.Contains(logs, l => l.Contains("dropped", StringComparison.OrdinalIgnoreCase) && l.Contains("1024", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UtteranceCoordinator_SentenceTarget_and_Stop_preempts_in_flight_cold_load()
    {
        Assert.Equal(7, UtteranceCoordinator.SentenceTarget("First. Second. Third.", 0, idle: false, skip: 1));
        Assert.Null(UtteranceCoordinator.SentenceTarget("First. Second.", 0, idle: true, skip: 0));

        var cfg = new HostConfig(Data, Models);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        bool aborted = false;

        var provider = new BlockingColdProvider(entered, release, () => aborted = true);
        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers: [provider]);
        using var sink = new StubSink();
        using var session = new SpeechSession(engines, sink, cfg.SessionOptions);
        var status = new DaemonStatusService(
            new DaemonOptions(Version: "test"), cfg, session, engines, null,
            new DiagnosticsTracker(), new object(), new object());
        var coord = new UtteranceCoordinator(
            new DaemonOptions(Version: "test"), cfg, session, new NullSelectionSource(),
            null, engines, new ClientDisplay(), status, new object(), new object());

        var speakTask = Task.Run(() => coord.Speak(new Request { Verb = RequestVerb.Speak, Voice = "supertonic:M1", Text = "Hello world." }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(coord.IsLoading);

        long epochBeforeStop = coord.UtteranceEpoch;
        var stopReply = coord.Stop();
        Assert.True(stopReply.Ok);
        Assert.True(coord.UtteranceEpoch > epochBeforeStop);

        release.Set();
        var speakReply = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(speakReply.Ok);
        Assert.Equal(ToggleAction.Ignored, speakReply.Action);
        Assert.False(aborted);
    }

    [Fact]
    public async Task RenderService_PlanRender_and_binary_json_parity()
    {
        var cfg = new HostConfig(Data, Models);
        var fragments = SsmlDocument.TryParse("<speak>Hello<break time=\"100ms\"/><mark name=\"m1\"/>world.</speak>", out var parsed)
            ? parsed : [];
        var steps = DaemonServer.PlanRender(cfg, fragments, cfg.SessionOptions, new Request { Verb = RequestVerb.Render });
        Assert.Contains(steps, s => s.SilenceMs == 100);
        Assert.Contains(steps, s => s.Mark == "m1");
        Assert.Contains(steps, s => s.Text is not null);

        string sockRoot = Path.Combine(_root, "rsock");
        Directory.CreateDirectory(sockRoot);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", sockRoot);

        using var synth = new StubSynth(22050);
        using var sink = new StubSink();
        using var session = new SpeechSession(synth, sink, cfg.SessionOptions);
        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false, providers: [new TestSupertonicProvider(synth)]);
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), cfg, engines, session, engines: engines);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = server.RunAsync(cts.Token);
        string sockPath = Protocol.SocketPath();
        while (!File.Exists(sockPath)) await Task.Delay(10, cts.Token);

        int jsonSamples = 0;
        using (var c1 = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await c1.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
            await using var ns = new NetworkStream(c1, ownsSocket: false);
            using var r = new StreamReader(ns, Encoding.UTF8);
            await using var w = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
            await w.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                Text = "Hello world.",
                Voice = "supertonic:M1",
                BinaryAudio = false,
            }));
            while (true)
            {
                var resp = Protocol.TryDecode<Response>((await r.ReadLineAsync(cts.Token))!);
                Assert.NotNull(resp);
                Assert.True(resp!.Ok, resp.Error);
                if (resp.Audio!.Pcm is { } b64)
                    jsonSamples += Convert.FromBase64String(b64).Length / 2;
                if (resp.Audio.Final) break;
            }
        }

        int binSamples = 0;
        using (var c2 = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await c2.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token);
            await using var ns = new NetworkStream(c2, ownsSocket: false);
            await using var w = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
            await w.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                Text = "Hello world.",
                Voice = "supertonic:M1",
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

        Assert.True(jsonSamples > 0);
        Assert.Equal(jsonSamples, binSamples);

        cts.Cancel();
        await runTask;
    }

    private sealed class BlockingEventStream : Stream
    {
        private readonly TaskCompletionSource _writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeTokenCancelled;

        public Task WriteEntered => _writeEntered.Task;
        public bool WriteTokenCancelled => Volatile.Read(ref _writeTokenCancelled) != 0;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (WriteTokenCancelled || !cancellationToken.CanBeCanceled)
                return;

            _writeEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _writeTokenCancelled, 1);
                throw;
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class TestSupertonicProvider(ISynthesizer synth, bool supportsBenchmark = false) : IEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Supertonic;
        public bool DeferSampleRateOnStartup => false;
        public bool OwnsInstances => true;
        public bool OwnsVoice(VoiceId voice) => voice.Engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified;
        public string SlotKey(VoiceId voice, string? precision) => $"supertonic:{voice.Bare}";
        public int EstimatedRamMb(VoiceId voice, string? precision) => 100;
        public ISynthesizer Create(VoiceId voice, string? precision) => synth;
        public bool SupportsBenchmark => supportsBenchmark;
        public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider) => synth;
    }

    [Fact]
    public async Task VoiceCatalogService_and_BenchmarkService_preserve_measurement_state_guards()
    {
        var cfg = new HostConfig(Data, Models);
        string piperDir = Path.Combine(Models, "piper", "en_US-lessac-medium");
        Directory.CreateDirectory(piperDir);
        File.WriteAllText(Path.Combine(piperDir, "en_US-lessac-medium.onnx"), "fake");
        File.WriteAllText(Path.Combine(piperDir, "en_US-lessac-medium.onnx.json"),
            """{"audio":{"sample_rate":22050,"quality":"medium"},"espeak":{"voice":"en-us"},"inference":{"noise_scale":0.667,"length_scale":1,"noise_w":0.8},"phoneme_id_map":{"_":[0]},"num_speakers":1}""");

        using var synth = new StubSynth(22050);
        using var sink = new StubSink();
        using var session = new SpeechSession(synth, sink, cfg.SessionOptions);
        var utteranceGate = new object();
        var configGate = new object();
        var status = new DaemonStatusService(
            new DaemonOptions(Version: "test"), cfg, session, null, null,
            new DiagnosticsTracker(), utteranceGate, configGate);

        bool benchmarking = false;
        string? benchVoice = null;
        var voices = new VoiceCatalogService(
            cfg, session, null, null, status, utteranceGate, configGate,
            () => benchmarking, () => benchmarking, () => benchVoice, () => null);

        voices.SetCatalogForTest(new PiperCatalog());
        voices.SetKokoroCatalogForTest(new KokoroCatalog());
        voices.SetPhononCatalogForTest(new PhononCatalog());
        voices.SetBlueTtsCatalogForTest(new BlueTtsCatalog());
        voices.SetSupertonicManifestForTest(new Manifest());

        var listResp = voices.Voices();
        Assert.True(listResp.Ok);
        Assert.Contains(listResp.Voices!.Installed, v => v.Id == "piper:en_US-lessac-medium");

        benchmarking = true;
        benchVoice = "piper:en_US-lessac-medium";
        var blockedRemove = voices.VoiceRemove(new Request { Verb = RequestVerb.VoiceRemove, Voice = "piper:en_US-lessac-medium" });
        Assert.False(blockedRemove.Ok);
        Assert.Contains("benchmarked", blockedRemove.Error ?? "", StringComparison.OrdinalIgnoreCase);
        benchmarking = false;

        // BenchmarkService cancellation during active sweep persists Cancelled in measurement-state.json.
        using var enteredSweep = new ManualResetEventSlim(false);
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var benchSynth = new StubSynth(22050, onSynth: ct =>
        {
            enteredSweep.Set();
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            ct.ThrowIfCancellationRequested();
        });
        using var benchEngines = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false,
            providers: [new TestSupertonicProvider(benchSynth, supportsBenchmark: true)]);
        var benchSvc = new BenchmarkService(
            new DaemonOptions(Version: "test"), cfg, session, benchEngines, null, status, utteranceGate, configGate);

        using var benchStream = new MemoryStream();
        await using var benchWriter = new StreamWriter(benchStream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var benchTask = benchSvc.BenchmarkAsync(
            benchWriter,
            new Request { Verb = RequestVerb.Benchmark, Voice = "supertonic:M1", Force = true },
            cancelCts.Token);

        Assert.True(enteredSweep.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(benchSvc.IsBenchmarking);
        Assert.True(benchSvc.IsSweepActive);
        cancelCts.Cancel();

        await benchTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(benchSvc.IsBenchmarking);
        Assert.False(benchSvc.IsSweepActive);

        var stateDoc = MeasurementStateStore.Load(Path.Combine(Data, MeasurementStateStore.FileName));
        Assert.True(stateDoc.Voices.TryGetValue("supertonic:M1", out var cancelledRec));
        Assert.Equal(MeasurementStatus.Cancelled, cancelledRec!.Status);

        // BenchmarkSnapshot reports Applied=true when provider/threads match and not stale.
        var machine = MachineFacts.Current(Models, 5, "supertonic:M1", "en", engine: "supertonic", precision: "fp32");
        var prof = new BenchmarkProfile(
            CpuBudget.Auto, ExecutionProviders.Cpu, DateTime.UtcNow.ToString("O"), machine,
            [new BenchmarkRow("auto", CpuBudget.Auto, ExecutionProviders.Cpu, 10, 0.2, 1, 0.2)],
            [], 1.0);
        var snap = BenchmarkService.BenchmarkSnapshot(prof, new ExecutionDecision(CpuBudget.Auto, ExecutionProviders.Cpu, "ok", true), machine);
        Assert.NotNull(snap);
        Assert.True(snap!.Applied);
    }
}
