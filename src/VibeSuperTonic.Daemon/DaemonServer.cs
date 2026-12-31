using System.Collections.Concurrent;
using System.Net.Sockets;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Onnx.Shared.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Thin daemon coordinator wiring IPC, event broadcasting, utterance launch,
/// rendering, voice catalog management, benchmarking, and status/update services.
/// </summary>
public sealed class DaemonServer : IDisposable
{
    private readonly DaemonOptions _options;
    private readonly HostConfig _config;
    private readonly ISynthesizer _synth;
    private readonly SpeechSession _session;
    private readonly EngineRegistry? _engines;
    private readonly object _utteranceGate = new();
    private readonly object _configGate = new();
    private readonly ConcurrentDictionary<Task, byte> _activePreloads = new();

    private readonly IpcListener _ipc;
    private readonly EventBroadcaster _events;
    private readonly UtteranceCoordinator _utterance;
    private readonly RenderService _render;
    private readonly VoiceCatalogService _voices;
    private readonly BenchmarkService _benchmark;
    private readonly DaemonStatusService _status;

    internal const int DefaultMaxRequestChars = IpcListener.DefaultMaxRequestChars;
    internal const int MaxSubscriberLineChars = IpcListener.MaxSubscriberLineChars;
    internal const int MaxRenderSilenceMs = RenderService.MaxRenderSilenceMs;

    public DaemonServer(
        DaemonOptions options,
        HostConfig config,
        ISynthesizer synth,
        SpeechSession session,
        ISelectionSource? selection = null,
        LazyAudioSink? sink = null,
        EngineRegistry? engines = null,
        InstallCheck? installCheck = null,
        DiagnosticsTracker? diagnostics = null,
        Func<int>? auxiliaryCpuThreads = null,
        Func<VoiceEngine, IReadOnlyList<string>>? sweepableGpuProviders = null)
    {
        _options = options;
        _config = config;
        _synth = synth;
        _session = session;
        _engines = engines;

        var diag = diagnostics ?? new DiagnosticsTracker();
        var selectionSource = selection ?? new NullSelectionSource();

        _status = new DaemonStatusService(
            options, config, session, engines, installCheck, diag, _utteranceGate, _configGate);

        _events = new EventBroadcaster(
            DaemonLog.Write,
            onBeforeBroadcast: e =>
            {
                _utterance!.HandleSessionStateChanged(e);
                _status.RecordSessionDiagnostics(e);
            });

        _ipc = new IpcListener(
            _events,
            Handle,
            (w, s, req, ct) => _render!.RenderAsync(w, s, req, ct),
            (w, req, ct) => _benchmark!.BenchmarkAsync(w, req, ct),
            (w, req, ct) => _voices!.VoiceInstallAsync(w, req, ct),
            (w, req, ct) => _voices!.VoiceCloneAsync(w, req, ct),
            (req, ct) => _status.UpdateCheckAsync(req, ct),
            (w, req, ct) => _status.UpdateApplyAsync(w, req, ct),
            () => _status.ShortcutsConfigureHandler,
            () => _status.Snapshot(),
            DaemonStatusService.SteppedAsidePath,
            () => _utterance!.AdvanceEpochAndClearLoading(),
            DaemonLog.Write,
            startWatchers: serving =>
            {
                _ = _status.WatchForUpdateAsync(serving);
                _ = _status.WatchForGitHubUpdateAsync(serving);
            },
            getDrainTasks: () => _activePreloads.Keys.ToArray());

        _utterance = new UtteranceCoordinator(
            options, config, session, selectionSource, sink, engines,
            _ipc.ClientDisplay, _status, _utteranceGate, _configGate);

        _render = new RenderService(
            options, config, session, engines, _status, _utteranceGate, _configGate,
            () => _utterance.MarkUtteranceStarted());

        _benchmark = new BenchmarkService(
            options, config, session, engines, sweepableGpuProviders, _status, _utteranceGate, _configGate);

        _voices = new VoiceCatalogService(
            config, session, engines, auxiliaryCpuThreads, _status, _utteranceGate, _configGate,
            () => _benchmark.IsBenchmarking,
            () => _benchmark.IsSweepActive,
            () => _benchmark.ActiveBenchmarkVoice,
            () => _utterance.LoadingSlotSnapshot);

        _status.BindRuntimeCallbacks(
            isModelLoaded: () => _utterance.ModelLoaded,
            getRateSteps: () => _utterance.RateStepsNow(),
            advanceEpochAndClearLoading: () => _utterance.AdvanceEpochAndClearLoading(),
            emitSessionEvent: _events.OnSessionEvent,
            requestShutdown: _ipc.RequestShutdown);

        _session.Emitted += OnSessionEvent;
    }

