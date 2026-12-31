using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Onnx.Shared;

namespace VibeSuperTonic.Daemon;

internal sealed record PreparedVoiceInstall(
    string DisplayId,
    string InstalledBare,
    long EstimatedBytes,
    string LicenceSummary,
    Func<IProgress<string>, IProgress<DownloadProgress>, CancellationToken, Task<VoiceInstallOutcome>> ExecuteAsync);

internal sealed record VoiceInstallOutcome(
    bool Ok,
    string DisplayId,
    string? Path,
    string Message,
    bool TriggersPostInstall = false,
    string? Notice = null);

/// <summary>
/// Unified catalog, install, removal, and discovery contract for one engine in
/// <see cref="DaemonServer"/>'s voice management pipeline.
/// </summary>
internal interface IVoiceCatalogProvider
{
    VoiceEngine Engine { get; }
    EngineDescriptor Descriptor { get; }
    int LookupPriority { get; }

    void AppendInstalledAndAvailable(
        HostConfig config,
        VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine,
        List<VoiceEntry> installed,
        List<VoiceEntry> available,
        List<string> notes);

    bool HasCatalogEntry(string bareVoice);

    bool TryPrepareInstall(
        HostConfig config,
        Request request,
        string bareVoice,
        string baseDir,
        out PreparedVoiceInstall? prepared,
        out string? error);

    bool IsInstalledForRemove(HostConfig config, string bareVoice);

    bool TryResolveInstalledForRemove(
        HostConfig config,
        string bareVoice,
        out string canonicalBare,
        out string displayId,
        out bool isLastVoice);

    VoiceInstallResult RemoveOnDisk(HostConfig config, string canonicalBare, out bool noneLeft);

    void PurgeOptCachesAfterRemove(string modelsRoot, string canonicalBare, bool noneLeft)
    {
        if (!noneLeft) return;
        string cacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
        foreach (string owner in Descriptor.OptCacheOwnersForRemoval(canonicalBare))
            OptCacheManager.PurgeOwner(cacheDir, owner);
        if (!string.IsNullOrWhiteSpace(Descriptor.OptCacheOwnerPrefix))
        {
            OptCacheManager.PurgeOwner(cacheDir, $"{Descriptor.OptCacheOwnerPrefix}-{EngineCapabilities.PrecisionFp32}");
            OptCacheManager.PurgeOwner(cacheDir, $"{Descriptor.OptCacheOwnerPrefix}-{EngineCapabilities.PrecisionInt8}");
        }
    }

    void InvalidateStore(HostConfig config);
}

internal sealed class SupertonicCatalogProvider(Func<Manifest?> getManifest) : IVoiceCatalogProvider
{
    public VoiceEngine Engine => VoiceEngine.Supertonic;
    public EngineDescriptor Descriptor => EngineCapabilities.Supertonic;
    public int LookupPriority => 20;

    public void AppendInstalledAndAvailable(
        HostConfig config,
        VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine,
        List<VoiceEntry> installed,
        List<VoiceEntry> available,
        List<string> notes)
    {
        var installer = new SupertonicVoiceInstaller(config.ModelsRoot);
        var manifest = getManifest();

        IReadOnlyList<string> styles = installer.IsModelInstalled()
            ? installer.Installed()
            : (!installer.HasAnyOnnxFile()
                ? SupertonicVoiceStore.InstalledStyles(config.ModelsRoot)
                : Array.Empty<string>());
        var installedSet = new HashSet<string>(styles, StringComparer.OrdinalIgnoreCase);

        foreach (string style in styles)
        {
            bool isDefault = configuredDefaultEngine == Engine
                && string.Equals(configuredDefault.Bare, style, StringComparison.OrdinalIgnoreCase);
            installed.Add(new VoiceEntry(
                Id: VoiceId.For(Engine, style).ToString(),
                Engine: Descriptor.Key,
                Name: SupertonicVoiceInstaller.DisplayNameFor(style),
                Installed: true,
                IsDefault: isDefault,
                Language: $"{SupertonicLanguages.All.Length} languages",
                SampleRate: Descriptor.DefaultSampleRate,
                Bytes: installer.BytesOnDisk(style),
                Licence: SupertonicVoiceInstaller.LicenceName,
                LicenceClass: SupertonicVoiceInstaller.LicenceClass,
                LicenceUrl: SupertonicVoiceInstaller.LicenceUrl,
                Speakers: 1,
                SpeakerNames: [style],
                EstimatedRamMb: Descriptor.EstimatedRamMb()));
        }

        if (manifest is not null)
        {
            foreach (var v in SupertonicVoiceInstaller.CatalogVoices(manifest))
            {
                if (installedSet.Contains(v.Id)) continue;
                available.Add(new VoiceEntry(
                    Id: v.Qualified().ToString(),
                    Engine: Descriptor.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    Language: $"Multilingual ({SupertonicLanguages.All.Length} languages)",
                    SampleRate: Descriptor.DefaultSampleRate,
                    Bytes: installer.EstimatedDownloadBytes(manifest, v),
                    Licence: SupertonicVoiceInstaller.LicenceName,
                    LicenceClass: SupertonicVoiceInstaller.LicenceClass,
                    LicenceUrl: SupertonicVoiceInstaller.LicenceUrl,
                    EstimatedRamMb: Descriptor.EstimatedRamMb()));
            }
        }
    }

