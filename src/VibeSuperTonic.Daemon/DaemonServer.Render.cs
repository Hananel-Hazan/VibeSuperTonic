using System.Net.Sockets;
using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// <see cref="RequestVerb.Render"/> — synthesise, and hand the samples back
/// instead of playing them.
///
/// <para><b>Why the daemon must not play this.</b> The first customer is a
/// Speech Dispatcher module, and speech-dispatcher has to be able to stop an
/// utterance the instant the next keystroke arrives — which it can only do to a
/// process it owns. If this daemon played, <c>spd-say -C</c> would kill a pipe
/// that is not the daemon and the speech would carry on. Orca interrupts itself
/// on every keypress, so "carries on" means every keystroke's audio queued
/// behind the last. docs/SPEECHD-PLAN.md, trap 3.</para>
///
/// <para><b>It is not speech and must not disturb any.</b> No sink, no playback
/// clock, no tray state, no <c>ToggleGate</c>. A render while the user is
/// listening to something must leave that something alone — the only thing it
/// shares with the press path is the engine, and that sharing is the one
/// genuinely awkward part (see the concurrency note below).</para>
/// </summary>
public sealed partial class DaemonServer
{
    /// <summary>
    /// Chunks are bounded so one utterance is not one allocation.
    ///
    /// <para><c>StreamReader.ReadLineAsync</c> has no length cap in either
    /// direction, so "one line per utterance" would be unbounded memory chosen
    /// by whoever is sending the text. 8,192 samples (16,384 bytes PCM, ~21.8 KB
    /// base64 / ~43.7 KB UTF-16) stays strictly below .NET's 85 KB LOH
    /// threshold while starting playback promptly.</para>
    /// </summary>
    private const int RenderChunkSamples = 8192;
    private static readonly short[] ZeroChunk = new short[RenderChunkSamples];

    /// <summary>
    /// A cap on silence across one render, in milliseconds. A guard: nothing a
    /// real document asks for comes near it, and without it a client can name
    /// any number of breaks of any length.
    /// </summary>
    internal const int MaxRenderSilenceMs = 60_000;

