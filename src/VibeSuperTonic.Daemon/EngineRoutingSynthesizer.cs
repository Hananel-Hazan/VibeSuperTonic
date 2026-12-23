using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Which engine speaks, decided per utterance from the voice and changed only
/// between them.
///
/// <para><b>The third layer of the same rule.</b> The audio device reconnects
/// between utterances (<c>LazyAudioSink</c>), the execution provider changes
/// between utterances (<see cref="ProviderSwitchingSynthesizer"/>), and now the
/// engine does too — all for the identical reason: a fresh anything has rendered
/// or played nothing while the clock and every scheduled boundary are counted
/// against the old one. Here it is sharper still, because the engines do not
/// share a sample rate: a switch inside an utterance would play the remainder at
/// the wrong speed as well as putting the highlight permanently wrong.</para>
///
/// <para><b>Both engines stay warm.</b> P2 measured a Piper session at 138-194 MB
/// against Supertonic's ~830 MB, so loading one does not have to evict the other
/// and a user who alternates does not pay a model load per press. One Piper
/// voice is held at a time; changing voice disposes the previous one after the
/// swap, off the gate, exactly as the provider switch does.</para>
///
/// <para><b>A refusal is not a fallback.</b> If the voice names a Piper voice
/// and that engine cannot be built — espeak-ng missing, a truncated download —
/// the utterance fails with a sentence naming the cause. Quietly speaking in
/// another voice would be a hotkey that works and lies, which is worse than one
/// that says why it cannot.</para>
/// </summary>
public sealed class EngineRoutingSynthesizer : ISynthesizer
{
    private readonly ISynthesizer _supertonic;
    private readonly PiperVoiceStore _store;

    /// <summary>
    /// The installed Piper voices, for the paths that change them. Exposed so
    /// <c>voice install</c> and <c>voice remove</c> can say "the store just
    /// changed" rather than waiting for a timestamp to notice.
    /// </summary>
    public PiperVoiceStore Voices => _store;
    private readonly Func<string, ISynthesizer> _buildPiper;
    private readonly Func<SpeechStateProbe> _sessionIdle;
    private readonly Action<string> _log;

    private readonly object _gate = new();
    private ISynthesizer _current;
    private string? _currentPiperVoice;
    private ISynthesizer? _piper;
    private string? _auxPiperVoice;
    private ISynthesizer? _auxPiper;

    /// <summary>
    /// Engines a render is holding, and how many renders hold each. Compared by
    /// reference: two instances of one voice are two sessions.
    /// </summary>
    private readonly Dictionary<ISynthesizer, int> _pins = new(ReferenceEqualityComparer.Instance);

    /// <summary>Swapped out while pinned: disposed when the last render lets go.</summary>
    private readonly HashSet<ISynthesizer> _retired = new(ReferenceEqualityComparer.Instance);

    /// <summary>Piper voices a render is speaking through, for <see cref="IsRendering"/>.</summary>
    private readonly Dictionary<string, int> _pinnedVoices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Voices whose calibration has been attempted, so a failure is not retried per press.</summary>
    private readonly HashSet<string> _calibrationAttempted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _calibrationTokens = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <param name="supertonic">
    /// The provider-switching Supertonic synthesizer. Owned by the caller's
    /// <c>using</c>, not by this class — it is the default engine and outlives
    /// every switch.
    /// </param>
    /// <param name="buildPiper">Builds a Piper synthesizer for a model path.</param>
    /// <param name="sessionIdle">Whether it is safe to swap right now.</param>
    public EngineRoutingSynthesizer(
        ISynthesizer supertonic,
        PiperVoiceStore store,
        Func<string, ISynthesizer> buildPiper,
        Func<SpeechStateProbe> sessionIdle,
        Action<string> log)
    {
        _supertonic = supertonic ?? throw new ArgumentNullException(nameof(supertonic));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildPiper = buildPiper ?? throw new ArgumentNullException(nameof(buildPiper));
        _sessionIdle = sessionIdle ?? throw new ArgumentNullException(nameof(sessionIdle));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _current = supertonic;
    }

    /// <summary>Which engine is in force, for <c>status</c> and the log.</summary>
    public string Engine
    {
        get { lock (_gate) return _currentPiperVoice is null ? "supertonic" : "piper"; }
    }