    public bool HasCatalogEntry(string bareVoice) =>
        SupertonicVoiceInstaller.FindVoice(getManifest(), bareVoice) is not null;

    public bool TryPrepareInstall(
        HostConfig config,
        Request request,
        string bareVoice,
        string baseDir,
        out PreparedVoiceInstall? prepared,
        out string? error)
    {
        prepared = null;
        if (getManifest() is not { } manifest)
        {
            error = $"no {SupertonicVoiceInstaller.ManifestFileName} beside {baseDir} — " +
                    "this install has no Supertonic manifest to download from";
            return false;
        }

        if (SupertonicVoiceInstaller.FindVoice(manifest, bareVoice) is not { } voice)
        {
            error = $"'{bareVoice}' is not in the Supertonic manifest. `vst-ctl voices` lists what is.";
            return false;
        }

        string qualifiedId = voice.Qualified().ToString();
        if (request.AcceptLicence != true)
        {
            error = $"{qualifiedId} is licensed \"{SupertonicVoiceInstaller.LicenceName}\" " +
                    $"({SupertonicVoiceInstaller.LicenceUrl}). Re-send with acceptLicence to download it.";
            return false;
        }

        var installer = new SupertonicVoiceInstaller(config.ModelsRoot);
        long downloadBytes = installer.EstimatedDownloadBytes(manifest, voice);
        error = null;
        prepared = new PreparedVoiceInstall(
            DisplayId: qualifiedId,
            InstalledBare: voice.Id,
            EstimatedBytes: downloadBytes,
            LicenceSummary: SupertonicVoiceInstaller.LicenceName,
            ExecuteAsync: async (log, bytes, token) =>
            {
                var r = await installer.InstallAsync(voice, manifest, log: log, bytes: bytes, ct: token);
                return new VoiceInstallOutcome(r.Ok, qualifiedId, r.Path, r.Message);
            });
        return true;
    }

    public bool IsInstalledForRemove(HostConfig config, string bareVoice) =>
        new SupertonicVoiceInstaller(config.ModelsRoot).HasStyleFile(bareVoice);