    /// <summary>
    /// Render <paramref name="request"/>'s text, one reply per chunk.
    ///
    /// <para>Owns the writer for the duration, like <c>BenchmarkAsync</c> and
    /// <c>VoiceInstallAsync</c>. The contract a client reads against: replies
    /// arrive until one has <see cref="AudioChunk.Final"/> set, the first
    /// carries the format and no samples, and a failure arrives as an ordinary
    /// <see cref="Response.Ok"/> <c>false</c> at any point.</para>
    /// </summary>
    private async Task RenderAsync(StreamWriter writer, Stream stream, Request request, CancellationToken token)
    {
        // TRAP 11, AND IT ARRIVES WHETHER ANYONE ASKED FOR IT. speechd clients
        // can set SSML mode, and the gate probe measured what that means here: a
        // plain `spd-say "hello"` reaches a module as <speak>hello</speak>. Fed
        // to the model, "speak" is a word the user hears.
        //
        // SINCE 2026-10-03 THE DOCUMENT IS PARSED RATHER THAN ONLY STRIPPED, and
        // that is what brings Linux level with Windows, where SAPI hands the
        // engine the same pieces already parsed: xml:lang switches the language
        // for the text it encloses, <prosody rate> adjusts the pace of its own
        // fragment, <break> is silence and <mark> a bookmark. See SsmlDocument.
        // Anything it cannot parse comes back as "not a document" and is
        // STRIPPED exactly as before — never an error to the client — and text
        // that is not SSML at all reaches this unchanged (Ssml leaves it alone,
        // so reading source code aloud still reads the brackets).
        //
        // PUNCTUATION VERBOSITY IS DECIDED BY OMISSION, DELIBERATELY. speechd's
        // four levels mean "say the punctuation out loud" and this product has
        // no concept of it. All four map to nothing, INSTALL.txt says so (S4),
        // and that is a better answer than a half-implementation the user has to
        // discover the shape of.
        string raw = request.Text ?? "";
        IReadOnlyList<SsmlFragment> fragments = SsmlDocument.TryParse(raw, out var parsedFragments)
            ? parsedFragments
            : new[] { SsmlFragment.Speak(Ssml.Strip(raw), null, 0) };

        // The whole text path, once per text fragment: the same
        // SynthTextPipeline the hotkey and the Windows engine run, so
        // pronunciation rules, hyphen joins and the invisible-character strip
        // apply to a screen reader as they do everywhere else.
        //
        // ROUTE FIRST, AND REFUSE ON ERROR RATHER THAN RENDERING ANYWAY. Select
        // is what discovers "there are no models yet", and since 2026-08-27 it
        // reports that instead of throwing.
        //
        // AND HOLD THE ENGINE IT CHOSE UNTIL THE LAST CHUNK. This loop used to
        // route once and then synthesise every chunk through the router, which
        // answers with whatever is selected NOW — and a render does not keep the
        // session busy, so a hotkey press or another render could switch engines
        // halfway through. The rest of the sentence then reached Supertonic with
        // PiperOptions (or the reverse), Require threw, and the screen reader
        // was cut off mid-word. Reported 2026-10-04; see Select(id, out lease)
        // for why this pins instead of making renders count as busy.
        SpeechSessionOptions renderOptions;
        List<RenderStep> steps;
        int chunkCount;
        EngineRegistry.EngineLease? lease = null;
        List<EngineRegistry.EngineLease>? extraLeases = null;
        List<string>? auxVoices = null;
        string? refusal = null;
        string? fallbackNotice = null;
        bool noEngines = false;
        bool configReloaded = false;
        int fallbackRate = TimeStretch.SupertonicSampleRate;
        bool isSpeechdClient = string.Equals(
            request.ClientKind, Request.ClientKindSpeechd, StringComparison.OrdinalIgnoreCase);

        if (isSpeechdClient)
            _engines?.NotifySpeechdActivity();

        string? renderVoice = null;
        lock (_utteranceGate)
        {
            RefreshConfigLocked(force: false, out configReloaded);

            string? requestedVoice = NonBlank(request.Voice) ?? NonBlank(_options.VoiceOverride);
            string? requestedLanguage = NonBlank(request.Language) ?? NonBlank(_options.LanguageOverride);
            lock (_configGate)
            {
                renderOptions = _config.SessionOptionsFor(requestedVoice);
                steps = PlanRender(
                    _config,
                    fragments,
                    renderOptions,
                    request with { Voice = requestedVoice, Language = requestedLanguage },
                    out fallbackNotice);
                renderVoice = FirstStepVoice(steps) ?? requestedVoice ?? _config.ConfiguredVoice;
                fallbackRate = _config.SampleRateHint(renderVoice);
            }

            chunkCount = steps.Count(x => x.Text is not null);
            if (chunkCount > 0)
            {
                if (_engines is null)
                {
                    noEngines = true;
                }
                else
                {
                    Volatile.Write(ref _utteranceStarted, true);
                    _engines.RetireStaleSlotsWhenIdle();

                    // Collect auxiliary voices for multi-run renders; validation and
                    // primary/auxiliary cold ONNX loads run OUTSIDE _utteranceGate below.
                    var seenVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { renderVoice };
                    foreach (var s in steps)
                    {
                        if (s.Text is null || string.IsNullOrWhiteSpace(s.Voice)) continue;
                        if (!seenVoices.Add(s.Voice)) continue;
                        auxVoices ??= [];
                        auxVoices.Add(s.Voice);
                    }
                }
            }
        }
        if (configReloaded) ConfigReloaded?.Invoke();
        if (token.IsCancellationRequested)
            return;

        if (chunkCount > 0 && !noEngines && _engines is { } renderEngines && renderVoice is not null)
        {
            if (auxVoices is not null)
            {
                string? auxValidationError = null;
                foreach (string auxVoice in auxVoices)
                {
                    auxValidationError = renderEngines.ValidateVoice(auxVoice);
                    if (auxValidationError is not null)
                        break;
                }
                if (auxValidationError is not null)
                {
                    refusal = auxValidationError;
                    auxVoices = null;
                }
            }

            if (refusal is null)
            {
                var selection = renderEngines.Select(renderVoice, out lease);
                if (token.IsCancellationRequested)
                {
                    try { lease?.Dispose(); } catch { }
                    return;
                }

                refusal = RenderAdmission.Refuse(_session.State, selection.NeedsIdle, selection.Error);
                if (refusal is not null || lease is null)
                {
                    try { lease?.Dispose(); } catch { }
                    lease = null;
                    auxVoices = null;
                }
            }
        }

        using var engine = lease;
        extraLeases = auxVoices is not null ? new List<EngineRegistry.EngineLease>(auxVoices.Count) : null;
        using var _auxDisposer = extraLeases is not null ? new LeaseGroupDisposer(extraLeases) : null;
        if (auxVoices is not null && _engines is { } pinEngines)
        {
            foreach (string auxVoice in auxVoices)
            {
                if (token.IsCancellationRequested)
                    return;
                if (pinEngines.PinVoice(auxVoice, out string? pinError) is { } auxLease)
                {
                    extraLeases!.Add(auxLease);
                }
                else
                {
                    refusal ??= pinError ?? $"auxiliary voice '{auxVoice}' is not available";
                    break;
                }
            }
        }
        if (token.IsCancellationRequested)
            return;
        if (fallbackNotice is { Length: > 0 })
            Log($"render: {fallbackNotice}");

        bool binaryAudio = request.BinaryAudio == true;
        bool wantMarks = request.Marks == true;
        bool hasSilenceOrMarks = steps.Any(s => s.SilenceMs > 0 || (wantMarks && s.Mark is not null));

        async Task WriteFailureAsync(string error, bool afterHeader, int sampleRate)
        {
            if (!binaryAudio)
            {
                await WriteAsync(writer, Response.Fail(error));
                return;
            }

            if (!afterHeader)
            {
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream,
                    RenderFrameKind.HeaderJson,
                    RenderBinaryProtocol.BuildHeaderError(error),
                    token);
            }
            else
            {
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream,
                    RenderFrameKind.FinalJson,
                    RenderBinaryProtocol.BuildFinalError(error, sampleRate, 1),
                    token);
            }
        }

        if (chunkCount == 0 && !hasSilenceOrMarks)
        {
            // Not an error. A screen reader sends whatever the focused widget
            // held, and an empty label is a real thing that happens dozens of
            // times a session. It renders to no audio and says so.
            if (binaryAudio)
            {
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream,
                    RenderFrameKind.HeaderJson,
                    RenderBinaryProtocol.BuildHeaderSuccess(0, 1),
                    token);
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream,
                    RenderFrameKind.FinalJson,
                    RenderBinaryProtocol.BuildFinalSuccess(0, 1),
                    token);
            }
            else
            {
                await WriteAsync(writer, new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(0, 1, null, Final: true),
                });
            }
            return;
        }

        if (chunkCount > 0)
        {
            if (noEngines)
            {
                await WriteFailureAsync("this daemon has no engine", afterHeader: false, sampleRate: 0);
                return;
            }

            if (refusal is not null)
            {
                await WriteFailureAsync(refusal, afterHeader: false, sampleRate: 0);
                return;
            }

            if (engine is null)
            {
                await WriteFailureAsync("the engine could not be held for this render", afterHeader: false, sampleRate: 0);
                return;
            }
        }

        int rate = engine?.SampleRate ?? fallbackRate;

        // The format, before any audio. A caller writing a WAV header needs the
        // rate and cannot wait for the first samples to guess it.
        if (binaryAudio)
        {
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream,
                RenderFrameKind.HeaderJson,
                RenderBinaryProtocol.BuildHeaderSuccess(rate, 1),
                token);
        }
        else
        {
            await WriteAsync(writer, new Response
            {
                Ok = true,
                Audio = new AudioChunk(rate, 1, null, Final: false),
            });
        }

        float speechdGain = request.Volume is { } speechdVolume
            ? SpeechRate.SpeechdVolumeScale(speechdVolume)
            : 1f;
        double speechdPitchSemitones = request.Pitch is { } speechdPitch
            ? SpeechRate.SpeechdPitchSemitones(speechdPitch)
            : 0.0;

        var pendingMarks = new List<RenderMark>();
        long emitted = 0;                              // samples written so far, silence included
        int silenceBudgetMs = MaxRenderSilenceMs;
        int renderedChunks = 0;

        // Streams samples in bounded replies without intermediate byte[] copies.
        async Task WriteSamplesAsync(ReadOnlyMemory<short> pcm)
        {
            for (int at = 0; at < pcm.Length; at += RenderChunkSamples)
            {
                int count = Math.Min(RenderChunkSamples, pcm.Length - at);

                IReadOnlyList<RenderMark>? marks = null;
                if (pendingMarks.Count > 0)
                {
                    marks = pendingMarks.ToArray();
                    pendingMarks.Clear();
                }

                if (binaryAudio)
                {
                    if (marks is not null)
                    {
                        await RenderBinaryProtocol.WriteJsonFrameAsync(
                            stream,
                            RenderFrameKind.MarkJson,
                            RenderBinaryProtocol.BuildMark(rate, marks, 1),
                            token);
                    }

                    await RenderBinaryProtocol.WritePcm16Async(stream, pcm.Slice(at, count), token);
                }
                else
                {
                    string b64 = Convert.ToBase64String(MemoryMarshal.AsBytes(pcm.Span.Slice(at, count)));
                    await WriteAsync(writer, new Response
                    {
                        Ok = true,
                        Audio = new AudioChunk(rate, 1, b64, Final: false, marks),
                    });
                }

                emitted += count;
            }
        }

        try
        {
            foreach (var step in steps)
            {
                token.ThrowIfCancellationRequested();

                if (step.Mark is { } markName)
                {
                    if (wantMarks) pendingMarks.Add(new RenderMark(markName, emitted));
                    continue;
                }

                if (step.SilenceMs > 0)
                {
                    int ms = Math.Min(step.SilenceMs, silenceBudgetMs);
                    silenceBudgetMs -= ms;
                    long remaining = (long)rate * ms / 1000;
                    while (remaining > 0)
                    {
                        int n = (int)Math.Min(RenderChunkSamples, remaining);
                        await WriteSamplesAsync(ZeroChunk.AsMemory(0, n));
                        remaining -= n;
                    }
                    continue;
                }

                // Off the socket thread: Synthesize is a blocking inference and
                // this connection is one of a handful the daemon serves.
                string chunk = step.Text!;
                var plan = step.Plan;
                var scoped = step.ScopedSettings;
                bool trimEdges = scoped?.TrimChunkEdges ?? renderOptions.TrimChunkEdges;
                bool trimLead = scoped?.TrimLeadingSilence
                                ?? request.TrimLeadingSilence
                                ?? (isSpeechdClient ? true : renderOptions.TrimLeadingSilence);

                int keepLead = step.IsFirstTextChunk
                    ? (trimLead ? EdgeSilence.LeadKeepMs : -1)
                    : (step.HasAdjacentPrevText && trimEdges
                        ? (step.MidSentenceBefore ? EdgeSilence.ClauseKeepMs : EdgeSilence.SentenceKeepMs)
                        : -1);
                int keepTrail = step.HasAdjacentNextText && trimEdges
                    ? (step.MidSentenceAfter ? EdgeSilence.ClauseKeepMs : EdgeSilence.SentenceKeepMs)
                    : -1;

                double basePitchSemitones = scoped?.PitchSemitones ?? renderOptions.PitchSemitones;
                double pitchSemitones = Math.Clamp(
                    basePitchSemitones + speechdPitchSemitones,
                    PitchShift.MinSemitones,
                    PitchShift.MaxSemitones);
                float baseGain = scoped is not null
                    ? SpeechRate.VolumeScale(scoped.VolumeTrimDb)
                    : renderOptions.VolumeScale;

                if (engine!.CanStream(plan.Synthesis))
                {
                    StreamingChunkPostProcessor? streamDsp = null;
                    int activeRate = 0;
                    await foreach (var block in engine.SynthesizeStreamAsync(chunk, plan.Synthesis, token)
                                       .WithCancellation(token))
                    {
                        if (block.SampleRate > 0) activeRate = block.SampleRate;

                        if (block.Pcm.Length > 0)
                        {
                            if (activeRate <= 0) activeRate = rate;
                            streamDsp ??= new StreamingChunkPostProcessor(
                                sourceRate: activeRate,
                                targetRate: rate,
                                stretchFactor: plan.StretchFactor,
                                pitchSemitones: pitchSemitones,
                                gain: baseGain * speechdGain,
                                keepLeadMs: keepLead,
                                keepTrailMs: keepTrail);

                            short[] outPcm = streamDsp.ProcessBlock(block.Pcm);
                            if (outPcm.Length > 0)
                                await WriteSamplesAsync(outPcm);
                        }
                        if (block.IsFinal) break;
                    }

                    if (streamDsp is not null)
                    {
                        short[] tail = streamDsp.Flush();
                        if (tail.Length > 0)
                            await WriteSamplesAsync(tail);
                    }
                }
                else
                {
                    var detailed = await Task.Run(
                        () => engine.SynthesizeDetailed(chunk, plan.Synthesis, token), token);
                    int stepRate = detailed.SampleRate > 0 ? detailed.SampleRate : rate;
                    short[] pcm = detailed.Pcm;

                    pcm = ChunkPostProcessor.Process(
                        pcm,
                        sourceRate: stepRate,
                        targetRate: rate,
                        stretchFactor: plan.StretchFactor,
                        pitchSemitones: pitchSemitones,
                        gain: baseGain * speechdGain,
                        keepLeadMs: keepLead,
                        keepTrailMs: keepTrail);

                    await WriteSamplesAsync(pcm);
                }

                renderedChunks++;
            }
        }
        catch (OperationCanceledException)
        {
            // The daemon is shutting down. Nothing to report to a socket that is
            // about to close.
            return;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return;
        }
        catch (Exception ex)
        {
            string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
            Log($"render: failed after {renderedChunks}/{chunkCount} chunk(s): {why}");
            try { await WriteFailureAsync($"render failed — {why}", afterHeader: true, sampleRate: rate); }
            catch (Exception writeEx) when (writeEx is IOException or SocketException or ObjectDisposedException)
            {
                /* the client went away first */
            }
            return;
        }

        // A bookmark after the last word is still a bookmark. It rides on the
        // final reply, which has no samples of its own.
        IReadOnlyList<RenderMark>? trailingMarks = pendingMarks.Count > 0 ? pendingMarks.ToArray() : null;
        if (binaryAudio)
        {
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream,
                RenderFrameKind.FinalJson,
                RenderBinaryProtocol.BuildFinalSuccess(rate, 1, trailingMarks),
                token);
        }
        else
        {
            await WriteAsync(writer, new Response
            {
                Ok = true,
                Audio = new AudioChunk(rate, 1, null, Final: true, trailingMarks),
            });
        }
    }

    /// <summary>One thing for the render loop to do: speak a chunk, pause, or note a mark.</summary>
    internal readonly record struct RenderStep(
        string? Text,
        HostConfig.UtterancePlan Plan,
        int SilenceMs,
        string? Mark,
        LinuxSettings? ScopedSettings = null,
        string? Voice = null,
        bool IsFirstTextChunk = false,
        bool HasAdjacentPrevText = false,
        bool HasAdjacentNextText = false,
        bool MidSentenceBefore = false,
        bool MidSentenceAfter = false);

    private static string? FirstStepVoice(IReadOnlyList<RenderStep> steps)
    {
        foreach (var s in steps)
        {
            if (s.Text is not null && !string.IsNullOrWhiteSpace(s.Voice))
                return s.Voice;
        }
        return null;
    }

    internal static List<RenderStep> PlanRender(
        HostConfig config,
        IReadOnlyList<SsmlFragment> fragments, SpeechSessionOptions options, Request request) =>
        PlanRender(config, fragments, options, request, out _);

    /// <summary>
    /// Turn parsed fragments into steps, running each text fragment through
    /// <see cref="SynthTextPipeline"/> and the chunker, and resolving the plan —
    /// voice, language and pace — that fragment is spoken with.
    /// </summary>
    internal static List<RenderStep> PlanRender(
        HostConfig config,
        IReadOnlyList<SsmlFragment> fragments,
        SpeechSessionOptions options,
        Request request,
        out string? fallbackNotice)
    {
        var steps = new List<RenderStep>();
        var notices = new List<string>();
        double speechdScale = request.Rate is { } r ? SpeechRate.SpeechdRateScale(r) : 1.0;
        bool hasTextChunk = false;
        bool isSupertonicBase = config.ResolveEngine(NonBlank(request.Voice) ?? config.ConfiguredVoice) == VoiceEngine.Supertonic;

        foreach (var fragment in fragments)
        {
            switch (fragment.Kind)
            {
                case SsmlFragmentKind.Silence:
                    steps.Add(new RenderStep(null, default, fragment.SilenceMs, null));
                    break;

                case SsmlFragmentKind.Mark:
                    steps.Add(new RenderStep(null, default, 0, fragment.Mark));
                    break;

                default:
                {
                    string? explicitLang = isSupertonicBase
                        ? SupertonicLanguages.FromTag(fragment.Lang) ?? NonBlank(request.Language)
                        : NonBlank(fragment.Lang) ?? NonBlank(request.Language);
                    double fragRateScale = speechdScale * SpeechRate.RateAdjScale(fragment.RateAdj);
                    var scriptRuns = config.ResolveScriptRuns(
                        fragment.Text, NonBlank(request.Voice), explicitLang, fragRateScale, out string? runNotice);
                    if (!string.IsNullOrWhiteSpace(runNotice) && !notices.Contains(runNotice))
                        notices.Add(runNotice);

                    foreach (var sr in scriptRuns)
                    {
                        string slice = fragment.Text.Substring(sr.Start, sr.Length);
                        string spoken = SynthTextPipeline.Prepare(
                            slice, options.Pronunciations, options.CompiledPronunciations, out _, sr.Language, options.TextCleanup);
                        if (string.IsNullOrWhiteSpace(spoken)) continue;

                        bool first = !hasTextChunk;
                        bool isScopedOverride = !ReferenceEquals(sr.ScopedSettings, config.Settings);
                        int maxChars = isScopedOverride ? sr.ScopedSettings.MaxChunkChars : options.MaxChunkChars;
                        int minChars = isScopedOverride ? sr.ScopedSettings.MinChunkChars : options.MinChunkChars;

                        foreach (string chunk in SentenceChunker.Chunk(
                                     spoken, maxChars, minChars,
                                     first ? options.LeadChunkChars : 0,
                                     first && options.CutSecondAtClause))
                        {
                            if (!string.IsNullOrWhiteSpace(chunk))
                            {
                                hasTextChunk = true;
                                steps.Add(new RenderStep(
                                    chunk,
                                    sr.Plan,
                                    0,
                                    null,
                                    ScopedSettings: sr.ScopedSettings,
                                    Voice: sr.Voice));
                            }
                        }
                    }
                    break;
                }
            }
        }

        // Annotate text chunk adjacency so EdgeSilence.Trim trims chunk boundaries
        // without clipping across explicit SSML <break> pauses.
        bool seenFirstText = false;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Text is not { } curText) continue;

            bool isFirst = !seenFirstText;
            seenFirstText = true;

            int prevTextIdx = -1;
            for (int p = i - 1; p >= 0; p--)
            {
                if (steps[p].SilenceMs > 0) break;
                if (steps[p].Text is not null) { prevTextIdx = p; break; }
            }

            int nextTextIdx = -1;
            for (int n = i + 1; n < steps.Count; n++)
            {
                if (steps[n].SilenceMs > 0) break;
                if (steps[n].Text is not null) { nextTextIdx = n; break; }
            }

            steps[i] = steps[i] with
            {
                IsFirstTextChunk = isFirst,
                HasAdjacentPrevText = prevTextIdx >= 0,
                HasAdjacentNextText = nextTextIdx >= 0,
                MidSentenceBefore = prevTextIdx >= 0 && !SentenceChunker.EndsSentence(steps[prevTextIdx].Text!),
                MidSentenceAfter = nextTextIdx >= 0 && !SentenceChunker.EndsSentence(curText),
            };
        }

        fallbackNotice = notices.Count > 0 ? string.Join(" ", notices) : null;
        return steps;
    }

    private sealed class LeaseGroupDisposer(List<EngineRegistry.EngineLease> leases) : IDisposable
    {
        public void Dispose()
        {
            foreach (var l in leases)
                try { l.Dispose(); } catch { }
        }
    }
}
