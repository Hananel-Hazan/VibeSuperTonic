using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Core.Session;

/// <summary>Knobs a session needs that are not per-utterance.</summary>
/// <param name="Pronunciations">Rules to apply, or null for none.</param>
/// <param name="CompiledPronunciations">Cached regexes matching the rules by index.</param>
/// <param name="MaxChunkChars">Chunker upper target.</param>
/// <param name="MinChunkChars">Chunker merge threshold.</param>
/// <param name="WriteBlockMs">
/// Audio handed to the sink per write. Bounds stop latency and sets how finely
/// the clock can move; 20 ms is what Phase 2 measured against.
/// </param>
/// <param name="PrimeMs">Playback-clock priming window — see <see cref="PlaybackClock"/>.</param>
/// <param name="StretchFactor">
/// Pitch-preserving time-stretch applied to each rendered chunk before it is
/// queued: greater than 1 plays faster. This is the half of the requested rate
/// the model could not supply — see <see cref="SpeechRate.Compute"/>. 1.0
/// disables the stage entirely.
/// </param>
/// <param name="VolumeScale">
/// Linear gain applied with the stretch. 1.0 disables it. From
/// <see cref="SpeechRate.VolumeScale"/>, never from dB directly.
/// </param>
/// <param name="LeadChunkChars">
/// Cap on the first chunk, which is what press-to-speech latency actually is:
/// nothing is heard until the first chunk has rendered, and the merge pass will
/// happily glue three short opening sentences into one. 64 characters is about
/// one sentence of prose. See <see cref="SentenceChunker.Chunk"/>.
/// </param>
/// <param name="InterChunkSilenceMs">
/// Silence written between one chunk and the next, so a run of sentences is
/// heard as speech rather than as one unbroken stream. Windows parity: the SAPI
/// engine writes exactly this gap through its site, from the same
/// <c>settings.json</c> key, and Linux ignored it until now.
///
/// <para><b>Zero here, 200 in the product.</b> This record's defaults are the
/// neutral values — <c>StretchFactor</c> 1.0 and <c>VolumeScale</c> 1.0 disable
/// their stages the same way — and the shipped number comes from settings, which
/// is what makes a direct <c>new SpeechSessionOptions()</c> mean "no processing"
/// rather than "whatever the product happens to default to this month".</para>
///
/// <para>It is not cosmetic: the gap is real audio in the stream, so it moves
/// every boundary after it. See <see cref="SpeechSession.Run"/> for why it is
/// counted into the stream position before the next chunk is planned.</para>
/// </param>
/// <param name="CutSecondAtClause">
/// Cut a long second chunk after a comma, semicolon, colon or dash, so it
/// renders inside the lead's playback (item 84). See
/// <see cref="SentenceChunker.Chunk"/>. Off here, on in the product.
/// </param>
/// <param name="TrimChunkEdges">
/// Cut each chunk's edge silence to <see cref="EdgeSilence.SentenceKeepMs"/> a
/// side at a sentence end and <see cref="EdgeSilence.ClauseKeepMs"/> at a cut,
/// and write no <c>InterChunkSilenceMs</c> at a cut. The first chunk's start and
/// the last chunk's end are kept. Off here, on in the product.
/// </param>
/// <summary>
/// One contiguous run inside an utterance when script-based voice/language
/// routing (<c>AutoDetectLanguage</c>) splits a paragraph across multiple voices
/// or languages. <see cref="Start"/> and <see cref="Length"/> index into the
/// spoken text slice (starting after <c>startOffset</c>).
/// </summary>
public sealed record SpeechUtteranceRun(
    int Start,
    int Length,
    SynthesisOptions Synthesis,
    string? Language = null,
    double StretchFactor = 1.0,
    double PitchSemitones = 0.0,
    float VolumeScale = 1.0f,
    int InterChunkSilenceMs = 0,
    bool TrimChunkEdges = false,
    bool TrimLeadingSilence = false,
    int SampleRate = 0);

public sealed record SpeechSessionOptions(
    PronunciationsConfig? Pronunciations = null,
    IReadOnlyList<Regex?>? CompiledPronunciations = null,
    int MaxChunkChars = SentenceChunker.MaxChunkChars,
    int MinChunkChars = SentenceChunker.MinChunkChars,
    int WriteBlockMs = 20,
    int PrimeMs = PlaybackClock.DefaultPrimeMs,
    double StretchFactor = 1.0,
    float VolumeScale = 1.0f,
    int LeadChunkChars = 64,
    int InterChunkSilenceMs = 0,
    bool CutSecondAtClause = false,
    bool TrimChunkEdges = false,
    bool TrimLeadingSilence = false,
    double PitchSemitones = 0.0,
    string? Language = null,
    Func<string, IReadOnlyList<SpeechUtteranceRun>>? PlanRuns = null,
    TextCleanupOptions? TextCleanup = null);

/// <summary>
/// One utterance at a time, from text to speakers, with a running answer to
/// "which word is the user hearing right now?"
///
/// <para>Everything platform-specific is behind the two interfaces it is handed:
/// <see cref="ISynthesizer"/> and <see cref="IAudioSink"/>. So this class — the
/// state machine, the render-ahead pipeline, the stop sequence, the coordinate
/// bookkeeping — is portable, and is tested against fakes that can be made to
/// fail in ways real hardware only manages on someone else's machine.</para>
///
/// <para><b>Stop is three operations, not one</b> [R-8]. The pipeline renders
/// ahead, so at any moment there is typically an inference in flight that can
/// take seconds. Cancelling only the audio feed leaves the session busy and
/// queues the next request behind a dead utterance — and with one key doing both,
/// stop-then-speak is the *normal* two-press pattern, not a rare one. So stop
/// cancels the in-flight inference, flushes the sink, and discards what is
/// queued.</para>
///
/// <para><b>The write loop is the clock's poll loop.</b> <see cref="IAudioSink.Write"/>
/// blocks until the device has room, so it is already paced by playback at
/// exactly the rate the clock wants sampling. A separate timer would add jitter,
/// a thread and a race, and measure nothing better.</para>
/// </summary>
public sealed class SpeechSession : IDisposable
{
    private readonly ISynthesizer _synth;
    private readonly IAudioSink _sink;
    private readonly object _gate = new();