    internal long UtteranceEpoch => _utterance.UtteranceEpoch;
    public bool UiAttached => _events.UiAttached;
    public bool IsOwnUiPid(int pid) => _events.IsOwnUiPid(pid);
    public bool UiFocused => _events.UiFocused;
    public ClientDisplay ClientDisplay => _ipc.ClientDisplay;
    public string? PendingRestartAppImage => _status.PendingRestartAppImage;
    internal double CurrentRateScale => _utterance.CurrentRateScale;

    public bool IsBusyForUpdate =>
        _session.State != SpeechState.Idle
        || _voices.IsInstalling
        || _benchmark.IsBenchmarking
        || _utterance.IsLoading;

    internal int MaxRequestChars
    {
        get => _ipc.MaxRequestChars;
        set => _ipc.MaxRequestChars = value;
    }

    internal Func<Socket, CancellationToken, ValueTask<Socket>> Accept
    {
        get => _ipc.Accept;
        set => _ipc.Accept = value;
    }

    internal AppUpdateService? UpdateService
    {
        get => _status.UpdateService;
        set => _status.UpdateService = value;
    }

    public Func<string>? TrayStatus
    {
        get => _status.TrayStatus;
        set => _status.TrayStatus = value;
    }

    public Func<ShortcutsPayload>? ShortcutsStatus
    {
        get => _status.ShortcutsStatus;
        set => _status.ShortcutsStatus = value;
    }

    public Func<string?, Task<Response>>? ShortcutsConfigureHandler
    {
        get => _status.ShortcutsConfigureHandler;
        set => _status.ShortcutsConfigureHandler = value;
    }

    public Action<EarconKind>? EarconPlayer
    {
        get => _status.EarconPlayer;
        set => _status.EarconPlayer = value;
    }

    internal Func<string, string, string, string, int, CancellationToken, BlueTtsVoiceCloner.CloneResult>? VoiceCloneRunner
    {
        get => _voices.VoiceCloneRunner;
        set => _voices.VoiceCloneRunner = value;
    }

    public event Action<int>? UpdatePending
    {
        add => _status.UpdatePending += value;
        remove => _status.UpdatePending -= value;
    }

    public event Action? UiAttachedChanged
    {
        add => _events.UiAttachedChanged += value;
        remove => _events.UiAttachedChanged -= value;
    }

    public event Action? ConfigReloaded
    {
        add => _status.ConfigReloaded += value;
        remove => _status.ConfigReloaded -= value;
    }

    public event Action<UpdateCheckResult>? GitHubUpdateAvailable
    {
        add => _status.GitHubUpdateAvailable += value;
        remove => _status.GitHubUpdateAvailable -= value;
    }

