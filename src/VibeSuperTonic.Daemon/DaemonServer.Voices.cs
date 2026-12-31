using System.Text;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Voice catalog listing, install, cloning, and removal verbs — unified across all engines via
/// <see cref="IVoiceCatalogProvider"/>.
/// </summary>
public sealed partial class DaemonServer
{
    private readonly object _catalogGate = new();
    private PiperCatalog? _catalog;
    private bool _catalogLoaded;
    private KokoroCatalog? _kokoroCatalog;
    private bool _kokoroCatalogLoaded;
    private PhononCatalog? _phononCatalog;
    private bool _phononCatalogLoaded;
    private BlueTtsCatalog? _blueTtsCatalog;
    private bool _blueTtsCatalogLoaded;
    private Manifest? _supertonicManifest;
    private bool _supertonicManifestLoaded;

    private IVoiceCatalogProvider[]? _catalogProvidersOrdered;
    private Dictionary<VoiceEngine, IVoiceCatalogProvider>? _catalogProvidersByEngine;
    private SupertonicCatalogProvider? _supertonicCatalogProvider;
    private BlueTtsCatalogProvider? _blueTtsCatalogProvider;

    /// <summary>One install/remove mutation at a time so concurrent fetches/deletes never race on one directory.</summary>
    private int _installing;

    private void EnsureCatalogProviders()
    {
        if (_catalogProvidersOrdered is not null) return;
        lock (_catalogGate)
        {
            if (_catalogProvidersOrdered is not null) return;
            _supertonicCatalogProvider = new SupertonicCatalogProvider(SupertonicManifestInstance);
            var piper = new PiperCatalogProvider(Catalog);
            var kokoro = new KokoroCatalogProvider(KokoroCatalogInstance);
            var phonon = new PhononCatalogProvider(PhononCatalogInstance);
            _blueTtsCatalogProvider = new BlueTtsCatalogProvider(BlueTtsCatalogInstance);

            _catalogProvidersOrdered =
            [
                _supertonicCatalogProvider,
                piper,
                kokoro,
                phonon,
                _blueTtsCatalogProvider,
            ];
            _catalogProvidersByEngine = _catalogProvidersOrdered.ToDictionary(p => p.Engine);
        }
    }

    private PiperCatalog? Catalog()
    {
        lock (_catalogGate)
        {
            if (_catalogLoaded) return _catalog;
            _catalog = PiperCatalog.TryLoad(LinuxDataPaths.BaseDir);
            _catalogLoaded = true;
            return _catalog;
        }
    }

    internal void SetCatalogForTest(PiperCatalog catalog)
    {
        lock (_catalogGate)
        {
            _catalog = catalog;
            _catalogLoaded = true;
        }
    }

    private KokoroCatalog? KokoroCatalogInstance()
    {
        lock (_catalogGate)
        {
            if (_kokoroCatalogLoaded) return _kokoroCatalog;
            _kokoroCatalog = KokoroCatalog.TryLoad(LinuxDataPaths.BaseDir);
            _kokoroCatalogLoaded = true;
            return _kokoroCatalog;
        }
    }

    internal void SetKokoroCatalogForTest(KokoroCatalog? catalog)
    {
        lock (_catalogGate)
        {
            _kokoroCatalog = catalog;
            _kokoroCatalogLoaded = true;
        }
    }

    private PhononCatalog? PhononCatalogInstance()
    {
        lock (_catalogGate)
        {
            if (_phononCatalogLoaded) return _phononCatalog;
            _phononCatalog = PhononCatalog.TryLoad(LinuxDataPaths.BaseDir);
            _phononCatalogLoaded = true;
            return _phononCatalog;
        }
    }

    internal void SetPhononCatalogForTest(PhononCatalog? catalog)
    {
        lock (_catalogGate)
        {
            _phononCatalog = catalog;
            _phononCatalogLoaded = true;
        }
    }