    // Two more locks, each closing a window between a state check under _gate
    // and an action taken after it. Both were reported, both were driven in
    // SpeechSessionStressTests, and both failed there every run before these.
    //
    // _emitGate orders STATE EVENTS. Emits happen outside _gate on purpose (see
    // SetStateLocked), which left Stop() announcing Stopping on its own thread
    // while the worker announced Idle on another — so subscribers could be told
    // "stopping" about an utterance that had already ended, and the toggle gate
    // acts on what it is told. Every state change now sets the state and
    // announces it under this lock, so announcements arrive in the order the
    // states were set. _gate itself is still never held across a subscriber.
    // Lock order: _emitGate, then _gate; never the reverse.
    //
    // _flushGate makes a stop's flush request belong to the utterance it
    // stopped. See Stop() for the race, and Run() for the other half.
    private readonly object _emitGate = new();
    private readonly object _flushGate = new();

    // Swappable, because config can change under a running daemon: Phase 4b's
    // `reload` re-reads settings.json and pronunciations.json and has to reach
    // the session without restarting it. Reference assignment, so a reader
    // never sees a torn object — but see Options and the snapshot in Run for
    // the part that actually matters.
    private volatile SpeechSessionOptions _options;

    private const long LatencyQueryIntervalMs = 100;
    private int _latencyResetEpoch;

    private CancellationTokenSource? _cts;
    private Task _worker = Task.CompletedTask;
    private SpeechState _state = SpeechState.Idle;
    private bool _disposed;
    private bool _unpausedDisposed;
    private volatile bool _paused;
    private string? _currentText;
    private int _currentStartOffset;
    private string? _lastText;
    private BoundaryEvent? _lastBoundary;

    // Pause is a modifier on Preparing and Speaking rather than a state of its
    // own: the hotkey contract has four states and adding a fifth would change
    // what the key means, which is a product decision and not this class's to
    // make. The clock needs no special handling — with writing stopped the sink
    // drains, latency falls to zero and played converges on written, which is
    // the truth: everything written really has been heard.
    //
    // Preparing too, since 2026-11-20 (review item 43). A cold load is 2-5 s,
    // the user presses pause in it, and speech started anyway when the model
    // was ready, because Pause refused anything but Speaking. The writer waits
    // on this before EVERY write, the first one included, so a pause taken in
    // Preparing holds the first audio until Resume; the state stays Preparing
    // until that write, as it always has. Set again on the way to Idle (see
    // SetStateLocked), because an utterance can now end while paused.
    private readonly ManualResetEventSlim _unpaused = new(true);

    public SpeechSession(ISynthesizer synth, IAudioSink sink, SpeechSessionOptions? options = null)
    {
        _synth = synth ?? throw new ArgumentNullException(nameof(synth));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _options = options ?? new SpeechSessionOptions();
    }

    /// <summary>
    /// The knobs that are not per-utterance — pronunciation rules, chunk sizes,
    /// the clock's priming window.
    ///
    /// <para>Settable so a running daemon can pick up an edited
    /// <c>pronunciations.json</c> or <c>settings.json</c> without restarting.
    /// A change takes effect on the <b>next</b> utterance, never the one in
    /// flight: <see cref="Run"/> snapshots this once and uses the snapshot
    /// throughout. That is not a limitation to work around — re-reading it
    /// mid-utterance would let the chunker and the offset maps disagree about
    /// the same text, which is the R-2/R-14 failure with a new cause.</para>
    /// </summary>
    public SpeechSessionOptions Options
    {
        get => _options;
        set => _options = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Every event the session produces. Raised on the worker thread, so a
    /// handler that blocks stalls playback — subscribers that do real work
    /// should hand off.
    ///
    /// <para><b>And a handler that blocks on a state change stalls
    /// <see cref="Stop"/> and <see cref="Speak"/> too</b>, on whatever thread
    /// called them: state changes are announced under <c>_emitGate</c>, which
    /// both take, so a stop press waits behind a subscriber still handling the
    /// previous announcement. Checked 2026-11-20 (review item 63) for the two
    /// subscribers the daemon attaches: <c>DaemonServer.OnSessionEvent</c> only
    /// <c>TryWrite</c>s each line onto a bounded per-client channel and drops a
    /// client whose queue is full, so a stalled socket cannot reach this thread;
    /// <c>TrayIcon.OnSessionEvent</c> sends its D-Bus signals with
    /// <c>TrySendMessage</c>. A new subscriber must keep that shape.</para>
    /// </summary>
    public event Action<SessionEvent>? Emitted;

    public SpeechState State { get { lock (_gate) return _state; } }

    /// <summary>
    /// True while paused. Only meaningful in <see cref="SpeechState.Preparing"/>
    /// and <see cref="SpeechState.Speaking"/>; false whenever the session is
    /// <see cref="SpeechState.Idle"/>.
    /// </summary>
    public bool IsPaused => _paused;

    public string? CurrentText { get { lock (_gate) return _currentText; } }

    public int CurrentStartOffset { get { lock (_gate) return _currentStartOffset; } }

    public string? LastText { get { lock (_gate) return _lastText; } }

    public BoundaryEvent? LastBoundary { get { lock (_gate) return _lastBoundary; } }

    private int _underruns;

    /// <summary>
    /// Times the renderer failed to keep ahead of the device since this session
    /// was built — see <see cref="UnderrunPolicy"/> for what is counted. Reported
    /// by the daemon's <c>diagnostics</c> verb; a non-zero number that keeps
    /// growing means inference is slower than real time on this machine.
    /// </summary>
    public int UnderrunCount => Volatile.Read(ref _underruns);

    /// <summary>
    /// Start speaking <paramref name="text"/>, optionally from part way in.
    /// </summary>
    /// <param name="startOffset">
    /// Where in <paramref name="text"/> to begin. Everything before it is not
    /// rendered, but it remains part of <see cref="CurrentText"/> and every
    /// reported offset stays in <em>whole-text</em> coordinates — see
    /// <see cref="Run"/>. Use <see cref="BoundaryPlanner.SnapToWordStart"/> to
    /// turn a click into one of these.
    /// </param>
    /// <param name="notice">
    /// Something the user should know about this utterance — a truncated
    /// selection, a selection that never changed. Carried out on the
    /// <see cref="SpeechState.Preparing"/> event so subscribers see it; see
    /// <see cref="SessionEvent.Notice"/>. Null when there is nothing to say.
    /// </param>
    /// <returns>
    /// False if the session was not idle. The caller decides what that means —
    /// <see cref="ToggleGate"/> turns a press during speech into a stop, so this
    /// returning false is a race (two clients, or a press that beat a state
    /// update), not a normal path.
    /// </returns>
    public bool Speak(string text, SynthesisOptions synthesisOptions, int startOffset = 0,
        string? notice = null, SpeechSessionOptions? sessionOptions = null, bool startPaused = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(synthesisOptions);
        if (startOffset < 0 || startOffset > text.Length)
            throw new ArgumentOutOfRangeException(nameof(startOffset));

        if (startOffset > 0 && startOffset < text.Length
            && char.IsLowSurrogate(text[startOffset])
            && char.IsHighSurrogate(text[startOffset - 1]))
        {
            startOffset--;
        }

        var effectiveOptions = sessionOptions ?? _options;
        CancellationTokenSource cts;
        lock (_emitGate)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_state != SpeechState.Idle) return false;

                _cts = cts = new CancellationTokenSource();
                _state = SpeechState.Preparing;

                // Under the same lock Pause() checks the state in. Outside it, a
                // Pause that had found the PREVIOUS utterance speaking could
                // reset the event after this set it, and the new utterance sat
                // paused before making a sound, with nothing anywhere saying why.
                if (startPaused) _unpaused.Reset();
                else _unpaused.Set();
                _paused = startPaused;

                _currentText = text;
                _currentStartOffset = startOffset;
                _lastText = text;
                _lastBoundary = null;
            }

