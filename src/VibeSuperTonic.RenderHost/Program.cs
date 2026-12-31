using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Export; // ExportFormat + MfAudioEncoder (linked sources)
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.RenderHost;

internal sealed record PersistentRenderRequest
{
    [JsonPropertyName("cmd")]
    public string Cmd { get; init; } = "";

    [JsonPropertyName("voice")]
    public string? Voice { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("textPath")]
    public string? TextPath { get; init; }

    [JsonPropertyName("outPath")]
    public string? OutPath { get; init; }

    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("bitrate")]
    public int? Bitrate { get; init; }

    [JsonPropertyName("controlPath")]
    public string? ControlPath { get; init; }

    [JsonPropertyName("telemetryDir")]
    public string? TelemetryDir { get; init; }

    [JsonPropertyName("runs")]
    public int? Runs { get; init; }

    [JsonPropertyName("warmups")]
    public int? Warmups { get; init; }

    [JsonPropertyName("unpaced")]
    public bool? Unpaced { get; init; }

    [JsonPropertyName("noProfile")]
    public bool? NoProfile { get; init; }

    [JsonPropertyName("overrideSettings")]
    public JsonElement? OverrideSettings { get; init; }
}

internal sealed record PersistentRenderResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("cmd")]
    public string Cmd { get; init; } = "";

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("lines")]
    public IReadOnlyList<string> Lines { get; init; } = Array.Empty<string>();
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PersistentRenderRequest))]
[JsonSerializable(typeof(PersistentRenderResponse))]
internal partial class PersistentRenderJsonContext : JsonSerializerContext { }

/// <summary>
/// Out-of-process SAPI host for everything the Control Panel needs the neural
/// engine to do: render text to a file (Export), speak to the default audio
/// device (Tune's "Test voice"), and time a synthesis run (Benchmark).
///
/// Why this exists: the Control Panel (VibeSuperTonic.exe) is a self-contained
/// single-file app, and running either the neural COM engine (ONNX Runtime) or
/// the MF encoder in-process there fails — ONNX access-violates (0xc0000005 in
/// InferenceSession.RunImpl), MF returns MF_E_INVALIDMEDIATYPE (0xC00D36B4).
/// Ordinary SAPI hosts work fine, so this framework-dependent helper mirrors
/// that shape and does the whole job.
///
/// Speaks ASYNC so it can report progress ("PROGRESS &lt;pct&gt;" on stdout) and
/// honor pause/resume/stop — the parent writes "pause"/"resume"/"stop" into the
/// --control file, which we poll and apply via ISpVoice, so the user can give
/// the machine a breather. Cancellation is the parent killing this process.
///
/// Args: --mode &lt;render|speak|bench&gt; --voice &lt;id&gt; --text &lt;utf8 file&gt;
///       --persistent (NDJSON stdin/stdout loop reusing one STA COM host)
///       bench:  [--telemetry &lt;sessions dir&gt;] [--runs N] [--warmups N] [--unpaced] [--no-profile]
///       render: --out &lt;path&gt; --format &lt;wav|mp3|aac&gt; [--bitrate &lt;bps&gt;]
///       any:    [--control &lt;file&gt;]
/// --mode defaults to "render" so pre-0.3 callers keep working unchanged.
/// Exit: 0 ok, 2 bad args, 1 failure (reason on stderr).
/// </summary>
internal static class Program
{
    private const string SettingsOverrideEnvVar = "VST_SETTINGS_OVERRIDE";
    private const int SPFM_CREATE_ALWAYS = 3;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const uint SVSFlagsAsync = 1;
    private const uint SVSFPurgeBeforeSpeak = 2;
    private const uint SpeechRunStateDone = 1; // SRSEDone

    private static readonly Guid CLSID_SpVoice = new("96749377-3391-11D2-9EE3-00C04F797396");
    private static readonly Guid CLSID_SpFileStream = new("947812B3-2AE1-4644-BA86-9E90DED7EC91");
    private static readonly Guid CLSID_SpObjectTokenCategory = new("A9101871-F9C0-41DB-A531-30D009ACE09B");
    private static readonly Guid SPDFID_WaveFormatEx = new("C31ADBAE-527F-4FF5-A230-F62BB61FF70C");
    private const string SPCAT_VOICES = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Speech\Voices";

    [STAThread]
    private static int Main(string[] args)
    {
        // Match the encoding the parent decodes with. Left at the console code
        // page, every non-ASCII character in our own progress lines is silently
        // dropped on the way through the pipe.
        try { Console.InputEncoding = new UTF8Encoding(false); } catch { /* no console attached */ }
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* no console attached */ }

        if (HasFlag(args, "--persistent"))
            return RunPersistent();