    private BlueTtsCatalog? BlueTtsCatalogInstance()
    {
        lock (_catalogGate)
        {
            if (_blueTtsCatalogLoaded) return _blueTtsCatalog;
            _blueTtsCatalog = BlueTtsCatalog.TryLoad(LinuxDataPaths.BaseDir);
            _blueTtsCatalogLoaded = true;
            return _blueTtsCatalog;
        }
    }

    internal void SetBlueTtsCatalogForTest(BlueTtsCatalog? catalog)
    {
        lock (_catalogGate)
        {
            _blueTtsCatalog = catalog;
            _blueTtsCatalogLoaded = true;
        }
    }

    private Manifest? SupertonicManifestInstance()
    {
        lock (_catalogGate)
        {
            if (_supertonicManifestLoaded) return _supertonicManifest;
            _supertonicManifest = Manifest.TryLoad(LinuxDataPaths.BaseDir);
            _supertonicManifestLoaded = true;
            return _supertonicManifest;
        }
    }

    internal void SetSupertonicManifestForTest(Manifest? manifest)
    {
        lock (_catalogGate)
        {
            _supertonicManifest = manifest;
            _supertonicManifestLoaded = true;
        }
    }

    private PiperVoiceInstaller Installer() => new(_config.ModelsRoot);
    private BlueTtsVoiceInstaller BlueTtsInstaller() => new(_config.ModelsRoot);

    private static void WriteLocked(StreamWriter writer, object gate, Response response)
    {
        lock (gate)
        {
            try { writer.WriteLine(Protocol.Encode(response)); }
            catch (IOException) { /* the client went away mid-install */ }
            catch (ObjectDisposedException) { }
        }
    }

    // ------------------------------------------------------------------ voices

    private Response Voices()
    {
        RefreshConfig(force: false);
        EnsureCatalogProviders();

        var installed = new List<VoiceEntry>();
        var available = new List<VoiceEntry>();
        var notes = new List<string>();

        string effectiveVoice;
        VoiceEngine defEngine;
        lock (_configGate)
        {
            effectiveVoice = EffectiveVoice;
            defEngine = _config.ResolveEngine(effectiveVoice);
        }
        var def = VoiceId.Parse(effectiveVoice);

        foreach (var provider in _catalogProvidersOrdered!)
            provider.AppendInstalledAndAvailable(_config, def, defEngine, installed, available, notes);

        foreach (var desc in EngineCapabilities.All)
        {
            if (_catalogProvidersByEngine!.ContainsKey(desc.Engine))
                continue;
            AppendDescriptorInstalledVoices(_config, desc, def, defEngine, installed);
        }

        bool defaultInstalled = installed.Any(v => v.IsDefault);
        if (!defaultInstalled)
        {
            notes.Add($"the configured default voice '{effectiveVoice}' is not installed — " +
                      "the next press will refuse until another is chosen.");
        }

        ReconcileAndPopulateMeasurementState(installed);

        var catalog = Catalog();
        bool reportBlueTtsPacks = _blueTtsCatalogProvider?.ReportPacks(_config) == true;
        return new Response
        {
            Ok = true,
            Voices = new VoicesPayload(
                installed,
                available,
                Installer().StoreRoot,
                catalog?.Source?.Revision,
                notes.Count > 0 ? notes : null,
                BlueTtsHebrewInstalled: reportBlueTtsPacks ? _config.BlueTtsVoices.HasHebrewPack : null,
                BlueTtsClonerInstalled: reportBlueTtsPacks ? _config.BlueTtsVoices.HasReferenceEncoder : null),
        };
    }

