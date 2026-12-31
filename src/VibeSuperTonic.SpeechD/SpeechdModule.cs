using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.SpeechD;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.SpeechD;

/// <summary>
/// The Speech Dispatcher output module: a state machine over stdin and stdout.
///
/// <para><b>Single-threaded, deliberately, the way upstream's own modules are.</b>
/// The audio loop writes a block and then reads whatever has arrived on stdin
/// before writing the next one, which is how a <c>STOP</c> interrupts an
/// utterance already in flight. A worker thread producing audio while the main
/// thread answered commands would need a lock around stdout, and every reply
/// would race the block being written beside it — for no gain, because the thing
/// that has to be responsive is the *stop*, and the stop is already checked
/// between blocks.</para>
///
/// <para><b>The one rule underneath all of it: never go silent.</b> A screen
/// reader that says nothing is, to someone navigating by ear, indistinguishable
/// from a machine that has died. So every failure of the neural voice falls back
/// to the espeak this archive ships — docs/SPEECHD-PLAN.md, trap 16.</para>
/// </summary>
internal sealed class SpeechdModule : IDisposable
{
    private readonly Stream _out;
    private readonly LineReader _in;
    private readonly Voices _voices;
    private readonly InstalledVoices _installed;
    private readonly Action<string> _log;
    private Socket? _activeSocket;
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    /// <summary>Set by a STOP that arrives while audio is being written.</summary>
    private bool _stopRequested;

    /// <summary>
    /// Set by a PAUSE that arrives while audio is being written. Like a stop it
    /// ends the audio loop, but the utterance is reported as paused and not as
    /// ended or stopped — see <see cref="HandleSpeak"/>.
    /// </summary>
    private bool _pauseRequested;

    /// <summary>Either interruption: the audio loop's one question.</summary>
    private bool Interrupted => _stopRequested || _pauseRequested;

    // speech-dispatcher's SET parameters that this module acts on. Everything
    // else is accepted and ignored — see HandleSet.
    private int _rate;

    /// <summary>
    /// speechd's −100..100, applied as a gain by the daemon and as amplitude by
    /// the espeak fallback.
    /// </summary>
    private int _volume;

    /// <summary>
    /// speechd's −100..100, forwarded to <c>vst-ctl render --pitch</c> (±6 semitones)
    /// and to the espeak fallback's <c>-p</c>.
    /// </summary>
    private int _pitch;

    // ---- one utterance's bookkeeping, reset by HandleSpeak ----

    /// <summary>Samples handed to the server so far, silence included.</summary>
    private long _samplesSent;

    /// <summary>Sample rate of the audio last sent, for writing silence at it.</summary>
    private int _streamRate = FallbackRate;

    /// <summary>Marks the renderer reported that the audio has not yet reached.</summary>
    private readonly List<VibeSuperTonic.Core.Ipc.RenderMark> _dueMarks = new();

    /// <summary>
    /// How often stdin is looked at while a renderer has not yet sent its header.
    /// About a third of an audio block, so a STOP during a model load is obeyed
    /// no later than one during audio would be.
    /// </summary>
    private const int HeaderPollMs = 30;

    private static readonly byte[] SilenceBlock = new byte[AudioBlock.MaxChunkBytes];

    /// <summary>Signals that the server-facing stdout pipe broke, distinct from child renderer I/O errors.</summary>
    private sealed class OutputBrokenException(IOException inner) : Exception(inner.Message, inner);
    /// <summary>espeak-ng's own output rate, for silence written before any audio exists.</summary>
    private const int FallbackRate = 22050;

    /// <summary>
    /// The longest silence one utterance may carry, summed over its breaks. The
    /// daemon bounds the neural path's the same way; this is the fallback's.
    /// </summary>
    private const int MaxSilenceMs = 60_000;
    private string? _language;
    private string? _synthesisVoice;

    /// <summary>speechd's <c>cap_let_recogn</c>, as espeak-ng's <c>-k</c>; 0 is off.</summary>
    private int _capitals;

    /// <summary>
    /// espeak-ng voices this install has been seen to speak, and ones it has been
    /// seen to lack — item 1 of docs/CODE-REVIEW-2026-11-09.md. The payload ships
    /// about 31 dictionaries; for any other language espeak-ng prints
    /// <c>Can't read dictionary file</c>, exits 0 and writes a WAV of silence.
    /// </summary>
    private readonly HashSet<string> _espeakSpeaks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _espeakLacks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// speechd's <c>voice=male1</c> and friends. Read because it is the DEFAULT
    /// selection path rather than an exotic one: measured against 0.12.1, a
    /// client that has not picked a specific voice sends this on every SET with
    /// <c>synthesis_voice=NULL</c> beside it. S3.
    /// </summary>
    private string? _symbolicVoice;

    /// <param name="inputFd">
    /// The descriptor <paramref name="input"/> reads from, so readiness is asked
    /// about the right file. Negative for a stream that cannot block, which is
    /// how the tests drive this.
    /// </param>
    internal SpeechdModule(
        Stream input, Stream output, Voices voices, Action<string> log,
        int inputFd = LineReader.StdinFd)
    {
        _in = new LineReader(input, inputFd);
        _out = output;
        _voices = voices;
        _log = log;
        _installed = new InstalledVoices(voices.ModelsRoot);
    }

    // ------------------------------------------------------------------ loop

    internal int Run()
    {
        while (true)
        {
            string? line = _in.ReadLine(block: true);
            if (line is null) return 0;              // speech-dispatcher closed stdin

            _owed.Clear();
            _blockOpen = false;

            // ONE COMMAND'S FAILURE IS NOT THE MODULE'S (item 56, 2026-11-09).
            // An exception escaping here used to end the process mid-utterance,
            // and speechd then has no module for this voice until the next login.
            // So it is logged, whatever the command still owed the server is sent
            // (for an utterance, its END), and the loop goes on. Only a failure to
            // write that reply escapes: then the server is gone and so is the point.
            try
            {
                switch (line)
                {
                    case "INIT": HandleInit(); break;
                    case "AUDIO": HandleAudio(); break;
                    case "SET": HandleSet(); break;
                    case "LOGLEVEL": HandleLogLevel(); break;
                    case "STOP": Reply("703 STOP"); break;
                    case "PAUSE": Reply("704 PAUSE"); break;
                    case "QUIT": Reply("210 OK QUIT"); return 0;

                    default:
                        if (ModuleRouting.Parse(line) is { } type) HandleSpeak(type);
                        else if (line.StartsWith("LIST VOICES", StringComparison.Ordinal)) HandleListVoices();
                        else if (line.StartsWith("DEBUG", StringComparison.Ordinal)) Reply("200 OK DEBUGGING SET");
                        else Reply("300 ERROR UNKNOWN COMMAND");
                        break;
                }
            }
            catch (OutputBrokenException ex)
            {
                throw ex.InnerException!;
            }
            catch (Exception ex)
            {
                try { _log($"{line}: {ex.GetType().Name}: {ex.Message}; answering what it owed and carrying on"); }
                catch (Exception) { /* the log is what failed; the reply still matters */ }

                // The rest of a parameter block would otherwise be read as commands.
                if (_blockOpen)
                    while (_in.ReadLine(block: true) is { } rest && rest != ".") { }
                _blockOpen = false;

                foreach (string owed in _owed.ToArray()) Reply(owed);
            }
        }
    }

