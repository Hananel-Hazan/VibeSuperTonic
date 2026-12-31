using System.Collections.Concurrent;
using System.Diagnostics;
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
public sealed class DaemonColdLoadConcurrencyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-coldload-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");
    private string SocketDir => Path.Combine(_root, "sock");

    public DaemonColdLoadConcurrencyTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
        Directory.CreateDirectory(SocketDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_root, recursive: true); } catch { }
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

    private HostConfig LoadedConfig()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        return config;
    }

    private sealed class NoDevice(int sampleRate = 24000) : IAudioSink
    {
        public int SampleRate => sampleRate;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class CountingSynth(int sampleRate = 22050, Action<string>? onSynthesize = null) : ISynthesizer
    {
        private int _synthCalls;
        private int _disposed;
        public int SynthCalls => Volatile.Read(ref _synthCalls);
        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public int SampleRate { get; } = sampleRate;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            onSynthesize?.Invoke(text);
            Interlocked.Increment(ref _synthCalls);
            return new short[SampleRate / 10];
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    }

    [Fact]
    public async Task Status_and_Stop_complete_under_50ms_during_500ms_cold_onnx_load()
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice);
        var config = LoadedConfig();

        using var entered = new ManualResetEventSlim();
        var piperSynth = new CountingSynth(22050);
        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        using var engines = TestRegistryFactory.Create(
            new CountingSynth(44100),
            config.PiperVoices,
            _ =>
            {
                entered.Set();
                Thread.Sleep(500);
                return piperSynth;
            },
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, engines: engines);

        // Warm JIT paths once before timing Status/Stop under contention.
        Assert.True(server.Invoke(new Request { Verb = RequestVerb.Status }).Ok);
        Assert.True(server.Invoke(new Request { Verb = RequestVerb.Stop }).Ok);

        var speakTask = Task.Run(() => server.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Voice = $"piper:{piperVoice}",
            Text = "Cold load concurrency test.",
        }));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        var swStatus = Stopwatch.StartNew();
        var statusReply = server.Invoke(new Request { Verb = RequestVerb.Status });
        swStatus.Stop();
        Assert.True(statusReply.Ok);
        Assert.True(
            swStatus.ElapsedMilliseconds < 50,
            $"Status took {swStatus.ElapsedMilliseconds} ms while cold ONNX load ran off _utteranceGate");

        var swStop = Stopwatch.StartNew();
        var stopReply = server.Invoke(new Request { Verb = RequestVerb.Stop });
        swStop.Stop();
        Assert.True(stopReply.Ok);
        Assert.True(
            swStop.ElapsedMilliseconds < 50,
            $"Stop took {swStop.ElapsedMilliseconds} ms while cold ONNX load ran off _utteranceGate");

        var speakReply = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(speakReply.Ok);
        Assert.Equal(ToggleAction.Ignored, speakReply.Action);
        Assert.Equal(0, piperSynth.SynthCalls);
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("Toggle")]
    [InlineData("Shutdown")]
    public async Task Stale_utterance_epoch_preempted_during_cold_load_cancels_cleanly_without_speaking(string preemptVerb)
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice);
        var config = LoadedConfig();

        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var piperSynth = new CountingSynth(22050);
        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        using var engines = TestRegistryFactory.Create(
            new CountingSynth(44100),
            config.PiperVoices,
            _ =>
            {
                entered.Set();
                proceed.Wait(TimeSpan.FromSeconds(10));
                return piperSynth;
            },
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, engines: engines);

        long initialEpoch = server.UtteranceEpoch;
        var speakTask = Task.Run(() => server.Invoke(new Request
        {
            Verb = RequestVerb.Toggle,
            Voice = $"piper:{piperVoice}",
            Text = "Preempted cold utterance.",
        }));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        long epochDuringLoad = server.UtteranceEpoch;
        Assert.True(epochDuringLoad > initialEpoch);

        Response preemptReply = preemptVerb switch
        {
            "Stop" => server.Invoke(new Request { Verb = RequestVerb.Stop }),
            "Toggle" => await Task.Run(async () =>
            {
                await Task.Delay(ToggleGate.DefaultDebounceMs + 30);
                return server.Invoke(new Request { Verb = RequestVerb.Toggle, Text = "Unused" });
            }),
            "Shutdown" => server.Invoke(new Request { Verb = RequestVerb.Shutdown }),
            _ => throw new ArgumentOutOfRangeException(nameof(preemptVerb)),
        };

        Assert.True(preemptReply.Ok, preemptReply.Error);
        if (preemptVerb == "Toggle")
            Assert.Equal(ToggleAction.Stop, preemptReply.Action);

        Assert.True(
            server.UtteranceEpoch > epochDuringLoad,
            $"Expected UtteranceEpoch to advance on {preemptVerb} preemption");

        proceed.Set();
        var speakReply = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(speakReply.Ok);
        Assert.Equal(ToggleAction.Ignored, speakReply.Action);
        Assert.Equal(0, piperSynth.SynthCalls);
        Assert.Equal(SpeechState.Idle, session.State);
    }

    [Fact]
    public async Task LoadingSlot_prevents_concurrent_Toggle_and_Read_from_both_observing_Idle_during_cold_load()
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice);
        var config = LoadedConfig();

        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var piperSynth = new CountingSynth(22050);
        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        using var engines = TestRegistryFactory.Create(
            new CountingSynth(44100),
            config.PiperVoices,
            _ =>
            {
                entered.Set();
                proceed.Wait(TimeSpan.FromSeconds(10));
                return piperSynth;
            },
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, engines: engines);

        const string text = "Concurrent cold-load guard.";
        var firstToggle = Task.Run(() => server.Invoke(new Request
        {
            Verb = RequestVerb.Toggle,
            Voice = $"piper:{piperVoice}",
            Text = text,
        }));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(server.IsBusyForUpdate);

        // Concurrent Speak while _loadingSlot is active must see Preparing (busy), not Idle.
        var concurrentSpeak = server.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Voice = "M1",
            Text = "Should be refused as busy",
        });
        Assert.False(concurrentSpeak.Ok);
        Assert.Contains("Preparing", concurrentSpeak.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // Wait past debounce so second Toggle evaluates EffectiveSpeechStateLocked() -> Preparing -> Stop.
        await Task.Delay(ToggleGate.DefaultDebounceMs + 30);
        long epochBeforeSecondToggle = server.UtteranceEpoch;
        var secondToggle = server.Invoke(new Request
        {
            Verb = RequestVerb.Toggle,
            Voice = $"piper:{piperVoice}",
            Text = text,
        });
        Assert.True(secondToggle.Ok);
        Assert.Equal(ToggleAction.Stop, secondToggle.Action);
        Assert.True(server.UtteranceEpoch > epochBeforeSecondToggle);

        proceed.Set();
        var firstReply = await firstToggle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(firstReply.Ok);
        Assert.Equal(ToggleAction.Ignored, firstReply.Action);
        Assert.Equal(0, piperSynth.SynthCalls);
    }

    private sealed class FixedSelectionSource(string text) : ISelectionSource
    {
        public SelectionResult Capture(string? display = null) => SelectionResult.Captured(text);
    }

    [Fact]
    public async Task Same_selection_Read_during_cold_load_stops_and_advances_UtteranceEpoch()
    {
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice);
        var config = LoadedConfig();

        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var piperSynth = new CountingSynth(22050);
        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        const string selectionText = "Same selection pressed twice during cold load.";
        var selection = new FixedSelectionSource(selectionText);

        using var engines = TestRegistryFactory.Create(
            new CountingSynth(44100),
            config.PiperVoices,
            _ =>
            {
                entered.Set();
                proceed.Wait(TimeSpan.FromSeconds(10));
                return piperSynth;
            },
            idle,
            _ => { });
        using var session = sessionRef = new SpeechSession(engines, new NoDevice(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, selection, engines: engines);

        var firstRead = Task.Run(() => server.Invoke(new Request
        {
            Verb = RequestVerb.Read,
            Voice = $"piper:{piperVoice}",
        }));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        await Task.Delay(ToggleGate.DefaultDebounceMs + 30);

        long epochBeforeStop = server.UtteranceEpoch;
        var secondRead = server.Invoke(new Request
        {
            Verb = RequestVerb.Read,
            Voice = $"piper:{piperVoice}",
        });

        Assert.True(secondRead.Ok);
        Assert.Equal(ToggleAction.Stop, secondRead.Action);
        Assert.True(server.UtteranceEpoch > epochBeforeStop);

        proceed.Set();
        var firstReply = await firstRead.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(firstReply.Ok);
        Assert.Equal(ToggleAction.Ignored, firstReply.Action);
        Assert.Equal(0, piperSynth.SynthCalls);
    }

    private sealed class HookedEngineProvider(
        IEngineProvider inner,
        Action onSlotActivated) : IEngineProvider
    {
        public VoiceEngine Engine => inner.Engine;
        public EngineDescriptor Descriptor => inner.Descriptor;
        public string Key => inner.Key;
        public bool OwnsVoice(VoiceId voice) => inner.OwnsVoice(voice);
        public bool IsInstalled => inner.IsInstalled;
        public int UnqualifiedPriority => inner.UnqualifiedPriority;
        public bool OwnsFallbackUnqualified => inner.OwnsFallbackUnqualified;
        public bool DeferSampleRateOnStartup => inner.DeferSampleRateOnStartup;
        public bool SharesSingleSlot => inner.SharesSingleSlot;
        public string SlotKey(VoiceId voice, string? precision) => inner.SlotKey(voice, precision);
        public int EstimatedRamMb(VoiceId voice, string? precision) => inner.EstimatedRamMb(voice, precision);
        public int KnownSampleRate(VoiceId voice) => inner.KnownSampleRate(voice);
        public bool SupportsStreaming => inner.SupportsStreaming;
        public bool OwnsInstances => inner.OwnsInstances;
        public ISynthesizer Create(VoiceId voice, string? precision) => inner.Create(voice, precision);
        public bool TryUnloadExternal() => inner.TryUnloadExternal();
        public bool TryUnloadExternal(Func<bool>? canUnload) => inner.TryUnloadExternal(canUnload);
        public bool IsExternalResident() => inner.IsExternalResident();
        public int ExternalResidentRamMb => inner.ExternalResidentRamMb;
        public int ExternalEstimatedRamMb => inner.ExternalEstimatedRamMb;
        public string ExternalResidentName => inner.ExternalResidentName;
        public bool UsesExternalResource(VoiceId voice) => inner.UsesExternalResource(voice);
        public void InvalidateStore() => inner.InvalidateStore();
        public string? ResolveEffectivePrecision(string? requestedPrecision) => inner.ResolveEffectivePrecision(requestedPrecision);
        public string? ResolveRepresentativeVoice(string? preferredVoice = null) => inner.ResolveRepresentativeVoice(preferredVoice);
        public string? LanguageForVoice(string voiceId) => inner.LanguageForVoice(voiceId);
        public SynthesisOptions? BuildSynthesisOptions(
            string bareVoice, string? language, float speedOrRate, int totalStep,
            float cfgScale, float silenceSeconds, string? precision) =>
            inner.BuildSynthesisOptions(bareVoice, language, speedOrRate, totalStep, cfgScale, silenceSeconds, precision);
        public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(WarmupContext context) =>
            inner.BuildStartupWarmupSteps(context);
        public bool OnPostInstall(string voiceId, Action<string>? progress = null, Func<bool, IDisposable?>? pinExternal = null) =>
            inner.OnPostInstall(voiceId, progress, pinExternal);
        public void OnBeforeRemove(string voiceId) => inner.OnBeforeRemove(voiceId);
        public void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth) =>
            inner.OnAfterRemove(voiceId, residentSlotSynth);
        public void OnSlotActivated(string? bareVoice, ISynthesizer synth, Func<bool, IDisposable?>? pinSlotAndExternal)
        {
            inner.OnSlotActivated(bareVoice, synth, pinSlotAndExternal);
            onSlotActivated();
        }
        public void WarmSlotAfterPreload(string? bareVoice, ISynthesizer innerSynth, CancellationToken token) =>
            inner.WarmSlotAfterPreload(bareVoice, innerSynth, token);
        public void DrainBackgroundWork(TimeSpan timeout) => inner.DrainBackgroundWork(timeout);
        public ExecutionDecision? ResolveExecution(string? precision) => inner.ResolveExecution(precision);
        public int ResolveInterOpThreads() => inner.ResolveInterOpThreads();
        public bool SupportsBenchmark => inner.SupportsBenchmark;
        public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider) =>
            inner.CreateForBenchmark(voice, precision, intraOpThreads, provider);
    }

    [Fact]
    public async Task Concurrent_RenderAsync_during_FinishUtteranceLaunch_gap_does_not_evict_or_hijack_spoken_engine()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", SocketDir);
        const string piperVoice = "en_US-lessac-medium";
        InstallPiperVoice(piperVoice, sampleRate: 22050);
        var config = LoadedConfig();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var errors = new ConcurrentQueue<string>();
        var renderCompleted = false;
        int piperBuilds = 0;
        int hookFired = 0;

        EngineRegistry? enginesRef = null;
        SpeechSession? sessionRef = null;
        Func<SpeechStateProbe> idle = () =>
            sessionRef?.State == SpeechState.Idle ? SpeechStateProbe.Idle : SpeechStateProbe.Busy;

        VoiceEngine? engineAtSpeakPreparing = null;
        string? voiceAtSpeakPreparing = null;
        int rateAtSpeakPreparing = 0;

        VoiceEngine? engineDuringSynth = null;
        string? voiceDuringSynth = null;
        int rateDuringSynth = 0;

        var supertonicSynth = new CountingSynth(44100);
        var builtPiperSynths = new List<CountingSynth>();
        int spokenSynthCalls = 0;
        const string spokenText = "Spoken utterance must keep Piper pinned and active.";

        var basePiper = new PiperEngineProvider(
            config.PiperVoices,
            _ =>
            {
                Interlocked.Increment(ref piperBuilds);
                var synth = new CountingSynth(22050, onSynthesize: text =>
                {
                    if (!text.Contains("Spoken utterance", StringComparison.Ordinal))
                        return;
                    Interlocked.Increment(ref spokenSynthCalls);
                    engineDuringSynth = enginesRef!.ActiveEngine;
                    voiceDuringSynth = enginesRef.ActiveVoice;
                    rateDuringSynth = enginesRef.SampleRate;
                });
                lock (builtPiperSynths) builtPiperSynths.Add(synth);
                return synth;
            },
            _ => { });

        var hookedPiper = new HookedEngineProvider(basePiper, () =>
        {
            if (Interlocked.Exchange(ref hookFired, 1) != 0)
                return;

            // Deterministically fire a concurrent RenderAsync for a different engine ("M1", 44100 Hz)
            // before FinishUtteranceLaunch enters Phase 3 (_utteranceGate) while _session.State == Idle.
            Task.Run(async () =>
            {
                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                client.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
                await using var stream = new NetworkStream(client, ownsSocket: false);
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                using var reader = new StreamReader(stream);

                await writer.WriteLineAsync(Protocol.Encode(new Request
                {
                    Verb = RequestVerb.Render,
                    Voice = "M1",
                    Text = "Concurrent render on Supertonic.",
                }));

                while (await reader.ReadLineAsync(cts.Token) is { } line)
                {
                    var resp = Protocol.TryDecode<Response>(line);
                    Assert.NotNull(resp);
                    Assert.True(resp.Ok, resp.Error);
                    if (resp.Audio?.Final == true)
                    {
                        renderCompleted = true;
                        break;
                    }
                }
            }, cts.Token).GetAwaiter().GetResult();
        });

        // Budget 700 MB < Supertonic (650 MB) + Piper (180 MB) = 830 MB:
        // without an active EngineLease, RenderAsync's Select("M1", out lease) LRU-evicts Piper.
        using var engines = enginesRef = TestRegistryFactory.Create(
            supertonicSynth,
            config.PiperVoices,
            _ => throw new InvalidOperationException("Should be overridden by hookedPiper"),
            idle,
            _ => { },
            maxResidentModelMb: () => 700,
            startIdleTimer: false,
            extraProviders: hookedPiper);

        using var sink = new LazyAudioSink(44100, rate => new NoDevice(rate));
        using var session = sessionRef = new SpeechSession(engines, sink, new SpeechSessionOptions(PrimeMs: 10));
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.Error)
                errors.Enqueue(e.Message ?? "error");
            else if (e.Kind == SessionEventKind.StateChanged && e.State == SpeechState.Preparing)
            {
                engineAtSpeakPreparing = engines.ActiveEngine;
                voiceAtSpeakPreparing = engines.ActiveVoice;
                rateAtSpeakPreparing = engines.SampleRate;
            }
        };

        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, sink: sink, engines: engines);

        server.Bind();
        var serving = server.RunAsync(cts.Token);

        try
        {
            var speakReply = await Task.Run(() => server.Invoke(new Request
            {
                Verb = RequestVerb.Speak,
                Voice = $"piper:{piperVoice}",
                Text = spokenText,
            }), cts.Token);

            Assert.True(speakReply.Ok, speakReply.Error);
            Assert.NotEqual(ToggleAction.Ignored, speakReply.Action);

            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(renderCompleted, "Concurrent RenderAsync did not complete in the Phase 2 -> Phase 3 window");
            Assert.True(errors.IsEmpty, $"Unexpected session errors: {string.Join(" | ", errors)}");

            Assert.Equal(1, piperBuilds);
            var firstPiper = Assert.Single(builtPiperSynths);
            Assert.False(firstPiper.Disposed, "Piper slot was LRU-evicted/disposed during Phase 2 -> Phase 3 gap");
            Assert.Equal(1, spokenSynthCalls);
            Assert.Equal(1, supertonicSynth.SynthCalls);

            Assert.Equal(VoiceEngine.Piper, engineAtSpeakPreparing);
            Assert.Equal(piperVoice, voiceAtSpeakPreparing);
            Assert.Equal(22050, rateAtSpeakPreparing);

            Assert.Equal(VoiceEngine.Piper, engineDuringSynth);
            Assert.Equal(piperVoice, voiceDuringSynth);
            Assert.Equal(22050, rateDuringSynth);
            Assert.Equal(22050, sink.SampleRate);
        }
        finally
        {
            cts.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
    }
}
