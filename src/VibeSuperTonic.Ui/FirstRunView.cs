using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The screen a fresh install opens on: choose a starter TTS engine &amp; voice,
/// review its licence, install via the daemon's <see cref="RequestVerb.VoiceInstall"/>
/// pipeline, and learn the global hotkeys.
///
/// <para><b>Triggered on "no models present", never on a marker file.</b> The
/// daemon already makes exactly that check, it is self-healing if the folder is
/// copied to another machine, and it needs no write — which matters on a
/// read-only data directory.</para>
/// </summary>
public sealed class FirstRunView : UserControl
{
    internal sealed record StarterVoiceChoice(
        string EngineKey,
        string EngineName,
        string VoiceId,
        string VoiceLabel,
        string ApproxSize,
        string LicenceShort,
        string LicenceTerms,
        string LicenceUrl,
        string Summary,
        string ConsentPrompt)
    {
        public override string ToString() => $"{EngineName} — {VoiceLabel} ({LicenceShort}, {ApproxSize})";
    }

    internal static readonly IReadOnlyList<StarterVoiceChoice> StarterChoices =
    [
        new(
            EngineKey: "kokoro",
            EngineName: "Kokoro 82M",
            VoiceId: "kokoro:af_heart",
            VoiceLabel: "af_heart (English US)",
            ApproxSize: "~90 MB INT8 / ~320 MB FP32",
            LicenceShort: "Apache-2.0",
            LicenceTerms: "Apache-2.0 (Kokoro 82M v1.0 & Misaki dictionaries)",
            LicenceUrl: "https://huggingface.co/onnx-community/Kokoro-82M-v1.0-ONNX-timestamped",
            Summary: "Fast, natural English and multilingual neural TTS under the permissive Apache-2.0 licence.",
            ConsentPrompt: "I accept the Apache-2.0 licence for Kokoro 82M"),
        new(
            EngineKey: "phonon",
            EngineName: "Phonon 31M",
            VoiceId: "phonon:default",
            VoiceLabel: "default — Marlowe (English)",
            ApproxSize: "~83 MB INT8",
            LicenceShort: "Apache-2.0",
            LicenceTerms: "Apache-2.0 (Phonon 31M ONNX & Mimi decoder)",
            LicenceUrl: "https://huggingface.co/onnx-community/phonon-31m-en-ONNX",
            Summary: "Compact streaming-capable English neural TTS under the permissive Apache-2.0 licence.",
            ConsentPrompt: "I accept the Apache-2.0 licence for Phonon 31M"),
        new(
            EngineKey: "piper",
            EngineName: "Piper",
            VoiceId: "piper:en_US-joe-medium",
            VoiceLabel: "en_US-joe-medium (English US)",
            ApproxSize: "~64 MB",
            LicenceShort: "Phonikud / MIT / CC-BY / CC0",
            LicenceTerms: "CC0 / MIT / CC-BY per-voice catalog (Hebrew Phonikud uses MIT ONNX + CC BY 4.0 rules)",
            LicenceUrl: "https://huggingface.co/rhasspy/piper-voices",
            Summary: "Lightweight VITS voices across dozens of languages; each catalog entry carries its own licence.",
            ConsentPrompt: "I accept the Piper starter voice licence (CC0 / MIT / CC-BY)"),
        new(
            EngineKey: "bluetts",
            EngineName: "BlueTTS V3",
            VoiceId: "bluetts:adam",
            VoiceLabel: "adam (English & multilingual)",
            ApproxSize: "~200 MB INT8",
            LicenceShort: "MIT / OpenRAIL-M / CC BY 4.0",
            LicenceTerms: "MIT (acoustic model) + OpenRAIL-M (vocoder) + CC BY 4.0 (voices)",
            LicenceUrl: "https://huggingface.co/notmax123/BlueV3-onnx",
            Summary: "Multilingual flow-matching TTS with optional Hebrew Phonikud/RenikudPlus G2P and voice cloning.",
            ConsentPrompt: "I accept the BlueTTS V3 licences (MIT acoustic / OpenRAIL-M vocoder / CC BY 4.0 voices)"),
        new(
            EngineKey: "supertonic",
            EngineName: "Supertonic 3",
            VoiceId: "supertonic:M1",
            VoiceLabel: "M1 (32 languages)",
            ApproxSize: "~400 MB",
            LicenceShort: "OpenRAIL-M",
            LicenceTerms: "Supertone OpenRAIL-M",
            LicenceUrl: "https://huggingface.co/Supertone/supertonic-3",
            Summary: "Supertone's 32-language neural TTS distributed under Supertone's OpenRAIL-M licence.",
            ConsentPrompt: "I accept Supertone's OpenRAIL-M licence for the Supertonic 3 models"),
    ];

    private readonly DaemonClient? _client;
    private readonly string _modelsRoot;

