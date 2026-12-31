using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Voice catalog listing, install, BlueTTS cloning, removal, and measurement-state
/// reconciliation across all engines via <see cref="IVoiceCatalogProvider"/>.
/// </summary>
internal sealed class VoiceCatalogService(
    HostConfig config, SpeechSession session, EngineRegistry? engines, Func<int>? auxiliaryCpuThreads,
    DaemonStatusService status, object utteranceGate, object configGate, Func<bool> isBenchmarking,
    Func<bool> isBenchmarkSweepActive, Func<string?> getActiveBenchmarkVoice, Func<string?> getLoadingSlotSnapshot)
{
    private readonly object _catalogGate = new();
    private PiperCatalog? _catalog;
    private KokoroCatalog? _kokoroCatalog;
    private PhononCatalog? _phononCatalog;
    private BlueTtsCatalog? _blueTtsCatalog;
    private Manifest? _supertonicManifest;
    private bool _catalogLoaded, _kokoroCatalogLoaded, _phononCatalogLoaded, _blueTtsCatalogLoaded, _supertonicManifestLoaded;
    private IVoiceCatalogProvider[]? _catalogProvidersOrdered;
    private Dictionary<VoiceEngine, IVoiceCatalogProvider>? _catalogProvidersByEngine;
    private SupertonicCatalogProvider? _supertonicCatalogProvider;
    private BlueTtsCatalogProvider? _blueTtsCatalogProvider;
    private int _installing;

    internal bool IsInstalling => Volatile.Read(ref _installing) != 0;
    internal Func<string, string, string, string, int, CancellationToken, BlueTtsVoiceCloner.CloneResult>? VoiceCloneRunner { get; set; }

    internal void SetCatalogForTest(PiperCatalog catalog) => SetCatalog(ref _catalog, ref _catalogLoaded, catalog);
    internal void SetKokoroCatalogForTest(KokoroCatalog? catalog) => SetCatalog(ref _kokoroCatalog, ref _kokoroCatalogLoaded, catalog);
    internal void SetPhononCatalogForTest(PhononCatalog? catalog) => SetCatalog(ref _phononCatalog, ref _phononCatalogLoaded, catalog);
    internal void SetBlueTtsCatalogForTest(BlueTtsCatalog? catalog) => SetCatalog(ref _blueTtsCatalog, ref _blueTtsCatalogLoaded, catalog);
    internal void SetSupertonicManifestForTest(Manifest? manifest) => SetCatalog(ref _supertonicManifest, ref _supertonicManifestLoaded, manifest);

    private T? LoadCatalog<T>(ref T? field, ref bool loaded, Func<string, T?> loader) where T : class
    {
        lock (_catalogGate) { if (loaded) return field; field = loader(LinuxDataPaths.BaseDir); loaded = true; return field; }
    }

    private void SetCatalog<T>(ref T? field, ref bool loaded, T? value) where T : class
    {
        lock (_catalogGate) { field = value; loaded = true; }
    }

    private PiperCatalog? Catalog() => LoadCatalog(ref _catalog, ref _catalogLoaded, PiperCatalog.TryLoad);
    private KokoroCatalog? KokoroCatalogInstance() => LoadCatalog(ref _kokoroCatalog, ref _kokoroCatalogLoaded, KokoroCatalog.TryLoad);
    private PhononCatalog? PhononCatalogInstance() => LoadCatalog(ref _phononCatalog, ref _phononCatalogLoaded, PhononCatalog.TryLoad);
    private BlueTtsCatalog? BlueTtsCatalogInstance() => LoadCatalog(ref _blueTtsCatalog, ref _blueTtsCatalogLoaded, BlueTtsCatalog.TryLoad);
    private Manifest? SupertonicManifestInstance() => LoadCatalog(ref _supertonicManifest, ref _supertonicManifestLoaded, Manifest.TryLoad);

    private void EnsureCatalogProviders()
    {
        if (_catalogProvidersOrdered is not null) return;
        lock (_catalogGate)
        {
            if (_catalogProvidersOrdered is not null) return;
            _supertonicCatalogProvider = new SupertonicCatalogProvider(SupertonicManifestInstance);
            _blueTtsCatalogProvider = new BlueTtsCatalogProvider(BlueTtsCatalogInstance);
            _catalogProvidersOrdered =
            [
                _supertonicCatalogProvider,
                new PiperCatalogProvider(Catalog),
                new KokoroCatalogProvider(KokoroCatalogInstance),
                new PhononCatalogProvider(PhononCatalogInstance),
                _blueTtsCatalogProvider,
            ];
            _catalogProvidersByEngine = _catalogProvidersOrdered.ToDictionary(p => p.Engine);
        }
    }

    internal Response Voices()
    {
        status.RefreshConfig(force: false);
        EnsureCatalogProviders();

        var installed = new List<VoiceEntry>();
        var available = new List<VoiceEntry>();
        var notes = new List<string>();

        string effectiveVoice;
        VoiceEngine defEngine;
        lock (configGate) { effectiveVoice = status.EffectiveVoice; defEngine = config.ResolveEngine(effectiveVoice); }
        var def = VoiceId.Parse(effectiveVoice);

        foreach (var provider in _catalogProvidersOrdered!)
            provider.AppendInstalledAndAvailable(config, def, defEngine, installed, available, notes);

        foreach (var desc in EngineCapabilities.All)
            if (!_catalogProvidersByEngine!.ContainsKey(desc.Engine))
                AppendDescriptorInstalledVoices(config, desc, def, defEngine, installed);

        if (!installed.Any(v => v.IsDefault))
            notes.Add($"the configured default voice '{effectiveVoice}' is not installed — the next press will refuse until another is chosen.");

        ReconcileAndPopulateMeasurementState(installed);

        var catalog = Catalog();
        bool reportBlueTtsPacks = _blueTtsCatalogProvider?.ReportPacks(config) == true;
        return new Response
        {
            Ok = true,
            Voices = new VoicesPayload(
                installed, available, new PiperVoiceInstaller(config.ModelsRoot).StoreRoot,
                catalog?.Source?.Revision, notes.Count > 0 ? notes : null,
                BlueTtsHebrewInstalled: reportBlueTtsPacks ? config.BlueTtsVoices.HasHebrewPack : null,
                BlueTtsClonerInstalled: reportBlueTtsPacks ? config.BlueTtsVoices.HasReferenceEncoder : null),
        };
    }

    private static void AppendDescriptorInstalledVoices(
        HostConfig config, EngineDescriptor desc, VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine, List<VoiceEntry> installed)
    {
        try
        {
            var snap = new StampCachedVoiceStore(config.ModelsRoot, desc).Snapshot();
            if (!snap.HasModel || snap.InstalledVoices.Count == 0) return;

            string langCode = desc.SupportedLanguages.FirstOrDefault() ?? "en";
            foreach (string bare in snap.InstalledVoices)
            {
                var vid = new VoiceId(desc.Engine, bare);
                long bytes = 0;
                if (snap.VoicePaths.TryGetValue(bare, out string? path))
                {
                    try { if (File.Exists(path)) bytes = new FileInfo(path).Length; } catch { }
                }
                bool isDefault = configuredDefaultEngine == desc.Engine
                    && string.Equals(configuredDefault.Bare, bare, StringComparison.OrdinalIgnoreCase);

                installed.Add(new VoiceEntry(
                    Id: vid.ToString(), Engine: desc.Key, Name: bare, Installed: true, IsDefault: isDefault,
                    LanguageCode: langCode, Language: langCode, SampleRate: desc.DefaultSampleRate, Bytes: bytes,
                    Licence: desc.NativeLicenceName, LicenceClass: desc.NativeLicenceClass,
                    EstimatedRamMb: desc.EstimatedRamMb(config.PrecisionFor(vid.ToString()))));
            }
        }
        catch { /* unreadable engine directory is non-fatal */ }
    }

    internal static void AppendSyntheticInstalledVoices(
        HostConfig config, List<VoiceEntry> installed, VoiceEngine engine, string folder,
        string[] voicePatterns, string licenceName, string licenceClass,
        VoiceId def, VoiceEngine defEngine, HashSet<string>? alreadyAdded = null)
    {
        try
        {
            string engineDir = Path.Combine(config.ModelsRoot, folder);
            string voicesDir = Path.Combine(engineDir, "voices");
            if (!Directory.Exists(engineDir) || !Directory.Exists(voicesDir)) return;
            if (!Directory.EnumerateFiles(engineDir, "*.onnx", SearchOption.TopDirectoryOnly).Any()) return;

            var desc = EngineCapabilities.For(engine);
            var seen = alreadyAdded is not null
                ? new HashSet<string>(alreadyAdded, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = voicePatterns
                .SelectMany(p => Directory.EnumerateFiles(voicesDir, p, SearchOption.TopDirectoryOnly))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                string bare = Path.GetFileNameWithoutExtension(file);
                if (!StorePath.IsSafeVoiceId(bare) || !seen.Add(bare)) continue;
                alreadyAdded?.Add(bare);
                var vid = new VoiceId(engine, bare);
                string langCode = engine switch
                {
                    VoiceEngine.Kokoro => HostConfig.KokoroLanguageForVoice(bare),
                    VoiceEngine.BlueTts => "he_IL",
                    _ => "en_US",
                };
                string langDisplay = engine switch
                {
                    VoiceEngine.BlueTts => "Hebrew / English",
                    VoiceEngine.Phonon => "English",
                    _ => langCode,
                };
                bool isDefault = defEngine == engine && string.Equals(def.Bare, bare, StringComparison.OrdinalIgnoreCase);

                installed.Add(new VoiceEntry(
                    Id: vid.ToString(), Engine: desc.Key, Name: bare, Installed: true, IsDefault: isDefault,
                    LanguageCode: langCode, Language: langDisplay, SampleRate: desc.DefaultSampleRate,
                    Bytes: new FileInfo(file).Length, Licence: licenceName, LicenceClass: licenceClass,
                    EstimatedRamMb: desc.EstimatedRamMb(config.PrecisionFor(vid.ToString()))));
            }
        }
        catch { /* unreadable engine directory is non-fatal */ }
    }

    internal async Task VoiceInstallAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        status.RefreshConfig(force: false);
        EnsureCatalogProviders();

        if (string.IsNullOrWhiteSpace(request.Voice)) { await IpcListener.WriteAsync(writer, Response.Fail("voice install needs a voice id")); return; }

        var wanted = VoiceId.Parse(request.Voice);
        IVoiceCatalogProvider? provider;
        if (wanted.Engine != VoiceEngine.Unspecified)
        {
            if (!_catalogProvidersByEngine!.TryGetValue(wanted.Engine, out provider))
            {
                string display = EngineCapabilities.ForOrNull(wanted.Engine)?.DisplayName ?? wanted.Engine.ToString();
                await IpcListener.WriteAsync(writer, Response.Fail($"'{request.Voice.Trim()}' is a {display} voice and cannot be downloaded via voice install."));
                return;
            }
        }
        else
        {
            provider = _catalogProvidersOrdered!.OrderBy(static p => p.LookupPriority)
                .FirstOrDefault(p => p.HasCatalogEntry(wanted.Bare))
                ?? _catalogProvidersByEngine![VoiceEngine.Piper];
        }

        if (!provider.TryPrepareInstall(config, request, wanted.Bare, LinuxDataPaths.BaseDir, out var prepared, out string? prepError) || prepared is null)
        { await IpcListener.WriteAsync(writer, Response.Fail(prepError ?? $"'{wanted.Bare}' is not in the catalog.")); return; }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        { await IpcListener.WriteAsync(writer, Response.Fail("a voice install is already running")); return; }

        try
        {
            var writeLock = new object();
            var log = CreateInstallLogProgress(writer, writeLock, prepared.DisplayId);
            var bytes = CreateInstallByteProgress(writer, writeLock, prepared.DisplayId);
            DaemonLog.Write($"voice install: {prepared.DisplayId} ({FormatBytesShort(prepared.EstimatedBytes)}, {prepared.LicenceSummary})");

            VoiceInstallOutcome outcome;
            try { outcome = await prepared.ExecuteAsync(log, bytes, token); }
            catch (OperationCanceledException)
            {
                DaemonLog.Write($"voice install: {prepared.DisplayId} cancelled");
                IpcListener.WriteLocked(writer, writeLock, Response.Fail($"{prepared.DisplayId} install cancelled"));
                return;
            }

            if (!outcome.Ok)
            {
                DaemonLog.Write($"voice install: {outcome.Message}");
                IpcListener.WriteLocked(writer, writeLock, new Response
                {
                    Ok = false, Error = outcome.Message,
                    Voice = new VoiceActionPayload(outcome.DisplayId, false, outcome.Path, outcome.Message),
                });
                return;
            }

            engines?.InvalidateStores();
            provider.InvalidateStore(config);

            if (!(provider.Engine == VoiceEngine.BlueTts && IsBlueTtsSharedPackBare(prepared.InstalledBare)))
            {
                string canonicalInstalled = MeasurementStateStore.NormalizeVoiceId(VoiceId.For(provider.Engine, prepared.InstalledBare).ToString());
                MeasurementStateStore.TryMarkNeedsMeasurement(MeasurementStateFilePath(), canonicalInstalled, "new_download", out _);
            }

            bool calibrating = outcome.TriggersPostInstall && (engines?.NotifyVoiceInstalled(
                provider.Engine, prepared.InstalledBare, line => DaemonLog.Write($"calibrate: {line}")) ?? false);
            string? notice = outcome.Notice ?? (calibrating
                ? "measuring this voice's rate curve in the background — until it finishes, a requested rate is served by the uncalibrated reciprocal" : null);

            DaemonLog.Write($"voice install: {outcome.Message}" + (calibrating ? "; calibrating" : ""));
            IpcListener.WriteLocked(writer, writeLock, new Response
            {
                Ok = true, Notice = notice,
                Voice = new VoiceActionPayload(outcome.DisplayId, true, outcome.Path, outcome.Message, calibrating),
            });
        }
        finally { Interlocked.Exchange(ref _installing, 0); }
    }

    internal async Task VoiceCloneAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        status.RefreshConfig(force: false);
        if (ValidateCloneRequest(request, out string bare, out string wavPath, out bool needsClonerDownload, out BlueTtsCatalog? catalog) is { } err)
        {
            await IpcListener.WriteAsync(writer, Response.Fail(err));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await IpcListener.WriteAsync(writer, Response.Fail("a voice install or clone is already running"));
            return;
        }

        string qualifiedId = VoiceId.For(VoiceEngine.BlueTts, bare).ToString();
        var writeLock = new object();
        try
        {
            var log = CreateInstallLogProgress(writer, writeLock, qualifiedId);
            var bytes = CreateInstallByteProgress(writer, writeLock, qualifiedId);

            if (needsClonerDownload && catalog is not null)
            {
                DaemonLog.Write($"voice clone: downloading reference_encoder.onnx for {qualifiedId}");
                var dl = await new BlueTtsVoiceInstaller(config.ModelsRoot).InstallClonerAsync(catalog, log, bytes, token);
                if (!dl.Ok)
                {
                    DaemonLog.Write($"voice clone: {dl.Message}");
                    IpcListener.WriteLocked(writer, writeLock, Response.Fail(dl.Message));
                    return;
                }
            }

            log.Report($"Extracting BlueTTS voice style for {qualifiedId} from {Path.GetFileName(wavPath)}…");
            int threads = ResolveVoiceCloneThreads();
            var cloneRunner = VoiceCloneRunner ?? BlueTtsVoiceCloner.CloneFromWav;
            var cloned = await Task.Run(() => cloneRunner(config.ModelsRoot, wavPath, bare, ExecutionProviders.Cpu, threads, token), token);

            engines?.InvalidateStores();
            config.BlueTtsVoices.Invalidate();
            MeasurementStateStore.TryMarkNeedsMeasurement(
                MeasurementStateFilePath(), MeasurementStateStore.NormalizeVoiceId(qualifiedId), "new_clone", out _);

            string msg = $"{qualifiedId} cloned from {Path.GetFileName(wavPath)} ({cloned.SourceDurationSeconds:0.1} s, {cloned.SourceSampleRate / 1000.0:0.#} kHz)";
            DaemonLog.Write($"voice clone: {msg}");
            IpcListener.WriteLocked(writer, writeLock, new Response { Ok = true, Voice = new VoiceActionPayload(qualifiedId, true, cloned.OutputPath, msg) });
        }
        catch (OperationCanceledException) { DaemonLog.Write($"voice clone: {qualifiedId} cancelled"); IpcListener.WriteLocked(writer, writeLock, Response.Fail($"{qualifiedId} voice clone cancelled")); }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidDataException or IOException)
        { DaemonLog.Write($"voice clone: {qualifiedId} failed — {ex.Message}"); IpcListener.WriteLocked(writer, writeLock, Response.Fail(ex.Message)); }
        catch (Exception ex)
        { DaemonLog.Write($"voice clone: {qualifiedId} failed — {ex.GetType().Name}: {ex.Message}"); IpcListener.WriteLocked(writer, writeLock, Response.Fail($"voice clone failed: {ex.Message}")); }
        finally { Interlocked.Exchange(ref _installing, 0); }
    }

    private string? ValidateCloneRequest(
        Request request, out string bare, out string wavPath, out bool needsClonerDownload, out BlueTtsCatalog? catalog)
    {
        bare = ""; wavPath = ""; needsClonerDownload = false; catalog = null;
        if (string.IsNullOrWhiteSpace(request.Voice)) return "voice clone needs a target voice name";

        var wanted = VoiceId.Parse(request.Voice);
        if (wanted.Engine is not (VoiceEngine.Unspecified or VoiceEngine.BlueTts))
            return "offline voice cloning is supported for BlueTTS voices only";

        bare = wanted.Bare.Trim();
        if (!StorePath.IsSafeVoiceId(bare) || IsBlueTtsSharedPackBare(bare))
            return $"'{bare}' is not a valid voice name (use letters, digits, hyphens, or underscores).";
        if (BlueTtsCatalogInstance()?.Find(bare) is not null)
            return $"'{bare}' is a built-in BlueTTS voice name — pick a distinct custom name so the built-in voice is not overwritten.";

        wavPath = request.Text?.Trim() ?? "";
        if (wavPath.Length == 0) return "reference WAV file not found: ''. Supply a local 8–10 s WAV clip.";

        try { BlueTtsVoiceCloner.ValidateReferenceFile(wavPath); }
        catch (FileNotFoundException) { return $"reference WAV file not found: '{wavPath}'. Supply a local 8–10 s WAV clip."; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException) { return ex.Message; }

        if (!config.BlueTtsVoices.HasAnyModel)
            return "BlueTTS core models are not installed yet — install any BlueTTS voice first (e.g. `vst-ctl voice install bluetts:adam --accept-licence`).";

        needsClonerDownload = !BlueTtsAssets.HasReferenceEncoder(config.ModelsRoot);
        if (!needsClonerDownload) return null;

        catalog = BlueTtsCatalogInstance();
        if (catalog is null || !catalog.SharedDependencies.TryGetValue(BlueTtsCatalog.ClonerDependencyId, out var clonerPack))
            return $"no {BlueTtsCatalog.FileName} cloner entry beside {LinuxDataPaths.BaseDir} — cannot download reference_encoder.onnx.";
        if (request.AcceptLicence != true)
        {
            string licUrl = string.IsNullOrWhiteSpace(clonerPack.Licence.Url) ? "" : $" ({clonerPack.Licence.Url})";
            return $"BlueTTS voice cloning requires downloading {clonerPack.Name} ({FormatBytesShort(clonerPack.Bytes)}), " +
                   $"licensed \"{clonerPack.Licence.Name}\"{licUrl}. Re-send with acceptLicence to download it.";
        }
        return null;
    }

    internal int ResolveVoiceCloneThreads()
    {
        if (auxiliaryCpuThreads is { } getThreads) return Math.Max(1, getThreads());
        int maxCpuPercent;
        lock (configGate) maxCpuPercent = config.Settings.MaxCpuPercent;
        return Math.Max(1, CpuBudget.WorkerIntraOpThreads(maxCpuPercent, Environment.ProcessorCount));
    }

    private static InlineProgress<string> CreateInstallLogProgress(StreamWriter writer, object writeLock, string voiceId) =>
        new(line => IpcListener.WriteLocked(writer, writeLock, new Response { Ok = true, VoiceProgress = new VoiceProgress(voiceId, Message: line) }));

    private static InlineProgress<DownloadProgress> CreateInstallByteProgress(StreamWriter writer, object writeLock, string voiceId) =>
        new(p => IpcListener.WriteLocked(writer, writeLock, new Response
        {
            Ok = true,
            VoiceProgress = new VoiceProgress(
                voiceId, Path.GetFileName(p.Path),
                p.OverallBytesTotal > 0 ? p.OverallBytesReceived : p.BytesReceived,
                p.OverallBytesTotal > 0 ? p.OverallBytesTotal : p.BytesTotal),
        }));

    private static string FormatBytesShort(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

    internal Response VoiceRemove(Request request)
    {
        if (string.IsNullOrWhiteSpace(request.Voice)) return Response.Fail("voice remove needs a voice id");

        EnsureCatalogProviders();
        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
            return Response.Fail("a voice install is currently running — wait for it to finish first");

        bool configReloaded = false;
        Response reply;
        try
        {
            lock (utteranceGate)
            {
                status.RefreshConfigLocked(force: false, out configReloaded);

                var wanted = VoiceId.Parse(request.Voice);
                IVoiceCatalogProvider? provider;
                if (wanted.Engine != VoiceEngine.Unspecified)
                {
                    if (!_catalogProvidersByEngine!.TryGetValue(wanted.Engine, out provider))
                    {
                        string display = EngineCapabilities.ForOrNull(wanted.Engine)?.DisplayName ?? wanted.Engine.ToString();
                        return Response.Fail($"'{request.Voice.Trim()}' is a {display} voice and cannot be removed with voice remove.");
                    }
                }
                else
                {
                    provider = _catalogProvidersOrdered!
                        .FirstOrDefault(c => c.Engine != VoiceEngine.Supertonic && c.IsInstalledForRemove(config, wanted.Bare))
                        ?? (_supertonicCatalogProvider!.IsInstalledForRemove(config, wanted.Bare)
                            ? _supertonicCatalogProvider! : _catalogProvidersByEngine![VoiceEngine.Piper]);
                }

                string effectiveVoice;
                VoiceEngine defEngine;
                lock (configGate) { effectiveVoice = status.EffectiveVoice; defEngine = config.ResolveEngine(effectiveVoice); }
                reply = RemoveVoiceLocked(provider, request, VoiceId.Parse(effectiveVoice), defEngine, wanted);
            }
        }
        finally { Interlocked.Exchange(ref _installing, 0); }

        if (configReloaded) status.NotifyConfigReloaded();
        return reply;
    }

    private Response RemoveVoiceLocked(
        IVoiceCatalogProvider provider, Request request, VoiceId def, VoiceEngine defEngine, VoiceId wanted)
    {
        if (!provider.TryResolveInstalledForRemove(config, wanted.Bare, out string canonicalBare, out string displayId, out bool isLastVoice))
            return Response.Fail($"'{displayId}' is not installed");

        if (defEngine == provider.Engine && string.Equals(def.Bare, canonicalBare, StringComparison.OrdinalIgnoreCase) && !(request.Force ?? false))
            return Response.Fail($"'{displayId}' is the configured default voice — choose another voice first, or re-send with force.");

        bool isSharedEngine = provider.Descriptor.StoreLayout != VoiceStoreLayout.PerVoiceSubdir;
        string qualifiedForEngine = VoiceId.For(provider.Engine, canonicalBare).ToString();
        string canonicalTarget = MeasurementStateStore.NormalizeVoiceId(qualifiedForEngine);

        if (isBenchmarking())
        {
            string? benchVoice = getActiveBenchmarkVoice();
            bool benchmarkingThis = !string.IsNullOrWhiteSpace(benchVoice) && string.Equals(benchVoice, canonicalTarget, StringComparison.OrdinalIgnoreCase);
            bool benchmarkingLastShared = isSharedEngine && isLastVoice && !string.IsNullOrWhiteSpace(benchVoice)
                && VoiceId.TryParse(benchVoice, out var benchVid) && benchVid.Engine == provider.Engine;
            if (benchmarkingThis || benchmarkingLastShared)
                return Response.Fail("Cannot remove voice while it is being benchmarked; cancel the benchmark first.");
        }

        bool speaking = engines?.IsRendering(displayId) == true || engines?.IsRendering(qualifiedForEngine) == true
            || (engines?.ActiveEngine == provider.Engine && engines.ActiveVoice is { } sp
                && string.Equals(sp, canonicalBare, StringComparison.OrdinalIgnoreCase) && session.State != SpeechState.Idle)
            || (isSharedEngine && isLastVoice && (engines?.IsEngineRendering(provider.Engine) == true
                || (engines?.ActiveEngine == provider.Engine && session.State != SpeechState.Idle)));

        if (speaking || IsVoiceLoading(provider.Engine, canonicalBare, displayId, qualifiedForEngine, isSharedEngine, isLastVoice))
            return Response.Fail($"'{displayId}' is speaking right now — stop it first");

        engines?.NotifyBeforeVoiceRemove(provider.Engine, canonicalBare);
        engines?.UnloadVoice(qualifiedForEngine, unloadSharedSlot: isLastVoice);

        var result = provider.RemoveOnDisk(config, canonicalBare, out bool noneLeft);
        if (result.Ok)
        {
            provider.PurgeOptCachesAfterRemove(config.ModelsRoot, canonicalBare, noneLeft);
            engines?.InvalidateStores();
            provider.InvalidateStore(config);
            engines?.UnloadVoice(qualifiedForEngine, unloadSharedSlot: noneLeft);
            MeasurementStateStore.TryRemoveVoice(MeasurementStateFilePath(), canonicalTarget, out _);
            DaemonLog.Write($"voice remove: {result.Message}");
        }

        return new Response
        {
            Ok = result.Ok, Error = result.Ok ? null : result.Message,
            Voice = new VoiceActionPayload(displayId, false, result.Path, result.Message),
        };
    }

    private bool IsVoiceLoading(
        VoiceEngine engine, string canonicalBare, string displayId, string qualifiedForEngine, bool isSharedEngine, bool isLastVoice)
    {
        string? loadingSlot = getLoadingSlotSnapshot();
        if (string.IsNullOrWhiteSpace(loadingSlot)) return false;
        if (string.Equals(loadingSlot, displayId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(loadingSlot, qualifiedForEngine, StringComparison.OrdinalIgnoreCase)
            || string.Equals(loadingSlot, canonicalBare, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!VoiceId.TryParse(loadingSlot, out var loadingVid)) return false;
        VoiceEngine loadingEngine;
        if (loadingVid.Engine != VoiceEngine.Unspecified) loadingEngine = loadingVid.Engine;
        else lock (configGate) loadingEngine = config.ResolveEngine(loadingSlot);

        return loadingEngine == engine
            && (string.Equals(loadingVid.Bare, canonicalBare, StringComparison.OrdinalIgnoreCase) || (isSharedEngine && isLastVoice));
    }

    private string MeasurementStateFilePath() => Path.Combine(config.DataDir, MeasurementStateStore.FileName);

    private static bool IsBlueTtsSharedPackBare(string? bare) =>
        !string.IsNullOrWhiteSpace(bare) && bare.Trim().ToLowerInvariant() is
            "hebrew" or "renikud" or "bluetts-hebrew" or "cloner" or "reference_encoder" or "bluetts-cloner"
            or "fp32" or "bluetts-fp32" or "int8" or "bluetts-int8";

    private void ReconcileAndPopulateMeasurementState(List<VoiceEntry> installed)
    {
        var installedCanonical = new List<string>(installed.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in installed)
        {
            if (string.IsNullOrWhiteSpace(entry.Id)) continue;
            string canonical = MeasurementStateStore.NormalizeVoiceId(entry.Id);
            if (seen.Add(canonical)) installedCanonical.Add(canonical);
        }

        HashSet<string>? activeInProgress = null;
        if (isBenchmarkSweepActive() && getActiveBenchmarkVoice() is { } activeBench && !string.IsNullOrWhiteSpace(activeBench))
            activeInProgress = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MeasurementStateStore.NormalizeVoiceId(activeBench) };

        var state = MeasurementStateStore.Reconcile(
            MeasurementStateFilePath(), installedCanonical,
            LinuxDataPaths.BenchmarkFile(config.DataDir), MachineFactsForVoice, activeInProgress);

        for (int i = 0; i < installed.Count; i++)
        {
            var entry = installed[i];
            if (string.IsNullOrWhiteSpace(entry.Id)) continue;
            if (!state.Voices.TryGetValue(MeasurementStateStore.NormalizeVoiceId(entry.Id), out var rec)) continue;

            installed[i] = entry with
            {
                MeasurementStatus = rec.Status.ToWireString(),
                MeasurementSummary = rec.Status == MeasurementStatus.Measured ? rec.Summary
                    : (rec.Status == MeasurementStatus.Failed ? rec.LastError : null),
                MeasuredUtc = rec.Status == MeasurementStatus.Measured ? rec.MeasuredUtc : null,
            };
        }
    }

    private BenchmarkMachine? MachineFactsForVoice(string canonicalVoiceId)
    {
        VoiceEngine engine;
        string precision, language;
        int totalStep;
        lock (configGate)
        {
            if (config.ResolveBenchmarkTarget(canonicalVoiceId) is { } target)
                (engine, precision, totalStep, language) = (target.Engine, target.Precision, target.TotalStep, target.Language);
            else
            {
                var parsed = VoiceId.Parse(canonicalVoiceId);
                engine = parsed.Engine != VoiceEngine.Unspecified ? parsed.Engine : config.ResolveEngine(canonicalVoiceId);
                string requestedPrec = config.PrecisionFor(canonicalVoiceId);
                precision = EngineCapabilities.ForOrNull(engine)?.ResolvePrecision(requestedPrec) ?? requestedPrec;
                totalStep = config.TotalStepFor(canonicalVoiceId);
                language = config.SettingsFor(canonicalVoiceId).Language;
            }
        }

        return MachineFacts.Current(
            config.ModelsRoot, totalStep, canonicalVoiceId, language,
            idleCpuPercent: 0, engine: EngineCapabilities.KeyFor(engine), precision: precision);
    }
}