    /// <summary>The Piper voice in force, or null while Supertonic is speaking.</summary>
    public string? PiperVoice
    {
        get { lock (_gate) return _currentPiperVoice; }
    }

    /// <summary>What <see cref="Select"/> decided.</summary>
    /// <param name="Changed">The engine or the voice actually moved.</param>
    /// <param name="SampleRate">What the sink must be tuned to before this utterance.</param>
    /// <param name="Error">Why the requested voice cannot speak, or null.</param>
    /// <param name="NeedsIdle">
    /// The engine would have changed, and the session is busy. <b>Not an error on
    /// its own</b>: a caller that is about to interrupt — which is what the read
    /// key does on every press — stops the session, waits, and asks again. A
    /// caller that is not gets a refusal, which is the same refusal
    /// <c>Speak</c> would have given it.
    /// </param>
    public readonly record struct Selection(
        bool Changed, int SampleRate, string? Error, bool NeedsIdle = false);

    /// <summary>
    /// Point this at the engine <paramref name="voiceId"/> belongs to.
    ///
    /// <para>Called from the daemon's speak funnel, in the same idle window as
    /// the provider switch and before the session starts scheduling anything. A
    /// swap while the session is busy is refused rather than deferred: the
    /// utterance in flight is using the current engine, and the next press asks
    /// again.</para>
    /// </summary>
    public Selection Select(string? requestedId) => SelectCore(requestedId, pin: false, out _);

    /// <summary>
    /// <see cref="Select"/>, and hold on to the engine it chose for as long as
    /// <paramref name="lease"/> is not disposed. For <c>render</c>.
    ///
    /// <para><b>Why a render pins rather than counting as "busy".</b> Select's
    /// rule is that the engine may change only while nothing is using it, and
    /// "nothing" was asked of the session alone — but a render is not speech and
    /// never touches the session. Reported 2026-10-04: Orca reading through a
    /// Piper voice, a hotkey asks for Supertonic, Select sees an idle session
    /// and swaps; the render's remaining chunks then went to Supertonic carrying
    /// <see cref="PiperOptions"/>, <c>Require</c> threw, and the sentence was
    /// cut off while the Piper session it had been using was disposed under
    /// it.</para>
    ///
    /// <para>Counting renders as busy would have closed that by turning it
    /// round: the press would be refused while a screen reader renders, which
    /// on a machine that runs one is very nearly always, and a second render for
    /// another voice — Orca changing language straight after a STOP whose
    /// IOException the first render has not seen yet — would be refused too.
    /// <c>RenderAdmission</c> decided that the press wins, and that stays true.
    /// Instead the render keeps the instance it started with: a swap moves
    /// <c>_current</c> for everyone else, and a swapped-out Piper session that a
    /// render still holds is disposed when the render lets go rather than
    /// immediately. The cost is a second Piper session — 138-194 MB — for the
    /// rest of one utterance.</para>
    ///
    /// <para>Taken under the same lock as the decision, so there is no window
    /// between choosing an engine and holding it. Null whenever the selection
    /// carries an <see cref="Selection.Error"/> or <see cref="Selection.NeedsIdle"/>.</para>
    /// </summary>
    public Selection Select(string? requestedId, out EngineLease? lease) =>
        SelectCore(requestedId, pin: true, out lease);

    /// <summary>
    /// The voice the daemon points itself at when it starts: <c>--voice</c>, or
    /// the configured voice.
    ///
    /// <para><b>The configured voice, not <c>DefaultVoice</c>.</b> Until
    /// 2026-11-09 startup read <c>Settings.DefaultVoice</c>, which is only ever
    /// written for a Supertonic style. A user on <c>piper:de_DE-thorsten-high</c>
    /// got Supertonic selected at every start, and the Piper load plus its first
    /// calibration landed on the first press, which is what the startup selection
    /// exists to avoid. <see cref="HostConfig.ConfiguredVoice"/> prefers
    /// <c>VoiceId</c>, the same answer every other reader of "the default voice"
    /// gets.</para>
    /// </summary>
    public static string StartupVoice(string? voiceOverride, HostConfig config) =>
        string.IsNullOrWhiteSpace(voiceOverride) ? config.ConfiguredVoice : voiceOverride.Trim();