    /// <summary>
    /// The replies the command in hand still owes the server, in order, for
    /// <see cref="Run"/>'s catch to send if it fails. Each handler states its debt
    /// with <see cref="Owe"/>; <see cref="Reply"/> pays it down.
    /// </summary>
    private readonly List<string> _owed = new();

    /// <summary>True while a parameter block's lines are still unread.</summary>
    private bool _blockOpen;

    private void Owe(params string[] lines)
    {
        _owed.Clear();
        _owed.AddRange(lines);
    }

    // -------------------------------------------------------------- commands

    /// <summary>
    /// <b>INIT is where a broken install has to announce itself</b>, because it
    /// is the only reply speech-dispatcher acts on: a module that fails here is
    /// dropped and simply never appears in <c>spd-say -O</c>. Trap 14.
    ///
    /// <para>It refuses only when there is <em>no</em> voice at all. A missing
    /// daemon or an undownloaded model is not a refusal — espeak still answers,
    /// and a module that declined to load because the neural voice was not ready
    /// would take the working voice down with it.</para>
    /// </summary>
    private void HandleInit()
    {
        // INIT owes a reply like every other command (item 107): one that goes
        // unanswered is a module speechd drops, and a refusal at least says why
        // in speechd's log, where Run's catch writes the exception.
        Owe("399 ERR CANT INIT MODULE");

        if (!_voices.EspeakPresent)
        {
            // No fast voice means no fallback, and no fallback means every
            // failure below becomes silence. Better to be absent than to be a
            // module that sometimes says nothing.
            Reply("399-no espeak-ng beside this module at " + _voices.EspeakPath);
            Reply("399 ERR CANT INIT MODULE");
            return;
        }

        Reply("299-VibeSuperTonic: neural voice for reading, espeak for keystroke echo");
        Reply("299 OK LOADED SUCCESSFULLY");
    }

    /// <summary>
    /// Server-side audio, which is the whole of route B: we describe the samples
    /// and hand them back, and speech-dispatcher plays them. This module opens no
    /// audio device on any distro — the gate proved 0.11.1 supports it too.
    /// </summary>
    private void HandleAudio()
    {
        Owe("207 OK RECEIVING AUDIO SETTINGS", "203 OK AUDIO INITIALIZED");
        Reply("207 OK RECEIVING AUDIO SETTINGS");

        foreach (var (key, value) in ReadParameters())
        {
            if (key == "audio_output_method" && value != "server")
            {
                // Only reachable on a server that does not offer server-side
                // audio. Nothing good happens next, and saying so in the log is
                // the only way anyone finds out why the module went quiet.
                _log($"the server asked for audio_output_method={value}; this module only does server");
            }
        }

        Reply("203 OK AUDIO INITIALIZED");
    }

    private void HandleSet()
    {
        Owe("203 OK RECEIVING SETTINGS", "203 OK SETTINGS RECEIVED");
        Reply("203 OK RECEIVING SETTINGS");

        foreach (var (key, value) in ReadParameters())
        {
            switch (key)
            {
                case "rate": _rate = ParseInt(value, 0); break;
                case "volume": _volume = Math.Clamp(ParseInt(value, 0), -100, 100); break;
                case "pitch": _pitch = Math.Clamp(ParseInt(value, 0), -100, 100); break;
                case "language": _language = Normalise(value); break;
                case "synthesis_voice": _synthesisVoice = Normalise(value); break;
                case "voice": _symbolicVoice = Normalise(value); break;

                // Read for key echo only: a CHAR that is a capital letter is
                // announced as one when the client asks (item 2, 2026-11-09).
                case "cap_let_recogn": _capitals = CharEcho.Capitals(value); break;

                // ACCEPTED AND IGNORED, WHICH IS A DECISION AND NOT AN OMISSION.
                // punctuation_mode and spelling_mode mean "say something extra
                // out loud" while reading, and this product has no concept of it.
                // (A CHAR always says its punctuation, as speechd's own espeak
                // module does.) Answering 303 to a parameter every client sends
                // would make the module look broken to a user who is not using the
                // feature at all. docs/SPEECHD-PLAN.md, trap 11.
                //
                // pitch_range has no counterpart in either engine and stays
                // accepted and ignored; pitch itself is forwarded above via
                // --pitch (±6 semitones) and espeak's -p.
                //
                // ssml_mode is not read either, because SSML is detected from the
                // text: trap 11 measured a plain `spd-say "hello"` arriving as
                // <speak>hello</speak> with the mode off.
                default: break;
            }
        }

        Reply("203 OK SETTINGS RECEIVED");
    }

    private void HandleLogLevel()
    {
        Owe("207 OK RECEIVING LOGLEVEL SETTINGS", "203 OK LOGLEVEL SET");
        Reply("207 OK RECEIVING LOGLEVEL SETTINGS");
        foreach (var _ in ReadParameters()) { }
        Reply("203 OK LOGLEVEL SET");
    }

    /// <summary>
    /// The voice list, read from the store every time it is asked for — S3.
    ///
    /// <para><b>Re-read per request rather than cached</b>, which is the whole
    /// advantage route B has here. A user who downloads a voice in the Voices tab
    /// expects it in their screen reader's picker, and this module is a
    /// long-lived process started at login: anything cached would go stale the
    /// moment they installed one and stay stale until they logged out. A client
    /// asks for the list when a human opens a voice picker, so the cost is a
    /// directory listing at human speed.</para>
    ///
    /// <para><b>The espeak row is always last and always present.</b> It is the
    /// voice that cannot fail (trap 16), it needs no model downloaded, and on a
    /// fresh install where nothing else exists it is the only thing standing
    /// between this module and trap 14's empty list — which a user cannot select
    /// from and which makes a working install look broken.</para>
    /// </summary>
    private void HandleListVoices()
    {
        Owe("200 OK VOICE LIST SENT");
        foreach (var v in _installed.Read())
            Reply($"200-{v.Name}\t{v.Language}\t{v.Variant}");

        Reply($"200-{EchoVoiceName}\ten\techo");
        Reply("200 OK VOICE LIST SENT");
    }

