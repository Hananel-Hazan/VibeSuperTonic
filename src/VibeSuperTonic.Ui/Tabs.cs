using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The four tabs that are views over <c>status</c> and <c>config</c>. They share
/// a file because they share a shape — ask a verb, render the reply — and
/// splitting four thin readers across four files would suggest four ideas.
/// </summary>
internal static class Ui
{
    public static TextBlock Label(string text) => new()
    {
        Text = text,
        Opacity = 0.7,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock Body(string text = "") => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontFamily = new FontFamily("monospace"),
    };

    public static StackPanel Page(params Control[] children)
    {
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }
}

/// <summary>
/// What this daemon is, where it read its configuration, and what it made of it.
/// Monitor folded into here: there is one daemon, and "which host is speaking"
/// stopped being a question when the N SAPI hosts went away. Its live numbers are
/// the <see cref="DiagnosticsPanel"/> at the bottom.
/// </summary>
public sealed class StatusTab : UserControl
{
    private readonly DaemonClient _client;
    private readonly ReaderTab _reader;
    private readonly TextBlock _body = Ui.Body();
    private int _refreshSeq;

    public StatusTab(DaemonClient client, ReaderTab reader)
    {
        _client = client;
        _reader = reader;

        var refresh = new Button { Content = "Refresh", HorizontalAlignment = HorizontalAlignment.Left };
        refresh.Click += async (_, _) => await RefreshAsync();

        Content = new ScrollViewer { Content = Ui.Page(refresh, _body, new Separator(), new DiagnosticsPanel(client)) };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        int seq = ++_refreshSeq;
        var status = await _client.SendAsync(new Request { Verb = RequestVerb.Status });
        if (seq != _refreshSeq) return;

        if (status?.Status is not { } s)
        {
            _body.Text = "no daemon is running.\n\n"
                       + "the next hotkey press starts one; this window reconnects by itself.";
            return;
        }

        var configTask = _client.SendAsync(new Request { Verb = RequestVerb.Config });
        var voicesTask = _client.SendAsync(new Request { Verb = RequestVerb.Voices });
        await Task.WhenAll(configTask, voicesTask);
        if (seq != _refreshSeq) return;

        var config = configTask.Result;
        var voices = voicesTask.Result;

        if (config?.Config is not { } c)
        {
            _body.Text = "no daemon is running.\n\n"
                       + "the next hotkey press starts one; this window reconnects by itself.";
            return;
        }

        string benchmark = c.Benchmark is { } b
            ? $"{b}"
            : "never measured on this machine — run `vst-ctl benchmark`";

        // The reason travels with the number. "cpu, 2 threads (benchmark
        // 2026-08-17)" and "cpu, 4 threads (20% of 20 logical processors, never
        // benchmarked)" are the same field answered two different ways, and only
        // one of them is a measurement.
        string residentLine = s.ResidentModelMb is > 0 && s.MaxResidentModelMb is > 0
            ? $"\nmodels ram  ~{s.ResidentModelMb} / {s.MaxResidentModelMb} MB budget"
              + (s.LoadedEngines is { Count: > 0 } loaded ? $" ({string.Join(", ", loaded)})" : "")
            : "";

        _body.Text = $"""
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

            chunking    {c.MinChunkChars}–{c.MaxChunkChars} chars, {c.InterChunkSilenceMs} ms between chunks
            steps       {c.TotalStep}

            acknowledge → painted   {Latency()}
            {string.Join("\n", c.Notes.Select(n => "note        " + n))}
            """;
    }

    /// <summary>
    /// Which engine will speak, and the language only when it means something.
    ///
    /// <para>A Supertonic voice takes a language per utterance and a Piper voice
    /// IS one, so "en_US-ljspeech-high / en" would report a setting that the
    /// voice cannot be asked to honour — see the Tune tab, which greys the field
    /// for the same reason.</para>
    /// </summary>
    private static string EngineSuffix(StatusPayload s)
    {
        var desc = EngineCapabilities.For(s.Engine);
        string prec = !string.IsNullOrWhiteSpace(s.Precision) && desc.SupportsPrecisionOverride
            ? $", {s.Precision}"
            : "";
        string engLabel = s.Engine ?? desc.Key;
        return desc.SupportsPerUtteranceLanguage
            ? $" / {s.Language}   ({engLabel}{prec})"
            : $"   ({engLabel}{prec})";
    }