    /// <summary>
    /// The daemon's startup selection: point at <paramref name="voiceId"/>'s
    /// engine without loading Supertonic.
    ///
    /// <para><b>Why this is not <see cref="Select"/>.</b> Select answers with the
    /// engine's sample rate, and the Supertonic engine answers that by loading
    /// its model (<c>OrtSynthesizer.SampleRate => EnsureLoaded().SampleRate</c>).
    /// Called from startup, that loaded 380 MB before the control socket was
    /// bound, on every start: the first press after login waited for it,
    /// <c>--preload</c> changed nothing, and a Piper-only user carried
    /// Supertonic resident. The router starts on Supertonic, so for a Supertonic
    /// voice there is nothing to switch and nothing to ask; the rate is asked on
    /// the first press, which needs the model anyway.</para>
    ///
    /// <para>A Piper voice is still built here, which is the point of calling this
    /// at startup: its session and its calibration start before anyone is
    /// waiting. <see cref="Selection.SampleRate"/> is 0 when nothing was asked.
    /// Like Select, this may fail and never throws.</para>
    /// </summary>
    public Selection SelectAtStartup(string? voiceId)
    {
        VoiceId? requested = VoiceId.TryParse(voiceId, out var parsed) ? parsed : null;
        bool piper = requested is { MayBePiper: true } && _store.ModelPath(requested.Value.Bare) is not null;
        if (!piper)
        {
            lock (_gate)
            {
                if (_currentPiperVoice is null)
                {
                    _log(requested is { Engine: VoiceEngine.Piper }
                        ? $"engine: '{voiceId}' is not installed; supertonic instead, loaded on first use"
                        : $"engine: supertonic for '{voiceId ?? "(default)"}', loaded on first use");
                    return new Selection(false, 0, null);
                }
            }
        }
        return Select(voiceId);
    }

    private Selection SelectCore(string? requestedId, bool pin, out EngineLease? lease)
    {
        lease = null;
        // Accepts either form. HostConfig.Utterance already unwraps the qualified
        // id before building the options, so the press path arrives bare — but
        // `vst-ctl speak --voice piper:xxx` and the daemon's own startup call
        // both come straight from a person, and an id that names its engine
        // should not be the one form that fails to resolve.
        VoiceId? requested = VoiceId.TryParse(requestedId, out var parsed) ? parsed : null;
        string? voiceId = requested?.Bare;
        string? modelPath = requested is { MayBePiper: true } ? _store.ModelPath(voiceId) : null;

        // An explicitly piper-qualified voice that is not installed must fail
        // honestly rather than silently falling through to Supertonic.
        if (requested is { Engine: VoiceEngine.Piper } && modelPath is null)
        {
            string msg = $"Piper voice '{voiceId}' is not installed.";
            _log($"engine: {msg}");
            return new Selection(false, 0, msg);
        }

        lock (_gate)
        {
            try
            {
                var selection = SelectLocked(requestedId, voiceId, modelPath);
                if (pin && selection.Error is null && !selection.NeedsIdle)
                    lease = PinLocked(selection.SampleRate);
                return selection;
            }
            catch (Exception ex)
            {
                // READING SampleRate CAN LOAD A MODEL, and on a fresh install
                // there is no model to load.
                //
                // The fast path below says it is "cheap — one directory stat and
                // a dictionary lookup", and it is, except that `_current.SampleRate`
                // asks the Supertonic engine its rate and the engine answers by
                // loading. With models/onnx absent that throws
                // DirectoryNotFoundException, and because the daemon's STARTUP
                // calls Select to point itself at the default voice, the throw
                // left no handler between here and Main: the daemon logged "no
                // onnx/ — starting anyway; speech will fail until the models are
                // downloaded" and then died. A fresh install could not start its
                // own daemon, which is the one it needs in order to stop being a
                // fresh install.
                //
                // Found 2026-08-27 by build/smoke-test.sh on its first run, in
                // the 0.2.11 tarball packed the same day. 0.2.10 predates it; the
                // startup call arrived with P3. Nothing caught it because every
                // machine that has ever run this has models on it.
                //
                // A routing decision is now allowed to FAIL but never to throw:
                // the press path already refuses on Error before it touches the
                // rate, and the startup call already logs it.
                string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
                _log($"engine: could not select '{requestedId ?? "(default)"}' ({why})");
                return new Selection(false, 0, $"the voice '{requestedId ?? "(default)"}' is not ready — {why}");
            }
        }
    }