    /// <summary>
    /// The bundled espeak, named so a user can choose it deliberately. Selecting
    /// it is the configuration [trap 10] says is a perfectly good outcome: the
    /// neural voice for reading a document, the fast one for keystroke echo.
    /// </summary>
    private const string EchoVoiceName = "vibesupertonic-echo";

    // ----------------------------------------------------------------- speak

    private void HandleSpeak(SpeechdMessageType type)
    {
        // An utterance, once begun, must end — even through Run's catch.
        Owe("202 OK RECEIVING MESSAGE", "200 OK SPEAKING", "701 BEGIN", "702 END");
        Reply("202 OK RECEIVING MESSAGE");
        string text = ReadMessage();

        _stopRequested = false;
        _pauseRequested = false;
        _samplesSent = 0;
        _streamRate = FallbackRate;
        _dueMarks.Clear();

        // SSML, PARSED ONCE HERE FOR THE TWO THINGS ONLY THIS PROCESS CAN DO: tell
        // an utterance with nothing to say from one with something, and drive the
        // espeak fallback fragment by fragment. The neural voice is handed the
        // text as it came and the daemon parses it again — one parser (Core's),
        // two callers, so they cannot disagree about what a document means. A
        // document that does not parse is null here and is STRIPPED, which is
        // what this module did for every document before 2026-10-03.
        //
        // KEY ECHO GETS ITS OWN SWITCHES (item 2). A CHAR is said with --punct
        // and, when the client asked, espeak's capital announcement; a space,
        // which as text is nothing at all, is named instead — see CharEcho. That
        // SSML is the module's own and is not parsed as the client's. A KEY is
        // a key name, handed to espeak as tts:key so that it is named in the
        // voice's language rather than read as an English word (item 104).
        var echo = type == SpeechdMessageType.Char
            ? new EspeakEcho(Punctuation: true, Capitals: _capitals, Ssml: false)
            : default;
        IReadOnlyList<SsmlFragment>? fragments;
        string plain;
        if (type == SpeechdMessageType.Char && CharEcho.WhitespaceSsml(text) is { } named)
        {
            fragments = null;
            plain = named;
            echo = echo with { Ssml = true };
        }
        else if (type == SpeechdMessageType.Key && CharEcho.KeySsml(text) is { } key)
        {
            fragments = null;
            plain = key;
            echo = new EspeakEcho(Punctuation: false, Capitals: 0, Ssml: true);
        }
        else
        {
            fragments = SsmlDocument.TryParse(text, out var parsed) ? parsed : null;
            plain = fragments is null ? Ssml.Strip(text) : SsmlDocument.SpokenText(fragments);
        }

        if (string.IsNullOrWhiteSpace(plain))
        {
            // An empty label is a real thing that happens dozens of times a
            // session. It is an utterance that produces no audio, not an error —
            // but the begin/end pair still has to arrive or the server waits for
            // an utterance that never ends. Any bookmarks it carried still fire:
            // a client waiting on `<speak><mark name="done"/></speak>` is waiting
            // for exactly that event.
            Reply("200 OK SPEAKING");
            Reply("701 BEGIN");
            if (fragments is not null)
                foreach (var f in fragments)
                    if (f.Kind == SsmlFragmentKind.Mark) ReportMark(f.Mark!);
            Reply("702 END");
            return;
        }

        Reply("200 OK SPEAKING");
        Reply("701 BEGIN");

        // THE USER CAN CHOOSE THE FAST VOICE DELIBERATELY, and choosing it has to
        // beat the message type. Trap 10 calls "excellent for a document, espeak
        // for echo" a perfectly good outcome for this release rather than a
        // failure; that is only true if picking the echo row in a voice list
        // actually means it, including for a SPEAK.
        bool echoChosen = string.Equals(
            _synthesisVoice, EchoVoiceName, StringComparison.OrdinalIgnoreCase);

        var chose = echoChosen ? RenderVoice.Espeak : ModuleRouting.For(type);

        bool wantsMarks = fragments?.Any(f => f.Kind == SsmlFragmentKind.Mark) == true;

        bool spoke = false;
        SpeechdVoice? pick = null;
        if (chose == RenderVoice.Neural)
        {
            // Resolved per utterance, off the same live read the voice list
            // answers from, because a client sets a voice once at connect and a
            // voice can be installed at any point in a session that lasts as long
            // as the login does.
            pick = VoiceList.Resolve(
                _installed.Read(), _synthesisVoice, _symbolicVoice, _language);

            if (pick is null && !string.IsNullOrWhiteSpace(_synthesisVoice))
            {
                // speechd does not check synthesis_voice against the list it was
                // given — measured — so a stale setting in a screen reader
                // arrives here verbatim. Speaking with the default is the right
                // answer and the log line is the only way anyone finds out why
                // they are not hearing the voice they chose.
                _log($"no installed voice matches '{_synthesisVoice}'; using the daemon's default");
            }

            spoke = _voices.UseDirectUds
                ? SpeakWithDirectUds(
                    text, pick?.RenderVoice, pick?.RenderLanguage, wantsMarks)
                : SpeakWith(
                    () => _voices.StartNeural(
                        text, pick?.RenderVoice, pick?.RenderLanguage, _rate, _volume, wantsMarks, _pitch),
                    "neural");
        }
        else if (!echoChosen && !string.IsNullOrWhiteSpace(_synthesisVoice))
        {
            pick = VoiceList.Resolve(_installed.Read(), _synthesisVoice, null, null);
        }

        // TRAP 16. Anything that went wrong with the neural voice — no daemon, a
        // model still loading, no voice installed, a refusal because the hotkey
        // is speaking — lands here, and here is the espeak that cannot fail. The
        // user hears a flat voice rather than nothing, and "my screen reader
        // sounds different" is a different kind of day from "my screen reader
        // stopped".
        if (!spoke && !Interrupted)
            spoke = SpeakEspeak(fragments, plain, echo, pick?.RenderLanguage ?? pick?.Language ?? _language);

        if (_stopRequested) Reply("703 STOP");

        // A PAUSE ENDS THE UTTERANCE WITHOUT AN END. speechd resumes by sending
        // the remainder as a new SPEAK, starting from the last index mark it saw
        // — which is why the marks above matter for more than highlighting — and
        // an END here would tell it the whole message had been spoken.
        else if (_pauseRequested) Reply("704 PAUSE");
        else if (spoke) Reply("702 END");
        else
        {
            // Both voices failed, which means the install is broken rather than
            // busy. Say so where speechd logs it, and still end the utterance:
            // an unterminated one wedges the server's queue for every module.
            _log("both voices failed; the utterance produced no audio");
            Reply("702 END");
        }
    }

