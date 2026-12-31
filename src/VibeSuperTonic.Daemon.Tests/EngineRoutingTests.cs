using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Which engine speaks, and when it is allowed to change.
///
/// <para>Tested here rather than in Core.Tests because the rule lives in the
/// daemon: Core holds one <see cref="ISynthesizer"/> and is deliberately unaware
/// that there are two engines behind it.</para>
/// </summary>
public class EngineRoutingTests : IDisposable
{
    private readonly string _models = Path.Combine(
        Path.GetTempPath(), $"vst-engines-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_models, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// A voice directory with the two files the store requires. The .onnx is a
    /// placeholder: nothing here loads a graph, and the store's rule is about
    /// which files are present.
    /// </summary>
    private string InstallVoice(string id, int sampleRate = 22050)
    {
        string dir = Path.Combine(_models, PiperVoiceStore.FolderName, id);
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
        var curve = new PiperRateCalibration(
            [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)], "probe", DateTimeOffset.UtcNow);
        curve.TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _);
        return dir;
    }

    private sealed class FakeSynth(int sampleRate) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public int Renders { get; private set; }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            Renders++;
            return new short[16];
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    /// <summary>
    /// A synthesizer that cannot answer its own rate — which is what the
    /// Supertonic engine IS on a machine with no models, because it answers
    /// <c>SampleRate</c> by loading one.
    /// </summary>
    private sealed class UnloadableSynth : ISynthesizer
    {
        public int SampleRate =>
            throw new DirectoryNotFoundException(
                "ONNX model directory not found: /nope/models/onnx. Models download on first run.");

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            throw new DirectoryNotFoundException("ONNX model directory not found");

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void A_fresh_install_with_no_models_can_still_start_its_daemon()
    {
        // THE 0.2.11 REGRESSION, and the reason build/smoke-test.sh exists.
        //
        // The daemon calls Select at STARTUP to point itself at the default
        // voice. Select's fast path reads _current.SampleRate — described in its
        // own comment as "cheap, one directory stat and a dictionary lookup" —
        // and the Supertonic engine answers that question by loading the model.
        // With models/onnx absent it throws, and at startup there is no handler
        // between Select and Main: the daemon logged "starting anyway; speech
        // will fail until the models are downloaded" and then died.
        //
        // A fresh install could not start the daemon it needs in order to stop
        // being a fresh install. Every machine that had ever run this had models
        // on it, so nothing saw it until an empty directory did.
        //
        // A routing decision may fail. It may not throw.
        var log = new List<string>();
        using var router = Router(new UnloadableSynth(),
            _ => throw new Xunit.Sdk.XunitException("must not build Piper"),
            () => SpeechStateProbe.Idle, log);

        var selection = router.Select("M1");

        Assert.NotNull(selection.Error);
        Assert.Contains("not ready", selection.Error);
        // The reason survives to the message, so a user is told what is missing
        // rather than that something went wrong.
        Assert.Contains("Models download on first run", selection.Error);
        Assert.Contains(log, m => m.Contains("could not select"));
    }

    [Fact]
    public void The_default_voice_at_startup_is_asked_for_by_a_null_id()
    {
        // A press with no voice asks for null. (Program's startup now goes
        // through SelectAtStartup with HostConfig.ConfiguredVoice, which never
        // reads the rate for a Supertonic voice; see DaemonStartupTests.) It must
        // reach the same refusal rather than a NullReferenceException on the way.
        using var router = Router(new UnloadableSynth(),
            _ => throw new Xunit.Sdk.XunitException("must not build Piper"),
            () => SpeechStateProbe.Idle);

        var selection = router.Select(null);

        Assert.NotNull(selection.Error);
        Assert.Contains("(default)", selection.Error);
    }

    private EngineRegistry Router(
        ISynthesizer supertonic,
        Func<string, ISynthesizer> buildPiper,
        Func<SpeechStateProbe> idle,
        List<string>? log = null)
        => TestRegistryFactory.Create(supertonic, new PiperVoiceStore(_models), buildPiper, idle, m => log?.Add(m));

    [Fact]
    public void A_voice_that_is_not_installed_as_piper_stays_on_supertonic()
    {
        // "M1" is a Supertonic style, and so is any id the store has never heard
        // of. The store is the whole rule — there is no Engine setting that
        // could disagree with the voice.
        var supertonic = new FakeSynth(44100);
        using var router = Router(supertonic, _ => throw new Xunit.Sdk.XunitException("must not build Piper"),
            () => SpeechStateProbe.Idle);

        var selection = router.Select("M1");

        Assert.Null(selection.Error);
        Assert.Equal(44100, selection.SampleRate);
        Assert.Equal("supertonic", router.Engine);

        // Selecting another Supertonic voice while already on Supertonic does not swap engines.
        var sameEngine = router.Select("M2");
        Assert.False(sameEngine.Changed);
        Assert.Equal("supertonic", router.Engine);
    }

    [Fact]
    public void An_installed_piper_voice_routes_to_piper_and_reports_its_rate()
    {
        InstallVoice("en_US-lessac-medium", sampleRate: 22050);
        var supertonic = new FakeSynth(44100);
        using var router = Router(supertonic, _ => new FakeSynth(22050), () => SpeechStateProbe.Idle);

        var selection = router.Select("en_US-lessac-medium");

        Assert.True(selection.Changed);
        Assert.Equal(22050, selection.SampleRate);
        Assert.Equal("piper", router.Engine);
        Assert.Equal("en_US-lessac-medium", router.ActiveVoice);
        Assert.Equal(22050, router.SampleRate);
    }

    [Fact]
    public void A_half_finished_download_is_not_a_voice()
    {
        // Weights with no config, which is what an interrupted fetch leaves. It
        // must not shadow a Supertonic voice of the same name or claim to be
        // speakable — the failure would otherwise land at render time.
        string dir = Path.Combine(_models, PiperVoiceStore.FolderName, "en_US-half-medium");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "en_US-half-medium.onnx"), "partial");

        using var router = Router(new FakeSynth(44100),
            _ => throw new Xunit.Sdk.XunitException("must not build Piper"),
            () => SpeechStateProbe.Idle);

        Assert.Equal("supertonic", router.Select("M1").Error is null ? router.Engine : "");
        Assert.False(router.Select("en_US-half-medium").Changed);
        Assert.Equal("supertonic", router.Engine);
    }

    [Fact]
    public void The_engine_does_not_change_while_something_is_being_read()
    {
        // The same rule as the audio-device reconnect and the provider switch,
        // and sharper here: the engines do not share a sample rate, so a change
        // inside an utterance would play the remainder at the wrong speed as
        // well as putting every boundary permanently wrong.
        InstallVoice("en_US-lessac-medium");
        var state = SpeechStateProbe.Idle;
        using var router = Router(new FakeSynth(44100), _ => new FakeSynth(22050), () => state);
        Assert.Null(router.Select("M1").Error);
        state = SpeechStateProbe.Busy;

        var busy = router.Select("en_US-lessac-medium");

        Assert.True(busy.NeedsIdle);
        Assert.Null(busy.Error);            // not a failure — the caller may stop and ask again
        Assert.Equal("supertonic", router.Engine);
        Assert.Equal(44100, busy.SampleRate);

        state = SpeechStateProbe.Idle;
        Assert.True(router.Select("en_US-lessac-medium").Changed);
    }

    [Fact]
    public void A_voice_that_will_not_load_is_refused_rather_than_replaced()
    {
        // Speaking in another voice would be a hotkey that works and lies, which
        // is worse than one that says why it cannot.
        InstallVoice("en_US-lessac-medium");
        var log = new List<string>();
        using var router = Router(new FakeSynth(44100),
            _ => throw new FileNotFoundException("libespeak-ng.so is missing"),
            () => SpeechStateProbe.Idle, log);
        Assert.Null(router.Select("M1").Error);

        var selection = router.Select("en_US-lessac-medium");

        Assert.NotNull(selection.Error);
        Assert.Contains("en_US-lessac-medium", selection.Error);
        Assert.Contains("libespeak-ng", selection.Error);
        Assert.Equal("supertonic", router.Engine);
        Assert.Contains(log, m => m.Contains("could not load"));
    }

    [Fact]
    public void Renders_go_to_the_selected_engine()
    {
        InstallVoice("en_US-lessac-medium");
        var supertonic = new FakeSynth(44100);
        var piper = new FakeSynth(22050);
        using var router = Router(supertonic, _ => piper, () => SpeechStateProbe.Idle);

        router.Synthesize("before", new SupertonicOptions("M1", "en"));
        router.Select("en_US-lessac-medium");
        router.Synthesize("after", new PiperOptions("en_US-lessac-medium"));

        Assert.Equal(1, supertonic.Renders);
        Assert.Equal(1, piper.Renders);
    }

    [Fact]
    public void Going_back_to_supertonic_releases_the_piper_voice_and_says_so()
    {
        InstallVoice("en_US-lessac-medium");
        var log = new List<string>();
        using var router = Router(new FakeSynth(44100), _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, log);

        router.Select("en_US-lessac-medium");
        var back = router.Select("M1");

        Assert.True(back.Changed);
        Assert.Equal(44100, back.SampleRate);
        Assert.Equal(VoiceEngine.Supertonic, router.ActiveEngine);
        Assert.Contains(log, m => m.Contains("piper -> supertonic"));
    }

    [Fact]
    public void Disposing_the_registry_disposes_both_active_piper_and_loaded_supertonic()
    {
        // Supertonic now lives in EngineRegistry._slots (OwnsInstances => true) just like other engines.
        InstallVoice("en_US-lessac-medium");
        var supertonic = new TrackingSynth(44100);
        var piper = new TrackingSynth(22050);
        var router = Router(supertonic, _ => piper, () => SpeechStateProbe.Idle);

        router.Select("M1");
        router.Select("en_US-lessac-medium");
        router.Dispose();

        Assert.True(piper.Disposed);
        Assert.True(supertonic.Disposed);
    }

    // ------------------------------------------------------------------ #134

    [Fact]
    public void Voice_remove_of_active_piper_voice_with_force_unloads_it()
    {
        string root = Path.Combine(Path.GetTempPath(), $"vst-vr-{Guid.NewGuid():N}");
        try
        {
            string data = Path.Combine(root, "data");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(Path.Combine(_models, "onnx"));
            const string id = "en_US-lessac-medium";
            InstallVoice(id);
            File.WriteAllText(Path.Combine(data, "settings.json"), $$"""{ "VoiceId": "piper:{{id}}" }""");

            var config = new HostConfig(data, _models);
            config.Reload(force: true);

            var supertonic = new TrackingSynth(44100);
            var piper = new TrackingSynth(22050);
            using var router = Router(supertonic, _ => piper, () => SpeechStateProbe.Idle);
            using var session = new VibeSuperTonic.Core.Session.SpeechSession(
                router, new NoDevice(), new VibeSuperTonic.Core.Session.SpeechSessionOptions(PrimeMs: 10));
            using var server = new DaemonServer(
                new DaemonOptions(Version: "test"), config, router, session, engines: router);

            Assert.Equal("piper", router.Select(id).Error is null ? router.Engine : "");
            Assert.Equal(id, router.ActiveVoice);

            var removed = server.Invoke(new VibeSuperTonic.Core.Ipc.Request
            {
                Verb = VibeSuperTonic.Core.Ipc.RequestVerb.VoiceRemove,
                Voice = id,
                Force = true,
            });
            Assert.True(removed.Ok, removed.Error);
            Assert.Null(router.ActiveEngine);
            Assert.Null(router.ActiveVoice);
            Assert.True(SpinWait.SpinUntil(() => piper.Disposed, TimeSpan.FromSeconds(5)),
                "removed Piper voice was never unloaded/disposed");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class NoDevice : VibeSuperTonic.Core.Audio.IAudioSink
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

    [Fact]
    public void Unloading_the_active_piper_voice_disposes_it_clears_active_engine_and_allows_fresh_reload()
    {
        const string id = "en_US-lessac-medium";
        InstallVoice(id);
        int buildCount = 0;
        var builtSynths = new List<TrackingSynth>();
        using var router = Router(new UnloadableSynth(), _ =>
        {
            buildCount++;
            var s = new TrackingSynth(22050);
            builtSynths.Add(s);
            return s;
        }, () => SpeechStateProbe.Idle);

        Assert.True(router.Select(id).Changed);
        Assert.Equal("piper", router.Engine);
        Assert.Equal(id, router.ActiveVoice);

        Assert.True(router.UnloadVoice(id));
        Assert.Null(router.ActiveEngine);
        Assert.Null(router.ActiveVoice);
        Assert.True(SpinWait.SpinUntil(() => builtSynths[0].Disposed, TimeSpan.FromSeconds(5)));

        // Re-selecting builds a fresh instance instead of reusing the unloaded one.
        var reload = router.Select(id);
        Assert.True(reload.Changed);
        Assert.Equal(2, buildCount);

        // An active render lease defers disposal until the lease is disposed.
        Assert.Null(router.Select(id, out var lease).Error);
        Assert.NotNull(lease);
        Assert.True(router.UnloadVoice(id));
        Assert.False(builtSynths[1].Disposed);
        lease.Dispose();
        Assert.True(SpinWait.SpinUntil(() => builtSynths[1].Disposed, TimeSpan.FromSeconds(5)));
    }

    private sealed class TrackingSynth(int sampleRate) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public bool Disposed { get; private set; }
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) => [];
        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void UnloadVoice_accepts_qualified_piper_ids_and_rejects_supertonic_ids()
    {
        const string id = "en_US-lessac-medium";
        InstallVoice(id);
        using var router = Router(new UnloadableSynth(), _ => new TrackingSynth(22050), () => SpeechStateProbe.Idle);

        Assert.True(router.Select(id).Changed);
        Assert.True(router.UnloadVoice($"piper:{id}"));
        Assert.Null(router.ActiveEngine);

        Assert.True(router.Select(id).Changed);
        Assert.True(router.UnloadVoice($"  PIPER:{id}  "));
        Assert.Null(router.ActiveEngine);

        Assert.True(router.Select(id).Changed);
        Assert.False(router.UnloadVoice($"supertonic:{id}"));
        Assert.False(router.UnloadVoice("supertonic:M1"));
        Assert.Equal("piper", router.Engine);

        Assert.True(router.UnloadVoice(id));
        Assert.Null(router.ActiveEngine);
    }
}
