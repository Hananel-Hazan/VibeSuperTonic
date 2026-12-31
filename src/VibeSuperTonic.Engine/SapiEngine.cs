using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Engine.Interop;
using VibeSuperTonic.Engine.Settings;
using VibeSuperTonic.Engine.Synth;
using VibeSuperTonic.Engine.Telemetry;
using VibeSuperTonic.Onnx.Shared.Supertonic;

namespace VibeSuperTonic.Engine;

[ComVisible(true)]
[Guid(EngineClsid)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class SapiEngine : ISpTTSEngine, ISpObjectWithToken, IDisposable
{
    public const string EngineClsid = "F2A8C7B1-1234-5678-9ABC-DEF012345678";

    private const int Channels = 1;
    private const int BitsPerSample = 16;
    private const int BlockAlign = Channels * BitsPerSample / 8;
    private const int ChunkBytes = 4096;

    // Per-chunk synth wait budget: "the driver is wedged, not slow." Past this we
    // force a session rebuild and surface E_FAIL instead of holding the COM
    // thread. Stop stays responsive throughout — the wait polls SPVES_ABORT.
    private const int SynthHardTimeoutMs =
        2 * WindowsExecutionCoordinator.SynthCallWatchdogMs + WindowsExecutionCoordinator.CpuReloadBudgetMs + 5_000;
    private const int SynthCancelGraceMs = 750;

    // Test hook: a nonzero value replaces SynthHardTimeoutMs for the next waits
    // (Step 12, item 34). Zero in production; set only by reflection.
    internal static int _testSynthHardTimeoutMs;

    private const string DefaultVoiceId = "M1";

    private object? _token;
    private string _voiceId = ResolveInitialVoiceId();

    private static string ResolveInitialVoiceId()
    {
        try
        {
            var s = EngineSettingsCache.Resolve();
            return string.IsNullOrEmpty(s.EffectiveVoice) ? DefaultVoiceId : s.EffectiveVoice;
        }
        catch { return DefaultVoiceId; }
    }

    static SapiEngine()
    {
        // Deliberately NO eager Supertonic ONNX preload here: eagerly loading
        // 641 MB of Supertonic weights in static init causes 32-bit win-x86 OOM
        // even when the user chose Phonon (~140 MB) or Kokoro INT8 (~215 MB).
        // SetObjectToken preloads ONLY the active voice's engine instead.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushTrace(1000);
        Trace("static-ctor", "engine assembly loaded (lazy per-voice preload deferred to SetObjectToken)");
        SupertonicSynthesizer.Diagnostic = msg =>
        {
            Trace("sdk", msg);
            if (BenchSwitches.IsAuthorised(
                    Environment.GetEnvironmentVariable(BenchSwitches.UnpacedVariable), Environment.ProcessId))
                Console.WriteLine(msg);
        };
    }

    public SapiEngine() { Trace("ctor", "instance created"); }

    public void Dispose() => FlushTrace(500);

    public int SetObjectToken(object pToken)
    {
        if (pToken is null) return SapiConstants.E_INVALIDARG;
        Trace("SetObjectToken", $"pToken={pToken.GetType().FullName}");
        try
        {
            _token = pToken;
            _voiceId = TryReadVoiceIdFromToken(pToken) ?? ResolveInitialVoiceId();
            Trace("SetObjectToken", $"voiceId={_voiceId} engine={WindowsEngineManager.ResolveVoiceEngine(_voiceId)}");
            // Preload ONLY the chosen voice's engine on a background thread.
            try { _ = WindowsEngineManager.PreloadVoiceAsync(_voiceId); }
            catch (Exception ex) { Log("SetObjectToken.Preload", ex); /* non-fatal */ }
            return SapiConstants.S_OK;
        }
        catch (Exception ex) { Log("SetObjectToken", ex); return SapiConstants.E_FAIL; }
    }

    private static unsafe string? TryReadVoiceIdFromToken(object? token)
    {
        if (token is null) return null;
        IntPtr unk = IntPtr.Zero;
        IntPtr tokenPtr = IntPtr.Zero;
        IntPtr attrsKey = IntPtr.Zero;
        try
        {
            unk = Marshal.GetIUnknownForObject(token);
            Guid iidSpObjectToken = new("14056589-E16C-11D2-BB90-00C04F8EE6C0");
            if (Marshal.QueryInterface(unk, iidSpObjectToken, out tokenPtr) != 0) return null;

            // ISpDataKey vtable: OpenKey=9, GetStringValue=6
            void** vtbl = *(void***)tokenPtr;
            var openKey = (delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr*, int>)vtbl[9];

            fixed (char* pAttrs = "Attributes")
            {
                IntPtr key;
                if (openKey(tokenPtr, pAttrs, &key) != 0) return null;
                attrsKey = key;
            }

            void** akVtbl = *(void***)attrsKey;
            var getStringValue = (delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr*, int>)akVtbl[6];

            // Prefer multi-engine canonical attribute ("VibeSuperTonicVoiceId"), falling back
            // to legacy "SupertonicVoiceId" so existing Supertonic tokens keep working untouched.
            return TryReadAttribute(attrsKey, getStringValue, "VibeSuperTonicVoiceId")
                   ?? TryReadAttribute(attrsKey, getStringValue, "SupertonicVoiceId");
        }
        catch (Exception ex) { Log("TryReadVoiceIdFromToken", ex); return null; }
        finally
        {
            if (attrsKey != IntPtr.Zero) Marshal.Release(attrsKey);
            if (tokenPtr != IntPtr.Zero) Marshal.Release(tokenPtr);
            if (unk != IntPtr.Zero) Marshal.Release(unk);
        }

        static string? TryReadAttribute(
            IntPtr attrsKey,
            delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr*, int> getStringValue,
            string name)
        {
            IntPtr resultStr = IntPtr.Zero;
            try
            {
                fixed (char* pName = name)
                {
                    IntPtr str;
                    if (getStringValue(attrsKey, pName, &str) != 0) return null;
                    resultStr = str;
                }
                string? val = Marshal.PtrToStringUni(resultStr);
                return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
            }
            finally
            {
                if (resultStr != IntPtr.Zero) Marshal.FreeCoTaskMem(resultStr);
            }
        }
    }

    public int GetObjectToken(out object ppToken)
    {
        ppToken = _token!;
        return _token is null ? SapiConstants.S_FALSE : SapiConstants.S_OK;
    }

    public int GetOutputFormat(
        IntPtr pTargetFmtId,
        IntPtr pTargetWaveFormatEx,
        out Guid pDesiredFormatId,
        out IntPtr ppCoMemDesiredWaveFormatEx)
    {
        pDesiredFormatId = SapiConstants.SPDFID_WaveFormatEx;
        ppCoMemDesiredWaveFormatEx = IntPtr.Zero;
        try
        {
            int nativeRate = WindowsEngineManager.SampleRateHintFor(_voiceId);
            if (nativeRate <= 0) nativeRate = EngineCapabilities.Supertonic.DefaultSampleRate;
            int desiredRate = nativeRate;

            // Keep the voice's native sample rate as the quality floor so default SAPI
            // hosts probing with a 22.05 kHz target never silently downsample 44.1 kHz
            // (Supertonic / BlueTTS) or 24 kHz (Kokoro / Phonon) voices. Only adopt a
            // client-requested rate when >= nativeRate (for example RenderHost's 44.1 kHz
            // SpFileStream for 22.05 / 24 kHz voices) so Speak upsamples cleanly once
            // via Catmull-Rom rather than triggering SAPI's linear resampler.
            if (pTargetWaveFormatEx != IntPtr.Zero)
            {
                var target = Marshal.PtrToStructure<WAVEFORMATEX>(pTargetWaveFormatEx);
                if (target.wFormatTag == SapiConstants.WAVE_FORMAT_PCM
                    && target.nSamplesPerSec >= (uint)nativeRate
                    && target.nSamplesPerSec <= 192000)
                {
                    desiredRate = (int)target.nSamplesPerSec;
                }
            }

            var wfx = new WAVEFORMATEX
            {
                wFormatTag = SapiConstants.WAVE_FORMAT_PCM,
                nChannels = Channels,
                nSamplesPerSec = (uint)desiredRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = BlockAlign,
                nAvgBytesPerSec = (uint)(desiredRate * BlockAlign),
                cbSize = 0,
            };
            int size = Marshal.SizeOf<WAVEFORMATEX>();
            IntPtr mem = Marshal.AllocCoTaskMem(size);
            Marshal.StructureToPtr(wfx, mem, fDeleteOld: false);
            ppCoMemDesiredWaveFormatEx = mem;
            return SapiConstants.S_OK;
        }
        catch (Exception ex) { Log("GetOutputFormat", ex); return SapiConstants.E_FAIL; }
    }

    public unsafe int Speak(
        uint dwSpeakFlags,
        ref Guid rguidFormatId,
        IntPtr pWaveFormatEx,
        IntPtr pTextFragList,
        object pOutputSite)
    {
        Trace("Speak", $"flags={dwSpeakFlags:X}, fragList={pTextFragList:X}, formatId={rguidFormatId}, pWfx={pWaveFormatEx:X}");
        _firstWriteTickMs = 0;
        _bytesWrittenThisSpeak = 0;

        UnpacedActive = BenchSwitches.IsAuthorised(
            Environment.GetEnvironmentVariable(BenchSwitches.UnpacedVariable), Environment.ProcessId);
        if (UnpacedActive) Trace("Speak", "real-time pacing and drain disabled for this process (benchmark)");

        // Negotiate output sample rate dynamically from pWaveFormatEx so 22.05 / 24 / 44.1 kHz
        // voices and mixed-engine utterances never play at the wrong speed or pitch.
        int targetRate = WindowsEngineManager.SampleRateHintFor(_voiceId);
        if (targetRate <= 0) targetRate = EngineCapabilities.Supertonic.DefaultSampleRate;
        if (pWaveFormatEx != IntPtr.Zero)
        {
            var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(pWaveFormatEx);
            Trace("Speak", $"  WFX: tag={wfx.wFormatTag} channels={wfx.nChannels} rate={wfx.nSamplesPerSec} bits={wfx.wBitsPerSample} blockAlign={wfx.nBlockAlign}");
            if (wfx.nSamplesPerSec is >= 8000 and <= 192000)
                targetRate = (int)wfx.nSamplesPerSec;
        }
        int bytesPerSecond = targetRate * BlockAlign;

        IntPtr sitePtr = IntPtr.Zero;
        IntPtr unkPtr = IntPtr.Zero;
        try
        {
            if (pOutputSite is null) return SapiConstants.E_INVALIDARG;
            unkPtr = Marshal.GetIUnknownForObject(pOutputSite);
            int qi = Marshal.QueryInterface(unkPtr, typeof(ISpTTSEngineSite).GUID, out sitePtr);
            if (qi != 0) { Trace("Speak", $"QI ISpTTSEngineSite failed 0x{qi:X8}"); return qi; }

            void** vtbl = *(void***)sitePtr;
            var addEvents = (delegate* unmanaged[Stdcall]<IntPtr, SPEVENT*, uint, int>)vtbl[3];
            var getActions = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[5];
            var write = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, int>)vtbl[6];
            var getRate = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[7];
            var getVolume = (delegate* unmanaged[Stdcall]<IntPtr, ushort*, int>)vtbl[8];

            int siteRate = 0;
            if (getRate(sitePtr, &siteRate) < 0) siteRate = 0;
            ushort siteVolumePct = 100;
            if (getVolume(sitePtr, &siteVolumePct) < 0) siteVolumePct = 100;

            var globalSettings = EngineSettingsCache.Resolve();
            var resolved = globalSettings.ResolveFor(_voiceId);
            float volTrimLinear = SpeechRate.VolumeScale(resolved.VolumeTrimDb);
            float SiteVolumeScale(ushort pct) => Math.Clamp(pct / 100f * volTrimLinear, 0f, 4f);
            float volumeScale = SiteVolumeScale(siteVolumePct);

            var baseEngine = WindowsEngineManager.ResolveVoiceEngine(_voiceId);
            string defaultLang = NormalizeLanguageForEngine(baseEngine, resolved.Language, _voiceId);
            bool speakPunctuation = (dwSpeakFlags & SapiConstants.SPF_NLP_SPEAK_PUNC) != 0;
            var planItems = BuildSpeakPlan(pTextFragList, globalSettings, _voiceId, defaultLang, speakPunctuation);
            Trace("Speak", $"siteRate={siteRate}, voiceId={_voiceId}, engine={baseEngine}, targetRate={targetRate}, lang={defaultLang}, autoLang={globalSettings.AutoDetectLanguage}, pitchSt={resolved.PitchSemitones:F1}, volume={siteVolumePct}%×{volTrimLinear:F2}, totalStep={resolved.TotalStep}, engSpeed={resolved.EngineSpeed:F2}, dspRate={resolved.DspRate:F2}, punctuation={(speakPunctuation ? "all" : "default")}, plan: {planItems.Count} item(s)");

            try { TelemetryWriter.BeginUtterance(); } catch { }
            try { TelemetryWriter.Update(true, _voiceId, "(starting)", resolved.TotalStep, resolved.EngineSpeed, resolved.DspRate, 0, double.NaN, 1, 0, TelemetryThreads(resolved), 0, ""); }
            catch { }

            if (planItems.Count == 0) return SapiConstants.S_OK;

            var execPlan = new List<object>(); // SpeakChunkExec | SpeakSilenceItem | SpeakBookmarkItem
            bool seenFirstChunk = false;
            foreach (var item in planItems)
            {
                if (item is SpeakTextItem speakItem)
                {
                    var itemSettings = string.Equals(speakItem.VoiceId, _voiceId, StringComparison.OrdinalIgnoreCase)
                        ? resolved
                        : globalSettings.ResolveFor(speakItem.VoiceId);
                    int leadCap = !seenFirstChunk ? 64 : 0;
                    bool cutSecond = !seenFirstChunk;
                    foreach (var chunk in SentenceChunker.ChunkWithOffsets(
                                 speakItem.Text, itemSettings.MaxChunkChars, itemSettings.MinChunkChars,
                                 leadCap, cutSecond))
                    {
                        if (string.IsNullOrWhiteSpace(chunk.Text)) continue;
                        seenFirstChunk = true;
                        execPlan.Add(new SpeakChunkExec(
                            chunk.Text, speakItem.SourceCharOffset,
                            TextOffsetMap.Chain(chunk.Map, speakItem.Offsets),
                            speakItem.RateAdj, speakItem.Lang,
                            speakItem.Gain, speakItem.PitchFactor,
                            speakItem.VoiceId,
                            AllowInlineCodeSwitch: speakItem.AllowInlineCodeSwitch));
                    }
                }
                else
                {
                    execPlan.Add(item);
                }
            }

            // Annotate edge-silence trimming parameters across adjacent speech chunks.
            bool annotatedFirst = false;
            for (int idx = 0; idx < execPlan.Count; idx++)
            {
                if (execPlan[idx] is not SpeakChunkExec curChunk) continue;
                bool isFirst = !annotatedFirst;
                annotatedFirst = true;

                var chunkSettings = string.Equals(curChunk.VoiceId, _voiceId, StringComparison.OrdinalIgnoreCase)
                    ? resolved
                    : globalSettings.ResolveFor(curChunk.VoiceId);
                bool trimEdges = chunkSettings.TrimChunkEdges ?? true;
                bool trimLead = chunkSettings.TrimLeadingSilence ?? false;

                int prevTextIdx = -1;
                for (int p = idx - 1; p >= 0; p--)
                {
                    if (execPlan[p] is SpeakSilenceItem) break;
                    if (execPlan[p] is SpeakChunkExec) { prevTextIdx = p; break; }
                }

                int nextTextIdx = -1;
                for (int n = idx + 1; n < execPlan.Count; n++)
                {
                    if (execPlan[n] is SpeakSilenceItem) break;
                    if (execPlan[n] is SpeakChunkExec) { nextTextIdx = n; break; }
                }

                bool midBefore = prevTextIdx >= 0
                    && !SentenceChunker.EndsSentence(((SpeakChunkExec)execPlan[prevTextIdx]).Text);
                bool midAfter = nextTextIdx >= 0
                    && !SentenceChunker.EndsSentence(curChunk.Text);

                int keepLead = isFirst
                    ? (trimLead ? EdgeSilence.LeadKeepMs : -1)
                    : (prevTextIdx >= 0 && trimEdges
                        ? (midBefore ? EdgeSilence.ClauseKeepMs : EdgeSilence.SentenceKeepMs)
                        : -1);
                int keepTrail = nextTextIdx >= 0 && trimEdges
                    ? (midAfter ? EdgeSilence.ClauseKeepMs : EdgeSilence.SentenceKeepMs)
                    : -1;

                execPlan[idx] = curChunk with
                {
                    KeepLeadMs = keepLead,
                    KeepTrailMs = keepTrail,
                    SkipInterChunkGap = trimEdges && midAfter,
                };
            }
            Trace("Speak", $"flattened to {execPlan.Count} exec item(s)");

            var synthIndices = new List<int>();
            for (int i = 0; i < execPlan.Count; i++)
                if (execPlan[i] is SpeakChunkExec) synthIndices.Add(i);

            if (synthIndices.Count == 0)
            {
                ulong streamOffset = 0;
                foreach (var item in execPlan)
                {
                    if (item is SpeakSilenceItem sil)
                    {
                        int silHr = WriteSilence(sil.Milliseconds, targetRate, bytesPerSecond, sitePtr, getActions, write, out ulong silBytes);
                        streamOffset += silBytes;
                        if (silHr < 0) return silHr;
                    }
                    else if (item is SpeakBookmarkItem bm)
                        EmitBookmark(addEvents, sitePtr, bm, streamOffset);
                }
                EmitEndOfStream(addEvents, sitePtr, streamOffset);
                return SapiConstants.S_OK;
            }

            var getSkipInfo = (delegate* unmanaged[Stdcall]<IntPtr, int*, int*, int>)vtbl[9];
            var completeSkip = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[10];

            if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
            {
                Trace("Speak", "abort before first synth launch");
                return SapiConstants.S_OK;
            }

            using var speakCts = new CancellationTokenSource();
            var speakToken = speakCts.Token;
            CancellationTokenSource? prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(speakToken);

            // Start first chunk prefetch ONLY for non-streaming chunks; streaming Phonon chunks
            // stream incrementally inline so first audio lands in ~25-50 ms without waiting for EOS.
            int nextSynthIdx = 1;
            var firstChunkExec = (SpeakChunkExec)execPlan[synthIndices[0]];
            Task<ProcessedChunk>? currentSynth = WindowsEngineManager.IsStreamingVoice(firstChunkExec.VoiceId)
                ? null
                : StartSynthForChunk(firstChunkExec, _voiceId, globalSettings, resolved, siteRate, targetRate, prefetchCts.Token);
            int currentSynthRate = siteRate;
            var firstSynthStartMs = Environment.TickCount64;
            double rollingRtf = double.NaN;

            ulong totalStreamBytes = 0;
            int chunksDone = 0;
            bool abortedSpeak = false;
            try
            {
            for (int i = 0; i < execPlan.Count; i++)
            {
                uint actions = getActions(sitePtr);

                if ((actions & SapiConstants.SPVES_RATE) != 0)
                {
                    int newRate = siteRate;
                    if (getRate(sitePtr, &newRate) >= 0 && newRate != siteRate)
                    {
                        Trace("Speak", $"rate {siteRate} → {newRate} before exec item {i}/{execPlan.Count}");
                        siteRate = newRate;
                    }
                }
                if ((actions & SapiConstants.SPVES_VOLUME) != 0)
                {
                    ushort newVolume = siteVolumePct;
                    if (getVolume(sitePtr, &newVolume) >= 0 && newVolume != siteVolumePct)
                    {
                        Trace("Speak", $"volume {siteVolumePct}% → {newVolume}% before exec item {i}/{execPlan.Count}");
                        siteVolumePct = newVolume;
                        volumeScale = SiteVolumeScale(siteVolumePct);
                    }
                }

                if ((actions & SapiConstants.SPVES_ABORT) != 0)
                {
                    Trace("Speak", $"abort before exec item {i}/{execPlan.Count}");
                    abortedSpeak = true;
                    try { speakCts.Cancel(); } catch { }
                    break;
                }
                if ((actions & SapiConstants.SPVES_SKIP) != 0)
                {
                    int skipType = 0, skipCount = 0;
                    if (getSkipInfo(sitePtr, &skipType, &skipCount) >= 0 && skipCount != 0)
                    {
                        int skipped = ApplySkip(execPlan, ref i, skipCount, ref nextSynthIdx, synthIndices,
                            _voiceId, globalSettings, siteRate, targetRate, ref currentSynth, ref currentSynthRate,
                            ref prefetchCts, resolved, speakToken);
                        Trace("Speak", $"skip {skipCount} requested, {skipped} applied (i={i})");
                        completeSkip(sitePtr, skipped);
                        continue;
                    }
                }

                switch (execPlan[i])
                {
                    case SpeakChunkExec chunk:
                    {
                        var chunkResolved = string.Equals(chunk.VoiceId, _voiceId, StringComparison.OrdinalIgnoreCase)
                            ? resolved
                            : globalSettings.ResolveFor(chunk.VoiceId);
                        float chunkVolScale = string.Equals(chunk.VoiceId, _voiceId, StringComparison.OrdinalIgnoreCase)
                            ? volumeScale
                            : Math.Clamp(siteVolumePct / 100f * SpeechRate.VolumeScale(chunkResolved.VolumeTrimDb), 0f, 4f);

                        if (WindowsEngineManager.IsStreamingVoice(chunk.VoiceId) && currentSynth is null)
                        {
                            // True streaming path (Phonon 31M): decode + DSP + progressive boundaries + write per ~640 ms block.
                            int streamHr = SpeakStreamingChunk(
                                chunk, chunkResolved, siteRate, targetRate, bytesPerSecond,
                                chunkVolScale, firstSynthStartMs, ref rollingRtf, ref chunksDone,
                                ref totalStreamBytes, ref abortedSpeak,
                                sitePtr, addEvents, getActions, write, speakCts);
                            if (streamHr < 0)
                            {
                                try { speakCts.Cancel(); } catch { }
                                return streamHr;
                            }
                            if (abortedSpeak) goto AfterSpeakLoop;

                            if (nextSynthIdx < synthIndices.Count
                                && (getActions(sitePtr) & SapiConstants.SPVES_ABORT) == 0)
                            {
                                var nextChunkExec = (SpeakChunkExec)execPlan[synthIndices[nextSynthIdx]];
                                if (!WindowsEngineManager.IsStreamingVoice(nextChunkExec.VoiceId))
                                {
                                    prefetchCts?.Dispose();
                                    prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(speakToken);
                                    currentSynth = StartSynthForChunk(nextChunkExec, _voiceId, globalSettings, resolved, siteRate, targetRate, prefetchCts.Token);
                                    currentSynthRate = siteRate;
                                }
                                nextSynthIdx++;
                            }
                        }
                        else
                        {
                            // Batch chunk path (Supertonic, Phonikud-Piper, Kokoro with exact WordTimings, BlueTTS).
                            if (currentSynth is null)
                            {
                                prefetchCts?.Dispose();
                                prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(speakToken);
                                currentSynth = StartSynthForChunk(chunk, _voiceId, globalSettings, resolved, siteRate, targetRate, prefetchCts.Token);
                                currentSynthRate = siteRate;
                            }

                            ProcessedChunk processed;
                            long synthEndMs;
                            try
                            {
                                var sw = System.Diagnostics.Stopwatch.StartNew();

                                int waitedMs = 0;
                                bool completed = false;
                                bool aborted = false;
                                int ceilingMs = _testSynthHardTimeoutMs > 0 ? _testSynthHardTimeoutMs : SynthHardTimeoutMs;
                                while (waitedMs < ceilingMs)
                                {
                                    if (currentSynth.Wait(50)) { completed = true; break; }
                                    waitedMs += 50;
                                    if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
                                    {
                                        Trace("Speak", $"abort observed during synth wait ({waitedMs}ms)");
                                        try { speakCts.Cancel(); } catch { }
                                        try { currentSynth.Wait(SynthCancelGraceMs); } catch { }
                                        aborted = true;
                                        abortedSpeak = true;
                                        break;
                                    }
                                }

                                if (aborted) goto AfterSpeakLoop;

                                if (!completed)
                                {
                                    try { speakCts.Cancel(); } catch { }
                                    string hangPreview = Truncate(chunk.Text, 60);
                                    string hangCodePoints = string.Concat(chunk.Text.Take(60).Select(c =>
                                        c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F)
                                            ? $"\\u{(int)c:X4}"
                                            : c.ToString()));
                                    Log("Speak.SynthHang", new TimeoutException(
                                        $"Synth wait exceeded {SynthHardTimeoutMs} ms for '{hangPreview}' " +
                                        $"(first 60 with escapes: [{hangCodePoints}]). Forcing session rebuild."));
                                    try { WindowsEngineManager.RequestSessionRebuild(); } catch { }
                                    try
                                    {
                                        TelemetryWriter.Update(false, chunk.VoiceId, "",
                                            chunkResolved.TotalStep, chunkResolved.EngineSpeed, chunkResolved.DspRate,
                                            0, double.NaN, 0, 0, TelemetryThreads(chunkResolved), 0,
                                            $"Synth hang > {SynthHardTimeoutMs / 1000}s — session reset queued");
                                    }
                                    catch { }
                                    return SapiConstants.E_FAIL;
                                }

                                processed = currentSynth.Result;
                                currentSynth = null;
                                synthEndMs = Environment.TickCount64;
                                chunksDone++;

                                short[] pcm = processed.Pcm;
                                IReadOnlyList<WordTiming>? wordTimings = processed.WordTimings;
                                if (currentSynthRate != siteRate)
                                {
                                    int oldLen = pcm.Length;
                                    pcm = Restretch(pcm, currentSynthRate, siteRate, chunk.RateAdj, chunk.VoiceId, chunkResolved, targetRate);
                                    if (wordTimings is { Count: > 0 } && oldLen > 0)
                                        wordTimings = ChunkPostProcessor.TransformWordTimings(wordTimings, 0, oldLen, pcm.Length);
                                    Trace("Speak", $"chunk {chunksDone} was synthesised at rate {currentSynthRate}; re-stretched to {siteRate}");
                                }

                                var (s, st) = ComputeSpeed(siteRate, chunk.RateAdj, chunk.VoiceId, chunkResolved);
                                double audioSec = targetRate > 0 ? (double)pcm.Length / targetRate : 0;
                                double synthSec = sw.ElapsedMilliseconds / 1000.0;
                                double chunkRtf = audioSec > 0 ? synthSec / audioSec : double.NaN;
                                rollingRtf = double.IsNaN(rollingRtf) ? chunkRtf : rollingRtf * 0.7 + chunkRtf * 0.3;
                                Trace("Speak", $"chunk {chunksDone}: {pcm.Length} samples ({audioSec:F2}s @ {targetRate}Hz) [synth wait {sw.ElapsedMilliseconds}ms, synth={s:F2} stretch={st:F2} rtf={chunkRtf:F2}]");

                                try
                                {
                                    double firstByte = chunksDone == 1 ? (synthEndMs - firstSynthStartMs) : 0;
                                    TelemetryWriter.Update(true, chunk.VoiceId, chunk.Text ?? "",
                                        chunkResolved.TotalStep, chunkResolved.EngineSpeed, chunkResolved.DspRate,
                                        firstByte, rollingRtf, 1, 0, TelemetryThreads(chunkResolved), 0, "");
                                }
                                catch { }

                                // Prefetch next batch chunk while streaming current PCM.
                                if (nextSynthIdx < synthIndices.Count
                                    && (getActions(sitePtr) & SapiConstants.SPVES_ABORT) == 0)
                                {
                                    var nextChunkExec = (SpeakChunkExec)execPlan[synthIndices[nextSynthIdx]];
                                    if (!WindowsEngineManager.IsStreamingVoice(nextChunkExec.VoiceId))
                                    {
                                        prefetchCts?.Dispose();
                                        prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(speakToken);
                                        currentSynth = StartSynthForChunk(nextChunkExec, _voiceId, globalSettings, resolved, siteRate, targetRate, prefetchCts.Token);
                                        currentSynthRate = siteRate;
                                    }
                                    nextSynthIdx++;
                                }

                                ApplyVolume(pcm, chunkVolScale * chunk.Gain);
                                EmitChunkBoundaries(addEvents, sitePtr, chunk, pcm.Length, totalStreamBytes, wordTimings);

                                int hr = StreamPcm(pcm, bytesPerSecond, sitePtr, getActions, write, out ulong chunkWritten);
                                if (hr < 0)
                                {
                                    try { speakCts.Cancel(); } catch { }
                                    return hr;
                                }
                                totalStreamBytes += chunkWritten;
                                if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
                                {
                                    abortedSpeak = true;
                                    try { speakCts.Cancel(); } catch { }
                                    goto AfterSpeakLoop;
                                }
                            }
                            catch (Exception ex)
                            {
                                if (IsCancellation(ex, speakCts))
                                {
                                    abortedSpeak = true;
                                    Trace("Speak", "synth cancelled by abort — breaking to drain");
                                    goto AfterSpeakLoop;
                                }
                                string failPreview = Truncate(chunk.Text, 200);
                                string codePoints = string.Concat(chunk.Text.Take(60).Select(c =>
                                    c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F)
                                        ? $"\\u{(int)c:X4}"
                                        : c.ToString()));
                                Log("Speak.Synthesize",
                                    new Exception($"Failed chunk text (first 60 with escapes): [{codePoints}] " +
                                                  $"| preview: \"{failPreview}\"", ex));
                                try { TelemetryWriter.Update(false, chunk.VoiceId, "", chunkResolved.TotalStep, chunkResolved.EngineSpeed, chunkResolved.DspRate, 0, double.NaN, 0, 0, TelemetryThreads(chunkResolved), 0, ex.Message); } catch { }
                                return SapiConstants.E_FAIL;
                            }
                        }

                        uint chunkInterSilence = (uint)Math.Max(0, chunkResolved.InterChunkSilenceMs);
                        if (chunkInterSilence > 0 && i + 1 < execPlan.Count && execPlan[i + 1] is SpeakChunkExec && !chunk.SkipInterChunkGap)
                        {
                            int silHr = WriteSilence(chunkInterSilence, targetRate, bytesPerSecond, sitePtr, getActions, write, out ulong silWritten);
                            totalStreamBytes += silWritten;
                            if (silHr < 0) { try { speakCts.Cancel(); } catch { } return silHr; }
                        }
                        break;
                    }
                    case SpeakSilenceItem sil:
                    {
                        int silHr = WriteSilence(sil.Milliseconds, targetRate, bytesPerSecond, sitePtr, getActions, write, out ulong silWritten);
                        totalStreamBytes += silWritten;
                        if (silHr < 0) { try { speakCts.Cancel(); } catch { } return silHr; }
                        break;
                    }
                    case SpeakBookmarkItem bm:
                        EmitBookmark(addEvents, sitePtr, bm, totalStreamBytes);
                        break;
                }
            }
            AfterSpeakLoop:
            try { speakCts.Cancel(); } catch { }

            if (!abortedSpeak && (getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
                abortedSpeak = true;

            if (chunksDone > 0 && !abortedSpeak)
            {
                uint padMs = TailPadMs(resolved.TailSilenceMs, totalStreamBytes, bytesPerSecond);
                Trace("Speak", $"tail pad {padMs}ms");
                int padHr = WriteSilence(padMs, targetRate, bytesPerSecond, sitePtr, getActions, write, out ulong padWritten);
                totalStreamBytes += padWritten;
                if (padHr < 0) return padHr;
            }

            EmitEndOfStream(addEvents, sitePtr, totalStreamBytes);

            double totalAudioMs = bytesPerSecond > 0 ? (double)totalStreamBytes / bytesPerSecond * 1000.0 : 0;
            long elapsedSinceFirstWriteMs = _firstWriteTickMs > 0
                ? Environment.TickCount64 - _firstWriteTickMs
                : 0;
            double drainMs = totalAudioMs - elapsedSinceFirstWriteMs + 150;
            if (drainMs < DrainFloorMs) drainMs = DrainFloorMs;
            if (drainMs > 60000) drainMs = 60000;
            if (UnpacedActive || abortedSpeak) drainMs = 0;
            if (drainMs > 0)
            {
                int sleptMs = 0;
                int totalSleepMs = (int)drainMs;
                while (sleptMs < totalSleepMs)
                {
                    if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0) break;
                    int slice = Math.Min(50, totalSleepMs - sleptMs);
                    System.Threading.Thread.Sleep(slice);
                    sleptMs += slice;
                }
                Trace("Speak", $"drained {sleptMs}ms (audio={totalAudioMs:F0}ms, sinceFirstWrite={elapsedSinceFirstWriteMs}ms)");
            }

            Trace("Speak", $"complete: {chunksDone} chunk(s), {totalStreamBytes} bytes total @ {targetRate}Hz");
            return SapiConstants.S_OK;
            }
            finally
            {
                try { prefetchCts?.Cancel(); } catch { }
                prefetchCts?.Dispose();
            }
        }
        catch (Exception ex) { Log("Speak", ex); try { TelemetryWriter.Update(false, _voiceId, "", 0, 0, 0, 0, double.NaN, 0, 0, 0, 0, ex.Message); } catch { } return SapiConstants.E_FAIL; }
        finally
        {
            try { TelemetryWriter.MarkIdle(); } catch { }
            if (sitePtr != IntPtr.Zero) Marshal.Release(sitePtr);
            if (unkPtr != IntPtr.Zero) Marshal.Release(unkPtr);
        }
    }

    // --------------------------------------------------------- Streaming Phonon chunk path

    private unsafe int SpeakStreamingChunk(
        SpeakChunkExec chunk,
        EngineSettings chunkResolved,
        int siteRate,
        int targetRate,
        int bytesPerSecond,
        float chunkVolScale,
        long firstSynthStartMs,
        ref double rollingRtf,
        ref int chunksDone,
        ref ulong totalStreamBytes,
        ref bool abortedSpeak,
        IntPtr sitePtr,
        delegate* unmanaged[Stdcall]<IntPtr, SPEVENT*, uint, int> addEvents,
        delegate* unmanaged[Stdcall]<IntPtr, uint> getActions,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, int> write,
        CancellationTokenSource speakCts)
    {
        var (synthSpeed, stretch) = ComputeSpeed(siteRate, chunk.RateAdj, chunk.VoiceId, chunkResolved);
        double totalPitchSemitones = ComputeTotalPitchSemitones(chunkResolved, chunk.PitchFactor);
        double effectiveSpeed = synthSpeed * stretch;
        long chunkStartFrame = (long)(totalStreamBytes / BlockAlign);

        var boundaryPlanner = new StreamingBoundaryPlanner(
            chunk.Text, chunk.Offsets, (int)chunk.FragmentSourceOffset,
            chunkStartFrame, targetRate, effectiveSpeed);
        StreamingChunkPostProcessor? post = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long totalChunkSamples = 0;
        bool reportedFirstBlock = false;
        var plannedEvents = new List<BoundaryEvent>(16);

        try
        {
            var enumerator = WindowsEngineManager.SynthesizeStreamAsync(chunk.VoiceId, chunk.Text, chunkResolved, speakCts.Token)
                .GetAsyncEnumerator(speakCts.Token);
            Task<bool>? pendingMove = null;
            try
            {
                while (true)
                {
                    if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
                    {
                        abortedSpeak = true;
                        try { speakCts.Cancel(); } catch { }
                        return SapiConstants.S_OK;
                    }

                    var moveTask = enumerator.MoveNextAsync().AsTask();
                    pendingMove = moveTask;
                    int waitedMs = 0;
                    int ceilingMs = _testSynthHardTimeoutMs > 0 ? _testSynthHardTimeoutMs : SynthHardTimeoutMs;
                    bool completed = false;
                    while (waitedMs < ceilingMs)
                    {
                        if (moveTask.Wait(50)) { completed = true; pendingMove = null; break; }
                        waitedMs += 50;
                        if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
                        {
                            abortedSpeak = true;
                            try { speakCts.Cancel(); } catch { }
                            try
                            {
                                if (moveTask.Wait(SynthCancelGraceMs))
                                    pendingMove = null;
                            }
                            catch { pendingMove = null; }
                            return SapiConstants.S_OK;
                        }
                    }

                    if (!completed)
                    {
                        try { speakCts.Cancel(); } catch { }
                        try { WindowsEngineManager.RequestSessionRebuild(); } catch { }
                        Log("Speak.StreamHang", new TimeoutException($"Streaming block wait exceeded {ceilingMs} ms."));
                        return SapiConstants.E_FAIL;
                    }

                    if (!moveTask.GetAwaiter().GetResult()) break;
                    var block = enumerator.Current;
                    post ??= new StreamingChunkPostProcessor(
                        block.SampleRate > 0 ? block.SampleRate : targetRate,
                        targetRate,
                        stretch,
                        totalPitchSemitones,
                        gain: 1.0f,
                        chunk.KeepLeadMs,
                        chunk.KeepTrailMs);

                    short[] outPcm = post.ProcessBlock(block.Pcm);
                    if (outPcm.Length > 0)
                    {
                        ApplyVolume(outPcm, chunkVolScale * chunk.Gain);
                        long blockStartFrame = (long)(totalStreamBytes / BlockAlign);
                        plannedEvents.Clear();
                        boundaryPlanner.PlanBlock(plannedEvents, blockStartFrame, outPcm.Length, isFinal: false);
                        EmitPlannedBoundaries(addEvents, sitePtr, plannedEvents);

                        if (!reportedFirstBlock && chunksDone == 0)
                        {
                            reportedFirstBlock = true;
                            double firstByteMs = Environment.TickCount64 - firstSynthStartMs;
                            try
                            {
                                TelemetryWriter.Update(true, chunk.VoiceId, chunk.Text ?? "",
                                    chunkResolved.TotalStep, chunkResolved.EngineSpeed, chunkResolved.DspRate,
                                    firstByteMs, rollingRtf, 1, 0, TelemetryThreads(chunkResolved), 0, "");
                            }
                            catch { }
                        }

                        int hr = StreamPcm(outPcm, bytesPerSecond, sitePtr, getActions, write, out ulong written);
                        if (hr < 0) return hr;
                        totalStreamBytes += written;
                        totalChunkSamples += (long)(written / BlockAlign);
                    }
                }

                // Flush streaming post-processor and remaining boundaries.
                if (post is not null && !abortedSpeak)
                {
                    short[] tail = post.Flush();
                    long tailStartFrame = (long)(totalStreamBytes / BlockAlign);
                    plannedEvents.Clear();
                    boundaryPlanner.PlanBlock(plannedEvents, tailStartFrame, tail.Length, isFinal: true);
                    EmitPlannedBoundaries(addEvents, sitePtr, plannedEvents);
                    if (tail.Length > 0)
                    {
                        ApplyVolume(tail, chunkVolScale * chunk.Gain);
                        int hr = StreamPcm(tail, bytesPerSecond, sitePtr, getActions, write, out ulong written);
                        if (hr < 0) return hr;
                        totalStreamBytes += written;
                        totalChunkSamples += (long)(written / BlockAlign);
                    }
                }
            }
            finally
            {
                if (pendingMove is not null && !pendingMove.IsCompleted)
                {
                    // Never call DisposeAsync concurrently with an in-flight MoveNextAsync:
                    // defer disposal until the wedged or cancelling move unwinds.
                    DeferAsyncDispose(pendingMove, enumerator);
                }
                else
                {
                    try { enumerator.DisposeAsync().AsTask().Wait(1000); } catch { }
                }
            }

            chunksDone++;
            double audioSec = targetRate > 0 ? (double)totalChunkSamples / targetRate : 0;
            double synthSec = sw.ElapsedMilliseconds / 1000.0;
            double chunkRtf = audioSec > 0 ? synthSec / audioSec : double.NaN;
            rollingRtf = double.IsNaN(rollingRtf) ? chunkRtf : rollingRtf * 0.7 + chunkRtf * 0.3;
            Trace("Speak", $"streaming chunk {chunksDone}: {totalChunkSamples} samples ({audioSec:F2}s @ {targetRate}Hz) [wall {sw.ElapsedMilliseconds}ms, stretch={stretch:F2} rtf={chunkRtf:F2}]");
            try
            {
                TelemetryWriter.Update(true, chunk.VoiceId, chunk.Text ?? "",
                    chunkResolved.TotalStep, chunkResolved.EngineSpeed, chunkResolved.DspRate,
                    0, rollingRtf, 1, 0, TelemetryThreads(chunkResolved), 0, "");
            }
            catch { }
            return SapiConstants.S_OK;
        }
        catch (Exception ex)
        {
            if (IsCancellation(ex, speakCts))
            {
                abortedSpeak = true;
                return SapiConstants.S_OK;
            }
            Log("Speak.SynthesizeStream", ex);
            try { TelemetryWriter.Update(false, chunk.VoiceId, "", chunkResolved.TotalStep, chunkResolved.EngineSpeed, chunkResolved.DspRate, 0, double.NaN, 0, 0, TelemetryThreads(chunkResolved), 0, ex.Message); } catch { }
            return SapiConstants.E_FAIL;
        }
    }

    // --------------------------------------------------------- Chunk execution & skip

    private sealed record SpeakChunkExec(
        string Text,
        uint FragmentSourceOffset,
        TextOffsetMap Offsets,
        int RateAdj,
        string Lang,
        float Gain,
        double PitchFactor,
        string VoiceId,
        int KeepLeadMs = -1,
        int KeepTrailMs = -1,
        bool SkipInterChunkGap = false,
        bool AllowInlineCodeSwitch = false);

    private static bool IsCancellation(Exception ex, CancellationTokenSource cts)
    {
        if (!cts.IsCancellationRequested) return false;
        if (ex is OperationCanceledException) return true;
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.Flatten().InnerExceptions)
                if (inner is OperationCanceledException) return true;
        }
        for (var e = ex.InnerException; e != null; e = e.InnerException)
            if (e is OperationCanceledException) return true;
        return false;
    }

    private static int ApplySkip(List<object> execPlan, ref int i, int skipCount,
        ref int nextSynthIdx, List<int> synthIndices, string baseVoiceId, EngineSettings globalSettings,
        int siteRate, int targetRate, ref Task<ProcessedChunk>? currentSynth, ref int currentSynthRate,
        ref CancellationTokenSource? prefetchCts, EngineSettings resolved, CancellationToken speakToken)
    {
        int actuallySkipped = 0;
        int direction = Math.Sign(skipCount);
        int remaining = Math.Abs(skipCount);

        while (remaining > 0 && i + direction >= 0 && i + direction < execPlan.Count)
        {
            i += direction;
            if (execPlan[i] is SpeakChunkExec) { actuallySkipped++; remaining--; }
        }

        if (direction > 0 && remaining > 0)
        {
            try { prefetchCts?.Cancel(); } catch { }
            currentSynth = null;
            nextSynthIdx = synthIndices.Count;
            i = execPlan.Count;
            return actuallySkipped;
        }

        if (direction < 0) actuallySkipped = -actuallySkipped;
        if (actuallySkipped == 0)
        {
            i--;
            return 0;
        }

        try { prefetchCts?.Cancel(); } catch { }
        prefetchCts?.Dispose();
        prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(speakToken);

        int searchI = i;
        int currentSynthIdx = synthIndices.IndexOf(searchI);
        if (currentSynthIdx < 0)
        {
            currentSynthIdx = synthIndices.FindIndex(idx => idx > searchI);
            if (currentSynthIdx < 0) currentSynthIdx = synthIndices.Count;
        }
        nextSynthIdx = currentSynthIdx;

        if (currentSynthIdx < synthIndices.Count)
        {
            var nextExec = (SpeakChunkExec)execPlan[synthIndices[currentSynthIdx]];
            currentSynth = WindowsEngineManager.IsStreamingVoice(nextExec.VoiceId)
                ? null
                : StartSynthForChunk(nextExec, baseVoiceId, globalSettings, resolved, siteRate, targetRate, prefetchCts.Token);
            currentSynthRate = siteRate;
            nextSynthIdx = currentSynthIdx + 1;
            i = synthIndices[currentSynthIdx] - 1;
        }
        else
        {
            currentSynth = null;
            i = execPlan.Count;
        }
        return actuallySkipped;
    }

    private static (float synthSpeed, double stretchFactor) ComputeSpeed(
        int siteRate, int fragRate, string voiceId, EngineSettings s)
    {
        var desc = EngineCapabilities.For(WindowsEngineManager.ResolveVoiceEngine(voiceId));
        return desc.ComputeRate(s.EngineSpeed, s.DspRate, s.RateClampCeiling, siteRate + fragRate);
    }

    private static double ComputeTotalPitchSemitones(EngineSettings resolved, double fragmentPitchFactor)
    {
        double configured = Math.Clamp(resolved.PitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones);
        double fragSt = fragmentPitchFactor > 0 && Math.Abs(fragmentPitchFactor - 1.0) > 0.0001
            ? 12.0 * Math.Log2(fragmentPitchFactor)
            : 0.0;
        return Math.Clamp(configured + fragSt, PitchShift.MinSemitones, PitchShift.MaxSemitones);
    }

    private static Task<ProcessedChunk> StartSynthForChunk(
        SpeakChunkExec chunk,
        string baseVoiceId,
        EngineSettings globalSettings,
        EngineSettings baseResolved,
        int siteRate,
        int targetRate,
        CancellationToken token)
    {
        bool sameVoice = string.Equals(chunk.VoiceId, baseVoiceId, StringComparison.OrdinalIgnoreCase);
        var chunkResolved = sameVoice ? baseResolved : globalSettings.ResolveFor(chunk.VoiceId);
        var (synthSpeed, stretch) = ComputeSpeed(siteRate, chunk.RateAdj, chunk.VoiceId, chunkResolved);
        double totalPitchSemitones = ComputeTotalPitchSemitones(chunkResolved, chunk.PitchFactor);

        return Task.Run(() =>
        {
            var raw = WindowsEngineManager.SynthesizeDetailed(
                chunk.VoiceId, chunk.Text, chunk.Lang, synthSpeed,
                chunkResolved, chunk.AllowInlineCodeSwitch, token);
            int sourceRate = raw.SampleRate > 0 ? raw.SampleRate : targetRate;
            return ChunkPostProcessor.Process(
                raw.Pcm,
                sourceRate,
                targetRate,
                stretch,
                totalPitchSemitones,
                gain: 1.0f,
                chunk.KeepLeadMs,
                chunk.KeepTrailMs,
                raw.WordTimings);
        }, token);
    }

    private static short[] Restretch(
        short[] pcm, int fromRate, int toRate, int fragRate, string voiceId, EngineSettings s, int targetRate)
    {
        var (fromSynth, fromStretch) = ComputeSpeed(fromRate, fragRate, voiceId, s);
        var (toSynth, toStretch) = ComputeSpeed(toRate, fragRate, voiceId, s);
        double from = fromSynth * fromStretch, to = toSynth * toStretch;
        if (from <= 0 || to <= 0) return pcm;
        return TimeStretch.Stretch(pcm, Math.Clamp(to / from, 0.5, 2.0), targetRate);
    }

    private const float EmphasisGain = 1.41f;
    private const int EmphasisRateAdj = -1;

    private static double PitchFactorFor(int middleAdj) =>
        Math.Pow(2.0, Math.Clamp(middleAdj, -10, 10) * 0.6 / 12.0);

    private static uint TailPadMs(int configuredMs, ulong audioBytes, int bytesPerSecond)
    {
        if (configuredMs >= 0) return (uint)Math.Min(configuredMs, 2000);
        double audioMs = bytesPerSecond > 0 ? audioBytes * 1000.0 / bytesPerSecond : 0;
        return (uint)Math.Clamp(audioMs / 10.0, 150.0, 700.0);
    }

    private const int DrainFloorMs = 250;

    private static int TelemetryThreads(EngineSettings resolved) =>
        WindowsExecutionCoordinator.EffectiveIntraOpThreads >= 0
            ? WindowsExecutionCoordinator.EffectiveIntraOpThreads
            : Math.Max(0, resolved.OnnxThreads);

    private static readonly short[] SilenceBuffer = new short[ChunkBytes / sizeof(short)];
    private const uint MaxSilenceMs = 60_000;

    private static void ApplyVolume(short[] pcm, float scale) =>
        SpeechRate.ApplyGain(pcm, scale);

    private unsafe int WriteSilence(uint ms, int targetRate, int bytesPerSecond, IntPtr sitePtr,
        delegate* unmanaged[Stdcall]<IntPtr, uint> getActions,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, int> write,
        out ulong totalWritten)
    {
        totalWritten = 0;
        uint clampedMs = Math.Min(ms, MaxSilenceMs);
        long remainingSamples = (long)targetRate * clampedMs / 1000L;
        if (remainingSamples <= 0) return SapiConstants.S_OK;

        while (remainingSamples > 0)
        {
            if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
                return SapiConstants.S_OK;

            int sliceSamples = (int)Math.Min(SilenceBuffer.Length, remainingSamples);
            int hr = StreamPcm(SilenceBuffer, sliceSamples, bytesPerSecond, sitePtr, getActions, write, out ulong chunkWritten);
            totalWritten += chunkWritten;
            if (hr < 0) return hr;
            if (chunkWritten < (ulong)(sliceSamples * sizeof(short)))
                return SapiConstants.S_OK;
            remainingSamples -= sliceSamples;
        }
        return SapiConstants.S_OK;
    }

    // --------------------------------------------------------- Unified BoundaryPlanner emission

    private static unsafe void EmitChunkBoundaries(
        delegate* unmanaged[Stdcall]<IntPtr, SPEVENT*, uint, int> addEvents,
        IntPtr sitePtr,
        SpeakChunkExec chunk,
        int pcmSamples,
        ulong streamOffsetBytes,
        IReadOnlyList<WordTiming>? wordTimings)
    {
        if (chunk.Text.Length == 0 || pcmSamples <= 0) return;

        long streamStartFrame = (long)(streamOffsetBytes / BlockAlign);
        var planned = new List<BoundaryEvent>(32);
        BoundaryPlanner.PlanChunk(
            planned,
            chunk.Text,
            chunk.Offsets,
            (int)chunk.FragmentSourceOffset,
            pcmSamples,
            streamStartFrame,
            wordTimings);

        EmitPlannedBoundaries(addEvents, sitePtr, planned);
    }

    private static unsafe void EmitPlannedBoundaries(
        delegate* unmanaged[Stdcall]<IntPtr, SPEVENT*, uint, int> addEvents,
        IntPtr sitePtr,
        List<BoundaryEvent> planned)
    {
        if (planned.Count == 0) return;

        var wordEvents = new List<SPEVENT>(planned.Count);
        foreach (var ev in planned)
        {
            ulong byteOffset = ((ulong)ev.Frame * BlockAlign) & ~1UL;
            if (ev.Kind == BoundaryKind.Sentence)
            {
                var sev = new SPEVENT
                {
                    eEventId = SapiConstants.SPEI_SENTENCE_BOUNDARY,
                    elParamType = SapiConstants.SPET_LPARAM_IS_UNDEFINED,
                    ulStreamNum = 0,
                    ullAudioStreamOffset = byteOffset,
                    wParam = (IntPtr)ev.SourceLength,
                    lParam = (IntPtr)ev.SourceOffset,
                };
                int hr = addEvents(sitePtr, &sev, 1);
                if (hr < 0) Trace("Speak", $"AddEvents(sentence) hr=0x{hr:X8}");
            }
            else if (ev.Kind == BoundaryKind.Word)
            {
                wordEvents.Add(new SPEVENT
                {
                    eEventId = SapiConstants.SPEI_WORD_BOUNDARY,
                    elParamType = SapiConstants.SPET_LPARAM_IS_UNDEFINED,
                    ulStreamNum = 0,
                    ullAudioStreamOffset = byteOffset,
                    wParam = (IntPtr)ev.SourceLength,
                    lParam = (IntPtr)ev.SourceOffset,
                });
            }
        }

        if (wordEvents.Count == 0) return;
        var arr = wordEvents.ToArray();
        fixed (SPEVENT* p = arr)
        {
            int hr = addEvents(sitePtr, p, (uint)arr.Length);
            Trace("Speak", $"AddEvents(word x{arr.Length}) hr=0x{hr:X8} firstOffset={arr[0].ullAudioStreamOffset} pos={(int)arr[0].lParam} len={(int)arr[0].wParam} offsets={string.Join(',', arr.Select(e => e.ullAudioStreamOffset))}");
        }
    }

    private static unsafe void EmitBookmark(
        delegate* unmanaged[Stdcall]<IntPtr, SPEVENT*, uint, int> addEvents,
        IntPtr sitePtr, SpeakBookmarkItem bookmark, ulong streamOffsetBytes)
    {
        IntPtr nameUtf16 = Marshal.StringToCoTaskMemUni(bookmark.Name);
        int wInt = int.TryParse(bookmark.Name, out int parsed) ? parsed : 0;
        var ev = new SPEVENT
        {
            eEventId = SapiConstants.SPEI_TTS_BOOKMARK,
            elParamType = SapiConstants.SPET_LPARAM_IS_STRING,
            ulStreamNum = 0,
            ullAudioStreamOffset = streamOffsetBytes,
            wParam = (IntPtr)wInt,
            lParam = nameUtf16,
        };
        try
        {
            int hr = addEvents(sitePtr, &ev, 1);
            if (hr < 0) Trace("Speak", $"AddEvents(bookmark) hr=0x{hr:X8}");
        }
        finally
        {
            Marshal.FreeCoTaskMem(nameUtf16);
        }
    }

    private static unsafe void EmitEndOfStream(
        delegate* unmanaged[Stdcall]<IntPtr, SPEVENT*, uint, int> addEvents,
        IntPtr sitePtr, ulong streamOffsetBytes)
    {
        var ev = new SPEVENT
        {
            eEventId = SapiConstants.SPEI_END_INPUT_STREAM,
            elParamType = SapiConstants.SPET_LPARAM_IS_UNDEFINED,
            ulStreamNum = 0,
            ullAudioStreamOffset = streamOffsetBytes,
            wParam = IntPtr.Zero,
            lParam = IntPtr.Zero,
        };
        int hr = addEvents(sitePtr, &ev, 1);
        if (hr < 0) Trace("Speak", $"AddEvents(end-of-stream) hr=0x{hr:X8}");
    }

    private long _firstWriteTickMs;
    private long _bytesWrittenThisSpeak;
    private const int LookaheadMs = 100;

    internal static volatile bool UnpacedActive;

    private unsafe int StreamPcm(short[] pcm, int bytesPerSecond, IntPtr sitePtr,
        delegate* unmanaged[Stdcall]<IntPtr, uint> getActions,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, int> write,
        out ulong bytesWritten) =>
        StreamPcm(pcm, pcm.Length, bytesPerSecond, sitePtr, getActions, write, out bytesWritten);

    private unsafe int StreamPcm(short[] pcm, int sampleCount, int bytesPerSecond, IntPtr sitePtr,
        delegate* unmanaged[Stdcall]<IntPtr, uint> getActions,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, int> write,
        out ulong bytesWritten)
    {
        int totalBytes = Math.Min(sampleCount, pcm.Length) * sizeof(short);
        int lookaheadBytes = Math.Max(ChunkBytes, (bytesPerSecond * LookaheadMs) / 1000);
        int offset = 0;
        try
        {
            while (offset < totalBytes)
            {
                if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0)
                {
                    Trace("Speak", "abort during Write");
                    break;
                }
                uint toWrite = (uint)Math.Min(ChunkBytes, totalBytes - offset);
                uint written;
                int hr;
                // Pin pcm only across the synchronous COM Write call so GC can compact
                // the managed heap freely during the 50 ms pacing sleep slices.
                fixed (short* pSamples = pcm)
                {
                    hr = write(sitePtr, (IntPtr)((byte*)pSamples + offset), toWrite, &written);
                }
                if (hr < 0) { Trace("Speak", $"Write hr=0x{hr:X8}"); return hr; }
                long nowMs = Environment.TickCount64;
                if (_firstWriteTickMs == 0) _firstWriteTickMs = nowMs;
                offset += (int)toWrite;
                _bytesWrittenThisSpeak += toWrite;

                if (!UnpacedActive && bytesPerSecond > 0)
                {
                    long elapsedMs = nowMs - _firstWriteTickMs;
                    long expectedBytes = (long)bytesPerSecond * elapsedMs / 1000L;
                    long aheadBytes = _bytesWrittenThisSpeak - expectedBytes;
                    if (aheadBytes < 0)
                    {
                        _firstWriteTickMs = nowMs - (_bytesWrittenThisSpeak * 1000L / bytesPerSecond);
                    }
                    else if (aheadBytes > lookaheadBytes)
                    {
                        int sleepMs = (int)((aheadBytes - lookaheadBytes) * 1000L / bytesPerSecond);
                        if (sleepMs > 0)
                        {
                            int slept = 0;
                            while (slept < sleepMs)
                            {
                                if ((getActions(sitePtr) & SapiConstants.SPVES_ABORT) != 0) return SapiConstants.S_OK;
                                int slice = Math.Min(50, sleepMs - slept);
                                System.Threading.Thread.Sleep(slice);
                                slept += slice;
                            }
                        }
                    }
                }
            }
            return SapiConstants.S_OK;
        }
        finally
        {
            bytesWritten = (ulong)offset;
            Trace("Speak", $"wrote {offset} of {totalBytes} bytes");
        }
    }

    // --------------------------------------------------------- Speak planning (multi-engine + BlueTTS inline HE/EN)

    private abstract record SpeakItem;
    private sealed record SpeakTextItem(
        string Text, uint SourceCharOffset, int RateAdj, string Lang, TextOffsetMap Offsets,
        float Gain, double PitchFactor, string VoiceId, bool AllowInlineCodeSwitch = false) : SpeakItem;
    private sealed record SpeakSilenceItem(uint Milliseconds) : SpeakItem;
    private sealed record SpeakBookmarkItem(string Name, uint SourceCharOffset) : SpeakItem;

    private static string ResolveWindowsLanguageVoice(
        IReadOnlyDictionary<string, string>? languageVoices,
        string language,
        string script,
        string fallbackVoice)
    {
        string? mapped = ScriptDetector.LookupLanguageVoice(languageVoices, language, script);
        if (string.IsNullOrWhiteSpace(mapped)) return fallbackVoice;
        if (!VoiceId.TryParse(mapped, out var parsed)) return fallbackVoice;

        string candidate = parsed.ToString();
        return WindowsEngineManager.IsVoiceInstalled(candidate) ? candidate : fallbackVoice;
    }

    private static string NormalizeLanguageForEngine(VoiceEngine engine, string? lang, string voiceId) => engine switch
    {
        VoiceEngine.Supertonic => SupertonicLanguages.Normalize(lang),
        // Kokoro voices are single-language (en-us / en-gb / zh / ja by voice-id prefix),
        // matching Linux HostConfig.KokoroLanguageForVoice so global Language never routes
        // CJK voices to English or English voices to espeak-only languages.
        VoiceEngine.Kokoro => KokoroVocab.LanguageFromVoiceId(VoiceId.Parse(voiceId).Bare),
        VoiceEngine.BlueTts => BlueTtsAssets.NormalizeModelLanguage(lang),
        VoiceEngine.Phonon => "en",
        // Piper voices are single-language (Phonikud Hebrew on Windows): derive from voice id
        // so number/punctuation expansion matches the voice rather than global Language ("en").
        VoiceEngine.Piper => VoiceSampleText.NormalizePrimary(VoiceId.Parse(voiceId).Bare) ?? "he",
        _ => SupertonicLanguages.Normalize(lang),
    };

    private static string? LanguageFromLcidForEngine(ushort langId, VoiceEngine engine)
    {
        if (langId == 0) return null;
        int primary = langId & 0x3FF;
        // Handle languages outside Supertonic's 31-language table (Hebrew 0x0D, Chinese 0x04, Yiddish 0x3D).
        if (primary == 0x0D) return "he";
        if (primary == 0x04) return "zh";
        if (primary == 0x3D) return "yi";
        if (langId == 0x0809 && engine == VoiceEngine.Kokoro) return "en-gb";
        return SupertonicLanguages.FromLcid(langId);
    }

    private static List<SpeakItem> BuildSpeakPlan(
        IntPtr pTextFragList,
        EngineSettings globalSettings,
        string baseVoiceId,
        string defaultLang,
        bool speakPunctuation)
    {
        var items = new List<SpeakItem>();
        if (pTextFragList == IntPtr.Zero) return items;

        var (pron, pronCompiled) = PronunciationsCache.Resolve();
        var baseEngine = WindowsEngineManager.ResolveVoiceEngine(baseVoiceId);

        IntPtr cur = pTextFragList;
        int safety = 0;
        while (cur != IntPtr.Zero && safety++ < 10000)
        {
            var frag = Marshal.PtrToStructure<SPVTEXTFRAG>(cur);
            string text = (frag.pTextStart != IntPtr.Zero && frag.ulTextLen > 0)
                ? Marshal.PtrToStringUni(frag.pTextStart, (int)frag.ulTextLen) ?? ""
                : "";

            switch (frag.State.eAction)
            {
                case SPVACTIONS.SPVA_Speak:
                case SPVACTIONS.SPVA_SpellOut:
                case SPVACTIONS.SPVA_Pronounce:
                    if (!string.IsNullOrEmpty(text))
                    {
                        bool spelled = frag.State.eAction == SPVACTIONS.SPVA_SpellOut;
                        uint vol = frag.State.Volume is 0 or > 100 ? 100u : frag.State.Volume;
                        bool emphasis = frag.State.EmphAdj != 0;
                        float gain = vol / 100f * (emphasis ? EmphasisGain : 1f);
                        int rateAdj = frag.State.RateAdj + (emphasis ? EmphasisRateAdj : 0);
                        double pitch = PitchFactorFor(frag.State.PitchAdj.MiddleAdj);

                        if (!spelled && frag.State.LangID == 0 && globalSettings.AutoDetectLanguage)
                        {
                            var runs = ScriptDetector.Split(text);
                            // Coalesce adjacent Hebr + Latn runs mapped to the same BlueTTS voice
                            // into one plain-text run with AllowInlineCodeSwitch = true (Trap 8).
                            int rIdx = 0;
                            while (rIdx < runs.Count)
                            {
                                var sr = runs[rIdx];
                                int spanStart = sr.Start;
                                int spanEnd = sr.Start + sr.Length;
                                string slice = text.Substring(spanStart, sr.Length);
                                string detectedLang = ScriptDetector.ResolveLanguage(
                                    sr.Script, defaultLang, globalSettings.ScriptLanguages, slice);
                                string runVoice = ResolveWindowsLanguageVoice(
                                    globalSettings.LanguageVoices, detectedLang, sr.Script, baseVoiceId);
                                var runEngine = WindowsEngineManager.ResolveVoiceEngine(runVoice);
                                bool inlineSwitch = false;

                                if ((EngineCapabilities.ForOrNull(runEngine)?.SupportsInlineCodeSwitch ?? false)
                                    && (sr.Script == "Hebr" || sr.Script == "Latn"))
                                {
                                    bool sawHebr = sr.Script == "Hebr";
                                    bool sawLatn = sr.Script == "Latn";
                                    int nextIdx = rIdx + 1;
                                    while (nextIdx < runs.Count)
                                    {
                                        var nextSr = runs[nextIdx];
                                        if (nextSr.Script != "Hebr" && nextSr.Script != "Latn") break;
                                        string nextSlice = text.Substring(nextSr.Start, nextSr.Length);
                                        string nextLang = ScriptDetector.ResolveLanguage(
                                            nextSr.Script, defaultLang, globalSettings.ScriptLanguages, nextSlice);
                                        string nextVoice = ResolveWindowsLanguageVoice(
                                            globalSettings.LanguageVoices, nextLang, nextSr.Script, baseVoiceId);
                                        if (!string.Equals(nextVoice, runVoice, StringComparison.OrdinalIgnoreCase))
                                            break;
                                        spanEnd = nextSr.Start + nextSr.Length;
                                        if (nextSr.Script == "Hebr") sawHebr = true;
                                        if (nextSr.Script == "Latn") sawLatn = true;
                                        nextIdx++;
                                    }
                                    if (sawHebr && sawLatn)
                                    {
                                        inlineSwitch = true;
                                        detectedLang = "he";
                                        slice = text.Substring(spanStart, spanEnd - spanStart);
                                        rIdx = nextIdx - 1;
                                    }
                                }

                                string runLang = NormalizeLanguageForEngine(runEngine, detectedLang, runVoice);
                                string runSpoken = SynthTextPipeline.Prepare(
                                    slice, pron, pronCompiled, out var runOffsets, runLang,
                                    speakPunctuation ? null : (globalSettings.TextCleanup ?? new TextCleanupOptions()));
                                if (!string.IsNullOrEmpty(runSpoken))
                                {
                                    if (speakPunctuation)
                                    {
                                        runSpoken = SapiTextModes.SpeakPunctuation(runSpoken, runLang, out var puncMap);
                                        runOffsets = TextOffsetMap.Chain(puncMap, runOffsets);
                                    }

                                    Trace("BuildSpeakPlan", $"script={sr.Script} detected={detectedLang} voice={runVoice} lang={runLang} inlineSwitch={inlineSwitch} spoken=\"{Truncate(runSpoken, 200)}\"");
                                    items.Add(new SpeakTextItem(
                                        runSpoken, frag.ulTextSrcOffset + (uint)spanStart,
                                        rateAdj, runLang, runOffsets, gain, pitch, runVoice, inlineSwitch));
                                }
                                rIdx++;
                            }
                        }
                        else
                        {
                            string? lcidLang = LanguageFromLcidForEngine(frag.State.LangID, baseEngine);
                            string fragLang = lcidLang is not null
                                ? NormalizeLanguageForEngine(baseEngine, lcidLang, baseVoiceId)
                                : defaultLang;
                            Trace("BuildSpeakPlan", $"frag LangID=0x{frag.State.LangID:X4} → lang={fragLang}");

                            bool allowInline = (EngineCapabilities.ForOrNull(baseEngine)?.SupportsInlineCodeSwitch ?? false)
                                               && string.Equals(fragLang, "he", StringComparison.OrdinalIgnoreCase);

                            string spoken = SynthTextPipeline.Prepare(
                                text,
                                spelled ? null : pron,
                                spelled ? null : pronCompiled,
                                out var offsets,
                                fragLang,
                                (spelled || speakPunctuation) ? null : (globalSettings.TextCleanup ?? new TextCleanupOptions()));
                            if (!string.IsNullOrEmpty(spoken))
                            {
                                if (spelled)
                                {
                                    spoken = SapiTextModes.SpellOut(spoken, fragLang, out var spellMap);
                                    offsets = TextOffsetMap.Chain(spellMap, offsets);
                                }
                                else if (speakPunctuation)
                                {
                                    spoken = SapiTextModes.SpeakPunctuation(spoken, fragLang, out var puncMap);
                                    offsets = TextOffsetMap.Chain(puncMap, offsets);
                                }

                                Trace("BuildSpeakPlan", $"frag action={frag.State.eAction} volume={vol} pitch={frag.State.PitchAdj.MiddleAdj} emph={frag.State.EmphAdj} spoken=\"{Truncate(spoken, 200)}\"");
                                items.Add(new SpeakTextItem(
                                    spoken, frag.ulTextSrcOffset, rateAdj, fragLang, offsets, gain, pitch, baseVoiceId, allowInline));
                            }
                        }
                    }
                    break;
                case SPVACTIONS.SPVA_Silence:
                    if (frag.State.SilenceMSecs > 0)
                        items.Add(new SpeakSilenceItem(frag.State.SilenceMSecs));
                    break;
                case SPVACTIONS.SPVA_Bookmark:
                    if (!string.IsNullOrEmpty(text))
                        items.Add(new SpeakBookmarkItem(text, frag.ulTextSrcOffset));
                    break;
            }
            cur = frag.pNext;
        }
        return items;
    }

    private static void DeferAsyncDispose(Task inFlight, IAsyncDisposable disposable)
    {
        _ = inFlight.ContinueWith(async _ =>
        {
            try { await disposable.DisposeAsync().ConfigureAwait(false); } catch { }
        }, TaskScheduler.Default).Unwrap();
    }

    private static string Truncate(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return s;
        // Collapse line breaks to spaces so spoken="..." never spans lines in engine.log
        // and cannot bypass timestamp-anchored redaction in DiagBundle.
        string singleLine = s.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= max ? singleLine : singleLine.Substring(0, max) + "…";
    }

    private const int MaxTraceQueueLines = 4096;
    private static readonly ConcurrentQueue<string> _traceQueue = new();
    private static readonly AutoResetEvent _traceSignal = new(false);
    private static readonly object _flushGate = new();
    private static int _traceQueueCount;
    private static int _traceWriterStarted;
    private static int _traceWriterWriting;
    private static string? _logPath;

    private static string ResolveLogPath()
    {
        string? cached = Volatile.Read(ref _logPath);
        if (cached is not null) return cached;
        string dir = Settings.DataPaths.LogsDir;
        try { Directory.CreateDirectory(dir); } catch { }
        string resolved = Path.Combine(dir, "engine.log");
        Volatile.Write(ref _logPath, resolved);
        return resolved;
    }

    private static void Trace(string where, string msg)
    {
        try
        {
            EnqueueTraceLine($"[{DateTime.Now:HH:mm:ss.fff}] {where}: {msg}\n");
        }
        catch { }
    }

    private static void Log(string where, Exception ex)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append($"[{DateTime.Now:HH:mm:ss.fff}] {where} EXCEPTION: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n");
            int depth = 0;
            for (var inner = ex.InnerException; inner is not null && depth < 8; inner = inner.InnerException, depth++)
                sb.Append($"  ---> Inner [{depth}] {inner.GetType().FullName}: {inner.Message}\n{inner.StackTrace}\n");
            sb.Append('\n');
            EnqueueTraceLine(sb.ToString());
        }
        catch { }
    }

    private static void EnqueueTraceLine(string formattedLine)
    {
        _traceQueue.Enqueue(formattedLine);
        if (Interlocked.Increment(ref _traceQueueCount) > MaxTraceQueueLines)
        {
            if (_traceQueue.TryDequeue(out _))
                Interlocked.Decrement(ref _traceQueueCount);
        }
        EnsureTraceWriterStarted();
        _traceSignal.Set();
    }

    private static void EnsureTraceWriterStarted()
    {
        if (Volatile.Read(ref _traceWriterStarted) != 0) return;
        if (Interlocked.CompareExchange(ref _traceWriterStarted, 1, 0) != 0) return;

        var thread = new Thread(TraceWriterLoop)
        {
            IsBackground = true,
            Name = "VibeSuperTonic.SapiEngine.TraceWriter",
        };
        thread.Start();
    }

    private static void TraceWriterLoop()
    {
        while (true)
        {
            if (!_traceQueue.IsEmpty)
            {
                Volatile.Write(ref _traceWriterWriting, 1);
                try
                {
                    DrainTraceBatch();
                }
                finally
                {
                    Volatile.Write(ref _traceWriterWriting, 0);
                    lock (_flushGate) { Monitor.PulseAll(_flushGate); }
                }
            }
            _traceSignal.WaitOne(250);
        }
    }

    private static void DrainTraceBatch()
    {
        try
        {
            string path = ResolveLogPath();
            LogRotation.RollIfNeeded(path);
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            using var writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = false };
            while (_traceQueue.TryDequeue(out string? line))
            {
                Interlocked.Decrement(ref _traceQueueCount);
                writer.Write(line);
            }
            writer.Flush();
        }
        catch
        {
            // Never stall or retain unbounded lines if log path is unwritable.
            while (_traceQueue.TryDequeue(out _))
                Interlocked.Decrement(ref _traceQueueCount);
        }
    }

    internal static void FlushTraceForTest() => FlushTrace(2000);

    private static void FlushTrace(int timeoutMs)
    {
        if (_traceQueue.IsEmpty && Volatile.Read(ref _traceWriterWriting) == 0)
            return;

        EnsureTraceWriterStarted();
        long deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
        lock (_flushGate)
        {
            while (!_traceQueue.IsEmpty || Volatile.Read(ref _traceWriterWriting) != 0)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                _traceSignal.Set();
                Monitor.Wait(_flushGate, (int)Math.Min(remaining, 50));
            }
        }
    }
}