    /// <summary>
    /// The fast voice for a whole utterance. A plain message is one espeak run; an
    /// SSML document is one run per text fragment, so that each fragment gets its
    /// own language and pace, a <c>&lt;break&gt;</c> becomes silence and a
    /// <c>&lt;mark&gt;</c> is reported where the audio before it ends.
    /// </summary>
    private bool SpeakEspeak(
        IReadOnlyList<SsmlFragment>? fragments, string plain, EspeakEcho echo, string? language)
    {
        // Not a document, or one that did not parse: the stripped text, in one
        // run. espeak-ng would otherwise be handed "<speak>" and read it.
        if (fragments is null)
            return RunEspeak(plain, language, 0, echo);

        bool any = false;
        int silenceLeft = MaxSilenceMs;

        foreach (var fragment in fragments)
        {
            if (Interrupted) break;

            switch (fragment.Kind)
            {
                case SsmlFragmentKind.Mark:
                    ReportMark(fragment.Mark!);
                    break;

                case SsmlFragmentKind.Silence:
                    int ms = Math.Min(fragment.SilenceMs, silenceLeft);
                    silenceLeft -= ms;
                    if (ms > 0) any |= SendSilence(ms);
                    break;

                default:
                    any |= RunEspeak(fragment.Text, fragment.Lang ?? language, fragment.RateAdj, echo);
                    break;
            }
        }

        return any;
    }

    /// <summary>
    /// One espeak-ng run, in <paramref name="language"/> when this install can
    /// speak it and in espeak's default voice when it cannot.
    ///
    /// <para><b>The fallback has a fallback (item 1, 2026-11-09).</b> With
    /// <c>-v he</c> the shipped espeak-ng prints <c>Can't read dictionary
    /// file</c>, exits 0 and writes a WAV of silence, which looked like success:
    /// a Hebrew user heard nothing for every key echo and for every sentence while
    /// the daemon was down, and nothing was logged. So the first run in a language
    /// holds back its leading silence, and if the run ends with nothing but
    /// silence <em>and</em> espeak-ng said it could not read a dictionary, that
    /// silence is dropped and the text is said again without <c>-v</c>. That is
    /// logged once, and every later run in that language goes straight to the
    /// default voice. The default voice reads foreign script letter by letter or
    /// by name, which is poor, but it is not silence.</para>
    ///
    /// <para><b>Both signals, not the stderr line alone (item 105).</b> The line
    /// alone once demoted a language for the module's life, and the line names a
    /// file rather than a language. A missing dictionary writes samples that are
    /// all exactly zero (measured on the shipped payload, <c>-v ja</c> and
    /// <c>-v ko</c>: 13 274 and 33 162 bytes, none non-zero), while speech has a
    /// non-zero byte within its first 1.2 KB (<c>de</c>, <c>en</c>, <c>he</c>).
    /// So a complaint beside real speech is logged nowhere and changes nothing.
    /// A demotion still lasts the module's life: it now needs a run that said
    /// nothing at all, which is what a missing dictionary is.</para>
    ///
    /// <para><b>It streams (item 106).</b> It used to hold the whole WAV until
    /// stderr ended; now only the leading zeros wait, and the first non-zero
    /// sample releases them and everything after it as it arrives.</para>
    /// </summary>
    private bool RunEspeak(string text, string? language, int rateAdj, EspeakEcho echo)
    {
        string? voice = string.IsNullOrWhiteSpace(language) || _espeakLacks.Contains(language) ? null : language;
        bool check = voice is not null && !_espeakSpeaks.Contains(voice);

        var outcome = Render(
            () => _voices.StartEspeak(text, voice, _rate, _volume, rateAdj, echo, _pitch), "espeak", check, out string? why);

        if (outcome == RenderOutcome.LanguageMissing)
        {
            _espeakLacks.Add(voice!);
            _log($"espeak-ng cannot speak '{voice}' in this install ({why}); using its default voice for it from now on");
            outcome = Render(
                () => _voices.StartEspeak(text, null, _rate, _volume, rateAdj, echo, _pitch), "espeak", false, out _);
        }
        else if (outcome == RenderOutcome.Spoke && voice is not null)
        {
            _espeakSpeaks.Add(voice);
        }

        return outcome == RenderOutcome.Spoke;
    }

    private enum RenderOutcome { Spoke, Silent, LanguageMissing }

    /// <summary>
    /// What espeak-ng prints when it cannot speak the voice it was given: the
    /// first with exit code 0 and a WAV of silence, the second with exit code 1
    /// and nothing. Both measured against the shipped payload.
    /// </summary>
    private static readonly string[] EspeakLacksLanguage =
    [
        "Can't read dictionary file",
        "voice does not exist",
    ];

    /// <summary>
    /// Write <paramref name="ms"/> of silence as audio blocks. Returns false if
    /// there was nothing to send, and stops at once on a STOP or PAUSE like the
    /// audio loop does.
    /// </summary>
    private bool SendSilence(int ms)
    {
        long remaining = (long)_streamRate * ms / 1000 * 2;       // 16-bit mono
        remaining -= remaining % 2;
        if (remaining <= 0) return false;

        bool sent = false;

        while (remaining > 0)
        {
            if (DrainCommandsAndCheckInterrupt()) return sent;

            int n = (int)Math.Min(remaining, SilenceBlock.Length);
            WriteAudioBlock(SilenceBlock.AsSpan(0, n), _streamRate, 1, 16);
            _samplesSent += n / 2;
            remaining -= n;
            sent = true;
        }

        return sent;
    }

    /// <summary>
    /// Run the neural renderer and forward its WAV as audio blocks. Returns false
    /// if it produced no audio, which is the caller's cue to fall back.
    /// </summary>
    private bool SpeakWith(Func<Process> start, string what) =>
        Render(start, what, checkLanguage: false, out _) == RenderOutcome.Spoke;

    private bool SpeakWithDirectUds(string text, string? voice, string? language, bool wantsMarks) =>
        RenderDirectUds(text, voice, language, wantsMarks) == RenderOutcome.Spoke;