    internal void RunStartupSelection()
    {
        try
        {
            if (_utterance.UtteranceStarted || _session.State != SpeechState.Idle) return;
            if (_engines is { } engines)
            {
                string startupVoice;
                lock (_configGate)
                    startupVoice = EngineRegistry.StartupVoice(DaemonStatusService.NonBlank(_options.VoiceOverride), _config);
                if (_utterance.UtteranceStarted || _session.State != SpeechState.Idle) return;
                if (engines.SelectAtStartup(
                        startupVoice,
                        () => _utterance.UtteranceStarted || _session.State != SpeechState.Idle) is { Error: { } engineError })
                    DaemonLog.Write($"engine: {engineError}");
            }
        }
        catch (Exception ex)
        {
            DaemonLog.Write($"engine: startup selection failed, the first press selects instead: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Bind() => _ipc.Bind();
    public Task RunAsync(CancellationToken token) => _ipc.RunAsync(token);
    public Response Invoke(Request request) => Handle(request);
    public void ApplyUpdate() => _status.ApplyUpdate();
    public void ScheduleAppImageRestart(string appImagePath) => _status.ScheduleAppImageRestart(appImagePath);
    public void ApplyGitHubUpdate() => _status.ApplyGitHubUpdate();
    public void RaiseWindow() => _events.RaiseWindow();

    internal int ResolveVoiceCloneThreads() => _voices.ResolveVoiceCloneThreads();
    internal void SetCatalogForTest(PiperCatalog catalog) => _voices.SetCatalogForTest(catalog);
    internal void SetKokoroCatalogForTest(KokoroCatalog? catalog) => _voices.SetKokoroCatalogForTest(catalog);
    internal void SetPhononCatalogForTest(PhononCatalog? catalog) => _voices.SetPhononCatalogForTest(catalog);
    internal void SetBlueTtsCatalogForTest(BlueTtsCatalog? catalog) => _voices.SetBlueTtsCatalogForTest(catalog);
    internal void SetSupertonicManifestForTest(Manifest? manifest) => _voices.SetSupertonicManifestForTest(manifest);

    internal static void AppendSyntheticInstalledVoices(
        HostConfig config, List<VoiceEntry> installed, VoiceEngine engine, string folder,
        string[] voicePatterns, string licenceName, string licenceClass,
        VoiceId def, VoiceEngine defEngine, HashSet<string>? alreadyAdded = null) =>
        VoiceCatalogService.AppendSyntheticInstalledVoices(
            config, installed, engine, folder, voicePatterns, licenceName, licenceClass, def, defEngine, alreadyAdded);

    internal static int? SentenceTarget(string text, int? position, bool idle, int skip) =>
        UtteranceCoordinator.SentenceTarget(text, position, idle, skip);

    internal static List<int> SentenceStarts(string text) =>
        UtteranceCoordinator.SentenceStarts(text);

    internal static List<RenderStep> PlanRender(
        HostConfig config, IReadOnlyList<SsmlFragment> fragments, SpeechSessionOptions options, Request request) =>
        RenderService.PlanRender(config, fragments, options, request);

    internal static List<RenderStep> PlanRender(
        HostConfig config, IReadOnlyList<SsmlFragment> fragments, SpeechSessionOptions options,
        Request request, out string? fallbackNotice) =>
        RenderService.PlanRender(config, fragments, options, request, out fallbackNotice);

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

    private Response Handle(Request request) => request.Verb switch
    {
        RequestVerb.Toggle => _utterance.Toggle(request),
        RequestVerb.Speak => _utterance.Speak(request),
        RequestVerb.Read => _utterance.ReadSelection(request),
        RequestVerb.Seek => _utterance.Seek(request),
        RequestVerb.Stop => _utterance.Stop(),
        RequestVerb.Pause => _utterance.Pause(),
        RequestVerb.Resume => _utterance.Resume(),
        RequestVerb.PauseToggle => _utterance.PauseToggle(),
        RequestVerb.Rate => _utterance.StepRate(request),
        RequestVerb.Status => new Response { Ok = true, Status = _status.Snapshot() },
        RequestVerb.Reload => new Response { Ok = true, Notice = _status.RefreshConfig(force: true) },
        RequestVerb.Config => ConfigResponse(),
        RequestVerb.Diagnostics => new Response
        {
            Ok = true,
            Diagnostics = _status.DiagnosticsSnapshot(includeSnippet: request.Text == Protocol.DiagnosticsSnippet),
        },
        RequestVerb.Shortcuts => _status.Shortcuts(),
        RequestVerb.ShortcutsConfigure => _status.ShortcutsConfigureSync(request),
        RequestVerb.Voices => _voices.Voices(),
        RequestVerb.VoiceRemove => _voices.VoiceRemove(request),
        RequestVerb.Hygiene => _status.Hygiene(request),
        RequestVerb.UpdateCheck => Response.Fail("update check is asynchronous and must be sent over a connection"),
        RequestVerb.UpdateApply => Response.Fail("update apply streams progress and must be sent over a connection"),
        RequestVerb.Render => Response.Fail("render streams audio and must be sent over a connection"),
        RequestVerb.VoiceInstall => Response.Fail("voice install streams progress and must be sent over a connection"),
        RequestVerb.VoiceClone => Response.Fail("voice clone streams progress and must be sent over a connection"),
        RequestVerb.Shutdown => ShutdownDirect(),
        _ => Response.Fail($"unsupported verb {request.Verb}"),
    };

    private Response ConfigResponse()
    {
        _status.RefreshConfig(force: false);
        return new Response { Ok = true, Config = _status.ConfigSnapshot() };
    }

    private Response ShutdownDirect()
    {
        _ipc.RequestShutdown();
        return Response.Success();
    }

    private void OnSessionEvent(SessionEvent e) => _events.OnSessionEvent(e);

    public async Task PreloadAsync(CancellationToken token)
    {
        var preloadDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activePreloads.TryAdd(preloadDone.Task, 0);
        try
        {
            await _synth.PreloadAsync(token);
            _utterance.ModelLoaded = true;
            DaemonLog.Write("model preloaded");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DaemonLog.Write($"preload failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _activePreloads.TryRemove(preloadDone.Task, out _);
            preloadDone.TrySetResult();
        }
    }

    public async Task PreloadActiveIfInstalledAsync(CancellationToken token)
    {
        VoiceEngine active = _engines?.ActiveEngine ?? _config.ResolveEngine(_status.EffectiveVoice);
        if (EngineCapabilities.ForOrNull(active) is not { } desc) return;
        if (!new StampCachedVoiceStore(_config.ModelsRoot, desc).HasModel) return;
        await PreloadAsync(token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _session.Emitted -= OnSessionEvent;
        _session.Dispose();
        _ipc.Dispose();
    }
}

public sealed record DaemonOptions(
    string? VoiceOverride = null,
    string? LanguageOverride = null,
    string Version = "unknown");

internal interface IClipboardCapture
{
    SelectionResult CaptureClipboard(string? display);
}