        string mode = (GetArg(args, "--mode") ?? "render").ToLowerInvariant();
        try
        {
            return mode switch
            {
                "render" => RunRender(args),
                "speak" => RunSpeak(args),
                "bench" => RunBench(args),
                _ => Usage($"unknown --mode '{mode}'"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(FormatException(ex));
            return 1;
        }
    }

    // ------------------------------------------------------------------ modes

    private static int RunPersistent()
    {
        TextWriter realStdout = Console.Out;
        string overridePath = Path.Combine(
            Path.GetTempPath(),
            $"vst_renderhost_override_{Environment.ProcessId}_{Guid.NewGuid():N}.json");
        long lastOverrideTicks = 0;

        using var session = new PersistentVoiceHost();
        try
        {
            string? line;
            while ((line = Console.In.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                PersistentRenderRequest? req;
                try
                {
                    req = JsonSerializer.Deserialize(line, PersistentRenderJsonContext.Default.PersistentRenderRequest);
                }
                catch (Exception ex)
                {
                    WritePersistentResponse(realStdout, new PersistentRenderResponse
                    {
                        Ok = false,
                        Cmd = "",
                        Error = $"Invalid JSON request: {ex.Message}",
                    });
                    continue;
                }

                if (req is null)
                {
                    WritePersistentResponse(realStdout, new PersistentRenderResponse
                    {
                        Ok = false,
                        Cmd = "",
                        Error = "Null JSON request.",
                    });
                    continue;
                }

                string cmd = (req.Cmd ?? "").Trim().ToLowerInvariant();
                if (cmd == "quit")
                {
                    WritePersistentResponse(realStdout, new PersistentRenderResponse
                    {
                        Ok = true,
                        Cmd = "quit",
                    });
                    break;
                }

                var capture = new StringWriter(CultureInfo.InvariantCulture);
                Console.SetOut(capture);
                try
                {
                    ApplyPersistentOverride(req, overridePath, ref lastOverrideTicks);
                    int code = ExecutePersistentCommand(cmd, req, session, out string? failureReason);
                    var lines = SplitCapturedLines(capture.ToString());
                    WritePersistentResponse(realStdout, new PersistentRenderResponse
                    {
                        Ok = code == 0,
                        Cmd = cmd,
                        Error = code == 0 ? null : (failureReason ?? $"Command '{cmd}' failed with exit code {code}."),
                        Lines = lines,
                    });
                }
                catch (Exception ex)
                {
                    // Reset cached voice on unexpected COM/engine error so the next
                    // candidate starts with a clean ISpVoice RCW.
                    session.ResetVoice();
                    var lines = SplitCapturedLines(capture.ToString());
                    WritePersistentResponse(realStdout, new PersistentRenderResponse
                    {
                        Ok = false,
                        Cmd = cmd,
                        Error = FormatException(ex),
                        Lines = lines,
                    });
                }
                finally
                {
                    Console.SetOut(realStdout);
                }
            }
            return 0;
        }
        finally
        {
            Console.SetOut(realStdout);
            Environment.SetEnvironmentVariable(SettingsOverrideEnvVar, null);
            Environment.SetEnvironmentVariable(BenchSwitches.UnpacedVariable, null);
            Environment.SetEnvironmentVariable(BenchSwitches.NoProfileVariable, null);
            try { File.Delete(overridePath); } catch { }
        }
    }

    private static void ApplyPersistentOverride(
        PersistentRenderRequest req,
        string overridePath,
        ref long lastOverrideTicks)
    {
        if (req.OverrideSettings is { ValueKind: JsonValueKind.Object } ov)
        {
            File.WriteAllText(overridePath, ov.GetRawText(), new UTF8Encoding(false));
            long nowTicks = DateTime.UtcNow.Ticks;
            if (nowTicks <= lastOverrideTicks)
                nowTicks = lastOverrideTicks + TimeSpan.TicksPerMillisecond;
            lastOverrideTicks = nowTicks;
            try { File.SetLastWriteTimeUtc(overridePath, new DateTime(nowTicks, DateTimeKind.Utc)); } catch { }
            Environment.SetEnvironmentVariable(SettingsOverrideEnvVar, overridePath);
        }
        else
        {
            Environment.SetEnvironmentVariable(SettingsOverrideEnvVar, null);
        }

        string cmd = (req.Cmd ?? "").Trim().ToLowerInvariant();
        bool unpaced = req.Unpaced == true || cmd == "render";
        Environment.SetEnvironmentVariable(
            BenchSwitches.UnpacedVariable,
            unpaced ? BenchSwitches.TokenFor(Environment.ProcessId) : null);

        Environment.SetEnvironmentVariable(
            BenchSwitches.NoProfileVariable,
            req.NoProfile == true ? BenchSwitches.TokenFor(Environment.ProcessId) : null);
    }

    private static int ExecutePersistentCommand(
        string cmd,
        PersistentRenderRequest req,
        PersistentVoiceHost session,
        out string? failureReason)
    {
        failureReason = null;
        string? voiceId = req.Voice;
        string? text = req.Text;
        if (text is null && !string.IsNullOrWhiteSpace(req.TextPath))
            text = File.ReadAllText(req.TextPath);

        switch (cmd)
        {
            case "bench":
                if (string.IsNullOrWhiteSpace(voiceId) || text is null)
                {
                    failureReason = "bench needs voice and text";
                    return 2;
                }
                int runs = Math.Clamp(req.Runs ?? 1, 1, 15);
                int warmups = Math.Clamp(req.Warmups ?? 0, 0, 5);
                return RunBenchCore(
                    voiceId!, text, req.TelemetryDir, runs, warmups,
                    req.ControlPath, req.Unpaced == true, req.NoProfile == true,
                    session, out failureReason);

            case "render":
                string format = (req.Format ?? "wav").ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(voiceId) || string.IsNullOrWhiteSpace(req.OutPath) || text is null)
                {
                    failureReason = "render needs voice, outPath, and text";
                    return 2;
                }
                if (format is not ("wav" or "mp3" or "aac"))
                {
                    failureReason = $"unknown format '{format}' (expected wav, mp3, or aac)";
                    return 2;
                }
                return RunRenderCore(
                    voiceId!, text, req.OutPath!, format,
                    req.Bitrate ?? 192_000, req.ControlPath, session, out failureReason);

            case "speak":
                if (string.IsNullOrWhiteSpace(voiceId) || text is null)
                {
                    failureReason = "speak needs voice and text";
                    return 2;
                }
                return RunSpeakCore(voiceId!, text, req.ControlPath, session, out failureReason);

            default:
                failureReason = $"unknown cmd '{cmd}'";
                return 2;
        }
    }

    private static void WritePersistentResponse(TextWriter stdout, PersistentRenderResponse resp)
    {
        stdout.WriteLine(JsonSerializer.Serialize(resp, PersistentRenderJsonContext.Default.PersistentRenderResponse));
        stdout.Flush();
    }

    private static string[] SplitCapturedLines(string captured)
    {
        if (string.IsNullOrEmpty(captured)) return Array.Empty<string>();
        var list = new List<string>();
        using var sr = new StringReader(captured);
        string? ln;
        while ((ln = sr.ReadLine()) is not null)
        {
            if (ln.Length > 0) list.Add(ln);
        }
        return list.ToArray();
    }

    private static int RunRender(string[] args)
    {
        string? voiceId = GetArg(args, "--voice");
        string? outPath = GetArg(args, "--out");
        string? textPath = GetArg(args, "--text");
        string format = (GetArg(args, "--format") ?? "wav").ToLowerInvariant();
        string? controlPath = GetArg(args, "--control");
        int bitrate = int.TryParse(GetArg(args, "--bitrate"), out int b) ? b : 192_000;

        if (string.IsNullOrWhiteSpace(voiceId) || string.IsNullOrWhiteSpace(outPath) || string.IsNullOrWhiteSpace(textPath))
            return Usage("render needs --voice, --out and --text");
        if (format is not ("wav" or "mp3" or "aac"))
            return Usage($"unknown --format '{format}' (expected wav, mp3, or aac)");
        if (!TryReadText(textPath!, out string text, out int code)) return code;

        // Offline file export has no hardware speaker draining at real-time speed, so
        // real-time write pacing would force every export to take 1.0x real time
        // instead of rendering at hardware speed.
        Environment.SetEnvironmentVariable(
            BenchSwitches.UnpacedVariable, BenchSwitches.TokenFor(Environment.ProcessId));

        int rc = RunRenderCore(voiceId!, text, outPath!, format, bitrate, controlPath, host: null, out string? err);
        if (rc != 0 && err is not null) Console.Error.WriteLine(err);
        return rc;
    }

    private static int RunRenderCore(
        string voiceId,
        string text,
        string outPath,
        string format,
        int bitrate,
        string? controlPath,
        PersistentVoiceHost? host,
        out string? failureReason)
    {
        failureReason = null;
        // For wav we render straight to the final path; otherwise to a temp WAV
        // that we then encode to the requested format.
        bool encode = format is "mp3" or "aac";
        string wavPath = encode
            ? Path.Combine(Path.GetTempPath(), $"vst_renderhost_{Guid.NewGuid():N}.wav")
            : outPath;

        try
        {
            var timing = Synthesize(voiceId, text, wavPath, controlPath, host: host);
            if (timing.Stopped)
            {
                if (!encode) { try { File.Delete(outPath); } catch { } }
                failureReason = "RenderHost: render stopped by control signal.";
                return 1;
            }

            if (encode)
            {
                Console.Out.WriteLine($"RenderHost: encoding {format.ToUpperInvariant()} @ {bitrate / 1000} kbps…");
                var fmt = format == "aac" ? ExportFormat.Aac : ExportFormat.Mp3;
                var log = new Progress<string>(Console.Out.WriteLine);
                MfAudioEncoder.TranscodeWavToOutput(wavPath, outPath, fmt, bitrate, log, CancellationToken.None);
            }

            Console.Out.WriteLine("PROGRESS 100");
            Console.Out.WriteLine("RenderHost: done.");
            return 0;
        }
        finally
        {
            if (encode) { try { File.Delete(wavPath); } catch { } }
        }
    }

    private static int RunSpeak(string[] args)
    {
        string? voiceId = GetArg(args, "--voice");
        string? textPath = GetArg(args, "--text");
        if (string.IsNullOrWhiteSpace(voiceId) || string.IsNullOrWhiteSpace(textPath))
            return Usage("speak needs --voice and --text");
        if (!TryReadText(textPath!, out string text, out int code)) return code;

        int rc = RunSpeakCore(voiceId!, text, GetArg(args, "--control"), host: null, out string? err);
        if (rc != 0 && err is not null) Console.Error.WriteLine(err);
        return rc;
    }

    private static int RunSpeakCore(
        string voiceId,
        string text,
        string? controlPath,
        PersistentVoiceHost? host,
        out string? failureReason)
    {
        failureReason = null;
        var t = Synthesize(voiceId, text, wavPath: null, controlPath, host: host);
        if (t.Stopped)
        {
            failureReason = "RenderHost: speak stopped by control signal.";
            return 1;
        }
        Console.Out.WriteLine($"RenderHost: spoke in {t.SpeakSeconds:F2}s (startup {t.StartupSeconds:F2}s).");
        return 0;
    }

    private static int RunBench(string[] args)
    {
        string? voiceId = GetArg(args, "--voice");
        string? textPath = GetArg(args, "--text");
        if (string.IsNullOrWhiteSpace(voiceId) || string.IsNullOrWhiteSpace(textPath))
            return Usage("bench needs --voice and --text");
        if (!TryReadText(textPath!, out string text, out int code)) return code;

        int runs = int.TryParse(GetArg(args, "--runs"), out int r) ? Math.Clamp(r, 1, 15) : 1;
        int warmups = int.TryParse(GetArg(args, "--warmups"), out int w) ? Math.Clamp(w, 0, 5) : 0;
        bool unpaced = HasFlag(args, "--unpaced");
        bool noProfile = HasFlag(args, "--no-profile");

        if (unpaced)
        {
            Environment.SetEnvironmentVariable(
                BenchSwitches.UnpacedVariable, BenchSwitches.TokenFor(Environment.ProcessId));
        }
        if (noProfile)
        {
            Environment.SetEnvironmentVariable(
                BenchSwitches.NoProfileVariable, BenchSwitches.TokenFor(Environment.ProcessId));
        }

        int rc = RunBenchCore(
            voiceId!, text, GetArg(args, "--telemetry"), runs, warmups,
            GetArg(args, "--control"), unpaced, noProfile, host: null, out string? err);
        if (rc != 0 && err is not null) Console.Error.WriteLine(err);
        return rc;
    }

    private static int RunBenchCore(
        string voiceId,
        string text,
        string? telemetryDir,
        int runs,
        int warmups,
        string? controlPath,
        bool unpaced,
        bool noProfile,
        PersistentVoiceHost? host,
        out string? failureReason)
    {
        failureReason = null;
        if (unpaced)
            Console.Out.WriteLine("RenderHost: requesting unpaced render (real-time write pacing off).");
        if (noProfile)
            Console.Out.WriteLine("RenderHost: ignoring any stored benchmark profile.");

        string warmPath = Path.Combine(Path.GetTempPath(), $"vst_warm_{Guid.NewGuid():N}.wav");
        string wavPath = Path.Combine(Path.GetTempPath(), $"vst_bench_{Guid.NewGuid():N}.wav");
        try
        {
            Console.Out.WriteLine("RenderHost: warming up (COM activation + model load)…");
            var warm = Synthesize(voiceId, WarmUpPhraseFor(voiceId), warmPath, controlPath: null, reportProgress: false, host: host);
            double startupSeconds = warm.StartupSeconds + warm.SpeakSeconds;
            Console.Out.WriteLine($"RenderHost: warm after {startupSeconds:F2}s — measuring.");

            Emit("startupSeconds", startupSeconds);

            for (int i = 1; i <= warmups; i++)
            {
                Console.Out.WriteLine($"RenderHost: settling run {i} of {warmups} (untimed)…");
                var settle = Synthesize(voiceId, text, wavPath, controlPath, reportProgress: false, host: host);
                if (settle.Stopped)
                {
                    failureReason = "RenderHost: benchmark stopped by control signal.";
                    return 1;
                }
            }

            for (int run = 1; run <= runs; run++)
            {
                if (runs > 1) Console.Out.WriteLine($"RenderHost: timed run {run} of {runs}…");

                var probe = new TelemetryProbe(telemetryDir);
                var t = Synthesize(voiceId, text, wavPath, controlPath,
                    reportProgress: runs == 1, probe: probe, host: host);
                if (t.Stopped)
                {
                    failureReason = "RenderHost: benchmark stopped by control signal.";
                    return 1;
                }

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();

                Emit("synthSeconds", t.SpeakSeconds);
                Emit("audioSeconds", WavAudioSeconds(wavPath));
                Emit("peakRssMb", proc.PeakWorkingSet64 / (1024.0 * 1024.0));
                Emit("cpuPercent", t.SpeakSeconds > 0 ? t.CpuSecondsDuringSpeak / t.SpeakSeconds * 100.0 : 0);
                Emit("cpuSeconds", t.CpuSecondsDuringSpeak);
                Emit("engineRtf", probe.Rtf);
                Emit("sustainRtf", probe.SustainRtf);
                Emit("firstByteMs", probe.FirstByteMs);
                Emit("underruns", probe.Underruns);
                Emit("onnxThreads", probe.OnnxThreads);
                Emit("unpaced", probe.Unpaced ? 1 : 0);
                Emit("profileApplied", probe.ProfileApplied ? 1 : 0);
                if (probe.ProviderSeen)
                    Emit("directml", probe.DirectMl ? 1 : 0);

                if (runs > 1) Console.Out.WriteLine($"PROGRESS {run * 100 / runs}");
            }

            Console.Out.WriteLine("PROGRESS 100");
            Console.Out.WriteLine("RenderHost: bench done.");
            return 0;
        }
        finally
        {
            try { File.Delete(warmPath); } catch { }
            try { File.Delete(wavPath); } catch { }
        }
    }

    /// <summary>
    /// Short enough not to waste the user's time, long enough that the model
    /// actually runs an inference rather than just loading.
    /// </summary>
    private const string WarmUpPhrase = "Warming up the engine.";

    private static string WarmUpPhraseFor(string voiceId)
    {
        string raw = (voiceId ?? "").Trim();
        int colon = raw.IndexOf(':');
        string engine = colon > 0 ? raw[..colon].Trim().ToLowerInvariant() : "";
        string bare = (colon >= 0 ? raw[(colon + 1)..] : raw).Trim().ToLowerInvariant();
        if (engine == "kokoro")
        {
            if (bare.StartsWith("zf_") || bare.StartsWith("zm_")) return "你好，这是一段简短的语音示例。";
            if (bare.StartsWith("jf_") || bare.StartsWith("jm_")) return "こんにちは、これは音声の短いサンプルです。";
        }
        if (bare.StartsWith("he_") || bare.StartsWith("he-"))
            return "שלום, כך נשמע הקול בעברית במערכת הקריאה.";
        return WarmUpPhrase;
    }

    // ------------------------------------------------------------- synthesis

    private readonly record struct SpeakTiming(
        double StartupSeconds,
        double SpeakSeconds,
        double CpuSecondsDuringSpeak,
        bool Stopped = false);

    private sealed class PersistentVoiceHost : IDisposable
    {
        public ISpVoice? Voice { get; set; }
        public string? BoundVoiceId { get; set; }
        public int BoundSampleRate { get; set; }

        public void ResetVoice()
        {
            if (Voice is not null)
            {
                try { Voice.SetOutput(null, true); } catch { }
                try { Marshal.FinalReleaseComObject(Voice); } catch { }
                Voice = null;
            }
            BoundVoiceId = null;
            BoundSampleRate = 0;
        }

        public void Dispose() => ResetVoice();
    }

    /// <summary>
    /// Binds the voice token and speaks using typed <c>[ComImport]</c> SAPI COM
    /// interfaces (zero <c>dynamic</c> / DLR dispatch). <paramref name="wavPath"/>
    /// null means "to the default audio device"; otherwise output is captured to
    /// that WAV at the voice's native sample rate.
    /// </summary>
    private static SpeakTiming Synthesize(
        string voiceId,
        string text,
        string? wavPath,
        string? controlPath,
        bool reportProgress = true,
        TelemetryProbe? probe = null,
        PersistentVoiceHost? host = null)
    {
        long t0 = Stopwatch.GetTimestamp();

        bool ownsVoice = host is null;
        ISpVoice voice;
        int nativeSampleRate;

        if (host?.Voice is not null)
        {
            voice = host.Voice;
            if (string.Equals(host.BoundVoiceId, voiceId, StringComparison.OrdinalIgnoreCase)
                && host.BoundSampleRate > 0)
            {
                nativeSampleRate = host.BoundSampleRate;
            }
            else
            {
                nativeSampleRate = BindVoice(voice, voiceId);
                host.BoundVoiceId = voiceId;
                host.BoundSampleRate = nativeSampleRate;
            }
        }
        else
        {
            Console.Out.WriteLine($"RenderHost: creating COM instances (text len={text.Length}).");
            voice = CreateSpVoice();
            if (host is not null) host.Voice = voice;
            try
            {
                nativeSampleRate = BindVoice(voice, voiceId);
                if (host is not null)
                {
                    host.BoundVoiceId = voiceId;
                    host.BoundSampleRate = nativeSampleRate;
                }
            }
            catch
            {
                if (ownsVoice)
                {
                    try { Marshal.FinalReleaseComObject(voice); } catch { }
                }
                else
                {
                    host?.ResetVoice();
                }
                throw;
            }
        }

        ISpStream? stream = null;
        try
        {
            if (wavPath is not null)
            {
                stream = CreateSpFileStream();
                var wfx = BuildPcmWaveFormat(nativeSampleRate);
                var fmtId = SPDFID_WaveFormatEx;
                Console.Out.WriteLine($"RenderHost: opening file stream ({nativeSampleRate} Hz 16-bit mono) → {wavPath}");
                CheckHr(stream.BindToFile(wavPath, SPFM_CREATE_ALWAYS, ref fmtId, ref wfx, 0), "ISpStream.BindToFile");
                CheckHr(voice.SetOutput(stream, fAllowFormatChanges: false), "ISpVoice.SetOutput");
            }

            long t1 = Stopwatch.GetTimestamp();
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            TimeSpan cpuAtStart = proc.TotalProcessorTime;

            Console.Out.WriteLine("RenderHost: calling Speak (async)…");
            // Everything the engine has written so far belongs to a previous run.
            probe?.Arm();
            CheckHr(voice.Speak(text, SVSFlagsAsync, IntPtr.Zero), "ISpVoice.Speak");

            int total = Math.Max(1, text.Length);
            int lastPct = -1;
            bool paused = false;
            bool stopped = false;
            while (true)
            {
                if (controlPath is not null)
                {
                    string cmd = ReadControl(controlPath);
                    if (cmd == "pause" && !paused) { try { CheckHr(voice.Pause(), "ISpVoice.Pause"); paused = true; Console.Out.WriteLine("RenderHost: paused."); } catch { } }
                    else if (cmd == "resume" && paused) { try { CheckHr(voice.Resume(), "ISpVoice.Resume"); paused = false; Console.Out.WriteLine("RenderHost: resumed."); } catch { } }
                    else if (cmd == "stop")
                    {
                        if (paused) { try { voice.Resume(); paused = false; } catch { } }
                        try { voice.Speak("", SVSFPurgeBeforeSpeak, IntPtr.Zero); } catch { }
                        try { voice.WaitUntilDone(2000); } catch { }
                        stopped = true;
                        Console.Out.WriteLine("RenderHost: stopped.");
                        break;
                    }
                }

                if (reportProgress)
                {
                    try
                    {
                        if (voice.GetStatus(out var status, IntPtr.Zero) >= 0)
                        {
                            int pos = (int)status.ulInputWordPos;
                            // Reserve the top 2% for the encode phase so the bar doesn't
                            // sit at 100% during transcode.
                            int pct = Math.Clamp(pos * 98 / total, 0, 98);
                            if (pct != lastPct) { lastPct = pct; Console.Out.WriteLine($"PROGRESS {pct}"); }
                        }
                    }
                    catch { /* Status unavailable this tick */ }
                }

                // Sample BEFORE waiting: the engine zeroes its live figures when it
                // goes idle, so the last reading has to be taken while it is still
                // speaking.
                probe?.Sample();

                bool done;
                try
                {
                    // S_OK (0) = done, S_FALSE (1) = timeout elapsed and still speaking.
                    int waitHr = voice.WaitUntilDone(200);
                    done = waitHr != 1;
                }
                catch { done = true; }

                if (done)
                {
                    if (!paused) break;
                    // Guard against pause arriving after Speak already finished (#140):
                    // if SAPI reports SRSEDone, resume and exit instead of spinning forever.
                    bool alreadyFinished = false;
                    try
                    {
                        alreadyFinished = voice.GetStatus(out var status, IntPtr.Zero) < 0
                            || status.dwRunningState == SpeechRunStateDone;
                    }
                    catch { alreadyFinished = true; }
                    if (alreadyFinished)
                    {
                        try { voice.Resume(); } catch { }
                        break;
                    }
                }
            }

            probe?.Sample();

            long t2 = Stopwatch.GetTimestamp();
            proc.Refresh();
            double cpuSeconds = (proc.TotalProcessorTime - cpuAtStart).TotalSeconds;
            Console.Out.WriteLine(stopped ? "RenderHost: Speak aborted." : "RenderHost: Speak finished.");
            return new SpeakTiming(Seconds(t0, t1), Seconds(t1, t2), cpuSeconds, stopped);
        }
        finally
        {
            if (stream is not null)
            {
                try { voice.SetOutput(null, fAllowFormatChanges: true); } catch { }
                try { stream.Close(); } catch { }
                try { Marshal.FinalReleaseComObject(stream); } catch { }
            }
            if (ownsVoice)
            {
                try { Marshal.FinalReleaseComObject(voice); } catch { }
            }
        }
    }

    private static ISpVoice CreateSpVoice()
    {
        Type? sapiType = Type.GetTypeFromProgID("SAPI.SpVoice") ?? Type.GetTypeFromCLSID(CLSID_SpVoice);
        if (sapiType is null)
            throw new InvalidOperationException("SAPI not registered (SAPI.SpVoice ProgID missing).");
        return (ISpVoice)Activator.CreateInstance(sapiType)!;
    }

    private static ISpStream CreateSpFileStream()
    {
        Type? streamType = Type.GetTypeFromProgID("SAPI.SpFileStream") ?? Type.GetTypeFromCLSID(CLSID_SpFileStream);
        if (streamType is null)
            throw new InvalidOperationException("SAPI.SpFileStream ProgID missing — SAPI runtime is incomplete.");
        return (ISpStream)Activator.CreateInstance(streamType)!;
    }

    private static ISpObjectTokenCategory CreateSpTokenCategory()
    {
        Type? catType = Type.GetTypeFromProgID("SAPI.SpObjectTokenCategory")
            ?? Type.GetTypeFromCLSID(CLSID_SpObjectTokenCategory);
        if (catType is null)
            throw new InvalidOperationException("SAPI.SpObjectTokenCategory ProgID missing — SAPI runtime is incomplete.");
        return (ISpObjectTokenCategory)Activator.CreateInstance(catType)!;
    }

    internal static WAVEFORMATEX BuildPcmWaveFormat(int sampleRate)
    {
        int rate = sampleRate is >= 8000 and <= 192000 ? sampleRate : 44100;
        return new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_PCM,
            nChannels = 1,
            nSamplesPerSec = (uint)rate,
            wBitsPerSample = 16,
            nBlockAlign = 2,
            nAvgBytesPerSec = (uint)(rate * 2),
            cbSize = 0,
        };
    }