    /// <summary>
    /// The rate the sink is tuned to, which since P3 is the VOICE's own rate
    /// rather than a constant.
    ///
    /// <para>Worth reporting for exactly that reason: 44.1 kHz used to be a
    /// property of the program and is now a property of whichever voice is
    /// selected, so "why does this voice sound different" has an answer here
    /// instead of nowhere.</para>
    /// </summary>
    private static string Rate(Response? voices, StatusPayload s)
    {
        var installed = voices?.Voices?.Installed;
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

        string calibration = EngineCapabilities.For(entry.Engine).SpeedMode == EngineSpeedMode.CalibratedLengthScale
                             && entry.Calibrated == false
            ? "   (rate curve not yet measured — a requested speed is approximate)"
            : "";

        return $"{rate} Hz{calibration}";
    }

    /// <summary>
    /// The half of Phase 6's latency criterion this process can see. The other
    /// half — press → acknowledge — was measured at 28 ms in Phase 3 and belongs
    /// to the daemon. Two numbers that can each be wrong on their own beat one
    /// number nothing can check.
    /// </summary>
    private string Latency() => double.IsNaN(_reader.LastPaintLatencyMs)
        ? "nothing has been read yet this session"
        : $"{_reader.LastPaintLatencyMs:F1} ms (last utterance)";
}

/// <summary>What this is and how it is driven.</summary>
public sealed class AboutTab : UserControl
{
    /// <summary>
    /// Kept in step with the Windows Control Panel's About tab, deliberately:
    /// two products out of one repository, and a user who reads one of them
    /// should not learn something different from the other. What differs between
    /// the two screens is only what is genuinely different — how the engine is
    /// hosted, and which GPU providers exist on that platform.
    ///
    /// <para>What is IN FORCE lives on the Status tab, which asks the daemon.
    /// This screen says what the product is, and it must not paraphrase a live
    /// value: an About tab claiming "CUDA" while the machine is on battery would
    /// be wrong in exactly the way the provider work exists to prevent.</para>
    /// </summary>
    public AboutTab()
    {
        string version = AppVersion.Current();

        Content = new ScrollViewer
        {
            Content = Ui.Page(
                new TextBlock { Text = "VibeSuperTonic", FontSize = 20, FontWeight = FontWeight.SemiBold },
                Ui.Body($"""
                    Reads what you select, out loud, in a neural voice that runs entirely on
                    this machine. Nothing is sent anywhere.

                    window      {version}

                    Select text anywhere and press the hotkey. The engine loads itself on the
                    first press and stays resident afterwards; nothing starts at login unless
                    you ran ./install.sh --autostart.

                    This window is a client. Everything it does, `vst-ctl` does too — and
                    the tray icon belongs to the engine, so it is there whether this window
                    is open or not.

                    SPEED. The engine measures this machine and uses what it measured:
                    `vst-ctl benchmark`, or the button on the Tune tab, tries every thread
                    count worth trying and keeps the whole table in data/benchmark.json. It
                    applies to the next thing you ask it to read — no restart.

                    An NVIDIA GPU can do the work instead, and on the machine this was
                    developed on it takes the wait before the first word from 802 ms to
                    77 ms. It is not in the download: run ./install-gpu.sh once, which
                    fetches about 3.1 GB, then benchmark again. An Intel GPU can too, through
                    ./install-openvino.sh (about 64 MB; not yet measured on Intel hardware).
                    Any other GPU with a Vulkan driver, AMD above all, can through
                    ./install-webgpu.sh (about 25 MB; needs libvulkan1 and a Vulkan driver,
                    not yet measured on AMD hardware), and the Status tab points an AMD
                    machine at it. ON BATTERY THE ENGINE STAYS
                    ON THE CPU — a discrete GPU is the difference between a laptop that
                    lasts an afternoon and one that does not — unless you set GpuOnBattery.
                    The Status tab says which is in force and why.

                    LICENCES. The program's own source is MIT. The Linux packages (since
                    0.2.11) are GPL-3.0-or-later as a whole, because they include espeak-ng;
                    see LICENSE-PHONEMIZER.txt. Linux packages also include the Apache-2.0
                    polyg2p G2P library for BlueTTS (see LICENSE-POLYG2P.txt). No voice models
                    are shipped in the package: Supertonic downloads on first run under
                    Supertone's OpenRAIL-M licence (LICENSE-MODELS.txt), Piper voices each
                    carry their own licence, Kokoro 82M and Phonon 31M download on demand
                    under Apache-2.0, and BlueTTS V3 downloads on demand (MIT acoustic graphs,
                    OpenRAIL-M vocoder, CC BY 4.0 voices, optional Apache-2.0 / CC BY 4.0
                    RenikudPlus Hebrew G2P) — all shown to you before download in the Voices tab.

                    https://github.com/Hananel-Hazan/VibeSuperTonic
                    """))
        };
    }
}
