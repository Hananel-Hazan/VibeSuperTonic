using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Daemon.Interop;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Coordinates interactive speech verbs (<c>toggle</c>, <c>read</c>, <c>speak</c>,
/// <c>seek</c>, <c>pause</c>, <c>rate</c>, <c>stop</c>), two-phase utterance launch
/// (off-gate cold ONNX load + on-gate epoch re-confirm), and <see cref="ToggleGate"/> state.
/// </summary>
internal sealed class UtteranceCoordinator(
    DaemonOptions options, HostConfig config, SpeechSession session, ISelectionSource selection,
    LazyAudioSink? sink, EngineRegistry? engines, ClientDisplay clientDisplay,
    DaemonStatusService status, object utteranceGate, object configGate)
{
    private readonly ToggleGate _gate = new();
    private readonly object _gateLock = new();
    private bool _utteranceStarted;
    private long _utteranceEpoch, _loadingEpoch;
    private string? _loadingSlot, _loadingText, _activeVoice, _activeLanguage, _pendingVoice, _pendingLanguage;
    private int _rateSteps;
    private volatile bool _modelLoaded;

    internal long UtteranceEpoch => Volatile.Read(ref _utteranceEpoch);
    internal bool UtteranceStarted => Volatile.Read(ref _utteranceStarted);
    internal void MarkUtteranceStarted() => Volatile.Write(ref _utteranceStarted, true);
    internal bool ModelLoaded { get => _modelLoaded; set => _modelLoaded = value; }
    internal bool IsLoading { get { lock (_gateLock) return _loadingSlot is not null; } }
    internal string? LoadingSlotSnapshot { get { lock (_gateLock) return _loadingSlot; } }
    internal double CurrentRateScale { get { lock (_gateLock) return Protocol.RateScale(_rateSteps); } }
    internal int RateStepsNow() { lock (_gateLock) return _rateSteps; }

    internal void AdvanceEpochAndClearLoading(bool noteStopping = false)
    {
        Interlocked.Increment(ref _utteranceEpoch);
        lock (_gateLock)
        {
            ClearLoadingLocked();
            if (noteStopping) _gate.NoteState(SpeechState.Stopping);
        }
    }

    internal void HandleSessionStateChanged(SessionEvent e)
    {
        if (e.Kind != SessionEventKind.StateChanged || e.State is not { } state) return;
        lock (_gateLock)
        {
            _gate.NoteState(state);
            if (state == SpeechState.Preparing) { _activeVoice = _pendingVoice; _activeLanguage = _pendingLanguage; _pendingVoice = null; _pendingLanguage = null; }
            else if (state == SpeechState.Idle) { _activeVoice = null; _activeLanguage = null; }
        }
    }

    internal Response Speak(Request request) =>
        string.IsNullOrWhiteSpace(request.Text) ? Response.Fail("speak needs text") : StartSpeaking(request.Text, request);

    internal Response Stop()
    {
        AdvanceEpochAndClearLoading(noteStopping: true);
        session.Stop();
        return Response.Success();
    }

    internal Response Pause() => SetPaused(pause: true);
    internal Response Resume() => SetPaused(pause: false);

    private Response SetPaused(bool pause)
    {
        bool shouldCue = session.State != SpeechState.Idle && (pause ? !session.IsPaused : session.IsPaused);
        if (pause) session.Pause(); else session.Resume();
        if (shouldCue) status.PlayEarcon(pause ? EarconKind.Pause : EarconKind.Resume);
        return Response.Success();
    }

    internal Response PauseToggle()
    {
        if (session.State == SpeechState.Idle)
            return new Response { Ok = true, Notice = "nothing is being read" };
        bool resuming = session.IsPaused;
        SetPaused(!resuming);
        return new Response { Ok = true, Notice = resuming ? "resumed" : "paused" };
    }

    internal Response ReadSelection(Request request)
    {
        lock (_gateLock)
        {
            if (!_gate.PressToRead(Environment.TickCount64))
            {
                DaemonLog.Write($"press ignored: within the {ToggleGate.DefaultDebounceMs} ms debounce window");
                return Response.Success(ToggleAction.Ignored);
            }
        }

        string? text = request.Text;
        string? notice = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            var sel = CaptureSelection(request);
            if (!sel.Ok) { status.PlayEarcon(EarconKind.Notice); return Refuse(sel.Reason!); }
            text = sel.Text;
            notice = sel.Notice;
            if (notice is { Length: > 0 }) DaemonLog.Write($"selection: {notice}");

            bool sameAsActiveOrLoading = false;
            SpeechState currentState = session.State;
            if (currentState != SpeechState.Idle)
                sameAsActiveOrLoading = string.Equals(text, session.CurrentText, StringComparison.Ordinal);
            else lock (_gateLock)
                if (_loadingSlot is not null && string.Equals(text, _loadingText, StringComparison.Ordinal))
                    (sameAsActiveOrLoading, currentState) = (true, SpeechState.Preparing);
            if (sameAsActiveOrLoading)
            {
                AdvanceEpochAndClearLoading(noteStopping: true);
                DaemonLog.Write($"press stops: already reading this selection ({text!.Length} chars, {currentState})");
                session.Stop();
                return Response.Success(ToggleAction.Stop);
            }
        }

        return PrepareAndLaunch((out Response? early, out bool reloaded) => LaunchUtterancePrepareLocked(
            text!, request, notice, stopFirst: true, startOffset: 0, startPaused: false,
            ToggleAction.Speak, checkIdleBeforeReserve: false, out early, out reloaded));
    }

    internal Response Seek(Request request) =>
        PrepareAndLaunch((out Response? early, out bool reloaded) => SeekPrepareLocked(request, out early, out reloaded));

    private (SpeechState State, int Position, string? CurrentText, string? LastText, bool Paused, string? Voice, string? Lang) ReadPlaybackSnapshot()
    {
        lock (_gateLock)
        {
            int pos = session.LastBoundary?.SourceOffset ?? session.CurrentStartOffset;
            Thread.MemoryBarrier();
            return (session.State, pos, session.CurrentText, session.LastText, session.IsPaused, _activeVoice, _activeLanguage);
        }
    }

    private PreparedUtterance? SeekPrepareLocked(Request request, out Response? earlyReply, out bool configReloaded)
    {
        configReloaded = false;
        var (state, position, currentText, lastText, _, activeVoice, activeLanguage) = ReadPlaybackSnapshot();
        bool idle = state == SpeechState.Idle || currentText is null;
        string? text = request.Text ?? currentText ?? lastText;

        int offset;
        if (request.Sentences is int skip)
        {
            text = currentText ?? lastText;
            if (string.IsNullOrEmpty(text)) { earlyReply = Response.Fail("nothing has been read yet, so there is no sentence to skip to"); return null; }
            if (SentenceTarget(text, idle ? null : position, idle, skip) is not int target)
            {
                earlyReply = SentenceStarts(text).Count == 0
                    ? Response.Fail("no sentences in this text")
                    : Response.Fail(skip > 0 ? "there is no sentence after this one" : "the reading has finished");
                return null;
            }
            offset = target;
        }
        else
        {
            if (request.Offset is not int at) { earlyReply = Response.Fail("seek needs an offset"); return null; }
            if (at < 0) { earlyReply = Response.Fail("offset cannot be negative"); return null; }
            if (string.IsNullOrEmpty(text)) { earlyReply = Response.Fail("nothing has been read yet, so there is nothing to seek in"); return null; }
            offset = at;
        }

        if (offset >= text.Length) { earlyReply = Response.Fail($"offset {offset} is past the end of {text.Length} characters"); return null; }

        var effective = request;
        if (!idle && (request.Sentences is not null || request.Text is null)
            && DaemonStatusService.NonBlank(request.Voice) is null
            && (activeVoice is not null || (DaemonStatusService.NonBlank(request.Language) is null && activeLanguage is not null)))
        {
            effective = request with { Voice = activeVoice, Language = DaemonStatusService.NonBlank(request.Language) ?? activeLanguage };
        }

        return LaunchUtterancePrepareLocked(
            text, effective, notice: null, stopFirst: true, startOffset: BoundaryPlanner.SnapToWordStart(text, offset),
            startPaused: false, ToggleAction.Speak, checkIdleBeforeReserve: false, out earlyReply, out configReloaded);
    }

    internal static int? SentenceTarget(string text, int? position, bool idle, int skip)
    {
        var sentences = SentenceStarts(text);
        if (sentences.Count == 0) return null;

        int current = idle ? sentences.Count : 0;
        if (!idle)
        {
            int at = position ?? 0;
            for (int i = 0; i < sentences.Count; i++)
                if (sentences[i] <= at) current = i;
        }

        long target = (long)current + skip;
        return target >= sentences.Count ? null : sentences[(int)Math.Max(0, target)];
    }

    internal static List<int> SentenceStarts(string text)
    {
        var starts = new List<int>();
        int cursor = 0;
        foreach (string sentence in SentenceChunker.SplitSentences(text, maxLength: 1))
        {
            int start = -1;
            foreach (char ch in sentence)
            {
                if (char.IsWhiteSpace(ch)) continue;
                while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
                if (cursor >= text.Length || text[cursor] != ch) return starts;
                if (start < 0) start = cursor;
                cursor++;
            }
            if (start >= 0) starts.Add(start);
        }
        return starts;
    }

    internal Response StepRate(Request request)
    {
        if (request.RateSteps is not int steps) return Response.Fail("rate needs a step");

        int prev, now;
        lock (_gateLock)
        {
            prev = _rateSteps;
            long next = request.RateAbsolute == true ? steps : (long)_rateSteps + steps;
            _rateSteps = (int)Math.Clamp(next, -Protocol.MaxRateSteps, Protocol.MaxRateSteps);
            now = _rateSteps;
        }

        string notice = $"speed {Protocol.RateScale(now):0.00}x of the configured rate (step {now:+0;-0;0})";
        if (Math.Abs(steps) > 0 && Math.Abs(now) == Protocol.MaxRateSteps && request.RateAbsolute != true)
            notice += ", the limit";
        DaemonLog.Write($"rate: {notice}");
        if (now != prev) status.PlayEarcon(now > prev ? EarconKind.RateUp : EarconKind.RateDown);

        return PrepareAndLaunch((out Response? earlyReply, out bool configReloaded) =>
        {
            configReloaded = false;
            var (state, offset, text, _, keepPaused, voice, language) = ReadPlaybackSnapshot();
            if (state is not (SpeechState.Preparing or SpeechState.Speaking) || text is null || offset >= text.Length)
            {
                earlyReply = new Response { Ok = true, Notice = notice };
                return null;
            }

            return LaunchUtterancePrepareLocked(
                text, new Request { Verb = RequestVerb.Seek, Voice = voice, Language = language },
                notice, stopFirst: true, startOffset: BoundaryPlanner.SnapToWordStart(text, offset),
                startPaused: keepPaused, successAction: null, checkIdleBeforeReserve: false,
                out earlyReply, out configReloaded);
        });
    }

    internal Response Toggle(Request request)
    {
        ToggleAction action;
        lock (_gateLock) { _gate.NoteState(EffectiveSpeechStateLocked()); action = _gate.Press(Environment.TickCount64); }

        switch (action)
        {
            case ToggleAction.Speak:
                if (!string.IsNullOrWhiteSpace(request.Text))
                {
                    var directReply = StartSpeaking(request.Text, request);
                    return directReply.Action is not null ? directReply : directReply with { Action = action };
                }

                var sel = CaptureSelection(request);
                if (!sel.Ok) { lock (_gateLock) _gate.NoteState(EffectiveSpeechStateLocked()); return Response.Fail(sel.Reason!); }
                var speakReply = StartSpeaking(sel.Text, request, sel.Notice);
                return speakReply.Action is not null ? speakReply : speakReply with { Action = action };

            case ToggleAction.Stop:
                AdvanceEpochAndClearLoading(noteStopping: true);
                session.Stop();
                return Response.Success(ToggleAction.Stop);

            default:
                return Response.Success(ToggleAction.Ignored);
        }
    }

    internal Response StartSpeaking(string text, Request request, string? notice = null) =>
        PrepareAndLaunch((out Response? early, out bool reloaded) => LaunchUtterancePrepareLocked(
            text, request, notice, stopFirst: false, startOffset: 0, startPaused: false,
            successAction: null, checkIdleBeforeReserve: true, out early, out reloaded));

    private delegate PreparedUtterance? PrepareLockedDelegate(out Response? earlyReply, out bool configReloaded);

    private Response PrepareAndLaunch(PrepareLockedDelegate prepare)
    {
        bool configReloaded;
        PreparedUtterance? prep;
        Response? earlyReply;
        lock (utteranceGate) prep = prepare(out earlyReply, out configReloaded);
        if (configReloaded) status.NotifyConfigReloaded();
        return prep is not null ? FinishUtteranceLaunch(prep) : earlyReply!;
    }

    private SelectionResult CaptureSelection(Request request)
    {
        var disp = clientDisplay.ForWindow(File.Exists);
        string? display = !string.IsNullOrWhiteSpace(request.Display) ? request.Display : disp.GetValueOrDefault("DISPLAY");
        if (selection is X11SelectionSource && NativeXAuthority.Apply(disp) is { } changed)
            DaemonLog.Write(changed);

        if (request.Clipboard == true)
            return selection is IClipboardCapture clipboard
                ? clipboard.CaptureClipboard(display)
                : SelectionResult.None("this desktop's selection reader cannot read the clipboard.");

        if (selection is WaylandSelectionSource wayland)
            return wayland.Capture(display, () =>
            {
                if (session.State != SpeechState.Idle) return session.CurrentText;
                lock (_gateLock) return _loadingSlot is not null ? _loadingText : null;
            });
        return selection.Capture(display);
    }

    private PreparedUtterance? LaunchUtterancePrepareLocked(
        string text, Request request, string? notice, bool stopFirst, int startOffset, bool startPaused,
        ToggleAction? successAction, bool checkIdleBeforeReserve, out Response? earlyReply, out bool configReloaded)
    {
        configReloaded = false;
        earlyReply = null;
        Volatile.Write(ref _utteranceStarted, true);

        if (checkIdleBeforeReserve)
        {
            SpeechState current = session.State;
            if (current != SpeechState.Idle) { lock (_gateLock) _gate.NoteState(current); earlyReply = Response.Fail($"busy ({current})"); return null; }
            lock (_gateLock) if (_loadingSlot is not null) { _gate.NoteState(SpeechState.Preparing); earlyReply = Response.Fail("busy (Preparing)"); return null; }
        }

        long myEpoch = Interlocked.Increment(ref _utteranceEpoch);
        if (stopFirst) { session.Stop(); try { session.Completion.Wait(3000); } catch { } }
        if (Volatile.Read(ref _utteranceEpoch) != myEpoch) { earlyReply = Response.Success(ToggleAction.Ignored); return null; }
        if (CheckModelsReadyLocked(request.Voice, request.Language, out configReloaded) is { } refusal) { earlyReply = refusal; return null; }

        engines?.RetireStaleSlotsWhenIdle();

        string planSlice = startOffset > 0 && startOffset < text.Length ? text[startOffset..] : text;
        var prep = ResolveUtterancePlanLocked(
            myEpoch, text, planSlice, request.Voice, request.Language,
            stopFirst, startOffset, startPaused, successAction, notice, out var planRefusal);
        if (prep is null) { earlyReply = planRefusal!; return null; }

        lock (_gateLock) { _loadingEpoch = myEpoch; _loadingSlot = prep.EffectiveVoice; _loadingText = text; _gate.NoteState(SpeechState.Preparing); }
        return prep;
    }

    private Response FinishUtteranceLaunch(PreparedUtterance prep)
    {
        EngineRegistry.EngineLease? utteranceLease = null;
        try
        {
            if (Volatile.Read(ref _utteranceEpoch) != prep.Epoch)
                return Response.Success(ToggleAction.Ignored);

            int selectedSampleRate = 0;
            if (engines is not null)
            {
                if (prep.InitialRuns is { Count: > 1 })
                {
                    foreach (string voice in prep.InitialRuns.Select(r => r.Voice).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (engines.ValidateVoice(voice) is { } runError)
                        {
                            lock (_gateLock) ClearLoadingIfEpochLocked(prep.Epoch);
                            return Refuse(runError);
                        }
                    }
                }

                // Phase 2: pin EngineLease off utteranceGate during cold ONNX load.
                var sel = engines.Select(prep.EffectiveVoice, out utteranceLease, () => Volatile.Read(ref _utteranceEpoch) != prep.Epoch);
                if (!CheckSelectionOutcome(sel, prep.Epoch, out selectedSampleRate, out var selReply)) return selReply!;
            }

            lock (utteranceGate)
            {
                if (Volatile.Read(ref _utteranceEpoch) != prep.Epoch) return Response.Success(ToggleAction.Ignored);

                if (engines is not null)
                {
                    // Phase 3: re-confirm active slot inside utteranceGate before retuning/starting.
                    var reconfirm = engines.Select(prep.EffectiveVoice, () => Volatile.Read(ref _utteranceEpoch) != prep.Epoch);
                    if (!CheckSelectionOutcome(reconfirm, prep.Epoch, out selectedSampleRate, out var reReply)) return reReply!;
                }

                if (selectedSampleRate > 0 && sink is not null && sink.Retune(selectedSampleRate))
                    DaemonLog.Write($"audio: re-tuned to {selectedSampleRate} Hz for {prep.Plan.Engine}");

                var sessionOptions = BuildSessionOptions(prep);
                session.Options = sessionOptions;
                if (CheckSinkReady() is { } sinkRefusal) return sinkRefusal;

                lock (_gateLock) { _pendingVoice = prep.RequestedVoice; _pendingLanguage = prep.RequestedLanguage; ClearLoadingIfEpochLocked(prep.Epoch); }

                bool started;
                try
                {
                    started = prep.StopFirst
                        ? session.Restart(prep.Text, prep.Plan.Synthesis, 0, prep.StartOffset, prep.Notice, sessionOptions, prep.StartPaused)
                        : session.Speak(prep.Text, prep.Plan.Synthesis, notice: prep.Notice, sessionOptions: sessionOptions);
                }
                finally { lock (_gateLock) { _pendingVoice = null; _pendingLanguage = null; } }

                if (!started)
                {
                    if (prep.StopFirst) return Refuse($"busy ({session.State})");
                    lock (_gateLock) _gate.NoteState(session.State);
                    return Response.Fail($"busy ({session.State})");
                }

                lock (_gateLock) _gate.NoteState(session.State);
                _modelLoaded = true;
                return new Response { Ok = true, Action = prep.SuccessAction, Notice = prep.Notice };
            }
        }
        finally
        {
            try { utteranceLease?.Dispose(); } catch { }
            lock (_gateLock) if (ClearLoadingIfEpochLocked(prep.Epoch) && session.State == SpeechState.Idle) _gate.NoteState(SpeechState.Idle);
        }
    }

    private bool CheckSelectionOutcome(EngineRegistry.Selection selection, long epoch, out int sampleRate, out Response? reply)
    {
        sampleRate = 0;
        if (Volatile.Read(ref _utteranceEpoch) != epoch) { reply = Response.Success(ToggleAction.Ignored); return false; }
        if (selection.NeedsIdle) { lock (_gateLock) ClearLoadingIfEpochLocked(epoch); reply = Refuse($"busy ({session.State})"); return false; }
        if (selection.Error is { } error) { lock (_gateLock) ClearLoadingIfEpochLocked(epoch); reply = Refuse(error); return false; }
        sampleRate = selection.SampleRate;
        reply = null;
        return true;
    }

    private Response? CheckModelsReadyLocked(string? requestedVoice, string? requestedLanguage, out bool configReloaded)
    {
        status.RefreshConfigLocked(force: false, out configReloaded);
        if (Directory.Exists(Path.Combine(config.ModelsRoot, "onnx"))) return null;

        bool installed, allowAutoDetect;
        lock (configGate)
        {
            string effective = DaemonStatusService.NonBlank(requestedVoice) ?? status.EffectiveVoice;
            installed = config.ResolveEngine(effective) != VoiceEngine.Supertonic && config.IsVoiceInstalled(effective);
            bool explicitVoice = !string.IsNullOrWhiteSpace(DaemonStatusService.NonBlank(requestedVoice) ?? DaemonStatusService.NonBlank(options.VoiceOverride));
            bool explicitLang = !string.IsNullOrWhiteSpace(DaemonStatusService.NonBlank(requestedLanguage) ?? DaemonStatusService.NonBlank(options.LanguageOverride));
            allowAutoDetect = !explicitVoice && !explicitLang && config.Settings.AutoDetectLanguage && config.HasAnyInstalledEngine();
        }

        return installed || allowAutoDetect ? null
            : Refuse($"no models under {config.ModelsRoot}. Open VibeSuperTonic and install a voice or download the model set.");
    }

    private Response? CheckSinkReady()
    {
        if (sink is null) return null;
        int before = sink.Reconnects;
        if (!sink.TryOpen(out string? audioError)) return Refuse($"no audio device available: {audioError}");
        if (sink.Reconnects != before)
            DaemonLog.Write($"audio device was lost ({sink.LastLoss}) — reopened, {sink.Reconnects} time(s) this run");
        return null;
    }

    private PreparedUtterance? ResolveUtterancePlanLocked(
        long epoch, string fullText, string planSlice, string? voice, string? language,
        bool stopFirst, int startOffset, bool startPaused, ToggleAction? successAction,
        string? notice, out Response? refusal)
    {
        int rateSteps;
        lock (_gateLock) rateSteps = _rateSteps;
        string? requestedVoice = DaemonStatusService.NonBlank(voice) ?? DaemonStatusService.NonBlank(options.VoiceOverride);
        string? requestedLanguage = DaemonStatusService.NonBlank(language) ?? DaemonStatusService.NonBlank(options.LanguageOverride);
        double rateScale = rateSteps == 0 ? 1.0 : Protocol.RateScale(rateSteps);

        HostConfig.UtterancePlan plan;
        SpeechSessionOptions baseSessionOptions;
        string effectiveVoice;
        string? routeNotice = null;
        bool multiRun = false;
        IReadOnlyList<HostConfig.ResolvedScriptRun>? initialRuns = null;
        bool hasSupertonicOnnx = Directory.Exists(Path.Combine(config.ModelsRoot, "onnx"));
        bool missingModels = false;

        lock (configGate)
        {
            if (config.Settings.AutoDetectLanguage && requestedLanguage is null && !string.IsNullOrEmpty(planSlice))
            {
                initialRuns = config.ResolveScriptRuns(planSlice, requestedVoice, requestedLanguage, rateScale, out routeNotice);
                if (!hasSupertonicOnnx)
                    missingModels = initialRuns.Any(r => config.ResolveEngine(r.Voice) == VoiceEngine.Supertonic || !config.IsVoiceInstalled(r.Voice));
                plan = initialRuns[0].Plan;
                effectiveVoice = initialRuns[0].Voice;
                baseSessionOptions = config.SessionOptionsFor(effectiveVoice);
                multiRun = true;
            }
            else
            {
                plan = config.Utterance(requestedVoice, requestedLanguage, rateScale);
                baseSessionOptions = config.SessionOptionsFor(requestedVoice);
                effectiveVoice = requestedVoice ?? config.ConfiguredVoice;
                if (!hasSupertonicOnnx && (config.ResolveEngine(effectiveVoice) == VoiceEngine.Supertonic || !config.IsVoiceInstalled(effectiveVoice)))
                    missingModels = true;
            }
        }

        string? combinedNotice = Combine(notice, Combine(routeNotice, plan.Note));
        if (missingModels)
        {
            refusal = Refuse($"no models under {config.ModelsRoot}. Open VibeSuperTonic and install a voice or download the model set.");
            return null;
        }

        refusal = null;
        return new PreparedUtterance(
            epoch, fullText, stopFirst, startOffset, startPaused, successAction, combinedNotice,
            requestedVoice, requestedLanguage, rateScale, plan, baseSessionOptions, effectiveVoice, multiRun, initialRuns);
    }

    private SpeechSessionOptions BuildSessionOptions(PreparedUtterance prep)
    {
        Func<string, IReadOnlyList<SpeechUtteranceRun>>? planRuns = null;
        if (prep.MultiRun)
        {
            bool useKnownRates = engines is not null;
            planRuns = activeSlice =>
            {
                IReadOnlyList<HostConfig.ResolvedScriptRun> resolved;
                lock (configGate)
                    resolved = config.ResolveScriptRuns(activeSlice, prep.RequestedVoice, prep.RequestedLanguage, prep.RateScale, out _);
                return resolved.Select(r => new SpeechUtteranceRun(
                    r.Start, r.Length, r.Plan.Synthesis, r.Language, r.Plan.StretchFactor,
                    Math.Clamp(r.ScopedSettings.PitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones),
                    SpeechRate.VolumeScale(r.ScopedSettings.VolumeTrimDb),
                    Math.Clamp(r.ScopedSettings.InterChunkSilenceMs, 0, HostConfig.MaxInterChunkSilenceMs),
                    r.ScopedSettings.TrimChunkEdges, r.ScopedSettings.TrimLeadingSilence ?? false,
                    useKnownRates ? r.KnownSampleRate : 0)).ToList();
            };
        }

        return prep.BaseSessionOptions with
        {
            StretchFactor = prep.Plan.StretchFactor,
            Language = prep.RequestedLanguage ?? prep.BaseSessionOptions.Language,
            PlanRuns = planRuns,
        };
    }

    private SpeechState EffectiveSpeechStateLocked() =>
        session.State != SpeechState.Idle ? session.State : (_loadingSlot is not null ? SpeechState.Preparing : SpeechState.Idle);
    private void ClearLoadingLocked() { _loadingSlot = null; _loadingText = null; _loadingEpoch = 0; }
    private bool ClearLoadingIfEpochLocked(long epoch) { if (_loadingEpoch != epoch) return false; ClearLoadingLocked(); return true; }

    private Response Refuse(string message)
    {
        lock (_gateLock) _gate.NoteState(EffectiveSpeechStateLocked());
        DaemonLog.Write($"refused: {message}");
        status.RecordError($"refused: {message}");
        return Response.Fail(message);
    }

    private static string? Combine(string? first, string? second) => first is null ? second : second is null ? first : $"{first} {second}";

    internal sealed record PreparedUtterance(
        long Epoch, string Text, bool StopFirst, int StartOffset, bool StartPaused,
        ToggleAction? SuccessAction, string? Notice, string? RequestedVoice, string? RequestedLanguage,
        double RateScale, HostConfig.UtterancePlan Plan, SpeechSessionOptions BaseSessionOptions,
        string EffectiveVoice, bool MultiRun, IReadOnlyList<HostConfig.ResolvedScriptRun>? InitialRuns);
}