            // Under _emitGate, so a Stop() racing this cannot announce Stopping
            // before the Preparing it is stopping.
            Emit(SessionEvent.Preparing(text, startOffset, notice));
            if (startPaused)
                Emit(SessionEvent.Of(SessionEventKind.Paused));

            // A DEDICATED THREAD, not the pool. This task blocks for the whole
            // utterance — paced by the device, seconds at a time — and so does the
            // renderer it starts, which is the textbook case for LongRunning. On the
            // pool, the renderer was queued from this worker onto its thread's LOCAL
            // queue, and the worker then blocked waiting for it: unless another pool
            // thread happened to be idle to steal it, the first word waited for the
            // pool's starvation injection, about a second. CI measured 971 ms for one
            // short sentence against a no-op sink; a busy daemon pays the same second
            // between a keypress and speech. One thread start per utterance costs
            // tens of microseconds. See SpeechSessionStressTests, pool starvation.
            //
            // Started inside _emitGate and assigned under _gate (matching lock
            // order: _emitGate, then _gate) so Dispose() cannot observe Preparing
            // and yet wait on the previous utterance's completed _worker.
            lock (_gate)
            {
                _worker = Task.Factory.StartNew(() => Run(text, startOffset, synthesisOptions, effectiveOptions, cts),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }
        return true;
    }

    /// <summary>
    /// Stop, from any state. Returns immediately; the worker completes the
    /// teardown and the session reaches <see cref="SpeechState.Idle"/> shortly
    /// after. Safe to call from any thread, and safe to call when already idle.
    /// </summary>
    public void Stop() => StopInternal();