    private static void AppendDescriptorInstalledVoices(
        HostConfig config,
        EngineDescriptor desc,
        VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine,
        List<VoiceEntry> installed)
    {
        try
        {
            var snap = new StampCachedVoiceStore(config.ModelsRoot, desc).Snapshot();
            if (!snap.HasModel || snap.InstalledVoices.Count == 0)
                return;

            string langCode = desc.SupportedLanguages.FirstOrDefault() ?? "en";
            foreach (string bare in snap.InstalledVoices)
            {
                var vid = new VoiceId(desc.Engine, bare);
                long bytes = 0;
                if (snap.VoicePaths.TryGetValue(bare, out string? path))
                {
                    try { if (File.Exists(path)) bytes = new FileInfo(path).Length; }
                    catch { /* best effort */ }
                }
                bool isDefault = configuredDefaultEngine == desc.Engine
                    && string.Equals(configuredDefault.Bare, bare, StringComparison.OrdinalIgnoreCase);

                installed.Add(new VoiceEntry(
                    Id: vid.ToString(),
                    Engine: desc.Key,
                    Name: bare,
                    Installed: true,
                    IsDefault: isDefault,
                    LanguageCode: langCode,
                    Language: langCode,
                    SampleRate: desc.DefaultSampleRate,
                    Bytes: bytes,
                    Licence: desc.NativeLicenceName,
                    LicenceClass: desc.NativeLicenceClass,
                    EstimatedRamMb: desc.EstimatedRamMb(config.PrecisionFor(vid.ToString()))));
            }
        }
        catch { /* unreadable engine directory is non-fatal */ }
    }

