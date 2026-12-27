using System.Text.Json.Serialization;

namespace VibeSuperTonic.Core.Telemetry;

/// <summary>
/// The on-disk session snapshot: one JSON file per engine instance under
/// <c>&lt;DataDir&gt;/sessions/&lt;pid&gt;.json</c>. The engine writes it; the
/// Control Panel's Monitor tab reads it.
///
/// This type existed twice — <c>SessionSnapshotDto</c> in the engine and
/// <c>TelemetrySnapshot</c> in the launcher — with twenty identical properties
/// and a comment on each telling the reader to keep them in sync by hand. That
/// is the same arrangement the pronunciation types had before Core, and it fails
/// the same way: the two sides are only ever *intended* to agree, and a field
/// added to the writer is invisible to the reader until someone notices the
/// column is always empty.
///
/// The serializer context lives here too, so the two sides cannot disagree about
/// options either — the previous pair each declared their own
/// <c>SnapshotJsonContext</c>, which happened to match.
/// </summary>
public sealed class SessionSnapshot
{
    public int SchemaVersion { get; set; }
    public int Pid { get; set; }
    public string ProcessName { get; set; } = "";
    public bool IsActive { get; set; }
    public string VoiceId { get; set; } = "";
    public string CurrentText { get; set; } = "";
    public string LastError { get; set; } = "";
    public int TotalStep { get; set; }
    public float EngineSpeed { get; set; }
    public float DspRate { get; set; }
    public double FirstByteLatencyMs { get; set; }
    public double RollingRtf { get; set; }
    public int PipelineDepth { get; set; }
    public double InterChunkGapMs { get; set; }
    public double EngineCpuPct { get; set; }
    public double EngineRssMb { get; set; }
    public int OnnxThreads { get; set; }
    public int UnderrunCount { get; set; }
    public int DeviceLossCount { get; set; }
    public bool DmlLatchedOff { get; set; }

    /// <summary>
    /// Whether this Speak ran with real-time write pacing disabled — see
    /// <see cref="Synthesis.BenchSwitches"/>. False for every ordinary SAPI host,
    /// and true only inside a benchmark helper that asked for it.
    ///
    /// Published rather than assumed for the same reason
    /// <see cref="OnnxThreads"/> is: the benchmark asks for unpaced rendering by
    /// setting an environment variable before it loads the engine, and an engine
    /// too old to know about the variable ignores it and produces a full set of
    /// perfectly plausible numbers six times more slowly. Reading it back is how
    /// the caller can tell "the engine did what I asked" from "the engine is the
    /// one left behind by a half-finished upgrade" — trap 16's symptom.
    /// </summary>
    public bool Unpaced { get; set; }

    /// <summary>
    /// Whether the session was built from a stored benchmark profile rather than
    /// from the settings as written — see
    /// <see cref="Synthesis.BenchSwitches.NoProfileVariable"/>.
    ///
    /// <para>The sweep asserts this is false on every row. It is the only way to
    /// verify the <c>auto</c> candidate, which the thread read-back exempts by
    /// design because it asks for 0 and the engine answers with what ORT chose.
    /// It is also the honest answer to "why this thread count" for
    /// <see cref="OnnxThreads"/>, which W2 has to report.</para>
    /// </summary>
    public bool ProfileApplied { get; set; }

    /// <summary>
    /// DirectML was wanted and the battery rule kept the session on the CPU.
    /// False on any build or host that does not know the rule.
    /// </summary>
    public bool GpuSkippedForBattery { get; set; }

    public DateTime SampleTimeUtc { get; set; }

    // ------------------------------------------------------------------
    // Added for the Linux daemon's `diagnostics` verb. All optional on the wire
    // and all zero/empty when unreported, so a Windows engine that has never
    // heard of them still writes a file the Linux code reads, and the reverse.
    // ------------------------------------------------------------------

    /// <summary>Execution provider in force — <c>cpu</c> or <c>cuda</c>. Empty when not reported.</summary>
    public string Provider { get; set; } = "";

    /// <summary>The inter-op thread count the session was built with. 0 when not reported.</summary>
    public int OnnxInterOpThreads { get; set; }

    /// <summary>When <see cref="LastError"/> happened, or null if it has not.</summary>
    public DateTime? LastErrorUtc { get; set; }

    /// <summary>
    /// Length in characters of the utterance being spoken, or of the last one when
    /// idle. Reported <em>instead of</em> the text where a caller does not need the
    /// words — <see cref="CurrentText"/> carries a truncated snippet for the
    /// window and is empty for <c>vst-ctl diagnostics</c>'s plain output.
    /// </summary>
    public int TextLength { get; set; }

    /// <summary>The wall/audio ratio of the most recent render. 0 until something has rendered.</summary>
    public double LastRtf { get; set; }

    /// <summary>Utterances started since the process did.</summary>
    public int UtteranceCount { get; set; }

    /// <summary>Seconds since the process started.</summary>
    public double UptimeSec { get; set; }

    /// <summary>Active engine key (e.g. <c>supertonic</c>, <c>piper</c>, <c>kokoro</c>, <c>phonon</c>, <c>bluetts</c>).</summary>
    public string Engine { get; set; } = "";

    /// <summary>Active inference precision (<c>fp32</c> or <c>int8</c>) when reported.</summary>
    public string Precision { get; set; } = "";

    /// <summary>Estimated resident model memory in MiB tracked by the engine registry.</summary>
    public int ResidentModelMb { get; set; }

    /// <summary>Configured resident model RAM budget in MiB.</summary>
    public int MaxResidentModelMb { get; set; }

    /// <summary>Comma-separated summary of currently loaded engine slots, or empty when none/unreported.</summary>
    public string LoadedEngines { get; set; } = "";

    /// <summary>Time to first audio block in milliseconds for streaming engines (0 when batch or unmeasured).</summary>
    public double LastFirstBlockMs { get; set; }

    /// <summary>
    /// When the reader observed this file, taken from its mtime — the heartbeat
    /// that says the writing process is still alive. A snapshot older than the
    /// reader's staleness window belongs to an engine instance whose host has
    /// gone away, usually by crashing rather than exiting.
    ///
    /// Never serialized: it describes the file, not its contents, and writing it
    /// would make the value stale the instant it landed on disk.
    /// </summary>
    [JsonIgnore]
    public DateTime FileMtimeUtc { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(SessionSnapshot))]
public partial class SnapshotJsonContext : JsonSerializerContext { }
