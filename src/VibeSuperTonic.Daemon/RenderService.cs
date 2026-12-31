using System.Net.Sockets;
using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Stateless PCM/SSML rendering service (<see cref="RequestVerb.Render"/>) for
/// Speech Dispatcher and CLI clients, streaming binary frames or JSON base64 chunks.
/// </summary>
internal sealed class RenderService
{
    private const int RenderChunkSamples = 8192;
    private static readonly short[] ZeroChunk = new short[RenderChunkSamples];
    internal const int MaxRenderSilenceMs = 60_000;

    private readonly DaemonOptions _options;
    private readonly HostConfig _config;
    private readonly SpeechSession _session;
    private readonly EngineRegistry? _engines;
    private readonly DaemonStatusService _status;
    private readonly object _utteranceGate;
    private readonly object _configGate;
    private readonly Action _markUtteranceStarted;

    public RenderService(
        DaemonOptions options,
        HostConfig config,
        SpeechSession session,
        EngineRegistry? engines,
        DaemonStatusService status,
        object utteranceGate,
        object configGate,
        Action markUtteranceStarted)
    {
        _options = options;
        _config = config;
        _session = session;
        _engines = engines;
        _status = status;
        _utteranceGate = utteranceGate;
        _configGate = configGate;
        _markUtteranceStarted = markUtteranceStarted;
    }