    private Task StopInternal()
    {
        CancellationTokenSource? cts;
        Task worker;
        lock (_emitGate)
        {
            lock (_gate)
            {
                worker = _worker;
                if (_state is SpeechState.Idle or SpeechState.Stopping) return worker;
                cts = _cts;
                _state = SpeechState.Stopping;
            }
            // The worker cannot announce Idle until this has been delivered, so
            // no subscriber hears Stopping after the end of the utterance.
            Emit(SessionEvent.Of(SpeechState.Stopping));
        }

        lock (_flushGate)
        {
            lock (_gate) { if (cts is null || !ReferenceEquals(_cts, cts)) return worker; }

            // Order matters. Cancel first so the renderer stops producing work that
            // is about to be thrown away, then release the writer — which may be
            // blocked inside the sink and will only notice between blocks.
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* raced with completion */ }
            AfterStopCancel?.Invoke();
            lock (_gate)
            {
                if (!_unpausedDisposed && ReferenceEquals(_cts, cts))
                {
                    _unpaused.Set();         // a paused writer must wake to see the flush
                    _paused = false;
                }
            }
            try { _sink.RequestFlush(); } catch { /* the worker's teardown covers it */ }
            Interlocked.Increment(ref _latencyResetEpoch);
        }
        return worker;
    }

    /// <summary>Stop feeding the device. Buffered audio plays out, then silence.</summary>
    public void Pause()
    {
        // Ordered under _emitGate -> _gate like every other state announcement,
        // so Paused is never emitted after Stopping or Idle, and subscribers
        // never run while _gate is held.
        lock (_emitGate)
        {
            lock (_gate)
            {
                if (_disposed || _state is not (SpeechState.Preparing or SpeechState.Speaking)) return;
                if (!_unpaused.IsSet) return;
                AfterPauseCheck?.Invoke();
                _unpaused.Reset();
                _paused = true;
                Interlocked.Increment(ref _latencyResetEpoch);
            }
            Emit(SessionEvent.Of(SessionEventKind.Paused));
        }
    }

    /// <summary>
    /// Test seam: runs inside <see cref="Pause"/> between its state check and
    /// the reset, which is where a preempted pause used to let the next
    /// utterance through. Public because Core grants no InternalsVisibleTo (see
    /// its csproj). Never set outside tests.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public Action? AfterPauseCheck { get; set; }

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public Action? AfterStopCancel { get; set; }

    /// <summary>
    /// How long an utterance's teardown waits for its renderer to return after
    /// cancelling it. Ten seconds in the product; a test seam, like
    /// <see cref="AfterPauseCheck"/>, so a renderer that ignores cancellation
    /// can be driven without a ten-second test. Never set outside tests.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public TimeSpan RendererStopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long <see cref="Dispose"/> waits for the worker thread to finish
    /// before leaving <see cref="_unpaused"/> for the garbage collector instead of
    /// disposing it under a still-running worker. Never set outside tests.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public TimeSpan DisposeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public void Resume()
    {
        lock (_emitGate)
        {
            lock (_gate)
            {
                if (_disposed || _state is not (SpeechState.Preparing or SpeechState.Speaking)) return;
                if (_unpaused.IsSet) return;
                _unpaused.Set();
                _paused = false;
                Interlocked.Increment(ref _latencyResetEpoch);
            }
            Emit(SessionEvent.Of(SessionEventKind.Resumed));
        }
    }

    /// <summary>
    /// Stop whatever is playing and immediately speak <paramref name="text"/>
    /// instead — one operation, so a caller cannot be left having stopped the
    /// old utterance and failed to start the new one.
    ///
    /// <para>This is what a "read the selection" key needs and what
    /// <see cref="Speak"/> cannot give it: <c>Speak</c> refuses unless the
    /// session is Idle, so a caller would have to stop, poll for Idle, and then
    /// start — with a window in the middle where another client can take the
    /// session. Here the wait is bounded and the start happens under the same
    /// lock discipline as any other <c>Speak</c>.</para>
    ///
    /// <para>Blocking, and deliberately so: it is the caller's request that must
    /// not be acknowledged before the swap has happened. A stop is ~40 ms, well
    /// inside the acknowledgement budget, and the daemon serves each client on
    /// its own task so nothing else is held up.</para>
    /// </summary>
    /// <returns>False if the previous utterance did not release in time.</returns>
    public bool Restart(string text, SynthesisOptions synthesisOptions, int timeoutMs = 3000,
        int startOffset = 0, string? notice = null, SpeechSessionOptions? sessionOptions = null,
        bool startPaused = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(synthesisOptions);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        // Capture the worker of the utterance StopInternal actually cancels so
        // a racing Speak() cannot leave us waiting on an already-finished task.
        Task worker = StopInternal();
        try { worker.Wait(timeoutMs); } catch { /* faulted or cancelled: either way it is done */ }

        return Speak(text, synthesisOptions, startOffset, notice, sessionOptions, startPaused);
    }

    /// <summary>Wait for the current utterance to finish or stop. For tests and shutdown.</summary>
    public Task Completion => _worker;

    // ------------------------------------------------------------------ worker

    /// <param name="startOffset">
    /// Where in <paramref name="text"/> to start rendering. The text before it is
    /// never handed to the synthesizer, but it is still counted: the offset is
    /// passed to <see cref="BoundaryPlanner.PlanChunk"/> as <c>sourceBase</c>, so
    /// every boundary is reported against the whole text rather than against the
    /// fragment being spoken.
    ///
    /// <para>That is the entire trick, and it is why seeking is a few lines
    /// rather than a coordinate-space rewrite. Speaking the substring and letting
    /// clients add the offset back would put a second coordinate space on the
    /// wire — which is R-2 and R-14, both of which were exactly this: an index
    /// from one space added to an offset from another. One space, resolved where
    /// the map already is, and a highlight cannot drift.</para>
    ///
    /// <para>Pronunciation rules see only the fragment, so a rule that would have
    /// matched across the cut does not fire. Inherent to starting mid-text, and
    /// the alternative — rewriting the whole text and then discarding the front —
    /// would make the offsets depend on text nobody is going to hear.</para>
    /// </param>
    private void Run(string text, int startOffset, SynthesisOptions synthesisOptions,
        SpeechSessionOptions options, CancellationTokenSource cts)
    {
        var token = cts.Token;

        int sinkRate = _sink.SampleRate;
        var scheduler = new BoundaryScheduler();
        var clock = new PlaybackClock(sinkRate, options.PrimeMs);
        bool started = false;
        bool cancelled = false;

        // AN UTTERANCE NEVER BEGINS UNDER A FLUSH REQUEST. Reported from daily
        // use twice: press the key, the text appears in the window, the highlight
        // never moves, no sound — and the press after it works.
        //
        // Stop() sets the sink's flush flag from the stopping thread, and only
        // the writer consumes it. The teardown below clears one the writer never
        // saw, which covers a stop that lands during Preparing. It does not cover
        // a stop that lands as the utterance ENDS: Stop() reads the state, finds
        // Speaking, cancels — and sets the flag afterwards, by which time a
        // worker in its last moments has already run that teardown and gone. The
        // flag then belongs to nobody, the next utterance's first write trips it,
        // flushes and throws, and that utterance dies silently. Tripping it is
        // also what clears it, which is why the press after always works.
        //
        // On a desktop that window is not exotic — it is a press landing as the
        // reading ends, which is exactly when people press: to cut off the tail,
        // or to read something new.
        //
        // Clearing it here, on the writer thread, at the start of the one
        // operation that must not inherit it, makes the invariant independent of
        // how any two threads happened to interleave. Flush is the right verb
        // rather than a new one: dropping whatever the device still holds from a
        // previous utterance is also correct, and after a stop it is required.
        //
        // Under _flushGate, which is what lets Stop() make the same promise from
        // its side: a stop checks it still owns an utterance and requests its
        // flush atomically with respect to this, so a request either lands
        // before this Flush (and is cleared by it) or is never made.
        lock (_flushGate)
        {
            try { _sink.Flush(); } catch { /* not open yet, or going away; either way there is nothing held */ }
        }

        // Created once chunks are planned: bounded at 1 for batch engines (the
        // device is the bottleneck and extra chunks are wasted on stop), or 3 for
        // streaming engines so ~640 ms incremental blocks stay ahead of playback.
        BlockingCollection<RenderedItem>? rendered = null;
        Task? renderTask = null;

        try
        {
            string activeText = startOffset == 0 ? text : text[startOffset..];
            var runs = options.PlanRuns?.Invoke(activeText);
            if (runs is null || runs.Count == 0)
            {
                runs =
                [
                    new SpeechUtteranceRun(
                        Start: 0,
                        Length: activeText.Length,
                        Synthesis: synthesisOptions,
                        Language: options.Language ?? synthesisOptions.EffectiveLanguage,
                        StretchFactor: options.StretchFactor,
                        PitchSemitones: options.PitchSemitones,
                        VolumeScale: options.VolumeScale,
                        InterChunkSilenceMs: options.InterChunkSilenceMs,
                        TrimChunkEdges: options.TrimChunkEdges,
                        TrimLeadingSilence: options.TrimLeadingSilence,
                        SampleRate: 0),
                ];
            }

            // The composition the Windows engine uses, in the one order that is
            // correct: prepare once per run, chunk the result, then chain each
            // chunk's map onto the pipeline's. Reversing it is R-2; skipping the
            // chunk map is R-14.
            var chunks = new List<(string Text, TextOffsetMap ComposedMap, int SourceBase, SpeechUtteranceRun Run)>();
            foreach (var run in runs)
            {
                int runStart = Math.Clamp(run.Start, 0, activeText.Length);
                int runLen = Math.Clamp(run.Length, 0, activeText.Length - runStart);
                if (runLen == 0 && activeText.Length > 0) continue;

                string slice = activeText.Substring(runStart, runLen);
                string? activeLang = run.Language ?? run.Synthesis.EffectiveLanguage;
                string spoken = SynthTextPipeline.Prepare(
                    slice, options.Pronunciations, options.CompiledPronunciations, out var pipelineMap, activeLang, options.TextCleanup);

                bool firstRunWithChunks = chunks.Count == 0;
                foreach (var c in SentenceChunker.ChunkWithOffsets(
                             spoken, options.MaxChunkChars, options.MinChunkChars,
                             firstRunWithChunks ? options.LeadChunkChars : 0,
                             firstRunWithChunks && options.CutSecondAtClause))
                {
                    // Whitespace-only chunks are dropped rather than rendered. A model
                    // asked to speak "" still produces audio — a breath, or a click —
                    // and an empty selection is meant to be a no-op, not a noise.
                    if (!string.IsNullOrWhiteSpace(c.Text))
                    {
                        chunks.Add((
                            c.Text,
                            TextOffsetMap.Chain(c.Map, pipelineMap),
                            startOffset + runStart,
                            run));
                    }
                }
            }

            if (chunks.Count == 0)
            {
                token.ThrowIfCancellationRequested();
                // Said, not just finished. A selection of icon-font glyphs or
                // zero-width characters sanitises to nothing, and this used to go
                // Preparing, Finished, Idle with no word anywhere: the key did
                // nothing and nothing said why (review item 42). Before Finished,
                // because subscribers forget the utterance on its terminal event.
                Emit(SessionEvent.NoticeOf(startOffset > 0
                    ? "nothing to read after that point"
                    : "nothing to read: the text has no speakable characters"));
                Finish(SessionEventKind.Finished, 0);
                return;
            }

            var streamingSynth = _synth as IStreamingSynthesizer;
            bool hasStreamingChunk = streamingSynth is not null
                && chunks.Any(c => streamingSynth.CanStream(c.Run.Synthesis));
            rendered = new BlockingCollection<RenderedItem>(hasStreamingChunk ? 3 : 1);

            // The renderer's failure has to reach the consumer, which is on
            // another thread and blocked waiting for audio that will never
            // arrive. Stashing it and rethrowing below is the only path: an
            // exception thrown here dies with the task, and the session would
            // report a clean Finished for an utterance nobody heard.
            Exception? renderError = null;

            // LongRunning for the reason given where the worker is started: it
            // blocks in Synthesize and in Add for the life of the utterance.
            renderTask = Task.Factory.StartNew(() =>
            {
                try
                {
                    for (int i = 0; i < chunks.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var current = chunks[i];

                        // DSP here, in the renderer, and NOT on the write path.
                        // Stretching, pitch-shifting and edge-trimming before the
                        // queue means boundaries are planned against the exact audio
                        // frame count that will actually be heard.
                        bool midBefore = i > 0 && !SentenceChunker.EndsSentence(chunks[i - 1].Text);
                        bool midAfter = i + 1 < chunks.Count && !SentenceChunker.EndsSentence(current.Text);
                        int keepLead = i == 0
                            ? (current.Run.TrimLeadingSilence ? EdgeSilence.LeadKeepMs : -1)
                            : (current.Run.TrimChunkEdges ? (midBefore ? EdgeSilence.ClauseKeepMs : EdgeSilence.SentenceKeepMs) : -1);
                        int keepTrail = i + 1 == chunks.Count
                            ? -1
                            : (current.Run.TrimChunkEdges ? (midAfter ? EdgeSilence.ClauseKeepMs : EdgeSilence.SentenceKeepMs) : -1);

                        if (streamingSynth is not null && streamingSynth.CanStream(current.Run.Synthesis))
                        {
                            StreamingChunkPostProcessor? streamDsp = null;
                            int activeRate = current.Run.SampleRate;
                            List<(int CharOffset, int CharLength, long RawStart, long RawEnd)>? pendingRawTimings = null;
                            long cumulativeInputSamples = 0;
                            long emittedOutputSamples = 0;
                            bool sawModelTimings = false;
                            bool streamFailed = false;
                            var enumerator = streamingSynth
                                .SynthesizeStreamAsync(current.Text, current.Run.Synthesis, token)
                                .GetAsyncEnumerator(token);
                            try
                            {
                                while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                                {
                                    token.ThrowIfCancellationRequested();
                                    var block = enumerator.Current;
                                    if (block.SampleRate > 0) activeRate = block.SampleRate;

                                    if (block.WordTimings is { Count: > 0 })
                                    {
                                        sawModelTimings = true;
                                        pendingRawTimings ??= new(block.WordTimings.Count);
                                        foreach (var wt in block.WordTimings)
                                        {
                                            pendingRawTimings.Add((
                                                wt.CharOffset,
                                                wt.CharLength,
                                                cumulativeInputSamples + wt.StartFrame,
                                                cumulativeInputSamples + wt.EndFrame));
                                        }
                                    }

                                    cumulativeInputSamples += block.Pcm.Length;

                                    if (block.Pcm.Length > 0)
                                    {
                                        if (activeRate <= 0) activeRate = _synth.SampleRate;
                                        streamDsp ??= new StreamingChunkPostProcessor(
                                            sourceRate: activeRate,
                                            targetRate: sinkRate,
                                            stretchFactor: current.Run.StretchFactor,
                                            pitchSemitones: current.Run.PitchSemitones,
                                            gain: current.Run.VolumeScale,
                                            keepLeadMs: keepLead,
                                            keepTrailMs: keepTrail);

                                        short[] outPcm = streamDsp.ProcessBlock(block.Pcm);
                                        if (outPcm.Length > 0)
                                        {
                                            long blockOutStart = emittedOutputSamples;
                                            long blockOutEnd = blockOutStart + outPcm.Length;
                                            List<WordTiming>? readyTimings = null;

                                            if (pendingRawTimings is { Count: > 0 })
                                            {
                                                int kept = 0;
                                                for (int t = 0; t < pendingRawTimings.Count; t++)
                                                {
                                                    var item = pendingRawTimings[t];
                                                    long mappedStart = streamDsp.MapInputFrameToOutputFrame(item.RawStart);
                                                    long mappedEnd = Math.Max(mappedStart, streamDsp.MapInputFrameToOutputFrame(item.RawEnd));

                                                    // Release only timings whose mapped output frame falls within the
                                                    // audio actually emitted so far; hold later timings while _trailBuf,
                                                    // Sonic, or the resampler buffers their samples.
                                                    if (mappedStart < blockOutEnd)
                                                    {
                                                        readyTimings ??= new List<WordTiming>(pendingRawTimings.Count - t);
                                                        int localStart = (int)Math.Clamp(mappedStart - blockOutStart, 0, outPcm.Length);
                                                        int localEnd = (int)Math.Clamp(mappedEnd - blockOutStart, localStart, outPcm.Length);
                                                        readyTimings.Add(new WordTiming(item.CharOffset, item.CharLength, localStart, localEnd));
                                                    }
                                                    else
                                                    {
                                                        pendingRawTimings[kept++] = item;
                                                    }
                                                }
                                                if (kept < pendingRawTimings.Count)
                                                    pendingRawTimings.RemoveRange(kept, pendingRawTimings.Count - kept);
                                            }

                                            emittedOutputSamples = blockOutEnd;
                                            rendered.Add(new RenderedItem(
                                                i, outPcm, readyTimings, IsStreaming: true, IsChunkFinal: false,
                                                SuppressProportional: sawModelTimings), token);
                                        }
                                    }

                                    if (block.IsFinal) break;
                                }
                            }
                            catch
                            {
                                streamFailed = true;
                                throw;
                            }
                            finally
                            {
                                try { enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                                catch (OperationCanceledException) { }
                                catch when (streamFailed) { /* preserve the primary synthesis failure */ }
                                if (streamFailed || token.IsCancellationRequested)
                                    streamDsp?.Dispose();
                            }

                            token.ThrowIfCancellationRequested();
                            short[] tail = streamDsp is not null ? streamDsp.Flush() : [];
                            streamDsp?.Dispose();
                            List<WordTiming>? tailTimings = null;
                            if (pendingRawTimings is { Count: > 0 })
                            {
                                tailTimings = new List<WordTiming>(pendingRawTimings.Count);
                                foreach (var item in pendingRawTimings)
                                {
                                    if (streamDsp is not null)
                                    {
                                        long mappedStart = streamDsp.MapInputFrameToOutputFrame(item.RawStart);
                                        long mappedEnd = Math.Max(mappedStart, streamDsp.MapInputFrameToOutputFrame(item.RawEnd));
                                        int localStart = (int)Math.Clamp(mappedStart - emittedOutputSamples, 0, tail.Length);
                                        int localEnd = (int)Math.Clamp(mappedEnd - emittedOutputSamples, localStart, tail.Length);
                                        tailTimings.Add(new WordTiming(item.CharOffset, item.CharLength, localStart, localEnd));
                                    }
                                    else
                                    {
                                        tailTimings.Add(new WordTiming(item.CharOffset, item.CharLength, 0, 0));
                                    }
                                }
                            }
                            rendered.Add(new RenderedItem(
                                i, tail, WordTimings: tailTimings, IsStreaming: true, IsChunkFinal: true,
                                SuppressProportional: sawModelTimings), token);
                        }
                        else
                        {
                            var synthResult = _synth.SynthesizeDetailed(current.Text, current.Run.Synthesis, token);
                            int synthRate = synthResult.SampleRate > 0
                                ? synthResult.SampleRate
                                : (current.Run.SampleRate > 0 ? current.Run.SampleRate : _synth.SampleRate);

                            var processed = ChunkPostProcessor.Process(
                                synthResult.Pcm,
                                sourceRate: synthRate,
                                targetRate: sinkRate,
                                stretchFactor: current.Run.StretchFactor,
                                pitchSemitones: current.Run.PitchSemitones,
                                gain: current.Run.VolumeScale,
                                keepLeadMs: keepLead,
                                keepTrailMs: keepTrail,
                                wordTimings: synthResult.WordTimings);

                            rendered.Add(new RenderedItem(
                                i, processed.Pcm, processed.WordTimings, IsStreaming: false, IsChunkFinal: true), token);
                        }
                    }
                }
                catch (OperationCanceledException) { /* stop */ }
                catch (InvalidOperationException) when (rendered.IsAddingCompleted)
                {
                    // Add raced the consumer's teardown. Narrowly guarded: an
                    // unguarded catch here swallowed real synthesizer failures,
                    // which arrive as InvalidOperationException as often as not.
                }
                catch (Exception ex) { renderError = ex; }
                finally { rendered.CompleteAdding(); }
            }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            long streamFrame = 0;
            // In long: SampleRate * ms in int wraps past ~48 s at 44.1 kHz, and
            // the Math.Max(1, ...) that followed turned the negative result into
            // a ONE-SAMPLE gap — a long pause setting that produced no pause.
            int blockFrames = (int)Math.Clamp((long)sinkRate * options.WriteBlockMs / 1000, 1, 1 << 20);
            var planned = new List<BoundaryEvent>();

            bool hasLatencySample = false;
            long lastMeasuredUsec = 0;
            long lastLatencyTickMs = 0;
            long lastLatencyTimestamp = 0;
            long framesSinceMeasure = 0;
            int seenLatencyEpoch = Volatile.Read(ref _latencyResetEpoch);

            long RefreshLatencyUsec()
            {
                lastMeasuredUsec = _sink.LatencyUsec;
                lastLatencyTickMs = Environment.TickCount64;
                lastLatencyTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                framesSinceMeasure = 0;
                hasLatencySample = true;
                return lastMeasuredUsec;
            }

            long QueryOrInterpolateLatencyUsec(bool forceFreshIfUnprimed)
            {
                int epochNow = Volatile.Read(ref _latencyResetEpoch);
                if (epochNow != seenLatencyEpoch)
                {
                    seenLatencyEpoch = epochNow;
                    hasLatencySample = false;
                }

                long nowTickMs = Environment.TickCount64;
                if (!hasLatencySample
                    || (forceFreshIfUnprimed && !clock.IsPrimed)
                    || nowTickMs - lastLatencyTickMs >= LatencyQueryIntervalMs)
                {
                    return RefreshLatencyUsec();
                }

                long elapsedUsec = (long)System.Diagnostics.Stopwatch.GetElapsedTime(lastLatencyTimestamp).TotalMicroseconds;
                long recentlyWrittenUsec = framesSinceMeasure * 1_000_000L / sinkRate;
                if (recentlyWrittenUsec - elapsedUsec > 40_000)
                    return RefreshLatencyUsec();

                return Math.Max(0L, lastMeasuredUsec - elapsedUsec + recentlyWrittenUsec);
            }

            short[]? silence = null;

            void WriteSilence(long frames)
            {
                silence ??= new short[(int)Math.Min(blockFrames, frames)];
                short[] block = silence;
                for (long left = frames; left > 0; left -= block.Length)
                    WriteFrames(left >= block.Length ? block.AsSpan() : block.AsSpan(0, (int)left));
            }

            // Chunk audio and inter-chunk silence both go through here, which is
            // the point: the gap is then paced by the device, interrupted by a
            // stop, held by a pause and counted by the playback clock exactly as
            // speech is. Silence written any other way would be audio the clock
            // never saw, and every boundary after it would fire early.
            void WriteFrames(ReadOnlySpan<short> buffer)
            {
                for (int offset = 0; offset < buffer.Length; offset += blockFrames)
                {
                    token.ThrowIfCancellationRequested();
                    bool wasPaused = !_unpaused.IsSet;
                    _unpaused.Wait(token);
                    if (wasPaused) hasLatencySample = false;

                    int count = Math.Min(blockFrames, buffer.Length - offset);
                    long before = _sink.WrittenFrames;
                    _sink.Write(buffer.Slice(offset, count));
                    long deltaFrames = _sink.WrittenFrames - before;
                    clock.AddWritten(deltaFrames);
                    framesSinceMeasure += deltaFrames;

                    if (!started)
                    {
                        started = true;
                        PromoteToSpeaking();
                    }

                    if (clock.Update(QueryOrInterpolateLatencyUsec(forceFreshIfUnprimed: true)))
                        Release(scheduler, clock);
                }
            }

            int taken = 0;
            StreamingBoundaryPlanner? streamPlanner = null;
            int streamChunkIndex = -1;
            while (true)
            {
                double bufferedMs = taken > 0 ? RefreshLatencyUsec() / 1000.0 : 0;
                long waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!rendered.TryTake(out var item, Timeout.Infinite, token)) break;
                if (taken++ > 0 && UnderrunPolicy.IsUnderrun(
                        System.Diagnostics.Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds, bufferedMs))
                {
                    Interlocked.Increment(ref _underruns);
                    hasLatencySample = false;
                }

                var current = chunks[item.Index];
                planned.Clear();

                if (item.IsStreaming)
                {
                    if (streamChunkIndex != item.Index)
                    {
                        streamChunkIndex = item.Index;
                        double modelSpeed = current.Run.Synthesis.EffectiveEngineSpeed;
                        double effSpeed = current.Run.StretchFactor * Math.Max(0.25, modelSpeed);
                        streamPlanner = new StreamingBoundaryPlanner(
                            current.Text,
                            current.ComposedMap,
                            current.SourceBase,
                            streamFrame,
                            sinkRate,
                            effSpeed);
                    }

                    streamPlanner!.PlanBlock(
                        planned,
                        blockStartFrame: streamFrame,
                        blockFrames: item.Pcm.Length,
                        isFinal: item.IsChunkFinal,
                        wordTimings: item.WordTimings,
                        suppressProportional: item.SuppressProportional);
                    scheduler.AddRange(planned);
                    streamFrame += item.Pcm.Length;

                    if (item.Pcm.Length > 0)
                        WriteFrames(item.Pcm);

                    if (item.IsChunkFinal)
                    {
                        streamPlanner = null;
                        streamChunkIndex = -1;
                    }
                }
                else
                {
                    BoundaryPlanner.PlanChunk(
                        planned,
                        current.Text,
                        current.ComposedMap,
                        sourceBase: current.SourceBase,
                        chunkFrames: item.Pcm.Length,
                        streamStartFrame: streamFrame,
                        wordTimings: item.WordTimings);
                    scheduler.AddRange(planned);
                    streamFrame += item.Pcm.Length;

                    WriteFrames(item.Pcm);
                }

                if (item.IsChunkFinal)
                {
                    long gapFrames = current.Run.InterChunkSilenceMs > 0
                        ? Math.Max(1, (long)sinkRate * current.Run.InterChunkSilenceMs / 1000)
                        : 0;
                    if (gapFrames > 0 && item.Index + 1 < chunks.Count
                        && !(current.Run.TrimChunkEdges && !SentenceChunker.EndsSentence(current.Text)))
                    {
                        streamFrame += gapFrames;
                        WriteSilence(gapFrames);
                    }
                }
            }

            // Before drain, not after: draining blocks until the device has
            // played everything, and there is nothing to play if rendering died.
            if (renderError is not null) throw renderError;
            token.ThrowIfCancellationRequested();

            _sink.Drain();
            clock.Drained();
            Release(scheduler, clock);
            Finish(SessionEventKind.Finished, (double)clock.WrittenFrames / sinkRate);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;

            // A cancellation with no stop behind it is the defect above coming
            // back: Stop() is the only thing that cancels this token or requests
            // a flush, and it sets Stopping before doing either. Anything else
            // that ends an utterance early is a silent hotkey, so it says so on
            // the event stream — which the daemon logs — rather than presenting
            // as a stop nobody asked for.
            if (State != SpeechState.Stopping)
                Emit(SessionEvent.Error(
                    "the utterance was interrupted without a stop request — " +
                    "this is the stale-flush defect, and it should not be reachable"));
        }
        catch (Exception ex)
        {
            Emit(SessionEvent.Error($"{ex.GetType().Name}: {ex.Message}"));
            cancelled = true;
        }
        finally
        {
            // Drain the renderer before releasing anything it might still be
            // writing into. Disposing the collection with a producer mid-Add
            // throws inside the producer and loses the real reason we stopped.
            //
            // Cancelled on every path, not only a stop's: after a write failure
            // the renderer used to go on synthesising the next chunk, which made
            // the bounded wait below a matter of luck. On Finished it has already
            // returned, and this is a no-op.
            rendered?.CompleteAdding();
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* cannot happen: disposed below */ }

            bool rendererReturned = true;
            if (renderTask is not null)
            {
                try { rendererReturned = renderTask.Wait(RendererStopTimeout); }
                catch { /* faulted or cancelled: either way it has returned */ }
            }

            if (rendered is not null)
                while (rendered.TryTake(out _)) { }   // the third part of stop: discard queued PCM

            lock (_gate)
            {
                if (ReferenceEquals(_cts, cts)) _cts = null;
            }

            if (rendererReturned)
            {
                rendered?.Dispose();
                cts.Dispose();
            }
            else
            {
                // A RENDERER THAT IGNORED ITS CANCELLATION (review item 62). The
                // session goes Idle anyway — waiting longer is a key that does
                // nothing for as long as a native call cares to run — so the next
                // utterance can start beside it, inside the same synthesizer. That
                // used to happen in silence, with the collection it was about to
                // Add into disposed under it. Now it is said, and the collection
                // and the token source are left to the collector rather than
                // disposed: the late Add then fails as adding-completed, which the
                // renderer already treats as the end.
                Emit(SessionEvent.Error(
                    $"the renderer did not stop within {RendererStopTimeout.TotalSeconds:0.#} s of being " +
                    "cancelled; it is still inside the synthesizer, and the next utterance may start beside it"));
            }

            if (cancelled)
            {
                // Clear a stop request the writer never got to see.
                //
                // Stop() sets the sink's flush flag from the stopping thread,
                // and only the writer consumes it — between blocks, inside
                // Write. But a stop arriving during Preparing unwinds through
                // the renderer and the cancellation token WITHOUT EVER ENTERING
                // Write, so nothing consumes the flag and it survives this
                // utterance. The next utterance's very first write then trips
                // it, flushes, and throws — so that utterance dies silently,
                // and the press after it works, because tripping the flag is
                // also what clears it.
                //
                // The symptom is a hotkey that needs "a couple of presses" to
                // restart after every stop, which reads as the key being
                // unreliable rather than as a bug with a cause. Reported from
                // real use; no test could have found it, because the fakes are
                // only ever driven through the path where Write does the
                // clearing for you.
                //
                // Safe here: this is the writer thread and the write loop has
                // finished, which is the whole reason RequestFlush exists as a
                // separate member (see PulseAudioSink's threading remarks).
                try { _sink.Flush(); } catch { /* the device is going away */ }

                Finish(SessionEventKind.Stopped, null);
            }
        }
    }

    private void Release(BoundaryScheduler scheduler, PlaybackClock clock)
    {
        foreach (var e in scheduler.Advance(clock.PlayedFrames))
        {
            lock (_gate) _lastBoundary = e;
            Emit(new SessionEvent
            {
                Kind = e.Kind == BoundaryKind.Word
                    ? SessionEventKind.WordBoundary
                    : SessionEventKind.SentenceBoundary,
                SourceOffset = e.SourceOffset,
                SourceLength = e.SourceLength,
                AudioSeconds = (double)e.Frame / clock.SampleRate,
            });
        }
    }

    private void Finish(SessionEventKind kind, double? audioSeconds)
    {
        // Keep terminal event + property clearing + Idle transition atomic under
        // _emitGate so a racing Stop() cannot announce Stopping after Finished.
        lock (_emitGate)
        {
            Emit(new SessionEvent { Kind = kind, AudioSeconds = audioSeconds });

            bool emitIdle;
            lock (_gate)
            {
                _currentText = null;
                _currentStartOffset = 0;
                _lastBoundary = null;

                emitIdle = _state != SpeechState.Idle;
                _state = SpeechState.Idle;
                if (!_disposed && !_unpausedDisposed) _unpaused.Set();
                _paused = false;
            }
            if (emitIdle)
                Emit(SessionEvent.Of(SpeechState.Idle));
        }
    }

    /// <summary>Preparing to Speaking, and nothing else to Speaking — see the write loop.</summary>
    private void PromoteToSpeaking()
    {
        lock (_emitGate)
        {
            lock (_gate)
            {
                if (_state != SpeechState.Preparing) return;
                _state = SpeechState.Speaking;
            }
            Emit(SessionEvent.Of(SpeechState.Speaking));
            Emit(SessionEvent.Of(SessionEventKind.Started));
        }
    }

    private void Emit(SessionEvent e)
    {
        // Invoke each subscriber independently so one throwing handler cannot
        // starve other subscribers (e.g., TrayIcon or another IPC listener).
        var handlers = Emitted;
        if (handlers is null) return;
        foreach (Action<SessionEvent> sub in handlers.GetInvocationList())
        {
            try { sub(e); } catch { /* swallow */ }
        }
    }

    private readonly record struct RenderedItem(
        int Index,
        short[] Pcm,
        IReadOnlyList<WordTiming>? WordTimings,
        bool IsStreaming,
        bool IsChunkFinal,
        bool SuppressProportional = false);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Task worker = StopInternal();
        bool completed = false;
        try { completed = worker.Wait(DisposeTimeout); } catch { completed = true; }
        if (completed)
        {
            lock (_gate)
            {
                _unpausedDisposed = true;
                _paused = false;
                _unpaused.Dispose();
            }
        }
    }
}