    private RenderOutcome RenderDirectUds(string text, string? voice, string? language, bool wantsMarks)
    {
        if (_disposed || DrainCommandsAndCheckInterrupt())
            return RenderOutcome.Silent;

        Socket? socket = _voices.ConnectNeuralDaemon(
            out string? connectError,
            out string? appImageHint,
            DrainCommandsAndCheckInterrupt);

        if (socket is null)
        {
            if (!Interrupted)
            {
                _log($"neural: {connectError ?? "could not connect to daemon"}");
                if (appImageHint is { } hint)
                    _log(hint);
            }
            return RenderOutcome.Silent;
        }

        using var cts = new CancellationTokenSource();
        Volatile.Write(ref _activeCts, cts);
        Volatile.Write(ref _activeSocket, socket);

        long sent = 0;
        try
        {
            if (_disposed || Interrupted)
            {
                InterruptActiveSocket();
                return RenderOutcome.Silent;
            }

            socket.SendTimeout = 10_000;
            var request = new Request
            {
                Verb = RequestVerb.Render,
                ClientKind = Request.ClientKindSpeechd,
                BinaryAudio = true,
                Text = text,
                Voice = voice,
                Language = language,
                Rate = _rate != 0 ? _rate : null,
                Volume = _volume != 0 ? _volume : null,
                Pitch = _pitch != 0 ? _pitch : null,
                Marks = wantsMarks ? true : null,
            };

            byte[] reqBytes = Encoding.UTF8.GetBytes(Protocol.Encode(request) + "\n");
            SendAll(socket, reqBytes);

            using var netStream = new NetworkStream(socket, ownsSocket: false);
            Stream readStream = _in.HasFd
                ? new PollReadStream(netStream, socket.SafeHandle, this)
                : new AsideReadStream(netStream, this);

            byte[] frameBuf = new byte[AudioBlock.MaxChunkBytes * 2];

            if (DrainCommandsAndCheckInterrupt())
                return RenderOutcome.Silent;

            if (!RenderBinaryProtocol.ReadFrame(readStream, ref frameBuf, out var kind, out int len))
            {
                if (!Interrupted && !_disposed)
                    _log("neural: daemon closed connection before header");
                return RenderOutcome.Silent;
            }

            if (_disposed || Interrupted)
                return RenderOutcome.Silent;

            if (kind != RenderFrameKind.HeaderJson)
            {
                _log($"neural: expected header frame, got {kind}");
                return RenderOutcome.Silent;
            }

            if (!RenderBinaryProtocol.TryParseHeader(
                    frameBuf.AsSpan(0, len),
                    out int sampleRate,
                    out int channels,
                    out string? headerError))
            {
                _log($"neural: {headerError ?? "invalid render header"}");
                return RenderOutcome.Silent;
            }

            if (sampleRate <= 0)
            {
                _log("neural: a header and no samples");
                return RenderOutcome.Silent;
            }

            if (channels <= 0 || channels > 64)
            {
                _log($"neural: invalid channel count {channels}");
                return RenderOutcome.Silent;
            }

            _streamRate = sampleRate;
            int frameBytes = channels * sizeof(short);
            int maxBlockBytes = AudioBlock.MaxChunkBytes - (AudioBlock.MaxChunkBytes % frameBytes);
            if (maxBlockBytes <= 0) maxBlockBytes = frameBytes;

            while (true)
            {
                if (DrainCommandsAndCheckInterrupt())
                    return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;

                if (!RenderBinaryProtocol.ReadFrame(readStream, ref frameBuf, out kind, out len))
                {
                    if (!Interrupted && !_disposed)
                        _log("neural: daemon closed connection mid-render");
                    return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
                }

                if (_disposed || Interrupted)
                    return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;

                switch (kind)
                {
                    case RenderFrameKind.Pcm16:
                    {
                        if (len % frameBytes != 0)
                        {
                            _log($"neural: Pcm16 frame length {len} is not whole {frameBytes}-byte frames");
                            return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
                        }

                        int offset = 0;
                        while (offset < len)
                        {
                            if (DrainCommandsAndCheckInterrupt())
                                return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;

                            int chunkBytes = Math.Min(maxBlockBytes, len - offset);
                            long blockEnd = _samplesSent + chunkBytes / frameBytes;
                            ReportMarks(before: blockEnd);

                            WriteAudioBlock(frameBuf.AsSpan(offset, chunkBytes), sampleRate, channels, 16);
                            sent += chunkBytes;
                            _samplesSent = blockEnd;
                            offset += chunkBytes;
                        }
                        break;
                    }

                    case RenderFrameKind.MarkJson:
                    {
                        if (RenderBinaryProtocol.TryParseMarks(frameBuf.AsSpan(0, len)) is { } marks)
                        {
                            foreach (var mark in marks)
                                _dueMarks.Add(mark);
                        }
                        break;
                    }

                    case RenderFrameKind.FinalJson:
                    {
                        if (!RenderBinaryProtocol.TryParseFinal(
                                frameBuf.AsSpan(0, len),
                                out bool finalOk,
                                out string? finalError,
                                out var trailingMarks))
                        {
                            _log("neural: unparseable final frame");
                            return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
                        }

                        if (trailingMarks is not null)
                        {
                            foreach (var mark in trailingMarks)
                                _dueMarks.Add(mark);
                        }

                        if (!finalOk)
                        {
                            _log($"neural: {finalError ?? "render failed"}");
                            return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
                        }

                        if (sent == 0)
                        {
                            _log("neural: a header and no samples");
                            return RenderOutcome.Silent;
                        }

                        ReportMarks(before: long.MaxValue);
                        return RenderOutcome.Spoke;
                    }

                    default:
                        _log($"neural: unexpected frame kind {kind}");
                        return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
                }
            }
        }
        catch (OutputBrokenException)
        {
            throw;
        }
        catch (Exception) when (Interrupted || _disposed)
        {
            return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
        }
        catch (Exception ex)
        {
            _log($"neural: {ex.GetType().Name}: {ex.Message}");
            return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
        }
        finally
        {
            Interlocked.Exchange(ref _activeSocket, null);
            Interlocked.Exchange(ref _activeCts, null);
            try { socket.Shutdown(SocketShutdown.Both); } catch { }
            socket.Dispose();
        }
    }