    /// <summary>The body of <see cref="Select"/>, under <c>_gate</c>.</summary>
    private Selection SelectLocked(string? requestedId, string? voiceId, string? modelPath)
    {
        {
            // Already there. Cheap and by far the common case — one directory
            // stat and a dictionary lookup.
            if (modelPath is null && _currentPiperVoice is null)
                return new Selection(false, _current.SampleRate, null);
            if (modelPath is not null && string.Equals(_currentPiperVoice, voiceId, StringComparison.OrdinalIgnoreCase))
                return new Selection(false, _current.SampleRate, null);

            if (_sessionIdle() != SpeechStateProbe.Idle)
                return new Selection(false, _current.SampleRate, null, NeedsIdle: true);

            if (modelPath is null)
            {
                var previous = _piper;
                _current = _supertonic;
                _currentPiperVoice = null;
                _piper = null;
                DisposeOffGate(previous, "the previous Piper voice");
                _log($"engine: piper -> supertonic, {_current.SampleRate} Hz");
                return new Selection(true, _current.SampleRate, null);
            }

            ISynthesizer built;
            try
            {
                built = _buildPiper(modelPath);
            }
            catch (Exception ex)
            {
                // Not a fallback to Supertonic: the user asked for this voice.
                string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
                _log($"engine: could not load the Piper voice '{voiceId}' ({why})");
                // Rate 0, not _current.SampleRate: a refusal is never played, and
                // asking Supertonic its rate here loads its model (on the startup
                // path too, where this refusal is only logged).
                return new Selection(false, 0,
                    $"the voice '{voiceId}' could not be loaded — {why}");
            }

            var old = _piper;
            _piper = built;
            _current = built;
            _currentPiperVoice = voiceId;
            DisposeOffGate(old, "the previous Piper voice");

            _log($"engine: {(old is null ? "supertonic" : "piper")} -> piper '{voiceId}', " +
                 $"{built.SampleRate} Hz");

            StartCalibrationIfNeededLocked(voiceId!, built);
            return new Selection(true, built.SampleRate, null);
        }
    }