    public bool TryResolveInstalledForRemove(
        HostConfig config,
        string bareVoice,
        out string canonicalBare,
        out string displayId,
        out bool isLastVoice)
    {
        var installer = new SupertonicVoiceInstaller(config.ModelsRoot);
        if (!installer.TryResolveStyleFile(bareVoice, out string? found, out _) || found is null)
        {
            canonicalBare = bareVoice;
            displayId = VoiceId.For(Engine, bareVoice).ToString();
            isLastVoice = false;
            return false;
        }

        canonicalBare = found;
        displayId = VoiceId.For(Engine, canonicalBare).ToString();
        string resolvedBare = found;
        isLastVoice = SupertonicVoiceStore.InstalledStyles(config.ModelsRoot)
            .All(s => string.Equals(s, resolvedBare, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    public VoiceInstallResult RemoveOnDisk(HostConfig config, string canonicalBare, out bool noneLeft)
    {
        var result = new SupertonicVoiceInstaller(config.ModelsRoot).Remove(canonicalBare);
        noneLeft = result.Ok && SupertonicVoiceStore.InstalledStyles(config.ModelsRoot).Count == 0;
        return result;
    }

    public void PurgeOptCachesAfterRemove(string modelsRoot, string canonicalBare, bool noneLeft)
    {
        if (!noneLeft) return;
        string cacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
        foreach (string owner in Descriptor.OptCacheOwnersForRemoval(canonicalBare))
            OptCacheManager.PurgeOwner(cacheDir, owner);
        StoreHygiene.PurgeLegacyOnnxOptimized(modelsRoot);
    }

    public void InvalidateStore(HostConfig config) { }
}

internal sealed class PiperCatalogProvider(Func<PiperCatalog?> getCatalog) : IVoiceCatalogProvider
{
    public VoiceEngine Engine => VoiceEngine.Piper;
    public EngineDescriptor Descriptor => EngineCapabilities.Piper;
    public int LookupPriority => 10;

    public void AppendInstalledAndAvailable(
        HostConfig config,
        VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine,
        List<VoiceEntry> installed,
        List<VoiceEntry> available,
        List<string> notes)
    {
        var installer = new PiperVoiceInstaller(config.ModelsRoot);
        var catalog = getCatalog();
        var installedIds = installer.Installed();
        var installedSet = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);

        foreach (string id in installedIds)
        {
            var entry = catalog?.Find(id);
            var cfg = config.PiperVoices.Config(id);
            bool isDefault = configuredDefaultEngine == Engine
                && string.Equals(configuredDefault.Bare, id, StringComparison.OrdinalIgnoreCase);
            int ramMb = entry is not null
                ? catalog!.EstimatedRamMb(entry)
                : Descriptor.EstimatedRamMb()
                  + (cfg?.IsPhonikud == true ? PhonikudAssets.DefaultEstimatedRamMb : 0);

            installed.Add(new VoiceEntry(
                Id: VoiceId.For(Engine, id).WithSpeaker(isDefault ? configuredDefault.Speaker : null).ToString(),
                Engine: Descriptor.Key,
                Name: entry?.Name ?? id,
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: entry?.Language.Code ?? cfg?.LanguageCode,
                Language: entry?.Language.Display(),
                Quality: entry?.Quality,
                SampleRate: cfg?.SampleRate ?? entry?.SampleRate,
                Bytes: installer.BytesOnDisk(id),
                Licence: entry?.Licence.Name ?? "not in the catalog — installed by hand",
                LicenceClass: entry?.Licence.Class,
                LicenceUrl: entry?.Licence.Url,
                Speakers: entry?.Speakers ?? cfg?.NumSpeakers,
                SpeakerNames: entry?.SpeakerNames,
                Calibrated: config.PiperVoices.Calibration(id) is not null,
                EstimatedRamMb: ramMb));
        }

        if (catalog is null)
        {
            notes.Add($"no {PiperCatalog.FileName} beside {LinuxDataPaths.BaseDir} — " +
                      "nothing can be offered for download, but installed voices still work.");
        }
        else
        {
            foreach (var v in catalog.Voices)
            {
                if (installedSet.Contains(v.Id)) continue;
                available.Add(new VoiceEntry(
                    Id: v.Qualified().ToString(),
                    Engine: Descriptor.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: v.Language.Code,
                    Language: v.Language.Display(),
                    Quality: v.Quality,
                    SampleRate: v.SampleRate,
                    Bytes: catalog.EstimatedDownloadBytes(v, config.ModelsRoot),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    Speakers: v.Speakers,
                    SpeakerNames: v.SpeakerNames,
                    EstimatedRamMb: catalog.EstimatedRamMb(v)));
            }
        }
    }

    public bool HasCatalogEntry(string bareVoice) =>
        getCatalog()?.Find(bareVoice) is not null;

    public bool TryPrepareInstall(
        HostConfig config,
        Request request,
        string bareVoice,
        string baseDir,
        out PreparedVoiceInstall? prepared,
        out string? error)
    {
        prepared = null;
        if (getCatalog() is not { } catalog)
        {
            error = $"no {PiperCatalog.FileName} beside {baseDir} — " +
                    "this install has no catalog to download from";
            return false;
        }

        if (catalog.Find(bareVoice) is not { } voice)
        {
            error = $"'{bareVoice}' is not in the catalog. `vst-ctl voices` lists what is.";
            return false;
        }

        if (request.AcceptLicence != true)
        {
            error = $"{voice.Id} is licensed \"{voice.Licence.Name}\"" +
                    (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                    (voice.Licence.IsNonCommercial ? " — NON-COMMERCIAL USE ONLY" : "") +
                    ". Re-send with acceptLicence to download it.";
            return false;
        }

        var installer = new PiperVoiceInstaller(config.ModelsRoot);
        long downloadBytes = catalog.EstimatedDownloadBytes(voice, config.ModelsRoot);
        error = null;
        prepared = new PreparedVoiceInstall(
            DisplayId: voice.Id,
            InstalledBare: voice.Id,
            EstimatedBytes: downloadBytes,
            LicenceSummary: voice.Licence.Name,
            ExecuteAsync: async (log, bytes, token) =>
            {
                var r = await installer.InstallAsync(voice, log, bytes, token, catalog);
                return new VoiceInstallOutcome(r.Ok, voice.Id, r.Path, r.Message, TriggersPostInstall: true);
            });
        return true;
    }

    public bool IsInstalledForRemove(HostConfig config, string bareVoice) =>
        new PiperVoiceInstaller(config.ModelsRoot).IsInstalled(bareVoice);

    public bool TryResolveInstalledForRemove(
        HostConfig config,
        string bareVoice,
        out string canonicalBare,
        out string displayId,
        out bool isLastVoice)
    {
        canonicalBare = bareVoice;
        displayId = bareVoice;
        isLastVoice = true;
        return new PiperVoiceInstaller(config.ModelsRoot).IsInstalled(bareVoice);
    }

    public VoiceInstallResult RemoveOnDisk(HostConfig config, string canonicalBare, out bool noneLeft)
    {
        var installer = new PiperVoiceInstaller(config.ModelsRoot);
        var result = installer.Remove(canonicalBare);
        noneLeft = result.Ok;
        return result;
    }

    public void PurgeOptCachesAfterRemove(string modelsRoot, string canonicalBare, bool noneLeft)
    {
        string cacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
        OptCacheManager.PurgeOwner(cacheDir, "piper-" + canonicalBare);
        if (!new PiperVoiceInstaller(modelsRoot).HasAnyInstalledPhonikudVoice())
            OptCacheManager.PurgeOwner(cacheDir, PhonikudAssets.DependencyId);
    }

    public void InvalidateStore(HostConfig config) => config.PiperVoices.Invalidate();
}

internal sealed class KokoroCatalogProvider(Func<KokoroCatalog?> getCatalog) : IVoiceCatalogProvider
{
    public VoiceEngine Engine => VoiceEngine.Kokoro;
    public EngineDescriptor Descriptor => EngineCapabilities.Kokoro;
    public int LookupPriority => 30;

    public void AppendInstalledAndAvailable(
        HostConfig config,
        VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine,
        List<VoiceEntry> installed,
        List<VoiceEntry> available,
        List<string> notes)
    {
        var installer = new KokoroVoiceInstaller(config.ModelsRoot);
        var catalog = getCatalog();
        var installedIds = installer.Installed();
        var installedSet = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);

        foreach (string id in installedIds)
        {
            var entry = catalog?.Find(id);
            string qualified = VoiceId.For(Engine, id).ToString();
            string prec = config.PrecisionFor(qualified);
            bool isDefault = configuredDefaultEngine == Engine
                && string.Equals(configuredDefault.Bare, id, StringComparison.OrdinalIgnoreCase);
            int ramMb = catalog?.ModelFor(prec)?.EstimatedRamMb is > 0 and var catRam
                ? catRam
                : Descriptor.EstimatedRamMb(prec);

            installed.Add(new VoiceEntry(
                Id: qualified,
                Engine: Descriptor.Key,
                Name: entry?.Name ?? id,
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: entry?.Language.Code ?? HostConfig.KokoroLanguageForVoice(id),
                Language: entry?.Language.Display() ?? HostConfig.KokoroLanguageForVoice(id),
                Quality: !string.IsNullOrWhiteSpace(entry?.Grade) ? entry.Grade : null,
                SampleRate: entry?.SampleRate ?? Descriptor.DefaultSampleRate,
                Bytes: installer.VoiceBytesOnDisk(id),
                Licence: entry?.Licence.Name ?? "Apache-2.0",
                LicenceClass: entry?.Licence.Class ?? "apache",
                LicenceUrl: entry?.Licence.Url,
                EstimatedRamMb: ramMb));
        }

        DaemonServer.AppendSyntheticInstalledVoices(
            config, installed, Engine, Descriptor.StoreFolderName, ["*.bin"],
            "Apache-2.0", "apache", configuredDefault, configuredDefaultEngine, installedSet);

        if (catalog is not null)
        {
            foreach (var v in catalog.Voices)
            {
                if (installedSet.Contains(v.Id)) continue;
                string qualified = v.Qualified().ToString();
                string prec = config.PrecisionFor(qualified);
                int ramMb = catalog.ModelFor(prec)?.EstimatedRamMb is > 0 and var catRam
                    ? catRam
                    : Descriptor.EstimatedRamMb(prec);
                available.Add(new VoiceEntry(
                    Id: qualified,
                    Engine: Descriptor.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: v.Language.Code,
                    Language: v.Language.Display(),
                    Quality: !string.IsNullOrWhiteSpace(v.Grade) ? v.Grade : null,
                    SampleRate: v.SampleRate,
                    Bytes: catalog.EstimatedDownloadBytes(v, precision: prec, modelsRoot: config.ModelsRoot),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    EstimatedRamMb: ramMb));
            }
        }
    }

    public bool HasCatalogEntry(string bareVoice) =>
        getCatalog()?.Find(bareVoice) is not null;

    public bool TryPrepareInstall(
        HostConfig config,
        Request request,
        string bareVoice,
        string baseDir,
        out PreparedVoiceInstall? prepared,
        out string? error)
    {
        prepared = null;
        if (getCatalog() is not { } catalog)
        {
            error = $"no {KokoroCatalog.FileName} beside {baseDir} — " +
                    "this install has no Kokoro catalog to download from";
            return false;
        }

        if (catalog.Find(bareVoice) is not { } voice)
        {
            error = $"'{bareVoice}' is not in the Kokoro catalog. `vst-ctl voices` lists what is.";
            return false;
        }

        string qualifiedId = voice.Qualified().ToString();
        if (request.AcceptLicence != true)
        {
            error = $"{qualifiedId} is licensed \"{voice.Licence.Name}\"" +
                    (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                    ". Re-send with acceptLicence to download it.";
            return false;
        }

        var installer = new KokoroVoiceInstaller(config.ModelsRoot);
        string precision = config.PrecisionFor(qualifiedId);
        long downloadBytes = catalog.EstimatedDownloadBytes(voice, precision: precision, modelsRoot: config.ModelsRoot);
        error = null;
        prepared = new PreparedVoiceInstall(
            DisplayId: qualifiedId,
            InstalledBare: voice.Id,
            EstimatedBytes: downloadBytes,
            LicenceSummary: $"{precision}, {voice.Licence.Name}",
            ExecuteAsync: async (log, bytes, token) =>
            {
                var r = await installer.InstallAsync(voice, catalog, log: log, bytes: bytes, ct: token, precision: precision);
                return new VoiceInstallOutcome(r.Ok, qualifiedId, r.Path, r.Message);
            });
        return true;
    }

    public bool IsInstalledForRemove(HostConfig config, string bareVoice) =>
        new KokoroVoiceInstaller(config.ModelsRoot).IsInstalled(bareVoice)
        || (KokoroAssets.VoicePathFor(config.ModelsRoot, bareVoice) is { } p && File.Exists(p));

    public bool TryResolveInstalledForRemove(
        HostConfig config,
        string bareVoice,
        out string canonicalBare,
        out string displayId,
        out bool isLastVoice)
    {
        canonicalBare = bareVoice;
        displayId = VoiceId.For(Engine, bareVoice).ToString();
        string? voicePath = KokoroAssets.VoicePathFor(config.ModelsRoot, bareVoice);
        if (voicePath is null || !File.Exists(voicePath))
        {
            isLastVoice = false;
            return false;
        }

        isLastVoice = new KokoroVoiceInstaller(config.ModelsRoot).Installed()
            .All(v => string.Equals(v, bareVoice, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    public VoiceInstallResult RemoveOnDisk(HostConfig config, string canonicalBare, out bool noneLeft)
    {
        var installer = new KokoroVoiceInstaller(config.ModelsRoot);
        var result = installer.Remove(canonicalBare);
        noneLeft = result.Ok && installer.Installed().Count == 0;
        return result;
    }

    public void InvalidateStore(HostConfig config) => config.KokoroVoices.Invalidate();
}

internal sealed class PhononCatalogProvider(Func<PhononCatalog?> getCatalog) : IVoiceCatalogProvider
{
    public VoiceEngine Engine => VoiceEngine.Phonon;
    public EngineDescriptor Descriptor => EngineCapabilities.Phonon;
    public int LookupPriority => 40;

    public void AppendInstalledAndAvailable(
        HostConfig config,
        VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine,
        List<VoiceEntry> installed,
        List<VoiceEntry> available,
        List<string> notes)
    {
        var installer = new PhononVoiceInstaller(config.ModelsRoot);
        var catalog = getCatalog();
        var installedIds = installer.Installed();
        var installedSet = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);

        foreach (string id in installedIds)
        {
            var entry = catalog?.Find(id);
            string qualified = VoiceId.For(Engine, id).ToString();
            string prec = config.PrecisionFor(qualified);
            bool isDefault = configuredDefaultEngine == Engine
                && string.Equals(configuredDefault.Bare, id, StringComparison.OrdinalIgnoreCase);
            int ramMb = catalog?.EstimatedRamMb(prec) ?? Descriptor.EstimatedRamMb(prec);

            installed.Add(new VoiceEntry(
                Id: qualified,
                Engine: Descriptor.Key,
                Name: entry?.Name ?? id,
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: "en_US",
                Language: "English (General)",
                SampleRate: entry?.SampleRate ?? PhononConstants.SampleRate,
                Bytes: installer.BytesOnDisk(id),
                Licence: entry?.Licence.Name ?? "Apache-2.0",
                LicenceClass: entry?.Licence.Class ?? "apache",
                LicenceUrl: entry?.Licence.Url,
                EstimatedRamMb: ramMb));
        }

        bool hasRealMarker = File.Exists(PhononAssets.Int8ModelPathFor(config.ModelsRoot))
                             || File.Exists(PhononAssets.Fp32ModelPathFor(config.ModelsRoot))
                             || File.Exists(PhononAssets.MimiDecoderPathFor(config.ModelsRoot));
        if (!hasRealMarker)
        {
            DaemonServer.AppendSyntheticInstalledVoices(
                config, installed, Engine, Descriptor.StoreFolderName, ["*.bin", "*.json"],
                "Apache-2.0", "apache", configuredDefault, configuredDefaultEngine, installedSet);
        }

        if (catalog is not null)
        {
            foreach (var v in catalog.Voices)
            {
                if (installedSet.Contains(v.Id)) continue;
                string qualified = v.Qualified().ToString();
                string prec = config.PrecisionFor(qualified);
                available.Add(new VoiceEntry(
                    Id: qualified,
                    Engine: Descriptor.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: "en_US",
                    Language: "English (General)",
                    SampleRate: v.SampleRate,
                    Bytes: catalog.EstimatedDownloadBytes(v, modelsRoot: config.ModelsRoot, precision: prec),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    EstimatedRamMb: catalog.EstimatedRamMb(prec)));
            }
        }
    }

    public bool HasCatalogEntry(string bareVoice) =>
        getCatalog()?.Find(bareVoice) is not null;

    public bool TryPrepareInstall(
        HostConfig config,
        Request request,
        string bareVoice,
        string baseDir,
        out PreparedVoiceInstall? prepared,
        out string? error)
    {
        prepared = null;
        if (getCatalog() is not { } catalog)
        {
            error = $"no {PhononCatalog.FileName} beside {baseDir} — " +
                    "this install has no Phonon catalog to download from";
            return false;
        }

        if (catalog.Find(bareVoice) is not { } voice)
        {
            error = $"'{bareVoice}' is not in the Phonon catalog. `vst-ctl voices` lists what is.";
            return false;
        }

        string qualifiedId = voice.Qualified().ToString();
        if (request.AcceptLicence != true)
        {
            error = $"{qualifiedId} is licensed \"{voice.Licence.Name}\"" +
                    (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                    ". Re-send with acceptLicence to download it.";
            return false;
        }

        var installer = new PhononVoiceInstaller(config.ModelsRoot);
        string precision = config.PrecisionFor(qualifiedId);
        long downloadBytes = catalog.EstimatedDownloadBytes(voice, modelsRoot: config.ModelsRoot, precision: precision);
        error = null;
        prepared = new PreparedVoiceInstall(
            DisplayId: qualifiedId,
            InstalledBare: voice.Id,
            EstimatedBytes: downloadBytes,
            LicenceSummary: $"{precision}, {voice.Licence.Name}",
            ExecuteAsync: async (log, bytes, token) =>
            {
                var r = await installer.InstallAsync(voice, catalog, log: log, bytes: bytes, ct: token, precision: precision);
                return new VoiceInstallOutcome(r.Ok, qualifiedId, r.Path, r.Message);
            });
        return true;
    }

    public bool IsInstalledForRemove(HostConfig config, string bareVoice) =>
        new PhononVoiceInstaller(config.ModelsRoot).IsInstalled(bareVoice)
        || (PhononAssets.VoicePathFor(config.ModelsRoot, bareVoice) is { } p && File.Exists(p));

    public bool TryResolveInstalledForRemove(
        HostConfig config,
        string bareVoice,
        out string canonicalBare,
        out string displayId,
        out bool isLastVoice)
    {
        canonicalBare = bareVoice;
        displayId = VoiceId.For(Engine, bareVoice).ToString();
        string? voicePath = PhononAssets.VoicePathFor(config.ModelsRoot, bareVoice);
        if (voicePath is null || !File.Exists(voicePath))
        {
            isLastVoice = false;
            return false;
        }

        isLastVoice = new PhononVoiceInstaller(config.ModelsRoot).Installed()
            .All(v => string.Equals(v, bareVoice, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    public VoiceInstallResult RemoveOnDisk(HostConfig config, string canonicalBare, out bool noneLeft)
    {
        var installer = new PhononVoiceInstaller(config.ModelsRoot);
        var result = installer.Remove(canonicalBare);
        noneLeft = result.Ok && installer.Installed().Count == 0;
        return result;
    }

    public void InvalidateStore(HostConfig config) => config.PhononVoices.Invalidate();
}

internal sealed class BlueTtsCatalogProvider(Func<BlueTtsCatalog?> getCatalog) : IVoiceCatalogProvider
{
    public VoiceEngine Engine => VoiceEngine.BlueTts;
    public EngineDescriptor Descriptor => EngineCapabilities.BlueTts;
    public int LookupPriority => 50;

    public bool ReportPacks(HostConfig config)
    {
        if (getCatalog() is not null) return true;
        if (new BlueTtsVoiceInstaller(config.ModelsRoot).Installed().Count > 0) return true;
        string dir = BlueTtsAssets.DirectoryFor(config.ModelsRoot);
        return File.Exists(Path.Combine(dir, BlueTtsAssets.TextEncoderFileName))
               || File.Exists(Path.Combine(dir, BlueTtsAssets.DurationPredictorFileName))
               || File.Exists(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName))
               || File.Exists(Path.Combine(dir, BlueTtsAssets.VectorEstimatorFp32FileName))
               || File.Exists(Path.Combine(dir, BlueTtsAssets.VocoderFileName));
    }

    public void AppendInstalledAndAvailable(
        HostConfig config,
        VoiceId configuredDefault,
        VoiceEngine configuredDefaultEngine,
        List<VoiceEntry> installed,
        List<VoiceEntry> available,
        List<string> notes)
    {
        var installer = new BlueTtsVoiceInstaller(config.ModelsRoot);
        var catalog = getCatalog();
        var installedIds = installer.Installed();
        var installedSet = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);
        bool hasHebrew = config.BlueTtsVoices.HasHebrewPack;

        foreach (string id in installedIds)
        {
            var entry = catalog?.Find(id);
            string qualified = VoiceId.For(Engine, id).ToString();
            string prec = config.PrecisionFor(qualified);
            bool isDefault = configuredDefaultEngine == Engine
                && string.Equals(configuredDefault.Bare, id, StringComparison.OrdinalIgnoreCase);
            bool isCloned = entry is null && config.BlueTtsVoices.IsClonedVoice(id);
            int ramMb = catalog?.EstimatedRamMb(prec) ?? Descriptor.EstimatedRamMb(prec);

            installed.Add(new VoiceEntry(
                Id: qualified,
                Engine: Descriptor.Key,
                Name: entry?.Name ?? (isCloned ? $"{id} (cloned)" : id),
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: hasHebrew ? "he_IL" : "en_US",
                Language: hasHebrew
                    ? "Hebrew / English / ES / IT / DE / RU"
                    : "English / ES / IT / DE / RU (Hebrew optional)",
                SampleRate: entry?.SampleRate ?? BlueTtsAssets.SampleRate,
                Bytes: installer.BytesOnDisk(id),
                Licence: entry?.Licence.Name ?? (isCloned ? "Local cloned voice" : "MIT + OpenRAIL-M vocoder"),
                LicenceClass: entry?.Licence.Class ?? (isCloned ? "local" : "openrail-m"),
                LicenceUrl: entry?.Licence.Url,
                EstimatedRamMb: ramMb));
        }

        string blueDir = BlueTtsAssets.DirectoryFor(config.ModelsRoot);
        bool hasRealMarker = File.Exists(Path.Combine(blueDir, BlueTtsAssets.TextEncoderFileName))
                             || File.Exists(Path.Combine(blueDir, BlueTtsAssets.DurationPredictorFileName))
                             || File.Exists(Path.Combine(blueDir, BlueTtsAssets.VectorEstimatorInt8FileName))
                             || File.Exists(Path.Combine(blueDir, BlueTtsAssets.VectorEstimatorFp32FileName))
                             || File.Exists(Path.Combine(blueDir, BlueTtsAssets.VocoderFileName));
        if (!hasRealMarker)
        {
            DaemonServer.AppendSyntheticInstalledVoices(
                config, installed, Engine, Descriptor.StoreFolderName, ["*.json", "*.bin"],
                "MIT", "mit", configuredDefault, configuredDefaultEngine, installedSet);
        }

        if (catalog is not null)
        {
            foreach (var v in catalog.Voices)
            {
                if (installedSet.Contains(v.Id)) continue;
                string qualified = v.Qualified().ToString();
                string prec = config.PrecisionFor(qualified);
                available.Add(new VoiceEntry(
                    Id: qualified,
                    Engine: Descriptor.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: "en_US",
                    Language: "Multilingual (EN / HE / ES / IT / DE / RU)",
                    SampleRate: v.SampleRate,
                    Bytes: catalog.EstimatedDownloadBytes(v, modelsRoot: config.ModelsRoot, precision: prec, includeHebrew: false),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    EstimatedRamMb: catalog.EstimatedRamMb(prec)));
            }
        }
    }

    public bool HasCatalogEntry(string bareVoice) =>
        getCatalog()?.Find(bareVoice) is not null;

    public bool TryPrepareInstall(
        HostConfig config,
        Request request,
        string bareVoice,
        string baseDir,
        out PreparedVoiceInstall? prepared,
        out string? error)
    {
        prepared = null;
        if (getCatalog() is not { } catalog)
        {
            error = $"no {BlueTtsCatalog.FileName} beside {baseDir} — " +
                    "this install has no BlueTTS catalog to download from";
            return false;
        }

        string bareLower = bareVoice.Trim().ToLowerInvariant();
        string? packId = bareLower switch
        {
            "hebrew" or "renikud" or "bluetts-hebrew" => BlueTtsCatalog.HebrewDependencyId,
            "cloner" or "reference_encoder" or "bluetts-cloner" => BlueTtsCatalog.ClonerDependencyId,
            "fp32" or "bluetts-fp32" => BlueTtsCatalog.Fp32DependencyId,
            "int8" or "bluetts-int8" => BlueTtsCatalog.Int8DependencyId,
            _ => null,
        };

        var installer = new BlueTtsVoiceInstaller(config.ModelsRoot);
        if (packId is not null)
        {
            if (!catalog.SharedDependencies.TryGetValue(packId, out var pack))
            {
                error = $"BlueTTS catalog does not declare pack '{packId}'.";
                return false;
            }

            string packLabel = VoiceId.For(Engine, bareVoice).ToString();
            long missingBytes = catalog.MissingDependencyBytes(packId, config.ModelsRoot);
            if (request.AcceptLicence != true)
            {
                error = $"{pack.Name} ({FormatBytesShort(pack.Bytes)}) is licensed \"{pack.Licence.Name}\"" +
                        (string.IsNullOrWhiteSpace(pack.Licence.Url) ? "" : $" ({pack.Licence.Url})") +
                        ". Re-send with acceptLicence to download it.";
                return false;
            }

            error = null;
            prepared = new PreparedVoiceInstall(
                DisplayId: packLabel,
                InstalledBare: bareVoice,
                EstimatedBytes: missingBytes,
                LicenceSummary: pack.Licence.Name,
                ExecuteAsync: async (log, bytes, token) =>
                {
                    var r = packId switch
                    {
                        BlueTtsCatalog.HebrewDependencyId => await installer.InstallHebrewPackAsync(catalog, log, bytes, token),
                        BlueTtsCatalog.ClonerDependencyId => await installer.InstallClonerAsync(catalog, log, bytes, token),
                        _ => await installer.InstallSharedPackAsync(catalog, packId, log, bytes, token),
                    };
                    string? notice = r.Ok && packId == BlueTtsCatalog.HebrewDependencyId && installer.Installed().Count == 0
                        ? "Download any BlueTTS voice under AVAILABLE below to speak Hebrew with BlueTTS."
                        : null;
                    return new VoiceInstallOutcome(r.Ok, packLabel, r.Path, r.Message, Notice: notice);
                });
            return true;
        }

        if (catalog.Find(bareVoice) is not { } voice)
        {
            error = $"'{bareVoice}' is not in the BlueTTS catalog. `vst-ctl voices` lists what is.";
            return false;
        }

        string qualifiedId = voice.Qualified().ToString();
        if (request.AcceptLicence != true)
        {
            error = $"{qualifiedId} is licensed \"{voice.Licence.Name}\"" +
                    (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                    ". Re-send with acceptLicence to download it.";
            return false;
        }

        string precision = config.PrecisionFor(qualifiedId);
        bool includeHebrew = !string.IsNullOrWhiteSpace(request.Language)
            && string.Equals(BlueTtsAssets.NormalizeModelLanguage(request.Language), "he", StringComparison.OrdinalIgnoreCase);
        long downloadBytes = catalog.EstimatedDownloadBytes(
            voice, modelsRoot: config.ModelsRoot, precision: precision, includeHebrew: includeHebrew);
        error = null;
        prepared = new PreparedVoiceInstall(
            DisplayId: qualifiedId,
            InstalledBare: voice.Id,
            EstimatedBytes: downloadBytes,
            LicenceSummary: $"{precision}{(includeHebrew ? ", +hebrew" : "")}, {voice.Licence.Name}",
            ExecuteAsync: async (log, bytes, token) =>
            {
                var r = await installer.InstallAsync(
                    voice, catalog, log: log, bytes: bytes, ct: token,
                    precision: precision, includeHebrew: includeHebrew);
                return new VoiceInstallOutcome(r.Ok, qualifiedId, r.Path, r.Message);
            });
        return true;
    }

    public bool IsInstalledForRemove(HostConfig config, string bareVoice) =>
        new BlueTtsVoiceInstaller(config.ModelsRoot).IsInstalled(bareVoice)
        || (StorePath.IsSafeVoiceId(bareVoice)
            && StorePath.Under(BlueTtsAssets.VoicesDirectoryFor(config.ModelsRoot), bareVoice + ".json") is { } bp
            && File.Exists(bp));

    public bool TryResolveInstalledForRemove(
        HostConfig config,
        string bareVoice,
        out string canonicalBare,
        out string displayId,
        out bool isLastVoice)
    {
        canonicalBare = bareVoice;
        displayId = VoiceId.For(Engine, bareVoice).ToString();
        string? voicePath = StorePath.IsSafeVoiceId(bareVoice)
            ? StorePath.Under(BlueTtsAssets.VoicesDirectoryFor(config.ModelsRoot), bareVoice + ".json")
            : null;
        if (voicePath is null || !File.Exists(voicePath))
        {
            isLastVoice = false;
            return false;
        }

        isLastVoice = new BlueTtsVoiceInstaller(config.ModelsRoot).Installed()
            .All(v => string.Equals(v, bareVoice, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    public VoiceInstallResult RemoveOnDisk(HostConfig config, string canonicalBare, out bool noneLeft)
    {
        var installer = new BlueTtsVoiceInstaller(config.ModelsRoot);
        var result = installer.Remove(canonicalBare);
        noneLeft = result.Ok && installer.Installed().Count == 0;
        return result;
    }

    public void InvalidateStore(HostConfig config) => config.BlueTtsVoices.Invalidate();

    private static string FormatBytesShort(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024 * 1024)} MB"
            : $"{Math.Max(1, (bytes + 512) / 1024)} KB";
}