    private readonly ComboBox _enginePicker;
    private readonly TextBlock _licenceDetail = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private readonly SelectableTextBlock _licenceUrl = Controls.Ui.SelectableReadOnly("");
    private readonly CheckBox _accept;
    private readonly Controls.WrappingTextBlock _acceptLabel;
    private readonly Button _download;
    private readonly Button _skipToVoices;
    private readonly SelectableTextBlock _log = Controls.Ui.SelectableReadOnly("");
    private readonly ScrollViewer _logScroller;
    private bool _installing;

    internal DaemonClient? ClientForTest => _client;
    internal ComboBox EnginePickerForTest => _enginePicker;
    internal CheckBox AcceptCheckBoxForTest => _accept;
    internal Button DownloadButtonForTest => _download;
    internal Button SkipToVoicesButtonForTest => _skipToVoices;
    internal SelectableTextBlock LogTextForTest => _log;

    /// <summary>Raised once a starter voice is installed on disk, so the window can become the Reader.</summary>
    public event Action? Completed;

    /// <summary>Raised when the user skips onboarding here to browse the full Voices tab catalog instead.</summary>
    public event Action? SkipToVoicesRequested;

    /// <param name="programRoot">Where shipped manifests/catalogs live beside the binaries.</param>
    /// <param name="storeRoot">Where user-downloaded models and data are written.</param>
    /// <param name="modelsRoot">Shown to the user, so they know what directory holds downloaded voices.</param>
    public FirstRunView(string programRoot, string storeRoot, string modelsRoot)
        : this(programRoot, storeRoot, modelsRoot, client: null)
    {
    }

    public FirstRunView(string programRoot, string storeRoot, string modelsRoot, DaemonClient? client)
    {
        _ = programRoot;
        _ = storeRoot;
        _modelsRoot = modelsRoot;
        _client = client;

        _enginePicker = new ComboBox
        {
            ItemsSource = StarterChoices,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 220,
            MaxWidth = 340,
            ItemTemplate = new FuncDataTemplate<StarterVoiceChoice>((c, _) => new TextBlock
            {
                Text = c?.ToString() ?? "",
                TextTrimming = TextTrimming.CharacterEllipsis,
            }),
        };
        AutomationProperties.SetName(_enginePicker, "Starter TTS engine and voice");

        _accept = Controls.Ui.CheckBox(StarterChoices[0].ConsentPrompt);
        _acceptLabel = (Controls.WrappingTextBlock)_accept.Content!;

        _download = new Button
        {
            IsEnabled = false,
            Margin = new Thickness(0, 2, 8, 2),
        };

        _skipToVoices = new Button
        {
            Content = "Skip Supertonic — choose open-licence voices (MIT / Apache 2.0)…",
            Margin = new Thickness(0, 2, 0, 2),
        };
        AutomationProperties.SetName(_skipToVoices, "Skip Supertonic download and open the Voices tab");
        AutomationProperties.SetName(_licenceUrl, "Selected engine licence URL");
        AutomationProperties.SetName(_log, "Starter voice download progress");

        _enginePicker.SelectionChanged += (_, _) =>
        {
            if (_installing) return;
            UpdateSelectedEngineUi(resetConsent: true);
        };

        _accept.IsCheckedChanged += (_, _) =>
        {
            if (!_installing)
                _download.IsEnabled = _accept.IsChecked == true;
        };

        _download.Click += async (_, _) => await InstallSelectedAsync();
        _skipToVoices.Click += (_, _) => SkipToVoicesRequested?.Invoke();

        _logScroller = new ScrollViewer { Content = _log, Height = 180 };

        UpdateSelectedEngineUi(resetConsent: false);

        var actionBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { _download, _skipToVoices },
        };