    /// <summary>
    /// Measure a voice that has just been installed, without selecting it.
    ///
    /// <para><b>Why P4 does this rather than leaving it to the first press.</b>
    /// The measurement is 50-odd renders — 7 to 9 seconds for a <c>medium</c>
    /// voice, about 47 for a <c>high</c> one — and it has to happen once per
    /// voice regardless. The install is the moment the user is already watching a
    /// progress bar for that voice and is least surprised by it continuing to
    /// work; the alternative is that it happens on the first press instead, where
    /// the rate is silently served by the reciprocal and can be 20% out.</para>
    ///
    /// <para><b>It builds its own session and disposes it.</b> Selecting the
    /// voice would be the cheaper way and the wrong one: installing a voice must
    /// not change which voice the next press uses. The cost is one extra Piper
    /// session — 138-194 MB by P2's measurements — for the length of the
    /// measurement, and it is off the press path entirely.</para>
    ///
    /// <para>Returns false without measuring when the voice is already calibrated,
    /// is not in the store, or when this process has already tried and failed —
    /// the same once-per-voice-per-process rule the press path uses, for the same
    /// reason.</para>
    /// </summary>
    public bool StartCalibration(string voiceId, Action<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        if (_store.ModelPath(voiceId) is not { } modelPath) return false;
        if (_store.Calibration(voiceId) is not null) return false;

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!_calibrationAttempted.Add(voiceId)) return false;
            if (_calibrationTokens.Remove(voiceId, out var prev))
                try { prev.Cancel(); } catch { }
            cts = new CancellationTokenSource();
            _calibrationTokens[voiceId] = cts;
        }

        string path = _store.CalibrationPath(voiceId);

        _ = Task.Run(() =>
        {
            ISynthesizer? built = null;
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                progress?.Invoke($"calibrating {voiceId} — measuring its rate curve");
                built = _buildPiper(modelPath);
                var voice = (built as Onnx.Ort.PiperSynthesizer)?.Voice ?? _store.Config(voiceId);
                if (voice is null)
                {
                    _log($"calibrate: '{voiceId}' has no readable voice config");
                    return;
                }

                var curve = PiperCalibrator.Measure(
                    scale => AverageSeconds(built, voiceId, voice, scale, cts.Token),
                    DateTimeOffset.UtcNow,
                    voice.LengthScale);

                if (!MaySaveCalibration(voiceId, modelPath, path, cts))
                {
                    _log($"calibrate: '{voiceId}' cancelled before save — voice was removed");
                    return;
                }

                if (curve.TrySave(path, out string? error))
                {
                    _log($"calibrate: '{voiceId}' delivers up to {curve.MaxRate:F2}x, " +
                         $"{curve.Points.Count} points, saved to {path}");
                    progress?.Invoke($"calibrated {voiceId} — up to {curve.MaxRate:F2}x");
                }
                else
                {
                    _log($"calibrate: measured '{voiceId}' but could not save it to {path}: {error}");
                    progress?.Invoke($"measured {voiceId} but could not save the curve: {error}");
                }
            }
            catch (OperationCanceledException)
            {
                _log($"calibrate: '{voiceId}' cancelled");
            }
            catch (Exception ex)
            {
                _log($"calibrate: could not measure '{voiceId}': {ex.GetType().Name}: " +
                     $"{ex.Message.Split('\n')[0].Trim()}");
            }
            finally
            {
                (built as IDisposable)?.Dispose();
                ReleaseCalibrationToken(voiceId, cts);
            }
        });

        return true;
    }

    /// <summary>
    /// Forget that a voice was ever calibrated by this process, and cancel any
    /// in-flight background calibration so it cannot resurrect a deleted directory.
    /// </summary>
    public void ForgetCalibration(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _calibrationAttempted.Remove(voiceId);
            _calibrationTokens.Remove(voiceId, out cts);
        }
        if (cts is not null)
            try { cts.Cancel(); } catch { }
    }

    /// <summary>
    /// Release the loaded Piper session for <paramref name="voiceId"/> if it is
    /// currently active, switching back to Supertonic so a removed (or
    /// reinstalled) voice cannot be served from the deleted session.
    /// </summary>
    public bool UnloadPiperVoice(string voiceId)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed) || !parsed.MayBePiper)
            return false;
        string bare = parsed.Bare;

        lock (_gate)
        {
            bool unloaded = false;
            if (string.Equals(_auxPiperVoice, bare, StringComparison.OrdinalIgnoreCase))
            {
                var prevAux = _auxPiper;
                _auxPiper = null;
                _auxPiperVoice = null;
                DisposeOffGate(prevAux, $"removed auxiliary Piper voice '{bare}'");
                unloaded = true;
            }

            if (!string.Equals(_currentPiperVoice, bare, StringComparison.OrdinalIgnoreCase))
                return unloaded;
            if (_sessionIdle() != SpeechStateProbe.Idle)
                return unloaded;

            var previous = _piper;
            _current = _supertonic;
            _currentPiperVoice = null;
            _piper = null;
            DisposeOffGate(previous, $"removed Piper voice '{bare}'");
            _log($"engine: unloaded Piper voice '{bare}' -> supertonic");
            return true;
        }
    }

    /// <summary>
    /// Measure this voice's <c>length_scale</c> curve, once, in the background.
    ///
    /// <para><b>Why it is not on the press path.</b> It is 50-odd renders — 7 to
    /// 9 seconds for a <c>medium</c> voice and about 47 for a <c>high</c> one —
    /// and the first press with a new voice must not wait for it. Until the curve
    /// exists the daemon plans rates with
    /// <see cref="PiperRateCalibration.Reciprocal"/>, which is what upstream does
    /// and is up to 20% out; the log says which was used, and the next utterance
    /// picks up the file.</para>
    ///
    /// <para>Attempted once per voice per process. A voice whose calibration
    /// failed to write — a read-only store — must not re-measure on every press,
    /// which would be a 7-second CPU burst per utterance for the life of the
    /// daemon.</para>
    /// </summary>
    private void StartCalibrationIfNeededLocked(string voiceId, ISynthesizer synth)
    {
        if (_disposed) return;
        if (!_calibrationAttempted.Add(voiceId)) return;
        if (_store.Calibration(voiceId) is not null) return;
        if (_store.ModelPath(voiceId) is not { } modelPath) return;
        var voice = (synth as Onnx.Ort.PiperSynthesizer)?.Voice ?? _store.Config(voiceId);
        if (voice is null) return;

        if (_calibrationTokens.Remove(voiceId, out var prev))
            try { prev.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _calibrationTokens[voiceId] = cts;

        string path = _store.CalibrationPath(voiceId);
        // Pin synth (without marking _pinnedVoices as an active render) so a
        // concurrent voice switch defers disposal until calibration exits.
        _pins[synth] = _pins.GetValueOrDefault(synth) + 1;

        _ = Task.Run(() =>
        {
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                _log($"calibrate: measuring '{voiceId}' — until it finishes, a requested rate " +
                     "is served by the uncalibrated reciprocal and can be up to 20% out");

                var curve = PiperCalibrator.Measure(
                    scale => AverageSeconds(synth, voiceId, voice, scale, cts.Token),
                    DateTimeOffset.UtcNow,
                    // 1.0x means THIS VOICE's own speed, not length_scale 1.0.
                    // en_GB-vctk-medium ships 1.4 and the difference is 16%.
                    voice.LengthScale);

                if (!MaySaveCalibration(voiceId, modelPath, path, cts))
                {
                    _log($"calibrate: '{voiceId}' cancelled before save — voice was removed");
                    return;
                }

                if (curve.TrySave(path, out string? error))
                    _log($"calibrate: '{voiceId}' delivers up to {curve.MaxRate:F2}x, " +
                         $"{curve.Points.Count} points, saved to {path}");
                else
                    _log($"calibrate: measured '{voiceId}' but could not save it to {path}: {error}. " +
                         "It will be measured again on the next daemon start.");
            }
            catch (OperationCanceledException)
            {
                _log($"calibrate: '{voiceId}' cancelled");
            }
            catch (ObjectDisposedException)
            {
                _log($"calibrate: '{voiceId}' abandoned — the voice is no longer loaded");
            }
            catch (Exception ex)
            {
                _log($"calibrate: could not measure '{voiceId}': {ex.GetType().Name}: " +
                     $"{ex.Message.Split('\n')[0].Trim()}");
            }
            finally
            {
                Release(synth, voice: null);
                ReleaseCalibrationToken(voiceId, cts);
            }
        });
    }

    private bool MaySaveCalibration(string voiceId, string modelPath, string calibrationPath, CancellationTokenSource cts)
    {
        string? dir = Path.GetDirectoryName(calibrationPath);
        if (cts.IsCancellationRequested || !File.Exists(modelPath)
            || (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)))
            return false;
        lock (_gate)
        {
            return !_disposed
                   && _calibrationTokens.TryGetValue(voiceId, out var active)
                   && ReferenceEquals(active, cts)
                   && File.Exists(modelPath)
                   && (string.IsNullOrEmpty(dir) || Directory.Exists(dir));
        }
    }

    private void ReleaseCalibrationToken(string voiceId, CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (_calibrationTokens.TryGetValue(voiceId, out var active) && ReferenceEquals(active, cts))
                _calibrationTokens.Remove(voiceId);
        }
        try { cts.Dispose(); } catch { }
    }

    /// <summary>
    /// One rung: render the probe <see cref="PiperCalibrator.Repeats"/> times
    /// with the voice's OWN noise settings and average the durations. Both of
    /// those were measured decisions — see <see cref="PiperCalibrator.Repeats"/>.
    /// </summary>
    private static double AverageSeconds(
        ISynthesizer piper, string voiceId, PiperVoiceConfig voice, float lengthScale,
        CancellationToken cancellationToken)
    {
        double total = 0;
        for (int i = 0; i < PiperCalibrator.Repeats; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = new PiperOptions(voiceId,
                LengthScale: lengthScale,
                NoiseScale: voice.NoiseScale,
                NoiseW: voice.NoiseW,
                SilenceSeconds: 0f);
            total += piper.Synthesize(PiperCalibrator.ProbeText, options, cancellationToken).Length / (double)piper.SampleRate;
        }
        return total / PiperCalibrator.Repeats;
    }

    /// <summary>Under <c>_gate</c>.</summary>
    private EngineLease PinLocked(int sampleRate)
    {
        var engine = _current;
        string? voice = _currentPiperVoice;
        _pins[engine] = _pins.GetValueOrDefault(engine) + 1;
        if (voice is not null) _pinnedVoices[voice] = _pinnedVoices.GetValueOrDefault(voice) + 1;
        return new EngineLease(this, engine, voice, sampleRate);
    }

    private void Release(ISynthesizer engine, string? voice)
    {
        lock (_gate)
        {
            if (voice is not null && _pinnedVoices.TryGetValue(voice, out int v))
            {
                if (v <= 1) _pinnedVoices.Remove(voice);
                else _pinnedVoices[voice] = v - 1;
            }

            // Absent after Dispose, which has already released everything.
            if (!_pins.TryGetValue(engine, out int n)) return;
            if (n > 1) { _pins[engine] = n - 1; return; }

            _pins.Remove(engine);
            if (_retired.Remove(engine))
                DisposeOffGate(engine, "a Piper voice a render was still using");
        }
    }

    /// <summary>
    /// Whether a render is speaking through <paramref name="voiceId"/> right
    /// now, whether or not it is still the voice in force. The session's state
    /// cannot say, because a render does not use the session — which is why
    /// <c>voice remove</c> asks this too. A Piper session reads its model on
    /// first use, so deleting the files under a render that has not reached its
    /// first chunk is a render that fails.
    /// </summary>
    public bool IsRendering(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        lock (_gate) return _pinnedVoices.ContainsKey(voiceId);
    }

    /// <summary>Under <c>_gate</c>.</summary>
    private void DisposeOffGate(ISynthesizer? synth, string what)
    {
        if (synth is null) return;

        // A render that pinned it is still inside it. Disposing now is what used
        // to turn a hotkey press into a dead session in the middle of a screen
        // reader's sentence; the render's last Release disposes it instead.
        if (_pins.ContainsKey(synth))
        {
            _retired.Add(synth);
            return;
        }

        // The session is idle and no render holds it, so nothing is left inside
        // it; the dispose is seconds of native teardown that the gate should not
        // be held for.
        Task.Run(() =>
        {
            try { synth.Dispose(); }
            catch (Exception ex) { _log($"engine: releasing {what} failed: {ex.Message}"); }
        });
    }

    // ------------------------------------------------------- ISynthesizer, delegated

    public int SampleRate
    {
        get { lock (_gate) return _current.SampleRate; }
    }

    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeWithRate(text, options, out _, cancellationToken);

    internal short[] SynthesizeWithRate(
        string text,
        SynthesisOptions options,
        out int sampleRate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Supertonic is always resident and owned by the caller; route directly
        // whenever SupertonicOptions is handed in, even if a Piper voice is active
        // on another run of a multilingual utterance.
        if (options is SupertonicOptions)
        {
            sampleRate = _supertonic.SampleRate;
            return _supertonic.Synthesize(text, options, cancellationToken);
        }

        if (options is PiperOptions piperOpts)
        {
            using var pin = AcquirePiperLease(piperOpts.VoiceId);
            sampleRate = pin.SampleRate;
            return pin.Synthesize(text, options, cancellationToken);
        }

        ISynthesizer current;
        lock (_gate) current = _current;
        sampleRate = current.SampleRate;
        return current.Synthesize(text, options, cancellationToken);
    }

    private EngineLease AcquirePiperLease(string bareVoiceId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_piper is not null && string.Equals(_currentPiperVoice, bareVoiceId, StringComparison.OrdinalIgnoreCase))
                return PinSpecificLocked(_piper, bareVoiceId, _piper.SampleRate);

            if (_auxPiper is not null && string.Equals(_auxPiperVoice, bareVoiceId, StringComparison.OrdinalIgnoreCase))
                return PinSpecificLocked(_auxPiper, bareVoiceId, _auxPiper.SampleRate);

            if (_store.ModelPath(bareVoiceId) is not { } modelPath)
                throw new InvalidOperationException($"Piper voice '{bareVoiceId}' is not installed.");

            var built = _buildPiper(modelPath);
            var oldAux = _auxPiper;
            _auxPiper = built;
            _auxPiperVoice = bareVoiceId;
            DisposeOffGate(oldAux, "the previous auxiliary Piper voice");
            StartCalibrationIfNeededLocked(bareVoiceId, built);
            return PinSpecificLocked(built, bareVoiceId, built.SampleRate);
        }
    }

    private EngineLease PinSpecificLocked(ISynthesizer engine, string? voice, int sampleRate)
    {
        _pins[engine] = _pins.GetValueOrDefault(engine) + 1;
        if (voice is not null) _pinnedVoices[voice] = _pinnedVoices.GetValueOrDefault(voice) + 1;
        return new EngineLease(this, engine, voice, sampleRate);
    }

    public Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        ISynthesizer current;
        lock (_gate) current = _current;
        return current.PreloadAsync(cancellationToken);
    }

    /// <summary>
    /// Releases the Piper voice only. The Supertonic synthesizer belongs to the
    /// caller's <c>using</c> — disposing it here would dispose it twice on the
    /// ordinary shutdown path.
    /// </summary>
    public void Dispose()
    {
        List<ISynthesizer> release = [];
        CancellationTokenSource[] calibrations;
        lock (_gate)
        {
            _disposed = true;
            calibrations = _calibrationTokens.Values.ToArray();
            _calibrationTokens.Clear();

            // The retired ones too: a render still holding one at shutdown would
            // otherwise leave it for the finaliser, and the token has already
            // cancelled that render anyway.
            if (_piper is not null) release.Add(_piper);
            if (_auxPiper is not null) release.Add(_auxPiper);
            release.AddRange(_retired);
            _retired.Clear();
            _pins.Clear();
            _pinnedVoices.Clear();
            _piper = null;
            _auxPiper = null;
            _auxPiperVoice = null;
            _current = _supertonic;
            _currentPiperVoice = null;
        }

        foreach (var cts in calibrations)
        {
            try { cts.Cancel(); } catch { }
        }

        foreach (var piper in release)
        {
            try { piper.Dispose(); } catch { /* going away either way */ }
        }
    }

    /// <summary>
    /// One render's hold on the engine it was routed to. Every chunk of the
    /// render goes through this rather than through the router, so a swap made
    /// by anyone else after the render began cannot reach it.
    /// </summary>
    public sealed class EngineLease : IDisposable
    {
        private readonly EngineRoutingSynthesizer _owner;
        private readonly string? _voice;
        private ISynthesizer? _engine;

        internal EngineLease(EngineRoutingSynthesizer owner, ISynthesizer engine, string? voice, int sampleRate)
        {
            _owner = owner;
            _engine = engine;
            _voice = voice;
            SampleRate = sampleRate;
        }

        /// <summary>
        /// The pinned engine's rate: the one the render announced, and the one
        /// every chunk is rendered at. Asking the router instead would answer for
        /// whatever was selected since.
        /// </summary>
        public int SampleRate { get; }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            Synthesize(text, options, out _, cancellationToken);

        public short[] Synthesize(string text, SynthesisOptions options, out int sampleRate, CancellationToken cancellationToken = default)
        {
            var engine = Volatile.Read(ref _engine) ?? throw new ObjectDisposedException(nameof(EngineLease));
            bool matchesPinned = (_voice is null && options is SupertonicOptions)
                                 || (_voice is not null && options is PiperOptions po
                                     && string.Equals(po.VoiceId, _voice, StringComparison.OrdinalIgnoreCase));
            if (matchesPinned)
            {
                sampleRate = SampleRate;
                return engine.Synthesize(text, options, cancellationToken);
            }

            return _owner.SynthesizeWithRate(text, options, out sampleRate, cancellationToken);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _engine, null) is { } engine)
                _owner.Release(engine, _voice);
        }
    }
}