    internal static void AppendSyntheticInstalledVoices(
        HostConfig config,
        List<VoiceEntry> installed,
        VoiceEngine engine,
        string folder,
        string[] voicePatterns,
        string licenceName,
        string licenceClass,
        VoiceId def,
        VoiceEngine defEngine,
        HashSet<string>? alreadyAdded = null)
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
                    VoiceEngine.Phonon => "en_US",
                    VoiceEngine.BlueTts => "he_IL",
                    _ => "en_US",
                };
                string langDisplay = engine switch
                {
                    VoiceEngine.BlueTts => "Hebrew / English",
                    VoiceEngine.Phonon => "English",
                    _ => langCode,
                };
                bool isDefault = defEngine == engine
                    && string.Equals(def.Bare, bare, StringComparison.OrdinalIgnoreCase);

                installed.Add(new VoiceEntry(
                    Id: vid.ToString(),
                    Engine: desc.Key,
                    Name: bare,
                    Installed: true,
                    IsDefault: isDefault,
                    LanguageCode: langCode,
                    Language: langDisplay,
                    SampleRate: desc.DefaultSampleRate,
                    Bytes: new FileInfo(file).Length,
                    Licence: licenceName,
                    LicenceClass: licenceClass,
                    EstimatedRamMb: desc.EstimatedRamMb(config.PrecisionFor(vid.ToString()))));
            }
        }
        catch { /* unreadable engine directory is non-fatal */ }
    }

    // ----------------------------------------------------------------- install

    private async Task VoiceInstallAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        RefreshConfig(force: false);
        EnsureCatalogProviders();

        if (string.IsNullOrWhiteSpace(request.Voice))
        {
            await WriteAsync(writer, Response.Fail("voice install needs a voice id"));
            return;
        }

        var wanted = VoiceId.Parse(request.Voice);
        IVoiceCatalogProvider? provider;

        if (wanted.Engine != VoiceEngine.Unspecified)
        {
            if (!_catalogProvidersByEngine!.TryGetValue(wanted.Engine, out provider))
            {
                string display = EngineCapabilities.ForOrNull(wanted.Engine)?.DisplayName ?? wanted.Engine.ToString();
                await WriteAsync(writer, Response.Fail(
                    $"'{request.Voice.Trim()}' is a {display} voice and cannot be downloaded via voice install."));
                return;
            }
        }
        else
        {
            provider = _catalogProvidersOrdered!
                .OrderBy(static p => p.LookupPriority)
                .FirstOrDefault(p => p.HasCatalogEntry(wanted.Bare))
                ?? _catalogProvidersByEngine![VoiceEngine.Piper];
        }

        if (!provider.TryPrepareInstall(_config, request, wanted.Bare, LinuxDataPaths.BaseDir, out var prepared, out string? prepError)
            || prepared is null)
        {
            await WriteAsync(writer, Response.Fail(prepError ?? $"'{wanted.Bare}' is not in the catalog."));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install is already running"));
            return;
        }

        try
        {
            var writeLock = new object();
            var log = CreateInstallLogProgress(writer, writeLock, prepared.DisplayId);
            var bytes = CreateInstallByteProgress(writer, writeLock, prepared.DisplayId);

            Log($"voice install: {prepared.DisplayId} ({FormatBytesShort(prepared.EstimatedBytes)}, {prepared.LicenceSummary})");

            VoiceInstallOutcome outcome;
            try
            {
                outcome = await prepared.ExecuteAsync(log, bytes, token);
            }
            catch (OperationCanceledException)
            {
                Log($"voice install: {prepared.DisplayId} cancelled");
                WriteLocked(writer, writeLock, Response.Fail($"{prepared.DisplayId} install cancelled"));
                return;
            }

            if (!outcome.Ok)
            {
                Log($"voice install: {outcome.Message}");
                WriteLocked(writer, writeLock, new Response
                {
                    Ok = false,
                    Error = outcome.Message,
                    Voice = new VoiceActionPayload(outcome.DisplayId, false, outcome.Path, outcome.Message),
                });
                return;
            }

            _engines?.InvalidateStores();
            provider.InvalidateStore(_config);

            bool isSharedPack = provider.Engine == VoiceEngine.BlueTts
                && IsBlueTtsSharedPackBare(prepared.InstalledBare);
            if (!isSharedPack)
            {
                string canonicalInstalled = MeasurementStateStore.NormalizeVoiceId(
                    VoiceId.For(provider.Engine, prepared.InstalledBare).ToString());
                MeasurementStateStore.TryMarkNeedsMeasurement(
                    MeasurementStateFilePath(), canonicalInstalled, "new_download", out _);
            }

            bool calibrating = false;
            if (outcome.TriggersPostInstall)
            {
                calibrating = _engines?.NotifyVoiceInstalled(
                    provider.Engine, prepared.InstalledBare, line => Log($"calibrate: {line}")) ?? false;
            }

            string? notice = outcome.Notice ?? (calibrating
                ? "measuring this voice's rate curve in the background — until it finishes, " +
                  "a requested rate is served by the uncalibrated reciprocal"
                : null);

            Log($"voice install: {outcome.Message}" + (calibrating ? "; calibrating" : ""));

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(
                    outcome.DisplayId, true, outcome.Path, outcome.Message, calibrating),
                Notice = notice,
            });
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }
    }

    private async Task VoiceCloneAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        RefreshConfig(force: false);

        if (string.IsNullOrWhiteSpace(request.Voice))
        {
            await WriteAsync(writer, Response.Fail("voice clone needs a target voice name"));
            return;
        }

        var wanted = VoiceId.Parse(request.Voice);
        if (wanted.Engine is not (VoiceEngine.Unspecified or VoiceEngine.BlueTts))
        {
            await WriteAsync(writer, Response.Fail("offline voice cloning is supported for BlueTTS voices only"));
            return;
        }

        string bare = wanted.Bare.Trim();
        if (!StorePath.IsSafeVoiceId(bare)
            || bare.ToLowerInvariant() is "hebrew" or "renikud" or "cloner" or "reference_encoder"
                or "fp32" or "int8" or "bluetts-hebrew" or "bluetts-cloner" or "bluetts-fp32" or "bluetts-int8")
        {
            await WriteAsync(writer, Response.Fail(
                $"'{bare}' is not a valid voice name (use letters, digits, hyphens, or underscores)."));
            return;
        }

        if (BlueTtsCatalogInstance()?.Find(bare) is not null)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{bare}' is a built-in BlueTTS voice name — pick a distinct custom name so the built-in voice is not overwritten."));
            return;
        }

        string wavPath = request.Text?.Trim() ?? "";
        if (wavPath.Length == 0)
        {
            await WriteAsync(writer, Response.Fail(
                "reference WAV file not found: ''. Supply a local 8–10 s WAV clip."));
            return;
        }

        try
        {
            BlueTtsVoiceCloner.ValidateReferenceFile(wavPath);
        }
        catch (FileNotFoundException)
        {
            await WriteAsync(writer, Response.Fail(
                $"reference WAV file not found: '{wavPath}'. Supply a local 8–10 s WAV clip."));
            return;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            await WriteAsync(writer, Response.Fail(ex.Message));
            return;
        }

        if (!_config.BlueTtsVoices.HasAnyModel)
        {
            await WriteAsync(writer, Response.Fail(
                "BlueTTS core models are not installed yet — install any BlueTTS voice first (e.g. `vst-ctl voice install bluetts:adam --accept-licence`)."));
            return;
        }

        bool needsClonerDownload = !BlueTtsAssets.HasReferenceEncoder(_config.ModelsRoot);
        BlueTtsCatalog? catalog = null;
        if (needsClonerDownload)
        {
            catalog = BlueTtsCatalogInstance();
            if (catalog is null || !catalog.SharedDependencies.TryGetValue(BlueTtsCatalog.ClonerDependencyId, out var clonerPack))
            {
                await WriteAsync(writer, Response.Fail(
                    $"no {BlueTtsCatalog.FileName} cloner entry beside {LinuxDataPaths.BaseDir} — cannot download reference_encoder.onnx."));
                return;
            }

            if (request.AcceptLicence != true)
            {
                await WriteAsync(writer, Response.Fail(
                    $"BlueTTS voice cloning requires downloading {clonerPack.Name} ({FormatBytesShort(clonerPack.Bytes)}), " +
                    $"licensed \"{clonerPack.Licence.Name}\"" +
                    (string.IsNullOrWhiteSpace(clonerPack.Licence.Url) ? "" : $" ({clonerPack.Licence.Url})") +
                    ". Re-send with acceptLicence to download it."));
                return;
            }
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install or clone is already running"));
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
                Log($"voice clone: downloading reference_encoder.onnx for {qualifiedId}");
                var dl = await BlueTtsInstaller().InstallClonerAsync(catalog, log, bytes, token);
                if (!dl.Ok)
                {
                    Log($"voice clone: {dl.Message}");
                    WriteLocked(writer, writeLock, Response.Fail(dl.Message));
                    return;
                }
            }

            log.Report($"Extracting BlueTTS voice style for {qualifiedId} from {Path.GetFileName(wavPath)}…");
            int threads = ResolveVoiceCloneThreads();
            var cloneRunner = VoiceCloneRunner ?? BlueTtsVoiceCloner.CloneFromWav;
            var cloned = await Task.Run(
                () => cloneRunner(
                    _config.ModelsRoot, wavPath, bare,
                    ExecutionProviders.Cpu,
                    threads,
                    token),
                token);

            _engines?.InvalidateStores();
            _config.BlueTtsVoices.Invalidate();

            MeasurementStateStore.TryMarkNeedsMeasurement(
                MeasurementStateFilePath(),
                MeasurementStateStore.NormalizeVoiceId(qualifiedId),
                "new_clone",
                out _);

            string msg = $"{qualifiedId} cloned from {Path.GetFileName(wavPath)} ({cloned.SourceDurationSeconds:0.1} s, {cloned.SourceSampleRate / 1000.0:0.#} kHz)";
            Log($"voice clone: {msg}");

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(qualifiedId, true, cloned.OutputPath, msg),
            });
        }
        catch (OperationCanceledException)
        {
            Log($"voice clone: {qualifiedId} cancelled");
            WriteLocked(writer, writeLock, Response.Fail($"{qualifiedId} voice clone cancelled"));
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidDataException or IOException)
        {
            Log($"voice clone: {qualifiedId} failed — {ex.Message}");
            WriteLocked(writer, writeLock, Response.Fail(ex.Message));
        }
        catch (Exception ex)
        {
            Log($"voice clone: {qualifiedId} failed — {ex.GetType().Name}: {ex.Message}");
            WriteLocked(writer, writeLock, Response.Fail($"voice clone failed: {ex.Message}"));
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }
    }

    internal Func<string, string, string, string, int, CancellationToken, BlueTtsVoiceCloner.CloneResult>? VoiceCloneRunner { get; set; }

    internal int ResolveVoiceCloneThreads()
    {
        if (_auxiliaryCpuThreads is { } getThreads)
            return Math.Max(1, getThreads());
        int maxCpuPercent;
        lock (_configGate) maxCpuPercent = _config.Settings.MaxCpuPercent;
        return Math.Max(1, CpuBudget.WorkerIntraOpThreads(maxCpuPercent, Environment.ProcessorCount));
    }

    private static InlineProgress<string> CreateInstallLogProgress(
        StreamWriter writer, object writeLock, string voiceId) =>
        new(line =>
        {
            lock (writeLock)
            {
                try
                {
                    writer.WriteLine(Protocol.Encode(new Response
                    {
                        Ok = true,
                        VoiceProgress = new VoiceProgress(voiceId, Message: line),
                    }));
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        });

    private static InlineProgress<DownloadProgress> CreateInstallByteProgress(
        StreamWriter writer, object writeLock, string voiceId) =>
        new(p =>
        {
            lock (writeLock)
            {
                try
                {
                    long received = p.OverallBytesTotal > 0 ? p.OverallBytesReceived : p.BytesReceived;
                    long total = p.OverallBytesTotal > 0 ? p.OverallBytesTotal : p.BytesTotal;
                    writer.WriteLine(Protocol.Encode(new Response
                    {
                        Ok = true,
                        VoiceProgress = new VoiceProgress(
                            voiceId, Path.GetFileName(p.Path), received, total),
                    }));
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        });

    private static string FormatBytesShort(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024 * 1024)} MB"
            : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

    // ------------------------------------------------------------------ remove

    private Response VoiceRemove(Request request)
    {
        if (string.IsNullOrWhiteSpace(request.Voice))
            return Response.Fail("voice remove needs a voice id");

        EnsureCatalogProviders();

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
            return Response.Fail("a voice install is currently running — wait for it to finish first");

        bool configReloaded = false;
        Response reply;
        try
        {
            lock (_utteranceGate)
            {
                RefreshConfigLocked(force: false, out configReloaded);

                var wanted = VoiceId.Parse(request.Voice);
                IVoiceCatalogProvider? provider = null;
                if (wanted.Engine != VoiceEngine.Unspecified)
                {
                    if (!_catalogProvidersByEngine!.TryGetValue(wanted.Engine, out provider))
                    {
                        string display = EngineCapabilities.ForOrNull(wanted.Engine)?.DisplayName ?? wanted.Engine.ToString();
                        return Response.Fail(
                            $"'{request.Voice.Trim()}' is a {display} voice and cannot be removed with voice remove.");
                    }
                }
                else
                {
                    foreach (var candidate in _catalogProvidersOrdered!)
                    {
                        if (candidate.Engine != VoiceEngine.Supertonic && candidate.IsInstalledForRemove(_config, wanted.Bare))
                        {
                            provider = candidate;
                            break;
                        }
                    }
                    provider ??= _supertonicCatalogProvider!.IsInstalledForRemove(_config, wanted.Bare)
                        ? _supertonicCatalogProvider!
                        : _catalogProvidersByEngine![VoiceEngine.Piper];
                }

                string effectiveVoice;
                VoiceEngine defEngine;
                lock (_configGate)
                {
                    effectiveVoice = EffectiveVoice;
                    defEngine = _config.ResolveEngine(effectiveVoice);
                }
                var def = VoiceId.Parse(effectiveVoice);

                reply = RemoveVoiceLocked(provider, request, wanted, def, defEngine);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }

        if (configReloaded) ConfigReloaded?.Invoke();
        return reply;
    }

    private Response RemoveVoiceLocked(
        IVoiceCatalogProvider provider,
        Request request,
        VoiceId wanted,
        VoiceId def,
        VoiceEngine defEngine)
    {
        if (!provider.TryResolveInstalledForRemove(
                _config, wanted.Bare, out string canonicalBare, out string displayId, out bool isLastVoice))
        {
            return Response.Fail($"'{displayId}' is not installed");
        }

        if (defEngine == provider.Engine
            && string.Equals(def.Bare, canonicalBare, StringComparison.OrdinalIgnoreCase)
            && !(request.Force ?? false))
        {
            return Response.Fail(
                $"'{displayId}' is the configured default voice — choose another voice first, " +
                "or re-send with force.");
        }

        bool isSharedEngine = provider.Descriptor.StoreLayout != VoiceStoreLayout.PerVoiceSubdir;
        string qualifiedForEngine = VoiceId.For(provider.Engine, canonicalBare).ToString();
        string canonicalTarget = MeasurementStateStore.NormalizeVoiceId(qualifiedForEngine);

        if (Volatile.Read(ref _benchmarking) != 0)
        {
            string? benchVoice = Volatile.Read(ref _activeBenchmarkVoice);
            bool benchmarkingThisVoice = !string.IsNullOrWhiteSpace(benchVoice)
                && string.Equals(benchVoice, canonicalTarget, StringComparison.OrdinalIgnoreCase);
            bool benchmarkingLastShared = isSharedEngine
                && isLastVoice
                && !string.IsNullOrWhiteSpace(benchVoice)
                && VoiceId.TryParse(benchVoice, out var benchVid)
                && benchVid.Engine == provider.Engine;
            if (benchmarkingThisVoice || benchmarkingLastShared)
            {
                return Response.Fail(
                    "Cannot remove voice while it is being benchmarked; cancel the benchmark first.");
            }
        }

        bool speakingThisVoice =
            _engines?.IsRendering(displayId) == true
            || _engines?.IsRendering(qualifiedForEngine) == true
            || (_engines?.ActiveEngine == provider.Engine
                && _engines.ActiveVoice is { } speaking
                && string.Equals(speaking, canonicalBare, StringComparison.OrdinalIgnoreCase)
                && _session.State != SpeechState.Idle);

        bool speakingLastShared =
            isSharedEngine
            && isLastVoice
            && (_engines?.IsEngineRendering(provider.Engine) == true
                || (_engines?.ActiveEngine == provider.Engine && _session.State != SpeechState.Idle));

        bool loadingThisVoice = false;
        bool loadingLastShared = false;
        string? loadingSlotSnapshot;
        lock (_gateLock) loadingSlotSnapshot = _loadingSlot;
        if (!string.IsNullOrWhiteSpace(loadingSlotSnapshot))
        {
            if (string.Equals(loadingSlotSnapshot, displayId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(loadingSlotSnapshot, qualifiedForEngine, StringComparison.OrdinalIgnoreCase)
                || string.Equals(loadingSlotSnapshot, canonicalBare, StringComparison.OrdinalIgnoreCase))
            {
                loadingThisVoice = true;
            }
            else if (VoiceId.TryParse(loadingSlotSnapshot, out var loadingVid))
            {
                VoiceEngine loadingEngine;
                if (loadingVid.Engine != VoiceEngine.Unspecified)
                {
                    loadingEngine = loadingVid.Engine;
                }
                else
                {
                    lock (_configGate) loadingEngine = _config.ResolveEngine(loadingSlotSnapshot);
                }

                if (loadingEngine == provider.Engine)
                {
                    if (string.Equals(loadingVid.Bare, canonicalBare, StringComparison.OrdinalIgnoreCase))
                        loadingThisVoice = true;
                    else if (isSharedEngine && isLastVoice)
                        loadingLastShared = true;
                }
            }
        }

        if (speakingThisVoice || speakingLastShared || loadingThisVoice || loadingLastShared)
            return Response.Fail($"'{displayId}' is speaking right now — stop it first");

        _engines?.NotifyBeforeVoiceRemove(provider.Engine, canonicalBare);
        _engines?.UnloadVoice(qualifiedForEngine, unloadSharedSlot: isLastVoice);

        var result = provider.RemoveOnDisk(_config, canonicalBare, out bool noneLeft);
        if (result.Ok)
        {
            provider.PurgeOptCachesAfterRemove(_config.ModelsRoot, canonicalBare, noneLeft);
            _engines?.InvalidateStores();
            provider.InvalidateStore(_config);
            _engines?.UnloadVoice(qualifiedForEngine, unloadSharedSlot: noneLeft);
            MeasurementStateStore.TryRemoveVoice(MeasurementStateFilePath(), canonicalTarget, out _);
            Log($"voice remove: {result.Message}");
        }

        return new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Message,
            Voice = new VoiceActionPayload(displayId, false, result.Path, result.Message),
        };
    }

    private string MeasurementStateFilePath() =>
        Path.Combine(_config.DataDir, MeasurementStateStore.FileName);

    private static bool IsBlueTtsSharedPackBare(string? bare)
    {
        if (string.IsNullOrWhiteSpace(bare)) return false;
        return bare.Trim().ToLowerInvariant() is
            "hebrew" or "renikud" or "bluetts-hebrew"
            or "cloner" or "reference_encoder" or "bluetts-cloner"
            or "fp32" or "bluetts-fp32"
            or "int8" or "bluetts-int8";
    }

    private void ReconcileAndPopulateMeasurementState(List<VoiceEntry> installed)
    {
        var installedCanonical = new List<string>(installed.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in installed)
        {
            if (string.IsNullOrWhiteSpace(entry.Id)) continue;
            string canonical = MeasurementStateStore.NormalizeVoiceId(entry.Id);
            if (seen.Add(canonical))
                installedCanonical.Add(canonical);
        }

        HashSet<string>? activeInProgress = null;
        if (Volatile.Read(ref _benchmarkSweepActive) != 0
            && Volatile.Read(ref _activeBenchmarkVoice) is { } activeBench
            && !string.IsNullOrWhiteSpace(activeBench))
        {
            activeInProgress = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                MeasurementStateStore.NormalizeVoiceId(activeBench),
            };
        }

        var state = MeasurementStateStore.Reconcile(
            MeasurementStateFilePath(),
            installedCanonical,
            LinuxDataPaths.BenchmarkFile(_config.DataDir),
            MachineFactsForVoice,
            activeInProgress);

        for (int i = 0; i < installed.Count; i++)
        {
            var entry = installed[i];
            if (string.IsNullOrWhiteSpace(entry.Id)) continue;
            string canonical = MeasurementStateStore.NormalizeVoiceId(entry.Id);
            if (!state.Voices.TryGetValue(canonical, out var rec)) continue;

            string? summary = rec.Status == MeasurementStatus.Measured
                ? rec.Summary
                : (rec.Status == MeasurementStatus.Failed ? rec.LastError : null);
            string? measuredUtc = rec.Status == MeasurementStatus.Measured ? rec.MeasuredUtc : null;

            installed[i] = entry with
            {
                MeasurementStatus = rec.Status.ToWireString(),
                MeasurementSummary = summary,
                MeasuredUtc = measuredUtc,
            };
        }
    }

    private BenchmarkMachine? MachineFactsForVoice(string canonicalVoiceId)
    {
        VoiceEngine engine;
        string precision;
        int totalStep;
        string language;
        lock (_configGate)
        {
            var target = _config.ResolveBenchmarkTarget(canonicalVoiceId);
            if (target is not null)
            {
                engine = target.Engine;
                precision = target.Precision;
                totalStep = target.TotalStep;
                language = target.Language;
            }
            else
            {
                var parsed = VoiceId.Parse(canonicalVoiceId);
                engine = parsed.Engine != VoiceEngine.Unspecified
                    ? parsed.Engine
                    : _config.ResolveEngine(canonicalVoiceId);
                string requestedPrec = _config.PrecisionFor(canonicalVoiceId);
                precision = EngineCapabilities.ForOrNull(engine)?.ResolvePrecision(requestedPrec) ?? requestedPrec;
                totalStep = _config.TotalStepFor(canonicalVoiceId);
                language = _config.SettingsFor(canonicalVoiceId).Language;
            }
        }

        return MachineFacts.Current(
            _config.ModelsRoot,
            totalStep,
            canonicalVoiceId,
            language,
            idleCpuPercent: 0,
            engine: EngineCapabilities.KeyFor(engine),
            precision: precision);
    }
}

internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