    internal async Task RenderAsync(StreamWriter writer, Stream stream, Request request, CancellationToken token)
    {
        string raw = request.Text ?? "";
        IReadOnlyList<SsmlFragment> fragments = SsmlDocument.TryParse(raw, out var parsedFragments)
            ? parsedFragments
            : new[] { SsmlFragment.Speak(Ssml.Strip(raw), null, 0) };

        SpeechSessionOptions renderOptions;
        List<DaemonServer.RenderStep> steps;
        int chunkCount;
        EngineRegistry.EngineLease? lease = null;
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
            _status.RefreshConfigLocked(force: false, out configReloaded);

            string? requestedVoice = DaemonStatusService.NonBlank(request.Voice)
                ?? DaemonStatusService.NonBlank(_options.VoiceOverride);
            string? requestedLanguage = DaemonStatusService.NonBlank(request.Language)
                ?? DaemonStatusService.NonBlank(_options.LanguageOverride);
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
                    _markUtteranceStarted();
                    _engines.RetireStaleSlotsWhenIdle();

                    var seenVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { renderVoice };
                    foreach (var s in steps)
                    {
                        if (s.Text is null || string.IsNullOrWhiteSpace(s.Voice) || !seenVoices.Add(s.Voice)) continue;
                        auxVoices ??= [];
                        auxVoices.Add(s.Voice);
                    }
                }
            }
        }
        if (configReloaded) _status.NotifyConfigReloaded();
        if (token.IsCancellationRequested) return;

        // Validate and load primary + auxiliary engines OUTSIDE _utteranceGate.
        if (chunkCount > 0 && !noEngines && _engines is { } renderEngines && renderVoice is not null)
        {
            if (auxVoices is not null)
            {
                string? auxError = auxVoices.Select(renderEngines.ValidateVoice).FirstOrDefault(e => e is not null);
                if (auxError is not null)
                {
                    refusal = auxError;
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
        var extraLeases = auxVoices is not null ? new List<EngineRegistry.EngineLease>(auxVoices.Count) : null;
        using var auxDisposer = extraLeases is not null ? new LeaseGroupDisposer(extraLeases) : null;
        if (auxVoices is not null && _engines is { } pinEngines)
        {
            foreach (string auxVoice in auxVoices)
            {
                if (token.IsCancellationRequested) return;
                if (pinEngines.PinVoice(auxVoice, out string? pinError) is { } auxLease)
                    extraLeases!.Add(auxLease);
                else
                {
                    refusal ??= pinError ?? $"auxiliary voice '{auxVoice}' is not available";
                    break;
                }
            }
        }
        if (token.IsCancellationRequested) return;
        if (fallbackNotice is { Length: > 0 })
            DaemonLog.Write($"render: {fallbackNotice}");

        bool binaryAudio = request.BinaryAudio == true;
        bool wantMarks = request.Marks == true;
        bool hasSilenceOrMarks = steps.Any(s => s.SilenceMs > 0 || (wantMarks && s.Mark is not null));

        async Task WriteFailureAsync(string error, bool afterHeader, int sampleRate)
        {
            if (!binaryAudio)
            {
                await IpcListener.WriteAsync(writer, Response.Fail(error));
                return;
            }
            var kind = afterHeader ? RenderFrameKind.FinalJson : RenderFrameKind.HeaderJson;
            var payload = afterHeader
                ? RenderBinaryProtocol.BuildFinalError(error, sampleRate, 1)
                : RenderBinaryProtocol.BuildHeaderError(error);
            await RenderBinaryProtocol.WriteJsonFrameAsync(stream, kind, payload, token);
        }

        if (chunkCount == 0 && !hasSilenceOrMarks)
        {
            if (binaryAudio)
            {
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream, RenderFrameKind.HeaderJson, RenderBinaryProtocol.BuildHeaderSuccess(0, 1), token);
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream, RenderFrameKind.FinalJson, RenderBinaryProtocol.BuildFinalSuccess(0, 1), token);
            }
            else
            {
                await IpcListener.WriteAsync(writer, new Response { Ok = true, Audio = new AudioChunk(0, 1, null, Final: true) });
            }
            return;
        }

        if (chunkCount > 0)
        {
            string? preError = noEngines ? "this daemon has no engine"
                : refusal ?? (engine is null ? "the engine could not be held for this render" : null);
            if (preError is not null)
            {
                await WriteFailureAsync(preError, afterHeader: false, sampleRate: 0);
                return;
            }
        }

        int rate = engine?.SampleRate ?? fallbackRate;
        if (binaryAudio)
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream, RenderFrameKind.HeaderJson, RenderBinaryProtocol.BuildHeaderSuccess(rate, 1), token);
        else
            await IpcListener.WriteAsync(writer, new Response { Ok = true, Audio = new AudioChunk(rate, 1, null, Final: false) });

        float speechdGain = request.Volume is { } vol ? SpeechRate.SpeechdVolumeScale(vol) : 1f;
        double speechdPitchSemitones = request.Pitch is { } pitch ? SpeechRate.SpeechdPitchSemitones(pitch) : 0.0;

        var pendingMarks = new List<RenderMark>();
        long emitted = 0;
        int silenceBudgetMs = MaxRenderSilenceMs;
        int renderedChunks = 0;

        async Task WriteSamplesAsync(ReadOnlyMemory<short> pcm)
        {
            for (int at = 0; at < pcm.Length; at += RenderChunkSamples)
            {
                int count = Math.Min(RenderChunkSamples, pcm.Length - at);
                IReadOnlyList<RenderMark>? marks = pendingMarks.Count > 0 ? pendingMarks.ToArray() : null;
                pendingMarks.Clear();

                if (binaryAudio)
                {
                    if (marks is not null)
                        await RenderBinaryProtocol.WriteJsonFrameAsync(
                            stream, RenderFrameKind.MarkJson, RenderBinaryProtocol.BuildMark(rate, marks, 1), token);
                    await RenderBinaryProtocol.WritePcm16Async(stream, pcm.Slice(at, count), token);
                }
                else
                {
                    string b64 = Convert.ToBase64String(MemoryMarshal.AsBytes(pcm.Span.Slice(at, count)));
                    await IpcListener.WriteAsync(writer, new Response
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

                double pitchSemitones = Math.Clamp(
                    (scoped?.PitchSemitones ?? renderOptions.PitchSemitones) + speechdPitchSemitones,
                    PitchShift.MinSemitones,
                    PitchShift.MaxSemitones);
                float baseGain = scoped is not null ? SpeechRate.VolumeScale(scoped.VolumeTrimDb) : renderOptions.VolumeScale;

                if (engine!.CanStream(plan.Synthesis))
                {
                    StreamingChunkPostProcessor? streamDsp = null;
                    int activeRate = 0;
                    await foreach (var block in engine.SynthesizeStreamAsync(chunk, plan.Synthesis, token).WithCancellation(token))
                    {
                        if (block.SampleRate > 0) activeRate = block.SampleRate;
                        if (block.Pcm.Length > 0)
                        {
                            if (activeRate <= 0) activeRate = rate;
                            streamDsp ??= new StreamingChunkPostProcessor(
                                activeRate, rate, plan.StretchFactor, pitchSemitones,
                                baseGain * speechdGain, keepLead, keepTrail);
                            short[] outPcm = streamDsp.ProcessBlock(block.Pcm);
                            if (outPcm.Length > 0) await WriteSamplesAsync(outPcm);
                        }
                        if (block.IsFinal) break;
                    }
                    if (streamDsp is not null)
                    {
                        short[] tail = streamDsp.Flush();
                        if (tail.Length > 0) await WriteSamplesAsync(tail);
                    }
                }
                else
                {
                    var detailed = await Task.Run(() => engine.SynthesizeDetailed(chunk, plan.Synthesis, token), token);
                    int stepRate = detailed.SampleRate > 0 ? detailed.SampleRate : rate;
                    short[] pcm = ChunkPostProcessor.Process(
                        detailed.Pcm, stepRate, rate, plan.StretchFactor, pitchSemitones,
                        baseGain * speechdGain, keepLead, keepTrail);
                    await WriteSamplesAsync(pcm);
                }
                renderedChunks++;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { return; }
        catch (Exception ex)
        {
            string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
            DaemonLog.Write($"render: failed after {renderedChunks}/{chunkCount} chunk(s): {why}");
            try { await WriteFailureAsync($"render failed — {why}", afterHeader: true, sampleRate: rate); }
            catch (Exception writeEx) when (writeEx is IOException or SocketException or ObjectDisposedException) { }
            return;
        }

        IReadOnlyList<RenderMark>? trailingMarks = pendingMarks.Count > 0 ? pendingMarks.ToArray() : null;
        if (binaryAudio)
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream, RenderFrameKind.FinalJson, RenderBinaryProtocol.BuildFinalSuccess(rate, 1, trailingMarks), token);
        else
            await IpcListener.WriteAsync(writer, new Response
            {
                Ok = true,
                Audio = new AudioChunk(rate, 1, null, Final: true, trailingMarks),
            });
    }

    private static string? FirstStepVoice(IReadOnlyList<DaemonServer.RenderStep> steps)
    {
        foreach (var s in steps)
            if (s.Text is not null && !string.IsNullOrWhiteSpace(s.Voice))
                return s.Voice;
        return null;
    }

    internal static List<DaemonServer.RenderStep> PlanRender(
        HostConfig config, IReadOnlyList<SsmlFragment> fragments, SpeechSessionOptions options, Request request) =>
        PlanRender(config, fragments, options, request, out _);

    internal static List<DaemonServer.RenderStep> PlanRender(
        HostConfig config,
        IReadOnlyList<SsmlFragment> fragments,
        SpeechSessionOptions options,
        Request request,
        out string? fallbackNotice)
    {
        var steps = new List<DaemonServer.RenderStep>();
        var notices = new List<string>();
        double speechdScale = request.Rate is { } r ? SpeechRate.SpeechdRateScale(r) : 1.0;
        bool hasTextChunk = false;
        bool isSupertonicBase = config.ResolveEngine(DaemonStatusService.NonBlank(request.Voice) ?? config.ConfiguredVoice) == VoiceEngine.Supertonic;

        foreach (var fragment in fragments)
        {
            switch (fragment.Kind)
            {
                case SsmlFragmentKind.Silence:
                    steps.Add(new DaemonServer.RenderStep(null, default, fragment.SilenceMs, null));
                    break;
                case SsmlFragmentKind.Mark:
                    steps.Add(new DaemonServer.RenderStep(null, default, 0, fragment.Mark));
                    break;
                default:
                {
                    string? explicitLang = isSupertonicBase
                        ? SupertonicLanguages.FromTag(fragment.Lang) ?? DaemonStatusService.NonBlank(request.Language)
                        : DaemonStatusService.NonBlank(fragment.Lang) ?? DaemonStatusService.NonBlank(request.Language);
                    double fragRateScale = speechdScale * SpeechRate.RateAdjScale(fragment.RateAdj);
                    var scriptRuns = config.ResolveScriptRuns(
                        fragment.Text, DaemonStatusService.NonBlank(request.Voice), explicitLang, fragRateScale, out string? runNotice);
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
                            if (string.IsNullOrWhiteSpace(chunk)) continue;
                            hasTextChunk = true;
                            steps.Add(new DaemonServer.RenderStep(
                                chunk, sr.Plan, 0, null, ScopedSettings: sr.ScopedSettings, Voice: sr.Voice));
                        }
                    }
                    break;
                }
            }
        }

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