    internal static int? SpeechAudioFormatTypeForRate(int sampleRate) => sampleRate switch
    {
        16000 => 18, // SAFT16kHz16BitMono
        22050 => 22, // SAFT22kHz16BitMono
        44100 => 34, // SAFT44kHz16BitMono
        _ => null,   // e.g. 24000 Hz uses explicit WAVEFORMATEX
    };

    internal static int ResolveVoiceSampleRate(string voiceId, string? baseDir = null)
    {
        string trimmed = (voiceId ?? "").Trim();
        string tokenName = WindowsSapiVoices.TokenNameFor(trimmed);
        string? root = string.IsNullOrWhiteSpace(baseDir)
            ? (WindowsDataPaths.RegisteredBaseDir() ?? WindowsDataPaths.BaseDir)
            : baseDir;

        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                foreach (var v in WindowsSapiVoices.DiscoverInstalled(root))
                {
                    if ((v.QualifiedId.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                         || v.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                         || v.TokenName.Equals(tokenName, StringComparison.OrdinalIgnoreCase))
                        && v.SampleRate is >= 8000 and <= 192000)
                    {
                        return v.SampleRate;
                    }
                }
            }
            catch { /* fall back to engine descriptor default */ }
        }

        var engine = WindowsSapiVoices.ResolveVoiceEngine(trimmed, root);
        return EngineCapabilities.ForOrNull(engine)?.DefaultSampleRate ?? 44100;
    }

    private static int BindVoice(ISpVoice voice, string voiceId)
    {
        string trimmed = voiceId.Trim();
        string tokenName = WindowsSapiVoices.TokenNameFor(trimmed);
        string tokenSuffix = $"\\{tokenName}";
        string legacyTokenName = $"VibeSuperTonic_{trimmed}";
        string legacySuffix = $"\\{legacyTokenName}";

        ISpObjectTokenCategory? category = null;
        IEnumSpObjectTokens? tokens = null;
        try
        {
            category = CreateSpTokenCategory();
            CheckHr(category.SetId(SPCAT_VOICES, fCreateIfNotExist: false), "ISpObjectTokenCategory.SetId");
            CheckHr(category.EnumTokens(null, null, out tokens), "ISpObjectTokenCategory.EnumTokens");
            CheckHr(tokens.GetCount(out uint count), "IEnumSpObjectTokens.GetCount");

            for (uint i = 0; i < count; i++)
            {
                CheckHr(tokens.Item(i, out var tok), "IEnumSpObjectTokens.Item");
                ISpDataKey? attrsKey = null;
                try
                {
                    string id = ReadTokenId(tok);
                    bool idMatch = id.EndsWith(tokenSuffix, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(id, tokenName, StringComparison.OrdinalIgnoreCase)
                        || id.EndsWith(legacySuffix, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(id, legacyTokenName, StringComparison.OrdinalIgnoreCase);

                    if (tok.OpenKey("Attributes", out attrsKey) < 0)
                        attrsKey = null;

                    if (!idMatch && attrsKey is not null)
                    {
                        // Match by VibeSuperTonicVoiceId / SupertonicVoiceId attribute so qualified
                        // or bare voice IDs across all 5 engines always resolve cleanly.
                        string? attrId = ReadDataKeyString(attrsKey, "VibeSuperTonicVoiceId");
                        if (string.Equals(attrId, trimmed, StringComparison.OrdinalIgnoreCase))
                            idMatch = true;
                        else
                        {
                            string? legacyAttr = ReadDataKeyString(attrsKey, "SupertonicVoiceId");
                            if (string.Equals(legacyAttr, trimmed, StringComparison.OrdinalIgnoreCase))
                                idMatch = true;
                        }
                    }

                    if (idMatch)
                    {
                        CheckHr(voice.SetVoice(tok), "ISpVoice.SetVoice");
                        int sampleRate = ResolveMatchedTokenSampleRate(trimmed, attrsKey);
                        Console.Out.WriteLine($"RenderHost: bound voice token {voiceId} ({sampleRate} Hz).");
                        return sampleRate;
                    }
                }
                finally
                {
                    if (attrsKey is not null) { try { Marshal.FinalReleaseComObject(attrsKey); } catch { } }
                    try { Marshal.FinalReleaseComObject(tok); } catch { }
                }
            }
            throw new InvalidOperationException($"SAPI voice token for '{voiceId}' ('{tokenName}') was not found. Sync voices on the Voices or Status tab.");
        }
        finally
        {
            if (tokens is not null) { try { Marshal.FinalReleaseComObject(tokens); } catch { } }
            if (category is not null) { try { Marshal.FinalReleaseComObject(category); } catch { } }
        }
    }

    private static int ResolveMatchedTokenSampleRate(string voiceId, ISpDataKey? attrsKey)
    {
        if (attrsKey is not null)
        {
            string? rawAttr = ReadDataKeyString(attrsKey, "SampleRate");
            if (int.TryParse(rawAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int attrRate)
                && attrRate is >= 8000 and <= 192000)
            {
                return attrRate;
            }
            if (attrsKey.GetDWORD("SampleRate", out uint dwordRate) >= 0
                && dwordRate is >= 8000 and <= 192000)
            {
                return (int)dwordRate;
            }
        }
        return ResolveVoiceSampleRate(voiceId);
    }

    private static string ReadTokenId(ISpObjectToken token)
    {
        IntPtr idPtr = IntPtr.Zero;
        try
        {
            if (token.GetId(out idPtr) < 0 || idPtr == IntPtr.Zero)
                return string.Empty;
            return Marshal.PtrToStringUni(idPtr) ?? string.Empty;
        }
        finally
        {
            if (idPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(idPtr);
        }
    }

    private static string? ReadDataKeyString(ISpDataKey key, string valueName)
    {
        IntPtr valPtr = IntPtr.Zero;
        try
        {
            if (key.GetStringValue(valueName, out valPtr) < 0 || valPtr == IntPtr.Zero)
                return null;
            return Marshal.PtrToStringUni(valPtr);
        }
        finally
        {
            if (valPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(valPtr);
        }
    }

    private static void CheckHr(int hr, string op)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    private static string FormatException(Exception ex)
    {
        var sb = new StringBuilder($"{ex.GetType().Name}: {ex.Message}");
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            sb.Append($" | inner: {inner.GetType().Name}: {inner.Message}");
        return sb.ToString();
    }

    /// <summary>
    /// Reads the engine's own per-PID telemetry snapshot while it speaks.
    ///
    /// The engine is loaded into THIS process, so it writes
    /// <c>&lt;sessionsDir&gt;\&lt;our pid&gt;.json</c> — the same file the Control Panel's
    /// Monitor tab reads. That snapshot carries the numbers wall-clock cannot see
    /// through SAPI's real-time write pacing: true synthesis RTF, time to first
    /// audio, and underruns.
    ///
    /// The directory is passed in rather than resolved here (<c>--telemetry</c>):
    /// the Control Panel owns data-path resolution, and this helper lives one
    /// folder down in <c>render\</c>, so deriving it from our own base directory
    /// would land in the wrong place. No flag means no engine metrics, and the
    /// caller falls back to wall clock.
    /// </summary>
    private sealed class TelemetryProbe
    {
        private readonly string? _path;

        public TelemetryProbe(string? sessionsDir) =>
            _path = string.IsNullOrWhiteSpace(sessionsDir)
                ? null
                : Path.Combine(sessionsDir, $"{Environment.ProcessId}.json");

        /// <summary>
        /// Worst RollingRtf seen — the number the verdict is built on.
        ///
        /// The engine's per-chunk RTF is synth-WAIT over audio produced, and it
        /// pre-synthesizes the next chunk while the current one's paced write
        /// drains. So chunk 1 (nothing precomputed) reports true compute cost,
        /// and later chunks report ~0 whenever the pipeline stayed ahead — which
        /// pacing all but guarantees on adequate hardware. Taking the last value
        /// would score every preset at ~0.02 and make the tab as useless as
        /// wall-clock did; taking the peak keeps the honest cost, and on hardware
        /// that genuinely falls behind it captures the worst moment rather than
        /// averaging it away.
        /// </summary>
        public double Rtf { get; private set; }

        /// <summary>
        /// Last RollingRtf seen — how far the pipeline was stalling by the end.
        /// Near zero means synthesis comfortably outran playback.
        /// </summary>
        public double SustainRtf { get; private set; }

        public double FirstByteMs { get; private set; }
        public double Underruns { get; private set; }

        /// <summary>
        /// Intra-op thread count the engine reports having built its session with.
        ///
        /// <para>Read back rather than assumed: the sweep asks for a thread count
        /// by writing <c>settings.json</c>, and the engine's ONNX session is a
        /// process-wide singleton built once. Every mechanism by which that
        /// request could fail to take effect produces the same symptom — a
        /// complete table of numbers that all describe the same configuration —
        /// so the parent compares this against what it asked for and discards the
        /// row if they differ.</para>
        /// </summary>
        public double OnnxThreads { get; private set; }

        /// <summary>
        /// Whether the engine reported actually rendering unpaced.
        ///
        /// <para>Read back for the same reason as <see cref="OnnxThreads"/>, and
        /// against a specific failure: an engine from before the unpaced path
        /// existed ignores the environment variable entirely. It then produces a
        /// complete, correct, six-times-slower set of numbers with the old
        /// noise — no error, no missing field, nothing to notice. Since the
        /// binary that gets left behind by a half-finished upgrade is exactly
        /// the engine (trap 16), this is the read-back that catches it.</para>
        ///
        /// <para>Latches true: the engine publishes its snapshot throughout the
        /// run and idles back to a quiet state, so "did it ever say yes" is the
        /// question, not "what does it say now".</para>
        /// </summary>
        public bool Unpaced { get; private set; }

        /// <summary>
        /// Whether the engine built this session from a stored benchmark profile.
        ///
        /// <para>Latches true, and the caller treats true as a failed row: it
        /// means the configuration under test was replaced by whatever the last
        /// sweep saved. This is the only check that covers the <c>auto</c>
        /// candidate — the thread read-back cannot, because auto asks for 0 and
        /// the engine truthfully answers with the count ORT chose.</para>
        /// </summary>
        public bool ProfileApplied { get; private set; }
        public bool ProviderSeen { get; private set; }
        public bool DirectMl { get; private set; }

        /// <summary>
        /// When this run started speaking. Snapshots older than this belong to a
        /// PREVIOUS run in the same process and must not be counted.
        ///
        /// <para>The engine leaves its last snapshot on disk — the 1 Hz
        /// heartbeat only touches the file's mtime — so at the moment run 2
        /// begins, the file still holds run 1's rate. Without this cutoff the
        /// <see cref="Rtf"/> maximum would carry the fastest reading of any run
        /// into all the others, and three runs that agree by construction have a
        /// spread of zero: the sweep would report its best-ever noise figure and
        /// look more trustworthy the more wrong it was.</para>
        /// </summary>
        private DateTime _liveFromUtc = DateTime.MinValue;

        /// <summary>
        /// Draw the line just before Speak, so everything already on disk is
        /// treated as history.
        /// </summary>
        public void Arm() => _liveFromUtc = DateTime.UtcNow;

        public void Sample()
        {
            if (_path is null || !File.Exists(_path)) return;
            try
            {
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var root = doc.RootElement;

                if (StampUtc(root) < _liveFromUtc) return;

                double rtf = Num(root, "RollingRtf");
                if (rtf > 0)
                {
                    Rtf = Math.Max(Rtf, rtf);
                    SustainRtf = rtf; // the engine publishes 0 once idle, so keep the last live one
                }

                double firstByte = Num(root, "FirstByteLatencyMs");
                if (firstByte > 0 && FirstByteMs == 0) FirstByteMs = firstByte;

                Underruns = Math.Max(Underruns, Num(root, "UnderrunCount"));

                // Max, not last: the engine publishes 0 for this field before a
                // session exists, and taking the last reading would report 0 for a
                // run that had just been measured at four threads.
                OnnxThreads = Math.Max(OnnxThreads, Num(root, "OnnxThreads"));

                if (Bool(root, "Unpaced")) Unpaced = true;
                if (Bool(root, "ProfileApplied")) ProfileApplied = true;
                if (root.TryGetProperty("Provider", out var prov) && prov.ValueKind == JsonValueKind.String)
                {
                    string? p = prov.GetString();
                    if (!string.IsNullOrWhiteSpace(p))
                    {
                        ProviderSeen = true;
                        DirectMl = string.Equals(p, "directml", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            catch { /* snapshot mid-rename or malformed — try again next tick */ }
        }

        private static double Num(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

        /// <summary>
        /// Absent reads as false — which is precisely the answer wanted from an
        /// engine too old to publish the field at all.
        /// </summary>
        private static bool Bool(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        /// <summary>
        /// The snapshot's own timestamp. Written by the engine in THIS process,
        /// so it is the same clock and needs no skew allowance.
        ///
        /// <para>Missing or unparseable reads as "now", which accepts the
        /// sample. Deliberate: an engine that does not stamp its snapshots
        /// should degrade to the older, cross-run-contaminated behaviour rather
        /// than to measuring nothing at all — a sweep that reports numbers it
        /// should not have trusted is recoverable, and one that reports no
        /// numbers is just broken.</para>
        /// </summary>
        private static DateTime StampUtc(JsonElement e) =>
            e.TryGetProperty("SampleTimeUtc", out var v)
            && v.ValueKind == JsonValueKind.String
            && v.TryGetDateTime(out var dt)
                ? dt.ToUniversalTime()
                : DateTime.UtcNow;
    }

    // ----------------------------------------------------------------- helpers

    private static double Seconds(long from, long to) => (to - from) / (double)Stopwatch.Frequency;

    private static void Emit(string key, double value) =>
        Console.Out.WriteLine($"BENCH {key}={value.ToString("R", CultureInfo.InvariantCulture)}");

    /// <summary>
    /// Duration of a RIFF/WAVE file from its fmt and data chunks. Walks the
    /// chunk list rather than assuming the canonical 44-byte header, because
    /// SpFileStream is free to write extra chunks (and does, on some SAPI
    /// versions). Returns 0 if the file is not a WAV or holds no samples.
    /// </summary>
    private static double WavAudioSeconds(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (fs.Length < 12) return 0;
            if (ReadFourCc(br) != "RIFF") return 0;
            br.ReadUInt32();
            if (ReadFourCc(br) != "WAVE") return 0;

            uint bytesPerSecond = 0, dataLength = 0;
            long dataStart = 0;
            while (fs.Position + 8 <= fs.Length)
            {
                string id = ReadFourCc(br);
                uint len = br.ReadUInt32();
                long body = fs.Position;
                long next = body + (long)len + (len & 1u); // chunks are word-aligned

                if (id == "fmt " && len >= 16)
                {
                    br.ReadUInt16();                       // wFormatTag
                    br.ReadUInt16();                       // nChannels
                    br.ReadUInt32();                       // nSamplesPerSec
                    bytesPerSecond = br.ReadUInt32();      // nAvgBytesPerSec
                }
                else if (id == "data")
                {
                    dataLength = len;
                    dataStart = body;
                }

                if (next < body || next > fs.Length) break;
                fs.Position = next;
            }

            if (dataLength == 0 || bytesPerSecond == 0) return 0;
            // A stream that was never closed cleanly leaves a stale (often huge)
            // length in the header; trust the file, not the claim.
            long actual = Math.Min(dataLength, Math.Max(0, fs.Length - dataStart));
            return actual / (double)bytesPerSecond;
        }
        catch { return 0; }
    }

    private static string ReadFourCc(BinaryReader br)
    {
        byte[] b = br.ReadBytes(4);
        return b.Length == 4 ? Encoding.ASCII.GetString(b) : string.Empty;
    }

    private static bool TryReadText(string path, out string text, out int exitCode)
    {
        try { text = File.ReadAllText(path); exitCode = 0; return true; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"cannot read text file: {ex.Message}");
            text = string.Empty;
            exitCode = 1;
            return false;
        }
    }

    private static int Usage(string? problem = null)
    {
        if (problem is not null) Console.Error.WriteLine(problem);
        Console.Error.WriteLine(
            "usage: --mode <render|speak|bench> --voice <id> --text <utf8 file> [--control <file>]\n" +
            "       --persistent  NDJSON stdin/stdout loop reusing one STA COM host\n" +
            "       render: --out <path> --format <wav|mp3|aac> [--bitrate <bps>]\n" +
            "       speak:  plays through the default audio device\n" +
            "       bench:  renders to a temp WAV, metrics on stdout as 'BENCH key=value'\n" +
            "               [--telemetry <sessions dir>] adds the engine's own RTF\n" +
            "               [--runs N] emits one set of metrics per timed run (default 1)\n" +
            "               [--warmups N] untimed renders of the text before timing (default 0)\n" +
            "               [--unpaced] render at hardware speed, not real time\n" +
            "                           (BENCH unpaced=1 confirms the engine honoured it)\n" +
            "               [--no-profile] build from settings, ignoring benchmark.json\n" +
            "                           (BENCH profileApplied=0 confirms it)");
        return 2;
    }

    private static string? GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    /// <summary>
    /// A valueless switch. Scans the whole array, unlike <see cref="GetArg"/>
    /// which stops one short because it needs a following value.
    /// </summary>
    private static bool HasFlag(string[] args, string name)
    {
        foreach (string a in args)
            if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string ReadControl(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim().ToLowerInvariant() : ""; }
        catch { return ""; } // file mid-write — retry next tick
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct WAVEFORMATEX
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SPVOICESTATUS
{
    public uint ulCurrentStream;
    public uint ulLastStreamQueued;
    public int hrLastResult;
    public uint dwRunningState;
    public uint ulInputWordPos;
    public uint ulInputWordLen;
    public uint ulInputSentPos;
    public uint ulInputSentLen;
    public int lBookmarkId;
    public ushort PhonemeId;
    public int VisemeId;
    public uint dwReserved1;
    public uint dwReserved2;
}

[ComImport, Guid("14056581-E16C-11D2-BB90-00C04F8EE6C0"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISpDataKey
{
    [PreserveSig] int Unused03_SetData();
    [PreserveSig] int Unused04_GetData();
    [PreserveSig] int Unused05_SetStringValue();
    [PreserveSig] int GetStringValue([In, MarshalAs(UnmanagedType.LPWStr)] string pszValueName, out IntPtr ppszValue);
    [PreserveSig] int Unused07_SetDWORD();
    [PreserveSig] int GetDWORD([In, MarshalAs(UnmanagedType.LPWStr)] string pszValueName, out uint pdwValue);
    [PreserveSig] int OpenKey([In, MarshalAs(UnmanagedType.LPWStr)] string pszSubKeyName, out ISpDataKey ppSubKey);
    [PreserveSig] int Unused10_CreateKey();
    [PreserveSig] int Unused11_DeleteKey();
    [PreserveSig] int Unused12_DeleteValue();
    [PreserveSig] int Unused13_EnumKeys();
    [PreserveSig] int Unused14_EnumValues();
}

[ComImport, Guid("14056589-E16C-11D2-BB90-00C04F8EE6C0"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISpObjectToken
{
    // ISpDataKey (slots 3..14)
    [PreserveSig] int Unused03_SetData();
    [PreserveSig] int Unused04_GetData();
    [PreserveSig] int Unused05_SetStringValue();
    [PreserveSig] int GetStringValue([In, MarshalAs(UnmanagedType.LPWStr)] string pszValueName, out IntPtr ppszValue);
    [PreserveSig] int Unused07_SetDWORD();
    [PreserveSig] int GetDWORD([In, MarshalAs(UnmanagedType.LPWStr)] string pszValueName, out uint pdwValue);
    [PreserveSig] int OpenKey([In, MarshalAs(UnmanagedType.LPWStr)] string pszSubKeyName, out ISpDataKey ppSubKey);
    [PreserveSig] int Unused10_CreateKey();
    [PreserveSig] int Unused11_DeleteKey();
    [PreserveSig] int Unused12_DeleteValue();
    [PreserveSig] int Unused13_EnumKeys();
    [PreserveSig] int Unused14_EnumValues();
    // ISpObjectToken (slots 15+)
    [PreserveSig] int Unused15_SetId();
    [PreserveSig] int GetId(out IntPtr ppszCoMemTokenId);
}

[ComImport, Guid("2D3D3845-39AF-4850-BBF9-40B49780011D"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISpObjectTokenCategory
{
    // ISpDataKey (slots 3..14)
    [PreserveSig] int Unused03_SetData();
    [PreserveSig] int Unused04_GetData();
    [PreserveSig] int Unused05_SetStringValue();
    [PreserveSig] int Unused06_GetStringValue();
    [PreserveSig] int Unused07_SetDWORD();
    [PreserveSig] int Unused08_GetDWORD();
    [PreserveSig] int Unused09_OpenKey();
    [PreserveSig] int Unused10_CreateKey();
    [PreserveSig] int Unused11_DeleteKey();
    [PreserveSig] int Unused12_DeleteValue();
    [PreserveSig] int Unused13_EnumKeys();
    [PreserveSig] int Unused14_EnumValues();
    // ISpObjectTokenCategory (slots 15..18)
    [PreserveSig] int SetId([In, MarshalAs(UnmanagedType.LPWStr)] string pszCategoryId, [MarshalAs(UnmanagedType.Bool)] bool fCreateIfNotExist);
    [PreserveSig] int Unused16_GetId();
    [PreserveSig] int Unused17_GetDataKey();
    [PreserveSig] int EnumTokens(
        [In, MarshalAs(UnmanagedType.LPWStr)] string? pszReqAttribs,
        [In, MarshalAs(UnmanagedType.LPWStr)] string? pszOptAttribs,
        out IEnumSpObjectTokens ppEnum);
}

[ComImport, Guid("06B64F9E-7FDA-11D2-B4F2-00C04F797396"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEnumSpObjectTokens
{
    [PreserveSig] int Unused03_Next();
    [PreserveSig] int Unused04_Skip();
    [PreserveSig] int Unused05_Reset();
    [PreserveSig] int Unused06_Clone();
    [PreserveSig] int Item(uint Index, out ISpObjectToken ppToken);
    [PreserveSig] int GetCount(out uint pCount);
}

[ComImport, Guid("12E3CCA9-7518-44C5-A5E7-BA5A79CB929E"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISpStream
{
    // ISequentialStream + IStream (slots 3..13)
    [PreserveSig] int Unused03_Read();
    [PreserveSig] int Unused04_Write();
    [PreserveSig] int Unused05_Seek();
    [PreserveSig] int Unused06_SetSize();
    [PreserveSig] int Unused07_CopyTo();
    [PreserveSig] int Unused08_Commit();
    [PreserveSig] int Unused09_Revert();
    [PreserveSig] int Unused10_LockRegion();
    [PreserveSig] int Unused11_UnlockRegion();
    [PreserveSig] int Unused12_Stat();
    [PreserveSig] int Unused13_Clone();
    // ISpStreamFormat (slot 14)
    [PreserveSig] int Unused14_GetFormat();
    // ISpStream (slots 15..18)
    [PreserveSig] int Unused15_SetBaseStream();
    [PreserveSig] int Unused16_GetBaseStream();
    [PreserveSig] int BindToFile(
        [In, MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
        int eMode,
        [In] ref Guid pFormatId,
        [In] ref WAVEFORMATEX pWaveFormatEx,
        ulong ullEventInterest);
    [PreserveSig] int Close();
}

[ComImport, Guid("6C44DF74-72B9-4992-A1EC-EF996E0422D4"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISpVoice
{
    // ISpNotifySource (slots 3..9)
    [PreserveSig] int Unused03_SetNotifySink();
    [PreserveSig] int Unused04_SetNotifyWindowMessage();
    [PreserveSig] int Unused05_SetNotifyCallbackFunction();
    [PreserveSig] int Unused06_SetNotifyCallbackInterface();
    [PreserveSig] int Unused07_SetNotifyWin32Event();
    [PreserveSig] int Unused08_WaitForNotifyEvent();
    [PreserveSig] int Unused09_GetNotifyEventHandle();
    // ISpEventSource (slots 10..12)
    [PreserveSig] int Unused10_SetInterest();
    [PreserveSig] int Unused11_GetEvents();
    [PreserveSig] int Unused12_GetInfo();
    // ISpVoice (slots 13..32)
    [PreserveSig] int SetOutput([In, MarshalAs(UnmanagedType.IUnknown)] object? pUnkOutput, [MarshalAs(UnmanagedType.Bool)] bool fAllowFormatChanges);
    [PreserveSig] int Unused14_GetOutputObjectToken();
    [PreserveSig] int Unused15_GetOutputStream();
    [PreserveSig] int Pause();
    [PreserveSig] int Resume();
    [PreserveSig] int SetVoice([In] ISpObjectToken? pToken);
    [PreserveSig] int Unused19_GetVoice();
    [PreserveSig] int Speak([In, MarshalAs(UnmanagedType.LPWStr)] string? pwcs, uint dwFlags, IntPtr pulStreamNumber);
    [PreserveSig] int Unused21_SpeakStream();
    [PreserveSig] int GetStatus(out SPVOICESTATUS pStatus, IntPtr ppszLastBookmark);
    [PreserveSig] int Unused23_Skip();
    [PreserveSig] int Unused24_SetPriority();
    [PreserveSig] int Unused25_GetPriority();
    [PreserveSig] int Unused26_SetAlertBoundary();
    [PreserveSig] int Unused27_GetAlertBoundary();
    [PreserveSig] int Unused28_SetRate();
    [PreserveSig] int Unused29_GetRate();
    [PreserveSig] int Unused30_SetVolume();
    [PreserveSig] int Unused31_GetVolume();
    [PreserveSig] int WaitUntilDone(uint msTimeout);
}