    private static void SendAll(Socket socket, ReadOnlySpan<byte> data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int n = socket.Send(data[offset..]);
            if (n <= 0) throw new IOException("socket closed while sending render request");
            offset += n;
        }
    }

    private void InterruptActiveSocket()
    {
        var cts = Volatile.Read(ref _activeCts);
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        // Shutdown only (never Dispose here): WaitForAudioOrInterrupt may hold
        // socket.SafeHandle via DangerousAddRef on this same thread, and on Linux
        // SafeSocketHandle.Dispose() waits for that refcount to hit 0, which would
        // self-deadlock. RenderDirectUds's finally disposes the socket after release.
        var sock = Volatile.Read(ref _activeSocket);
        if (sock is not null)
        {
            try { sock.Shutdown(SocketShutdown.Both); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        InterruptActiveSocket();
    }

    /// <summary>
    /// Run one renderer and forward its WAV as audio blocks.
    /// </summary>
    /// <param name="checkLanguage">
    /// Hold back the WAV's leading silence, and send none of it if the run was
    /// silence throughout and espeak-ng said it cannot speak the voice it was
    /// given. See <see cref="RunEspeak"/>.
    /// </param>
    /// <param name="why">espeak-ng's own line, when the outcome is LanguageMissing.</param>
    private RenderOutcome Render(Func<Process> start, string what, bool checkLanguage, out string? why)
    {
        why = null;
        Process process;
        try
        {
            process = start();
        }
        catch (Exception ex)
        {
            _log($"{what}: could not start — {ex.GetType().Name}: {ex.Message}");
            return RenderOutcome.Silent;
        }

        // EVERY RENDERER'S STDERR IS READ AS IT ARRIVES (2026-11-09). The neural
        // renderer reports bookmarks there; espeak-ng reports a missing
        // dictionary there and nowhere else, with exit code 0. It used to be read
        // only after a failure, so that report was never seen, and a renderer
        // that filled the pipe buffer would have blocked mid-utterance.
        var pump = new StderrPump(process.StandardError);
        StderrPump? marks = what == "neural" ? pump : null;

        string? Lacks()
        {
            pump.WaitForEnd();
            foreach (string said in EspeakLacksLanguage)
                if (pump.Find(said) is { } line) return line;
            return null;
        }

        long sent = 0;
        try
        {
            var stdout = process.StandardOutput.BaseStream;

            WavHeader? wav;
            if (_in.HasFd && StreamHandle(stdout) is { IsInvalid: false, IsClosed: false } hdrHandle)
            {
                wav = WavHeader.Read(new PollReadStream(stdout, hdrHandle, this));
                if (Interrupted) return RenderOutcome.Silent;
            }
            else
            {
                var headerRead = Task.Run(() => WavHeader.Read(stdout));
                if (!AwaitAside(headerRead)) return RenderOutcome.Silent;
                wav = headerRead.GetAwaiter().GetResult();
            }

            if (wav is not { } parsedWav)
            {
                if (checkLanguage && Lacks() is { } missing) { why = missing; return RenderOutcome.LanguageMissing; }
                pump.WaitForEnd();
                _log($"{what}: no audio ({pump.Message})");
                return RenderOutcome.Silent;
            }

            Stream pcm = stdout;
            if (checkLanguage)
            {
                if (HoldLeadingSilence(stdout) is not { } gate) return RenderOutcome.Silent;
                if (!gate.Heard && Lacks() is { } missing) { why = missing; return RenderOutcome.LanguageMissing; }
                pcm = gate.Pcm;
            }

            _streamRate = parsedWav.SampleRate;
            sent = SendAudio(pcm, parsedWav, marks);

            // NEVER REPORT SUCCESS HAVING PRODUCED NO AUDIO.
            if (sent == 0 && !Interrupted)
            {
                pump.WaitForEnd();
                _log($"{what}: a header and no samples ({pump.Message})");
                return RenderOutcome.Silent;
            }

            // Check child exit status on normal EOF so truncated/errored renders are logged.
            if (!Interrupted)
            {
                try { process.WaitForExit(500); } catch { }
                if (process.HasExited && process.ExitCode != 0)
                {
                    pump.WaitForEnd();
                    _log($"{what}: exited {process.ExitCode} after {sent} bytes ({pump.Message})");
                }
            }

            // The audio is all handed over, so every bookmark the renderer
            // printed is now due, in order — before the END that follows.
            if (!Interrupted && marks is not null)
            {
                marks.WaitForEnd();
                CollectMarks(marks);
                ReportMarks(before: long.MaxValue);
            }

            return RenderOutcome.Spoke;
        }
        catch (OutputBrokenException)
        {
            // Server-facing stdout pipe died: never swallow or fall back to espeak.
            throw;
        }
        catch (Exception ex)
        {
            _log($"{what}: {ex.GetType().Name}: {ex.Message}");
            // Once audio has already been written to speech-dispatcher, never fall
            // back to espeak and double-speak the whole sentence.
            return sent > 0 ? RenderOutcome.Spoke : RenderOutcome.Silent;
        }
        finally
        {
            StopProcess(process);
            pump.WaitForEnd(500);
        }
    }

    /// <summary>
    /// Read <paramref name="stdout"/> up to its first non-zero byte, counting the
    /// zeros before it rather than keeping them. Returns the stream to send from
    /// (those zeros, then the rest), and whether a non-zero byte was found before
    /// the end; null if a STOP or PAUSE arrived first. stdin is looked at between
    /// reads, as the audio loop does.
    /// </summary>
    private (Stream Pcm, bool Heard)? HoldLeadingSilence(Stream stdout)
    {
        var chunk = new byte[AudioBlock.MaxChunkBytes];
        long zeros = 0;

        while (true)
        {
            if (DrainCommandsAndCheckInterrupt()) return null;

            int n = ReadPcm(stdout, chunk, 0, chunk.Length);
            if (n < 0 || Interrupted) return null;
            if (n == 0) return (new HeldSilence(zeros, [], stdout), false);

            if (chunk.AsSpan(0, n).IndexOfAnyExcept((byte)0) < 0)
            {
                zeros += n;
                continue;
            }

            return (new HeldSilence(zeros, chunk[..n], stdout), true);
        }
    }

    /// <summary>
    /// <c>zeros</c> zero bytes, then <c>head</c>, then whatever <c>rest</c> still
    /// has: what <see cref="HoldLeadingSilence"/> read, put back in front.
    /// </summary>
    private sealed class HeldSilence(long zeros, byte[] head, Stream rest) : Stream
    {
        private long _zeros = zeros;
        private int _headAt;

        internal bool HasBuffered => _zeros > 0 || _headAt < head.Length;
        internal Stream Rest => rest;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;

            if (_zeros > 0)
            {
                int k = (int)Math.Min(_zeros, count);
                Array.Clear(buffer, offset, k);
                _zeros -= k;
                return k;
            }

            if (_headAt < head.Length)
            {
                int k = Math.Min(head.Length - _headAt, count);
                Array.Copy(head, _headAt, buffer, offset, k);
                _headAt += k;
                return k;
            }

            return rest.Read(buffer, offset, count);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Wait for a read running aside while answering stdin the way the audio loop
    /// does. False if a STOP or PAUSE arrived first.
    /// </summary>
    private bool AwaitAside(Task read)
    {
        _ = read.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        // The wait handle rather than Wait(ms), which throws for a faulted read
        // instead of reporting that it finished.
        var finished = ((IAsyncResult)read).AsyncWaitHandle;
        while (!finished.WaitOne(HeaderPollMs))
        {
            if (DrainCommandsAndCheckInterrupt()) return false;
        }

        return true;
    }

    private const int Eintr = 4;

    private static SafeHandle? StreamHandle(Stream stream) => stream switch
    {
        PipeStream ps => ps.SafePipeHandle,
        FileStream fs => fs.SafeFileHandle,
        _ => null,
    };

    private bool WaitForAudioOrInterrupt(SafeHandle outHandle)
    {
        bool refAdded = false;
        try
        {
            outHandle.DangerousAddRef(ref refAdded);
            int outFd = checked((int)outHandle.DangerousGetHandle());
            var fds = new LineReader.PollFd[2];

            while (true)
            {
                if (DrainCommandsAndCheckInterrupt()) return false;

                // Once stdin reaches EOF (e.g. a scripted session or a closed pipe
                // waiting for the final utterance to finish), stop polling stdin so
                // POLLHUP does not spin, and let the active utterance complete.
                bool watchIn = _in.HasFd && !_in.IsEof;
                nuint nfds = watchIn ? 2u : 1u;
                if (watchIn)
                {
                    fds[0] = new LineReader.PollFd { Fd = _in.Fd, Events = LineReader.PollIn, Revents = 0 };
                    fds[1] = new LineReader.PollFd { Fd = outFd, Events = LineReader.PollIn, Revents = 0 };
                }
                else
                {
                    fds[0] = new LineReader.PollFd { Fd = outFd, Events = LineReader.PollIn, Revents = 0 };
                }

                int ready = LineReader.poll(fds, nfds, -1);
                if (ready < 0)
                {
                    if (Marshal.GetLastPInvokeError() == Eintr) continue;
                    return true;
                }

                if (watchIn && (fds[0].Revents & LineReader.PollNval) != 0)
                {
                    _in.NoteInvalidFd();
                }
                else if (watchIn && (fds[0].Revents & (LineReader.PollIn | LineReader.PollHup | LineReader.PollErr)) != 0)
                {
                    if (DrainCommandsAndCheckInterrupt()) return false;
                }

                short outRevents = watchIn ? fds[1].Revents : fds[0].Revents;
                if ((outRevents & (LineReader.PollIn | LineReader.PollHup | LineReader.PollErr | LineReader.PollNval)) != 0)
                    return true;
            }
        }
        finally
        {
            if (refAdded) outHandle.DangerousRelease();
        }
    }

    private int ReadPcm(Stream source, byte[] buffer, int offset, int count)
    {
        if (source is HeldSilence hs && hs.HasBuffered)
            return source.Read(buffer, offset, count);

        Stream underlying = source is HeldSilence h ? h.Rest : source;
        if (_in.HasFd && StreamHandle(underlying) is { IsInvalid: false, IsClosed: false } handle)
        {
            if (!WaitForAudioOrInterrupt(handle)) return -1;
            return source.Read(buffer, offset, count);
        }

        var read = Task.Run(() => source.Read(buffer, offset, count));
        if (!AwaitAside(read)) return -1;
        return read.GetAwaiter().GetResult();
    }

    private sealed class AsideReadStream(Stream inner, SpeechdModule owner) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            byte[] owned = new byte[count];
            var task = Task.Run(() => inner.Read(owned, 0, count));
            if (!owner.AwaitAside(task)) return 0;
            int n = task.GetAwaiter().GetResult();
            if (n > 0) Buffer.BlockCopy(owned, 0, buffer, offset, n);
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            byte[] owned = new byte[buffer.Length];
            var task = Task.Run(() => inner.Read(owned, 0, owned.Length));
            if (!owner.AwaitAside(task)) return 0;
            int n = task.GetAwaiter().GetResult();
            if (n > 0) owned.AsSpan(0, n).CopyTo(buffer);
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Wraps a renderer stdout pipe so <see cref="WavHeader.Read"/> wakes on stdin STOP/PAUSE via poll(2).</summary>
    private sealed class PollReadStream(Stream inner, SafeHandle handle, SpeechdModule owner) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (!owner.WaitForAudioOrInterrupt(handle)) return 0;
            return inner.Read(buffer);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private void WriteAudioBlock(ReadOnlySpan<byte> pcm, int sampleRate, int channels, int bits)
    {
        try
        {
            AudioBlock.Write(_out, pcm, sampleRate, channels, bits);
        }
        catch (IOException ex)
        {
            throw new OutputBrokenException(ex);
        }
    }

    private long SendAudio(Stream pcmSource, WavHeader wav, StderrPump? pump)
    {
        var buffer = new byte[AudioBlock.MaxChunkBytes];
        long total = 0;
        int held = 0;

        while (true)
        {
            if (DrainCommandsAndCheckInterrupt()) return total;

            int n = ReadPcm(pcmSource, buffer, held, buffer.Length - held);
            if (n <= 0) break;

            held += n;

            // A block must contain whole frames, so a partial one at the end of a
            // read is carried into the next. Splitting a 16-bit sample across two
            // blocks would put a click in the audio at every chunk boundary.
            int whole = held - held % wav.FrameBytes;
            if (whole == 0) continue;

            long blockEnd = _samplesSent + whole / wav.FrameBytes;
            if (pump is not null)
            {
                CollectMarks(pump);
                ReportMarks(before: blockEnd);
            }

            WriteAudioBlock(buffer.AsSpan(0, whole), wav.SampleRate, wav.Channels, wav.Bits);
            total += whole;
            _samplesSent = blockEnd;

            held -= whole;
            if (held > 0) Array.Copy(buffer, whole, buffer, 0, held);
        }

        return total;
    }

    // ------------------------------------------------------------------ marks

    /// <summary>Move whatever the renderer has reported so far into the due list.</summary>
    private void CollectMarks(StderrPump pump)
    {
        while (pump.TryTake(out var mark)) _dueMarks.Add(mark);
    }

    /// <summary>
    /// Report the marks that fall before sample <paramref name="before"/> —
    /// <see cref="long.MaxValue"/> for all of them. In order, each exactly once.
    /// </summary>
    private void ReportMarks(long before)
    {
        int reported = 0;
        foreach (var mark in _dueMarks)
        {
            if (mark.Sample >= before) break;
            ReportMark(mark.Name);
            reported++;
        }

        _dueMarks.RemoveRange(0, reported);
    }

    /// <summary>
    /// <c>700-&lt;name&gt;</c> then <c>700 INDEX MARK</c>: speech-dispatcher's
    /// index-mark event, which is what lets a client highlight the word being
    /// read and lets the server resume a paused message from the right place. The
    /// name goes on one line, so control characters in it are neutralised — it
    /// came from a client.
    /// </summary>
    private void ReportMark(string name)
    {
        Reply("700-" + MarkLine.ForProtocolLine(name));
        Reply("700 INDEX MARK");
    }

    /// <summary>
    /// Read anything speech-dispatcher has sent without waiting for it, and
    /// report whether it told us to stop or to pause.
    ///
    /// <para>A command that is neither is put back: the server does not send
    /// a second SPEAK while one is in flight, so anything else here is a SET or a
    /// LIST for after this utterance, and losing it would be worth more than
    /// deferring it.</para>
    ///
    /// <para><b>And the look goes on past it.</b> It used to stop at the first
    /// command it put back, and, because it read through the put-back queue, find
    /// that same command on every later look. So a STOP behind a SET was not seen
    /// until the audio ran out. Now every line that has arrived is read, lines of a
    /// deferred command's block are deferred as text (a message may well say
    /// "STOP"), and only lines nobody has read yet are looked at.</para>
    ///
    /// <para><b>A PAUSE is an interruption, not a note for later.</b> It used to
    /// be put back with the others, so the audio carried on and the 704 arrived
    /// after the utterance had finished — a pause key that did nothing until it
    /// no longer mattered.</para>
    /// </summary>
    private bool DrainCommandsAndCheckInterrupt()
    {
        while (_in.ReadUnseen(out bool data) is { } line)
        {
            if (!data)
            {
                switch (line)
                {
                    case "STOP":
                        _stopRequested = true;
                        InterruptActiveSocket();
                        return true;

                    case "PAUSE":
                        _pauseRequested = true;
                        InterruptActiveSocket();
                        return true;

                    case "QUIT":
                        // Behind anything already deferred, so the commands the
                        // server sent before it are still answered before it.
                        _stopRequested = true;
                        _in.PushBack("QUIT");
                        InterruptActiveSocket();
                        return true;
                }
            }

            _in.PushBack(line);
        }

        return false;
    }

    // ----------------------------------------------------------------- input

    /// <summary>Key/value lines until a lone dot.</summary>
    private IEnumerable<(string Key, string Value)> ReadParameters()
    {
        _blockOpen = true;
        while (true)
        {
            string? line = _in.ReadLine(block: true);
            if (line is null || line == ".") { _blockOpen = false; yield break; }

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            yield return (line[..eq], line[(eq + 1)..]);
        }
    }

    /// <summary>
    /// The message body: lines until a lone dot, with a leading dot unescaped.
    /// <c>..</c> at the start of a line is how SSIP carries a line that really
    /// begins with a dot, and a module that skipped this would silently drop a
    /// character from any text that did.
    /// </summary>
    private string ReadMessage()
    {
        var sb = new StringBuilder();
        _blockOpen = true;

        while (true)
        {
            string? line = _in.ReadLine(block: true);
            if (line is null || line == ".") { _blockOpen = false; break; }

            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line.StartsWith("..", StringComparison.Ordinal) ? line[1..] : line);
        }

        return sb.ToString();
    }

    // ---------------------------------------------------------------- output

    private void Reply(string line)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(line.Length) + 1;
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int len = Encoding.UTF8.GetBytes(line, rented);
            rented[len++] = (byte)'\n';
            _out.Write(rented.AsSpan(0, len));
            _out.Flush();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        // Pay down the debt Run's catch would otherwise settle. Any terminator
        // settles an utterance, so a STOP or a PAUSE is not followed by an END;
        // INIT's success settles the refusal it owed.
        int paid = _owed.IndexOf(line);
        if (paid >= 0) _owed.RemoveRange(0, paid + 1);
        else if (line is "702 END" or "703 STOP" or "704 PAUSE" or "299 OK LOADED SUCCESSFULLY") _owed.Clear();
    }

    // ----------------------------------------------------------------- utils

    private static int ParseInt(string value, int fallback) =>
        int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int n) ? n : fallback;

    /// <summary>
    /// speech-dispatcher sends "NULL" for an unset string, and a literal voice
    /// named NULL is not what anyone meant.
    /// </summary>
    private static string? Normalise(string value) =>
        string.IsNullOrWhiteSpace(value) || value == "NULL" ? null : value;

    /// <summary>
    /// SIGTERM, a short grace, then SIGKILL — to the renderer alone, never its
    /// children. vst-ctl handles SIGTERM as a stop and exits 0 (S1); espeak-ng
    /// dies on it. Either way the point is that a cancelled utterance leaves no
    /// process still synthesising it, because Orca cancels constantly and they
    /// would otherwise accumulate for the session.
    ///
    /// <para><b>Until 2026-11-09 this said SIGTERM and sent SIGKILL to the whole
    /// process tree</b> (item 27). The tree is the reason it changed, not the
    /// signal. vst-ctl starts the daemon itself when none is running (R-5), with a
    /// plain Process.Start, so the daemon is that vst-ctl's child for as long as
    /// it runs, cold model load included. A STOP during that first utterance
    /// killed the daemon it had just started, and the next utterance began
    /// another cold start. ProtocolTests now shows such a child surviving.</para>
    /// </summary>
    private void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                if (kill(process.Id, Sigterm) == 0) process.WaitForExit(TermGraceMs);
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: false);
                    process.WaitForExit(2000);
                }
            }
        }
        catch (Exception) { /* it exited between the check and the kill */ }
        finally { process.Dispose(); }
    }

    /// <summary>
    /// How long a renderer has to obey SIGTERM. Both exit within milliseconds of
    /// it; this bounds only a hung one, and the module answers nothing meanwhile.
    /// </summary>
    private const int TermGraceMs = 250;

    private const int Sigterm = 15;

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);
}