        Content = new ScrollViewer
        {
            Content = Controls.Ui.Page(
                new TextBlock { Text = "VibeSuperTonic", FontSize = 22, FontWeight = FontWeight.SemiBold },
                new TextBlock
                {
                    Text = "Select text anywhere and press a key; this reads it aloud.",
                    Opacity = 0.8,
                    TextWrapping = TextWrapping.Wrap,
                },

                Section("The hotkeys", """
                    Ctrl + `            read what is selected now, interrupting anything playing
                    Ctrl + Shift + `    stop (Ctrl + ~ on KDE)
                    Ctrl + Alt + `      pause or resume
                    Ctrl + Alt + =      faster (+10%)
                    Ctrl + Alt + -      slower (-10%)
                    Ctrl + Alt + PgDn   next sentence
                    Ctrl + Alt + PgUp   previous sentence
                    Ctrl + Alt + ~      read the clipboard

                    The reading key never means stop. Pressing it while something is being read
                    starts the new selection, which is the obvious thing and saves a press; that
                    is only safe because stop has a key of its own.
                    """),

                Section("Nothing starts at login by default", """
                    The engine loads itself on the first press and stays resident afterwards, so
                    the first press of a session waits a moment for the model and the rest do not.
                    By default there is no autostart entry and no tray icon until then (pass
                    --autostart to install.sh to start the engine at login).

                    Everything this window does, `vst-ctl` also does — and the tray menu's last
                    item releases the engine's memory without disabling anything: the next press
                    brings it straight back.
                    """),

                Section("The voices", $"""
                    No voice models are bundled with VibeSuperTonic. Choose any starter engine below —
                    Kokoro 82M (Apache-2.0), Phonon 31M (Apache-2.0), Piper (Phonikud / MIT / CC-BY),
                    BlueTTS V3 (MIT / OpenRAIL-M / CC BY 4.0), or Supertonic 3 (OpenRAIL-M) — or open
                    the Voices tab to browse the full catalog.

                    Downloads are saved into {_modelsRoot} and verified against pinned SHA-256 hashes.
                    """),

                Controls.Ui.FormRow(
                    "Starter engine & voice",
                    _enginePicker,
                    "Pick any engine to start with; you can add or switch voices later in the Voices tab."),
                _licenceDetail,
                _licenceUrl,
                _accept,
                actionBar,
                _logScroller),
        };
    }

    private StarterVoiceChoice CurrentChoice =>
        _enginePicker.SelectedItem as StarterVoiceChoice ?? StarterChoices[0];

    private void UpdateSelectedEngineUi(bool resetConsent)
    {
        var choice = CurrentChoice;
        _licenceDetail.Text = $"{choice.Summary}\n"
                            + $"Voice: {choice.VoiceId} · Size: {choice.ApproxSize} · Licence: {choice.LicenceTerms}\n"
                            + $"Install location: {_modelsRoot}";
        _licenceUrl.Text = choice.LicenceUrl;
        _acceptLabel.Text = choice.ConsentPrompt;
        AutomationProperties.SetName(_accept, choice.ConsentPrompt);
        if (resetConsent)
            _accept.IsChecked = false;
        _download.Content = $"Download {choice.EngineName} starter ({choice.ApproxSize})";
        _download.IsEnabled = _accept.IsChecked == true;
    }

    private static Control Section(string heading, string body) => new StackPanel
    {
        Spacing = 4,
        Margin = new Thickness(0, 8, 0, 0),
        Children =
        {
            new TextBlock { Text = heading, FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 },
        },
    };

    private async Task InstallSelectedAsync()
    {
        var choice = CurrentChoice;
        if (_accept.IsChecked != true)
        {
            Write("Please accept the selected voice's licence first.");
            return;
        }

        if (_client is null)
        {
            Write("Daemon connection is not available yet. Start the engine or open the Voices tab once connected.");
            return;
        }

        _installing = true;
        _download.IsEnabled = false;
        _enginePicker.IsEnabled = false;
        _accept.IsEnabled = false;
        _skipToVoices.IsEnabled = false;

        Write($"Requesting {choice.VoiceId} ({choice.ApproxSize}) from daemon…");
        string? lastProgressLine = null;

        try
        {
            var final = await _client.SendStreamingAsync(
                new Request
                {
                    Verb = RequestVerb.VoiceInstall,
                    Voice = choice.VoiceId,
                    AcceptLicence = true,
                },
                reply =>
                {
                    if (reply.VoiceProgress is not { } vp) return;
                    string? line = FormatProgress(vp);
                    if (line is null || string.Equals(line, lastProgressLine, StringComparison.Ordinal))
                        return;
                    lastProgressLine = line;
                    Write(line);
                });

            if (final is null)
            {
                Write("The daemon is offline or did not answer. Start the engine (or use the Voices tab once connected) and try again.");
                return;
            }

            if (!final.Ok)
            {
                Write(final.Error ?? $"Could not install {choice.VoiceId}.");
                return;
            }

            Write(final.Voice?.Message ?? $"Installed {choice.VoiceId}.");
            if (!string.IsNullOrWhiteSpace(final.Notice))
                Write(final.Notice);
            Write("");
            Write("Done. Press Ctrl + ` with something selected.");
            Completed?.Invoke();
        }
        catch (Exception ex)
        {
            Write($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _installing = false;
            _enginePicker.IsEnabled = true;
            _accept.IsEnabled = true;
            _skipToVoices.IsEnabled = true;
            _download.IsEnabled = _accept.IsChecked == true;
        }
    }

    private static string? FormatProgress(VoiceProgress vp)
    {
        if (!string.IsNullOrWhiteSpace(vp.Message))
            return vp.Message;
        if (vp.BytesTotal > 0)
        {
            double pct = 100.0 * vp.BytesReceived / vp.BytesTotal;
            string file = string.IsNullOrWhiteSpace(vp.File) ? vp.VoiceId : vp.File;
            return $"{file}: {vp.BytesReceived / (1024.0 * 1024.0):F1} / {vp.BytesTotal / (1024.0 * 1024.0):F1} MB ({pct:F0}%)";
        }
        return null;
    }

    private void Write(string line) => Dispatcher.UIThread.Post(() =>
    {
        _log.Text = _log.Text is { Length: > 0 } existing ? $"{existing}\n{line}" : line;
        _logScroller.ScrollToEnd();
    });
}
