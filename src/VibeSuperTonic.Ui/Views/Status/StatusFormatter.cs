using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui.Views.Status;

/// <summary>
/// Formatting helpers for <see cref="StatusTab"/>.
/// </summary>
internal static class StatusFormatter
{
    public static string FormatStatusBody(
        StatusPayload s,
        ConfigPayload c,
        VoicesPayload? voices,
        double lastPaintLatencyMs)
    {
        string benchmark = c.Benchmark is { } b
            ? FormatBenchmarkSummary(b)
            : "never measured on this machine — run `vst-ctl benchmark`";

        string residentLine = s.ResidentModelMb is > 0 && s.MaxResidentModelMb is > 0
            ? $"\nmodels ram  ~{s.ResidentModelMb} / {s.MaxResidentModelMb} MB budget"
              + (s.LoadedEngines is { Count: > 0 } loaded ? $" ({string.Join(", ", loaded)})" : "")
            : "";

        string stepsLine = EngineCapabilities.TryGet(s.Engine, out var stepsDesc) && stepsDesc.SupportsDiffusionSteps
            ? $"\nsteps       {c.TotalStep}"
            : "";

        string latency = double.IsNaN(lastPaintLatencyMs)
            ? "nothing has been read yet this session"
            : $"{lastPaintLatencyMs:F1} ms (last utterance)";

        return $"""
            daemon      {s.Version}, {s.State}{(s.Paused ? " (paused)" : "")}
            model       {(s.ModelLoaded ? "loaded" : "not loaded yet")}
            voice       {s.Voice}{EngineSuffix(s)}
            output      {Rate(voices, s)}{residentLine}

            inference   {c.Provider}, {StatusFormat.FormatThreads(c.IntraOpThreads)} ({c.ThreadsReason})
            benchmark   {benchmark}

            base dir    {c.BaseDir}
            data dir    {c.DataDir}{(c.DataDirWritable ? "" : "   (NOT writable)")}
            models      {c.ModelsRoot}
            settings    {(c.SettingsFound ? "found" : "not found — defaults in use")}
            rules       {c.RuleCount} loaded, {(c.RulesEnabled ? "applied" : "disabled")}

            chunking    {c.MinChunkChars}–{c.MaxChunkChars} chars, {c.InterChunkSilenceMs} ms between chunks{stepsLine}

            acknowledge → painted   {latency}
            {string.Join("\n", c.Notes.Select(n => "note        " + n))}
            """;
    }

    public static string EngineSuffix(StatusPayload s)
    {
        if (!EngineCapabilities.TryGet(s.Engine, out var desc))
        {
            string unknownLabel = string.IsNullOrWhiteSpace(s.Engine) ? "unknown" : s.Engine;
            return $"   ({unknownLabel})";
        }
        string prec = !string.IsNullOrWhiteSpace(s.Precision) && desc.SupportsPrecisionOverride
            ? $", {s.Precision}"
            : "";
        string engLabel = s.Engine ?? desc.Key;
        return desc.SupportsPerUtteranceLanguage
            ? $" / {s.Language}   ({engLabel}{prec})"
            : $"   ({engLabel}{prec})";
    }

    public static string FormatBenchmarkSummary(BenchmarkSummary b)
    {
        string date = b.MeasuredUtc.Length >= 10 ? b.MeasuredUtc[..10] : b.MeasuredUtc;
        string threads = StatusFormat.FormatThreads(b.Threads);
        string status = b.Applied
            ? "applied"
            : b.Staleness is { Count: > 0 }
                ? $"not applied: {string.Join("; ", b.Staleness)}"
                : "not applied";
        return $"{date} — {b.Provider}, {threads} ({status})";
    }

    public static string Rate(VoicesPayload? voices, StatusPayload s)
    {
        var installed = voices?.Installed;
        VoiceEntry? entry = null;
        if (installed is not null)
        {
            string activeBase = string.IsNullOrWhiteSpace(s.Voice)
                ? ""
                : VoiceId.Parse(s.Voice).WithSpeaker(null).ToString();
            bool statusExpandsStyles = EngineCapabilities.TryGet(s.Engine, out var statusDesc)
                && statusDesc.ExpandsStylesAsVoices;
            entry = installed.FirstOrDefault(v =>
                !string.IsNullOrWhiteSpace(s.Voice)
                && (string.Equals(v.Id, s.Voice, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(VoiceId.Parse(v.Id).WithSpeaker(null).ToString(), activeBase, StringComparison.OrdinalIgnoreCase)
                    || (statusExpandsStyles
                        && EngineCapabilities.TryGet(v.Engine, out var entryDesc)
                        && entryDesc.ExpandsStylesAsVoices
                        && string.Equals(v.Engine, s.Engine, StringComparison.OrdinalIgnoreCase))))
                ?? installed.FirstOrDefault(v => v.IsDefault);
        }
        if (entry?.SampleRate is not { } rate) return "unknown";

        string calibration = EngineCapabilities.TryGet(entry.Engine, out var entryCap)
                             && entryCap.SpeedMode == EngineSpeedMode.CalibratedLengthScale
                             && entry.Calibrated == false
            ? "   (rate curve not yet measured — a requested speed is approximate)"
            : "";

        return $"{rate} Hz{calibration}";
    }
}
