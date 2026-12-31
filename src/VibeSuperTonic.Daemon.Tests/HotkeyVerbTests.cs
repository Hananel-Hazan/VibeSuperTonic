using System.Collections.Concurrent;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Daemon.Tray;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// The keys batch 4B added (review items 92, 93, 95) as the daemon answers them,
/// and the tray notice that used to vanish on the Idle after it (item 42's open
/// end from batch 3).
/// </summary>
public sealed class HotkeyVerbTests : IDisposable
{
    private const string Three = "One is first. Two is second. Three is last.";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-keys-{Guid.NewGuid():N}");
    private readonly ClipboardSelection _selection = new();
    private readonly SpeechSession _session;
    private readonly DaemonServer _server;
    private readonly ConcurrentQueue<SessionEvent> _events = new();

    public HotkeyVerbTests()
    {
        string data = Path.Combine(_root, "data");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(models, "onnx"));

        var config = new HostConfig(data, models);
        config.Reload(force: true);
        var synth = new UntilCancelled();
        _session = new SpeechSession(synth, new Sink(), new SpeechSessionOptions(PrimeMs: 10));
        _session.Emitted += e => _events.Enqueue(e);
        _server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, _session, _selection);
    }

    public void Dispose()
    {
        _server.Dispose();
        _session.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private class Selection : ISelectionSource
    {
        public string Text { get; set; } = "";
        public SelectionResult Capture(string? display = null) => SelectionResult.Captured(Text);
    }

    private sealed class ClipboardSelection : Selection, IClipboardCapture
    {
        public string Clipboard { get; set; } = "";
        public SelectionResult CaptureClipboard(string? display) => SelectionResult.Captured(Clipboard);
    }

    private sealed class UntilCancelled : ISynthesizer
    {
        public int SampleRate => 24000;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            ct.ThrowIfCancellationRequested();
            return [];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class Sink : IAudioSink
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

    private Response Send(Request r) => _server.Invoke(r);

    private async Task UntilIdle()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_session.State != SpeechState.Idle && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(SpeechState.Idle, _session.State);
    }

    private int LastPreparingOffset() =>
        _events.Where(e => e.Kind == SessionEventKind.StateChanged && e.State == SpeechState.Preparing)
               .Last().SourceOffset ?? -1;

    // ---------------------------------------------------------------- item 93

    [Theory]
    // Reading, at the first sentence: next is the second, previous stays on the first.
    [InlineData(0, false, 1, 14)]
    [InlineData(0, false, -1, 0)]
    [InlineData(0, false, 0, 0)]
    // Heard part way into the second sentence: 0 restarts it, -1 is the first.
    [InlineData(20, false, 0, 14)]
    [InlineData(20, false, -1, 0)]
    [InlineData(20, false, 1, 29)]
    // In the last: nothing after it.
    [InlineData(35, false, 1, null)]
    public void A_sentence_skip_moves_from_the_sentence_being_heard(int position, bool idle, int skip, int? expected)
    {
        Assert.Equal(expected, DaemonServer.SentenceTarget(Three, position, idle, skip));
    }

    [Fact]
    public void After_the_reading_ended_back_one_is_the_last_sentence()
    {
        Assert.Equal(29, DaemonServer.SentenceTarget(Three, null, idle: true, skip: -1));
        Assert.Equal(14, DaemonServer.SentenceTarget(Three, null, idle: true, skip: -2));
        Assert.Null(DaemonServer.SentenceTarget(Three, null, idle: true, skip: 0));
        Assert.Null(DaemonServer.SentenceTarget(Three, null, idle: true, skip: 1));
    }

    /// <summary>
    /// Sentences, not render chunks: the session's chunker merges sentences under
    /// 100 characters, which would make "next" skip all three of these at once.
    /// </summary>
    [Fact]
    public void Short_sentences_are_not_merged_into_one_skip()
    {
        Assert.NotNull(DaemonServer.SentenceTarget(Three, 0, idle: false, skip: 2));
    }

    [Fact]
    public async Task Seek_by_sentence_restarts_the_reading_at_the_next_one()
    {
        Assert.True(Send(new Request { Verb = RequestVerb.Speak, Text = Three }).Ok);

        var r = Send(new Request { Verb = RequestVerb.Seek, Sentences = 1 });
        Assert.True(r.Ok, r.Error);
        Assert.Equal(14, LastPreparingOffset());

        var past = Send(new Request { Verb = RequestVerb.Seek, Sentences = 5 });
        Assert.False(past.Ok);
        Assert.Contains("no sentence after", past.Error);

        _session.Stop();
        await UntilIdle();

        var back = Send(new Request { Verb = RequestVerb.Seek, Sentences = -1 });
        Assert.True(back.Ok, back.Error);
        Assert.Equal(29, LastPreparingOffset());
        _session.Stop();
        await UntilIdle();
    }

    // ---------------------------------------------------------------- item 92

    [Fact]
    public async Task Pause_toggle_pauses_then_resumes_and_says_which()
    {
        var idle = Send(new Request { Verb = RequestVerb.PauseToggle });
        Assert.True(idle.Ok);
        Assert.Equal("nothing is being read", idle.Notice);

        Assert.True(Send(new Request { Verb = RequestVerb.Speak, Text = Three }).Ok);

        var paused = Send(new Request { Verb = RequestVerb.PauseToggle });
        Assert.Equal("paused", paused.Notice);
        Assert.True(_session.IsPaused);

        var resumed = Send(new Request { Verb = RequestVerb.PauseToggle });
        Assert.Equal("resumed", resumed.Notice);
        Assert.False(_session.IsPaused);

        _session.Stop();
        await UntilIdle();
    }

    [Fact]
    public async Task A_rate_step_is_held_clamped_reported_and_reaches_the_next_utterance()
    {
        Assert.True(Send(new Request { Verb = RequestVerb.Speak, Text = Three }).Ok);
        double baseline = _session.Options.StretchFactor;
        _session.Stop();
        await UntilIdle();

        var up = Send(new Request { Verb = RequestVerb.Rate, RateSteps = 1 });
        Assert.True(up.Ok, up.Error);
        Assert.Contains("1.10x", up.Notice);
        Assert.Equal(1, Send(new Request { Verb = RequestVerb.Status }).Status!.RateSteps);

        Assert.True(Send(new Request { Verb = RequestVerb.Speak, Text = Three }).Ok);
        Assert.Equal(baseline * 1.1, _session.Options.StretchFactor, 3);
        _session.Stop();
        await UntilIdle();

        Send(new Request { Verb = RequestVerb.Rate, RateSteps = 50 });
        Assert.Equal(Protocol.MaxRateSteps, Send(new Request { Verb = RequestVerb.Status }).Status!.RateSteps);

        Send(new Request { Verb = RequestVerb.Rate, RateSteps = 0, RateAbsolute = true });
        Assert.Null(Send(new Request { Verb = RequestVerb.Status }).Status!.RateSteps);
    }

    // ---------------------------------------------------------------- item 95

    [Fact]
    public async Task Read_clipboard_reads_the_clipboard_not_the_selection()
    {
        _selection.Text = "The selection.";
        _selection.Clipboard = "The clipboard.";

        var r = Send(new Request { Verb = RequestVerb.Read, Clipboard = true });
        Assert.True(r.Ok, r.Error);
        Assert.Equal("The clipboard.", _session.CurrentText);
        _session.Stop();
        await UntilIdle();
    }

    [Fact]
    public void A_source_that_cannot_read_the_clipboard_refuses_rather_than_reading_the_selection()
    {
        string data = Path.Combine(_root, "data2");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        var config = new HostConfig(data, models);
        config.Reload(force: true);
        var synth = new UntilCancelled();
        using var session = new SpeechSession(synth, new Sink(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session,
            new Selection { Text = "The selection." });

        var r = server.Invoke(new Request { Verb = RequestVerb.Read, Clipboard = true });
        Assert.False(r.Ok);
        Assert.Contains("cannot read the clipboard", r.Error);
        Assert.Null(session.CurrentText);
    }

    // ------------------------------------------------- item 42, the tray's end

    [Fact]
    public void A_notice_survives_the_idle_that_follows_until_the_next_press()
    {
        var tray = new TrayIcon(_ => Response.Success(), () => false, _ => { });

        tray.OnSessionEvent(SessionEvent.Preparing("   ", 0));
        tray.OnSessionEvent(SessionEvent.NoticeOf("nothing to read: the text has no speakable characters"));
        tray.OnSessionEvent(SessionEvent.Of(SessionEventKind.Finished));
        tray.OnSessionEvent(SessionEvent.Of(SpeechState.Idle));
        Assert.Contains("no speakable characters", tray.ToolTip());

        tray.OnSessionEvent(SessionEvent.Preparing("Hello there.", 0));
        Assert.DoesNotContain("no speakable characters", tray.ToolTip());
    }

    [Fact]
    public void An_error_survives_the_idle_too()
    {
        var tray = new TrayIcon(_ => Response.Success(), () => false, _ => { });
        tray.OnSessionEvent(SessionEvent.Preparing("Hello.", 0));
        tray.OnSessionEvent(SessionEvent.Error("synthesis failed: out of memory"));
        tray.OnSessionEvent(SessionEvent.Of(SpeechState.Idle));
        Assert.Contains("out of memory", tray.ToolTip());
    }

    [Fact]
    public async Task The_pause_row_shows_only_while_reading_and_sends_the_toggle()
    {
        var sent = new TaskCompletionSource<Request>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tray = new TrayIcon(r => { sent.TrySetResult(r); return Response.Success(); }, () => false, _ => { });
        var row = tray.Rows().Single(r => r.Id == 6);

        Assert.False(row.Visible!());
        tray.OnSessionEvent(SessionEvent.Preparing("Hello.", 0));
        Assert.True(row.Visible!());

        row.Click();
        Assert.Equal(RequestVerb.PauseToggle, (await sent.Task.WaitAsync(TimeSpan.FromSeconds(5))).Verb);
    }

    // ------------------------------------------------------------------ #133

    private sealed class CapturingSynth : ISynthesizer
    {
        private readonly ManualResetEventSlim _firstDone = new();
        private readonly ManualResetEventSlim _secondGate = new();
        public List<(string VoiceId, string Language, string Text)> Calls { get; } = [];
        public int SampleRate => 24000;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            var st = Assert.IsType<SupertonicOptions>(options);
            lock (Calls) Calls.Add((st.VoiceId, st.Language, text));
            if (Calls.Count == 1)
            {
                _firstDone.Set();
                var pcm = new short[24000];
                Array.Fill(pcm, (short)1000);
                return pcm;
            }
            _secondGate.Set();
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            ct.ThrowIfCancellationRequested();
            return [];
        }

        public void WaitFirstRendered() => Assert.True(_firstDone.Wait(TimeSpan.FromSeconds(5)));
        public void WaitSecondEntered() => Assert.True(_secondGate.Wait(TimeSpan.FromSeconds(5)));
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CountingSink(int sampleRate = 24000, int writeDelayMs = 0) : IAudioSink
    {
        private long _writtenFrames;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Interlocked.Read(ref _writtenFrames);
        public long LatencyUsec => 1000;
        public void Write(ReadOnlySpan<short> pcm)
        {
            if (writeDelayMs > 0) Thread.Sleep(writeDelayMs);
            Interlocked.Add(ref _writtenFrames, pcm.Length);
        }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class ImmediateSynth(int sampleRate = 24000) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            var pcm = new short[48000];
            Array.Fill(pcm, (short)1000);
            return pcm;
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task StepRate_preserves_per_utterance_voice_and_language()
    {
        string data = Path.Combine(_root, "data-rate-voice");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        var config = new HostConfig(data, models);
        config.Reload(force: true);

        var synth = new CapturingSynth();
        var sink = new CountingSink();
        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);

        Assert.True(server.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Text = "Alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu nu xi omicron pi rho sigma tau upsilon. " +
                   "One two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen twenty. " +
                   "Another long sentence here to guarantee multiple chunks past two hundred characters in HostConfig.",
            Voice = "M4",
            Language = "fr",
        }).Ok);

        // Wait until first boundary is emitted so LastBoundary != null even on unpatched code.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.LastBoundary is null && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.NotNull(session.LastBoundary);
        synth.WaitSecondEntered();

        var rate = server.Invoke(new Request { Verb = RequestVerb.Rate, RateSteps = 1 });
        Assert.True(rate.Ok, rate.Error);

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (synth.Calls.Count < 3 && DateTime.UtcNow < deadline) await Task.Delay(10);

        session.Stop();
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.State != SpeechState.Idle && DateTime.UtcNow < deadline) await Task.Delay(10);

        Assert.Contains(synth.Calls, c => c.VoiceId == "M4" && c.Language == "fr");
        // The restarted synthesis after Rate must still use M4 / fr, not M1 / en.
        var last = synth.Calls[^1];
        Assert.Equal("M4", last.VoiceId);
        Assert.Equal("fr", last.Language);

        // After finishing to Idle, active voice/language must be cleared so a default Speak uses M1 / en.
        int countBeforeDefault = synth.Calls.Count;
        Assert.True(server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Default again." }).Ok);
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (synth.Calls.Count <= countBeforeDefault && DateTime.UtcNow < deadline) await Task.Delay(10);
        session.Stop();
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.State != SpeechState.Idle && DateTime.UtcNow < deadline) await Task.Delay(10);

        Assert.Equal("M1", synth.Calls[^1].VoiceId);
        Assert.Equal("en", synth.Calls[^1].Language);
    }

    [Fact]
    public async Task StepRate_during_Preparing_restarts_at_CurrentStartOffset()
    {
        Assert.True(Send(new Request { Verb = RequestVerb.Seek, Text = Three, Offset = 14 }).Ok);
        Assert.Equal(SpeechState.Preparing, _session.State);
        Assert.Null(_session.LastBoundary);
        int preparingBefore = _events.Count(e => e.Kind == SessionEventKind.StateChanged && e.State == SpeechState.Preparing);

        var r = Send(new Request { Verb = RequestVerb.Rate, RateSteps = 2 });
        Assert.True(r.Ok, r.Error);

        int preparingAfter = _events.Count(e => e.Kind == SessionEventKind.StateChanged && e.State == SpeechState.Preparing);
        Assert.Equal(preparingBefore + 1, preparingAfter);
        Assert.Equal(14, LastPreparingOffset());
        Assert.Equal(1.21, _session.Options.StretchFactor, 2);

        _session.Stop();
        await UntilIdle();
    }

    [Fact]
    public async Task StepRate_while_paused_writes_zero_frames_before_resume()
    {
        string data = Path.Combine(_root, "data-paused-rate");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        var config = new HostConfig(data, models);
        config.Reload(force: true);

        for (int i = 0; i < 10; i++)
        {
            var synth = new ImmediateSynth();
            var sink = new CountingSink(writeDelayMs: 30);
            using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 10));
            using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);

            Assert.True(server.Invoke(new Request
            {
                Verb = RequestVerb.Speak,
                Text = "One is first. Two is second. Three is third. Four is fourth. Five is fifth.",
            }).Ok);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (session.State != SpeechState.Speaking && DateTime.UtcNow < deadline) await Task.Delay(5);
            Assert.Equal(SpeechState.Speaking, session.State);

            Assert.True(server.Invoke(new Request { Verb = RequestVerb.Pause }).Ok);
            Assert.True(session.IsPaused);

            // Capture IsPaused at the exact Preparing event of the restarted utterance and
            // WrittenFrames once the prior utterance reaches Idle so any write on the
            // restarted utterance is observed without Stop()'s teardown interfering.
            var preparingStates = new List<bool>();
            long framesAtIdle = -1;
            void OnEmitted(SessionEvent e)
            {
                if (e.Kind == SessionEventKind.StateChanged && e.State == SpeechState.Idle)
                    Volatile.Write(ref framesAtIdle, sink.WrittenFrames);
                else if (e.Kind == SessionEventKind.StateChanged && e.State == SpeechState.Preparing)
                    lock (preparingStates) preparingStates.Add(session.IsPaused);
            }
            session.Emitted += OnEmitted;
            try
            {
                var rate = server.Invoke(new Request { Verb = RequestVerb.Rate, RateSteps = 1 });
                Assert.True(rate.Ok, rate.Error);
                await Task.Delay(50);

                Assert.True(session.IsPaused);
                Assert.Contains(true, preparingStates);
                long baseline = Volatile.Read(ref framesAtIdle);
                Assert.True(baseline >= 0);
                Assert.Equal(baseline, sink.WrittenFrames);
            }
            finally
            {
                session.Emitted -= OnEmitted;
            }

            session.Stop();
            deadline = DateTime.UtcNow.AddSeconds(5);
            while (session.State != SpeechState.Idle && DateTime.UtcNow < deadline) await Task.Delay(5);
        }
    }

    // ------------------------------------------------------------------ #135

    [Fact]
    public async Task Speak_and_Toggle_return_engineNote_in_Response_Notice()
    {
        string data = Path.Combine(_root, "data-note");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        string piperDir = Path.Combine(models, "piper", "en_US-lessac-medium");
        Directory.CreateDirectory(piperDir);
        File.WriteAllText(Path.Combine(piperDir, "en_US-lessac-medium.onnx"), "not a graph");
        File.WriteAllText(Path.Combine(piperDir, "en_US-lessac-medium.onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        File.WriteAllText(Path.Combine(data, "settings.json"), """{ "EngineSpeed": 1.5 }""");
        var config = new HostConfig(data, models);
        config.Reload(force: true);

        var synth = new UntilCancelled();
        using var engines = TestRegistryFactory.Create(
            synth, config.PiperVoices, _ => new UntilCancelled(), () => SpeechStateProbe.Idle, _ => { });
        using var session = new SpeechSession(engines, new Sink(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session,
            new Selection { Text = "Hello." }, engines: engines);

        var speak = server.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Text = "Hello.",
            Voice = "piper:en_US-lessac-medium",
        });
        Assert.True(speak.Ok, speak.Error);
        Assert.Contains("has not been measured yet", speak.Notice);

        session.Stop();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.State != SpeechState.Idle && DateTime.UtcNow < deadline) await Task.Delay(10);
        await Task.Delay(200); // clear ToggleGate debounce window

        var toggle = server.Invoke(new Request
        {
            Verb = RequestVerb.Toggle,
            Voice = "piper:en_US-lessac-medium",
        });
        Assert.True(toggle.Ok, toggle.Error);
        Assert.Contains("has not been measured yet", toggle.Notice);

        session.Stop();
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.State != SpeechState.Idle && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    private sealed class GatedSeekSynth : ISynthesizer
    {
        private int _callNumber;
        private readonly ManualResetEventSlim _firstEntered = new();
        private readonly ManualResetEventSlim _secondEntered = new();
        private readonly ManualResetEventSlim _thirdEntered = new();
        public List<(string VoiceId, string Language, string Text)> Calls { get; } = [];
        public int SampleRate => 24000;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            var st = Assert.IsType<SupertonicOptions>(options);
            int n = Interlocked.Increment(ref _callNumber);
            lock (Calls) Calls.Add((st.VoiceId, st.Language, text));

            if (n == 1)
            {
                _firstEntered.Set();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                ct.ThrowIfCancellationRequested();
                return [];
            }

            if (n == 2) _secondEntered.Set();
            else if (n == 3) _thirdEntered.Set();

            var pcm = new short[2400];
            Array.Fill(pcm, (short)1000);
            return pcm;
        }

        public bool WaitFirstEntered() => _firstEntered.Wait(TimeSpan.FromSeconds(5));
        public bool WaitSecondEntered() => _secondEntered.Wait(TimeSpan.FromSeconds(5));
        public bool WaitThirdEntered() => _thirdEntered.Wait(TimeSpan.FromSeconds(5));
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task Seek_while_active_preserves_per_utterance_voice_and_language()
    {
        string data = Path.Combine(_root, "data-seek-voice");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        var config = new HostConfig(data, models);
        config.Reload(force: true);

        var synth = new GatedSeekSynth();
        var sink = new CountingSink();
        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);

        async Task untilIdle()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (session.State != SpeechState.Idle && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.Equal(SpeechState.Idle, session.State);
        }

        Assert.True(server.Invoke(new Request
        {
            Verb = RequestVerb.Speak,
            Text = Three,
            Voice = "M4",
            Language = "fr",
        }).Ok);

        Assert.True(synth.WaitFirstEntered());

        var seek = server.Invoke(new Request { Verb = RequestVerb.Seek, Sentences = 1 });
        Assert.True(seek.Ok, seek.Error);

        Assert.True(synth.WaitSecondEntered());
        await untilIdle();

        Assert.True(synth.Calls.Count >= 2);
        var activeCall = synth.Calls[1];
        Assert.Equal("M4", activeCall.VoiceId);
        Assert.Equal("fr", activeCall.Language);
        Assert.Equal("Two is second. Three is last.", activeCall.Text);

        // Once Idle, Seek falls back to default voice/language.
        var seekIdle = server.Invoke(new Request { Verb = RequestVerb.Seek, Sentences = -1 });
        Assert.True(seekIdle.Ok, seekIdle.Error);

        Assert.True(synth.WaitThirdEntered());
        await untilIdle();

        Assert.True(synth.Calls.Count >= 3);
        var idleCall = synth.Calls[2];
        Assert.Equal("M1", idleCall.VoiceId);
        Assert.Equal("en", idleCall.Language);
        Assert.Equal("Three is last.", idleCall.Text);
    }

    private sealed class FastRecordingSynth : ISynthesizer
    {
        public ConcurrentQueue<(string VoiceId, string Language)> Calls { get; } = new();
        public int SampleRate => 24000;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            var st = Assert.IsType<SupertonicOptions>(options);
            Calls.Enqueue((st.VoiceId, st.Language));
            return new short[64];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task StepRate_under_concurrent_idle_finish_never_drops_per_utterance_voice()
    {
        string data = Path.Combine(_root, "data-rate-race");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        var config = new HostConfig(data, models);
        config.Reload(force: true);

        var synth = new FastRecordingSynth();
        using var session = new SpeechSession(synth, new Sink(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);

        using var stop = new CancellationTokenSource();
        var errors = new ConcurrentQueue<string>();
        int rateCalls = 0;

        var rater = Task.Run(async () =>
        {
            try
            {
                int step = 1;
                while (!stop.IsCancellationRequested)
                {
                    var resp = server.Invoke(new Request { Verb = RequestVerb.Rate, RateSteps = step });
                    if (!resp.Ok && resp.Error?.StartsWith("busy", StringComparison.Ordinal) != true)
                        errors.Enqueue($"Rate failed: {resp.Error}");
                    step = -step;
                    Interlocked.Increment(ref rateCalls);
                    // Pace with Task.Delay(1) so LongRunning session/render workers are not
                    // starved in Preparing across all utterances, while still hammering
                    // Speak/Restart/Idle transitions concurrently.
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
             i < 300 || (i < 2000 && (Volatile.Read(ref rateCalls) < 25 || synth.Calls.Count < 25));
             i++)
        {
            var speak = server.Invoke(new Request
            {
                Verb = RequestVerb.Speak,
                Text = "One is first. Two is second.",
                Voice = "M4",
                Language = "fr",
            });
            try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (!speak.Ok)
                await Task.Delay(1);
        }

        stop.Cancel();
        await rater.WaitAsync(TimeSpan.FromSeconds(5));
        session.Stop();
        try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

        Assert.True(errors.IsEmpty, string.Join(" | ", errors));
        Assert.NotEmpty(synth.Calls);
        Assert.True(synth.Calls.Count >= 20, $"Expected >= 20 synthesis calls, got {synth.Calls.Count} (rateCalls={rateCalls})");
        Assert.True(rateCalls >= 20, $"Expected >= 20 concurrent rate calls, got {rateCalls}");
        Assert.DoesNotContain(synth.Calls, c => c.VoiceId != "M4" || c.Language != "fr");
    }

    [Fact]
    public async Task Seek_under_concurrent_idle_finish_never_drops_per_utterance_voice()
    {
        string data = Path.Combine(_root, "data-seek-race");
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(models, "onnx"));
        var config = new HostConfig(data, models);
        config.Reload(force: true);

        var synth = new FastRecordingSynth();
        using var session = new SpeechSession(synth, new Sink(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);

        string text = string.Join(" ", Enumerable.Range(1, 80).Select(i => $"M4FR_s{i} word."));

        using var stop = new CancellationTokenSource();
        var errors = new ConcurrentQueue<string>();
        int seekCalls = 0;

        var seeker = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var resp = server.Invoke(new Request { Verb = RequestVerb.Seek, Sentences = 0 });
                    if (!resp.Ok &&
                        resp.Error != "the reading has finished" &&
                        resp.Error != "nothing has been read yet, so there is no sentence to skip to" &&
                        resp.Error?.StartsWith("busy", StringComparison.Ordinal) != true)
                    {
                        errors.Enqueue($"Seek failed: {resp.Error}");
                    }
                    Interlocked.Increment(ref seekCalls);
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

        for (int i = 0;
             i < 400 || (i < 2000 && (Volatile.Read(ref seekCalls) < 25 || synth.Calls.Count < 25));
             i++)
        {
            var speak = server.Invoke(new Request
            {
                Verb = RequestVerb.Speak,
                Text = text,
                Voice = "M4",
                Language = "fr",
            });
            try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (!speak.Ok)
                await Task.Delay(1);
        }

        stop.Cancel();
        await seeker.WaitAsync(TimeSpan.FromSeconds(5));
        session.Stop();
        try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

        Assert.True(errors.IsEmpty, string.Join(" | ", errors));
        Assert.NotEmpty(synth.Calls);
        Assert.True(synth.Calls.Count >= 20, $"Expected >= 20 synthesis calls, got {synth.Calls.Count} (seekCalls={seekCalls})");
        Assert.True(seekCalls >= 20, $"Expected >= 20 concurrent seek calls, got {seekCalls}");
        Assert.DoesNotContain(("M1", "en"), synth.Calls);
        Assert.DoesNotContain(synth.Calls, c => c.VoiceId != "M4" || c.Language != "fr");
    }

    // ------------------------------------------------------------------ Iteration 2 proofs

    [Fact]
    public async Task Seek_by_sentence_during_Preparing_advances_from_CurrentStartOffset()
    {
        Assert.True(Send(new Request { Verb = RequestVerb.Speak, Text = Three }).Ok);
        Assert.True(Send(new Request { Verb = RequestVerb.Seek, Offset = 14 }).Ok);
        Assert.Equal(SpeechState.Preparing, _session.State);
        Assert.Null(_session.LastBoundary);
        Assert.Equal(14, _session.CurrentStartOffset);

        var next = Send(new Request { Verb = RequestVerb.Seek, Sentences = 1 });
        Assert.True(next.Ok, next.Error);
        Assert.Equal(29, LastPreparingOffset());

        var same = Send(new Request { Verb = RequestVerb.Seek, Sentences = 0 });
        Assert.True(same.Ok, same.Error);
        Assert.Equal(29, LastPreparingOffset());

        var prev = Send(new Request { Verb = RequestVerb.Seek, Sentences = -1 });
        Assert.True(prev.Ok, prev.Error);
        Assert.Equal(14, LastPreparingOffset());

        _session.Stop();
        await UntilIdle();
    }

    [Fact]
    public async Task Seek_by_sentence_on_whitespace_only_text_reports_no_sentences()
    {
        Assert.True(Send(new Request { Verb = RequestVerb.Seek, Text = "   ", Offset = 0 }).Ok);
        await UntilIdle();

        foreach (int skip in new[] { -1, 0, 1 })
        {
            var resp = Send(new Request { Verb = RequestVerb.Seek, Sentences = skip });
            Assert.False(resp.Ok);
            Assert.Equal("no sentences in this text", resp.Error);
        }
    }
}
