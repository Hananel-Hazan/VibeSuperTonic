using System.Text;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The three voice verbs — P4's half of the daemon.
///
/// <para><b>Verbs before tabs</b>, the rule <c>benchmark</c> was landed under and
/// the reason Phase 8 was resequenced when it turned out a button had been wired
/// to nothing. All three of these have to work over ssh on a machine with no
/// window, and the Voices tab calls exactly them rather than reaching into the
/// store itself.</para>
///
/// <para>A partial of <see cref="DaemonServer"/> rather than a service of its
/// own, because every one of them needs the same three things the rest of the
/// server needs — the live config, the engine router, and the session's idea of
/// whether it is busy — and threading those through a second object would buy
/// nothing but a constructor.</para>
/// </summary>
public sealed partial class DaemonServer
{
    /// <summary>
    /// The catalog, loaded once and kept. It is a shipped file next to the
    /// executable that cannot change without the program being replaced, so
    /// re-reading it per request would be a syscall in service of nothing —
    /// unlike <c>settings.json</c>, which a user edits while the daemon runs.
    /// </summary>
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

    /// <summary>One install/remove mutation at a time so concurrent fetches/deletes never race on one directory.</summary>
    private int _installing;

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

    private SupertonicVoiceInstaller SupertonicInstaller() => new(_config.ModelsRoot);
    private PiperVoiceInstaller Installer() => new(_config.ModelsRoot);
    private KokoroVoiceInstaller KokoroInstaller() => new(_config.ModelsRoot);
    private PhononVoiceInstaller PhononInstaller() => new(_config.ModelsRoot);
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

        var supertonicInstaller = SupertonicInstaller();
        var supertonicManifest = SupertonicManifestInstance();
        var installer = Installer();
        var kokoroInstaller = KokoroInstaller();
        var phononInstaller = PhononInstaller();
        var blueTtsInstaller = BlueTtsInstaller();
        var catalog = Catalog();
        var kokoroCatalog = KokoroCatalogInstance();
        var phononCatalog = PhononCatalogInstance();
        var blueTtsCatalog = BlueTtsCatalogInstance();
        var notes = new List<string>();

        string effectiveVoice;
        lock (_configGate)
        {
            effectiveVoice = EffectiveVoice;
        }

        var def = VoiceId.Parse(effectiveVoice);
        VoiceEngine defEngine;
        bool defaultInstalled;
        lock (_configGate)
        {
            defEngine = _config.ResolveEngine(effectiveVoice);
            defaultInstalled = _config.IsVoiceInstalled(effectiveVoice);
        }

        bool defaultIsPiper = defEngine == VoiceEngine.Piper && IsPiperVoice(def.Bare);

        var installed = new List<VoiceEntry>();

        IReadOnlyList<string> styles = supertonicInstaller.IsModelInstalled()
            ? supertonicInstaller.Installed()
            : (!supertonicInstaller.HasAnyOnnxFile()
                ? SupertonicVoiceStore.InstalledStyles(_config.ModelsRoot)
                : Array.Empty<string>());
        var installedSupertonicSet = new HashSet<string>(styles, StringComparer.OrdinalIgnoreCase);

        bool defaultIsStyle = defEngine == VoiceEngine.Supertonic
            && installedSupertonicSet.Contains(def.Bare);
        if (defEngine == VoiceEngine.Supertonic)
            defaultInstalled = defaultIsStyle;

        foreach (string style in styles)
        {
            bool isDefault = defEngine == VoiceEngine.Supertonic
                && string.Equals(def.Bare, style, StringComparison.OrdinalIgnoreCase);
            installed.Add(new VoiceEntry(
                Id: VoiceId.ForSupertonic(style).ToString(),
                Engine: EngineCapabilities.Supertonic.Key,
                Name: SupertonicVoiceInstaller.DisplayNameFor(style),
                Installed: true,
                IsDefault: isDefault,
                Language: $"{SupertonicLanguages.All.Length} languages",
                SampleRate: EngineCapabilities.Supertonic.DefaultSampleRate,
                Bytes: supertonicInstaller.BytesOnDisk(style),
                Licence: SupertonicVoiceInstaller.LicenceName,
                LicenceClass: SupertonicVoiceInstaller.LicenceClass,
                LicenceUrl: SupertonicVoiceInstaller.LicenceUrl,
                Speakers: 1,
                SpeakerNames: [style],
                EstimatedRamMb: EngineCapabilities.Supertonic.EstimatedRamMb()));
        }

        if (!defaultInstalled && !defaultIsStyle)
        {
            notes.Add($"the configured default voice '{effectiveVoice}' is not installed — " +
                      "the next press will refuse until another is chosen.");
        }

        var installedIds = installer.Installed();
        var installedSet = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);

        foreach (string id in installedIds)
        {
            var entry = catalog?.Find(id);
            var cfg = _config.PiperVoices.Config(id);
            bool isDefault = defaultIsPiper
                && string.Equals(def.Bare, id, StringComparison.OrdinalIgnoreCase);
            int ramMb = entry is not null
                ? catalog!.EstimatedRamMb(entry)
                : EngineCapabilities.Piper.EstimatedRamMb()
                  + (cfg?.IsPhonikud == true ? PhonikudAssets.DefaultEstimatedRamMb : 0);

            installed.Add(new VoiceEntry(
                Id: VoiceId.ForPiper(id).WithSpeaker(isDefault ? def.Speaker : null).ToString(),
                Engine: "piper",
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
                Calibrated: _config.PiperVoices.Calibration(id) is not null,
                EstimatedRamMb: ramMb));
        }

        // Installed Kokoro voices (enriched from kokoro-voices.json when present).
        var installedKokoroIds = kokoroInstaller.Installed();
        var installedKokoroSet = new HashSet<string>(installedKokoroIds, StringComparer.OrdinalIgnoreCase);
        foreach (string id in installedKokoroIds)
        {
            var entry = kokoroCatalog?.Find(id);
            string qualified = VoiceId.ForKokoro(id).ToString();
            string prec = _config.PrecisionFor(qualified);
            bool isDefault = defEngine == VoiceEngine.Kokoro
                && string.Equals(def.Bare, id, StringComparison.OrdinalIgnoreCase);
            int ramMb = kokoroCatalog?.ModelFor(prec)?.EstimatedRamMb is > 0 and var catRam
                ? catRam
                : EngineCapabilities.Kokoro.EstimatedRamMb(prec);

            installed.Add(new VoiceEntry(
                Id: qualified,
                Engine: EngineCapabilities.Kokoro.Key,
                Name: entry?.Name ?? id,
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: entry?.Language.Code ?? HostConfig.KokoroLanguageForVoice(id),
                Language: entry?.Language.Display() ?? HostConfig.KokoroLanguageForVoice(id),
                Quality: !string.IsNullOrWhiteSpace(entry?.Grade) ? entry.Grade : null,
                SampleRate: entry?.SampleRate ?? EngineCapabilities.Kokoro.DefaultSampleRate,
                Bytes: kokoroInstaller.VoiceBytesOnDisk(id),
                Licence: entry?.Licence.Name ?? "Apache-2.0",
                LicenceClass: entry?.Licence.Class ?? "apache",
                LicenceUrl: entry?.Licence.Url,
                EstimatedRamMb: ramMb));
        }
        AppendInstalledEngineVoices(installed, VoiceEngine.Kokoro, "kokoro", ["*.bin"], "Apache-2.0", "apache", def, defEngine, installedKokoroSet);

        // Installed Phonon voices (enriched from phonon-voices.json when present).
        var installedPhononIds = phononInstaller.Installed();
        var installedPhononSet = new HashSet<string>(installedPhononIds, StringComparer.OrdinalIgnoreCase);
        foreach (string id in installedPhononIds)
        {
            var entry = phononCatalog?.Find(id);
            string qualified = VoiceId.ForPhonon(id).ToString();
            string prec = _config.PrecisionFor(qualified);
            bool isDefault = defEngine == VoiceEngine.Phonon
                && string.Equals(def.Bare, id, StringComparison.OrdinalIgnoreCase);
            int ramMb = phononCatalog?.EstimatedRamMb(prec) ?? EngineCapabilities.Phonon.EstimatedRamMb(prec);

            installed.Add(new VoiceEntry(
                Id: qualified,
                Engine: EngineCapabilities.Phonon.Key,
                Name: entry?.Name ?? id,
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: "en_US",
                Language: "English (General)",
                SampleRate: entry?.SampleRate ?? PhononConstants.SampleRate,
                Bytes: phononInstaller.BytesOnDisk(id),
                Licence: entry?.Licence.Name ?? "Apache-2.0",
                LicenceClass: entry?.Licence.Class ?? "apache",
                LicenceUrl: entry?.Licence.Url,
                EstimatedRamMb: ramMb));
        }
        bool hasRealPhononMarker = File.Exists(PhononAssets.Int8ModelPathFor(_config.ModelsRoot))
                                   || File.Exists(PhononAssets.Fp32ModelPathFor(_config.ModelsRoot))
                                   || File.Exists(PhononAssets.MimiDecoderPathFor(_config.ModelsRoot));
        if (!hasRealPhononMarker)
            AppendInstalledEngineVoices(installed, VoiceEngine.Phonon, "phonon", ["*.bin", "*.json"], "Apache-2.0", "apache", def, defEngine, installedPhononSet);

        // Installed BlueTTS V3 voices (built-in catalog voices + local Stage 4B cloned voices).
        var installedBlueTtsIds = blueTtsInstaller.Installed();
        var installedBlueTtsSet = new HashSet<string>(installedBlueTtsIds, StringComparer.OrdinalIgnoreCase);
        bool hasBlueTtsHebrew = _config.BlueTtsVoices.HasHebrewPack;
        foreach (string id in installedBlueTtsIds)
        {
            var entry = blueTtsCatalog?.Find(id);
            string qualified = VoiceId.ForBlueTts(id).ToString();
            string prec = _config.PrecisionFor(qualified);
            bool isDefault = defEngine == VoiceEngine.BlueTts
                && string.Equals(def.Bare, id, StringComparison.OrdinalIgnoreCase);
            bool isCloned = entry is null && _config.BlueTtsVoices.IsClonedVoice(id);
            int ramMb = blueTtsCatalog?.EstimatedRamMb(prec) ?? EngineCapabilities.BlueTts.EstimatedRamMb(prec);

            installed.Add(new VoiceEntry(
                Id: qualified,
                Engine: EngineCapabilities.BlueTts.Key,
                Name: entry?.Name ?? (isCloned ? $"{id} (cloned)" : id),
                Installed: true,
                IsDefault: isDefault,
                LanguageCode: hasBlueTtsHebrew ? "he_IL" : "en_US",
                Language: hasBlueTtsHebrew
                    ? "Hebrew / English / ES / IT / DE / RU"
                    : "English / ES / IT / DE / RU (Hebrew optional)",
                SampleRate: entry?.SampleRate ?? BlueTtsAssets.SampleRate,
                Bytes: blueTtsInstaller.BytesOnDisk(id),
                Licence: entry?.Licence.Name ?? (isCloned ? "Local cloned voice" : "MIT + OpenRAIL-M vocoder"),
                LicenceClass: entry?.Licence.Class ?? (isCloned ? "local" : "openrail-m"),
                LicenceUrl: entry?.Licence.Url,
                EstimatedRamMb: ramMb));
        }
        string blueDir = BlueTtsAssets.DirectoryFor(_config.ModelsRoot);
        bool hasRealBlueTtsMarker = File.Exists(Path.Combine(blueDir, BlueTtsAssets.TextEncoderFileName))
                                    || File.Exists(Path.Combine(blueDir, BlueTtsAssets.DurationPredictorFileName))
                                    || File.Exists(Path.Combine(blueDir, BlueTtsAssets.VectorEstimatorInt8FileName))
                                    || File.Exists(Path.Combine(blueDir, BlueTtsAssets.VectorEstimatorFp32FileName))
                                    || File.Exists(Path.Combine(blueDir, BlueTtsAssets.VocoderFileName));
        if (!hasRealBlueTtsMarker)
            AppendInstalledEngineVoices(installed, VoiceEngine.BlueTts, "bluetts", ["*.json", "*.bin"], "MIT", "mit", def, defEngine, installedBlueTtsSet);

        var available = new List<VoiceEntry>();
        if (supertonicManifest is not null)
        {
            foreach (var v in SupertonicVoiceInstaller.CatalogVoices(supertonicManifest))
            {
                if (installedSupertonicSet.Contains(v.Id)) continue;
                available.Add(new VoiceEntry(
                    Id: v.Qualified().ToString(),
                    Engine: EngineCapabilities.Supertonic.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    Language: $"Multilingual ({SupertonicLanguages.All.Length} languages)",
                    SampleRate: EngineCapabilities.Supertonic.DefaultSampleRate,
                    Bytes: supertonicInstaller.EstimatedDownloadBytes(supertonicManifest, v),
                    Licence: SupertonicVoiceInstaller.LicenceName,
                    LicenceClass: SupertonicVoiceInstaller.LicenceClass,
                    LicenceUrl: SupertonicVoiceInstaller.LicenceUrl,
                    EstimatedRamMb: EngineCapabilities.Supertonic.EstimatedRamMb()));
            }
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
                    Engine: "piper",
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: v.Language.Code,
                    Language: v.Language.Display(),
                    Quality: v.Quality,
                    SampleRate: v.SampleRate,
                    Bytes: catalog.EstimatedDownloadBytes(v, _config.ModelsRoot),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    Speakers: v.Speakers,
                    SpeakerNames: v.SpeakerNames,
                    EstimatedRamMb: catalog.EstimatedRamMb(v)));
            }
        }

        if (kokoroCatalog is not null)
        {
            foreach (var v in kokoroCatalog.Voices)
            {
                if (installedKokoroSet.Contains(v.Id)) continue;
                string qualified = v.Qualified().ToString();
                string prec = _config.PrecisionFor(qualified);
                int ramMb = kokoroCatalog.ModelFor(prec)?.EstimatedRamMb is > 0 and var catRam
                    ? catRam
                    : EngineCapabilities.Kokoro.EstimatedRamMb(prec);
                available.Add(new VoiceEntry(
                    Id: qualified,
                    Engine: EngineCapabilities.Kokoro.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: v.Language.Code,
                    Language: v.Language.Display(),
                    Quality: !string.IsNullOrWhiteSpace(v.Grade) ? v.Grade : null,
                    SampleRate: v.SampleRate,
                    Bytes: kokoroCatalog.EstimatedDownloadBytes(v, precision: prec, modelsRoot: _config.ModelsRoot),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    EstimatedRamMb: ramMb));
            }
        }

        if (phononCatalog is not null)
        {
            foreach (var v in phononCatalog.Voices)
            {
                if (installedPhononSet.Contains(v.Id)) continue;
                string qualified = v.Qualified().ToString();
                string prec = _config.PrecisionFor(qualified);
                available.Add(new VoiceEntry(
                    Id: qualified,
                    Engine: EngineCapabilities.Phonon.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: "en_US",
                    Language: "English (General)",
                    SampleRate: v.SampleRate,
                    Bytes: phononCatalog.EstimatedDownloadBytes(v, modelsRoot: _config.ModelsRoot, precision: prec),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    EstimatedRamMb: phononCatalog.EstimatedRamMb(prec)));
            }
        }

        if (blueTtsCatalog is not null)
        {
            foreach (var v in blueTtsCatalog.Voices)
            {
                if (installedBlueTtsSet.Contains(v.Id)) continue;
                string qualified = v.Qualified().ToString();
                string prec = _config.PrecisionFor(qualified);
                available.Add(new VoiceEntry(
                    Id: qualified,
                    Engine: EngineCapabilities.BlueTts.Key,
                    Name: v.Name,
                    Installed: false,
                    IsDefault: false,
                    LanguageCode: "en_US",
                    Language: "Multilingual (EN / HE / ES / IT / DE / RU)",
                    SampleRate: v.SampleRate,
                    Bytes: blueTtsCatalog.EstimatedDownloadBytes(v, modelsRoot: _config.ModelsRoot, precision: prec, includeHebrew: false),
                    Licence: v.Licence.Name,
                    LicenceClass: v.Licence.Class,
                    LicenceUrl: v.Licence.Url,
                    EstimatedRamMb: blueTtsCatalog.EstimatedRamMb(prec)));
            }
        }

        bool reportBlueTtsPacks = blueTtsCatalog is not null || installedBlueTtsIds.Count > 0 || hasRealBlueTtsMarker;
        return new Response
        {
            Ok = true,
            Voices = new VoicesPayload(
                installed, available, installer.StoreRoot,
                catalog?.Source?.Revision,
                notes.Count > 0 ? notes : null,
                BlueTtsHebrewInstalled: reportBlueTtsPacks ? _config.BlueTtsVoices.HasHebrewPack : null,
                BlueTtsClonerInstalled: reportBlueTtsPacks ? _config.BlueTtsVoices.HasReferenceEncoder : null),
        };
    }

    private bool IsPiperVoice(string bareId) => _config.PiperVoices.ModelPath(bareId) is not null;

    private void AppendInstalledEngineVoices(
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
            string engineDir = Path.Combine(_config.ModelsRoot, folder);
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
                    EstimatedRamMb: desc.EstimatedRamMb(_config.PrecisionFor(vid.ToString()))));
            }
        }
        catch { /* unreadable engine directory is non-fatal */ }
    }

    // ----------------------------------------------------------------- install

    /// <summary>
    /// Download one catalog voice, reporting progress as it goes, then calibrate
    /// it in the background.
    ///
    /// <para><b>Multi-reply, like the sweep.</b> Same contract, so a client reads
    /// lines until one arrives without <see cref="Response.VoiceProgress"/> set.
    /// A 137 MB voice is minutes on a domestic link and there is nothing else the
    /// user can be told in the meantime.</para>
    /// </summary>
    private async Task VoiceInstallAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        RefreshConfig(force: false);

        if (string.IsNullOrWhiteSpace(request.Voice))
        {
            await WriteAsync(writer, Response.Fail("voice install needs a voice id"));
            return;
        }

        var wanted = VoiceId.Parse(request.Voice);
        if (wanted.Engine == VoiceEngine.Supertonic)
        {
            await InstallSupertonicVoiceAsync(writer, request, wanted, token);
            return;
        }
        if (wanted.Engine == VoiceEngine.Kokoro)
        {
            await InstallKokoroVoiceAsync(writer, request, wanted, token);
            return;
        }
        if (wanted.Engine == VoiceEngine.Phonon)
        {
            await InstallPhononVoiceAsync(writer, request, wanted, token);
            return;
        }
        if (wanted.Engine == VoiceEngine.BlueTts)
        {
            await InstallBlueTtsVoiceAsync(writer, request, wanted, token);
            return;
        }
        if (!wanted.MayBePiper)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{request.Voice.Trim()}' is a {EngineCapabilities.For(wanted.Engine).DisplayName} voice and cannot be downloaded via voice install."));
            return;
        }

        // Unqualified ids check Piper first (preserving existing behavior), then fall back
        // to Supertonic, Kokoro, Phonon, and BlueTTS catalogs when no Piper voice matches.
        if (wanted.Engine == VoiceEngine.Unspecified
            && Catalog()?.Find(wanted.Bare) is null)
        {
            if (SupertonicVoiceInstaller.FindVoice(SupertonicManifestInstance(), wanted.Bare) is not null)
            {
                await InstallSupertonicVoiceAsync(writer, request, VoiceId.ForSupertonic(wanted.Bare), token);
                return;
            }
            if (KokoroCatalogInstance()?.Find(wanted.Bare) is not null)
            {
                await InstallKokoroVoiceAsync(writer, request, VoiceId.ForKokoro(wanted.Bare), token);
                return;
            }
            if (PhononCatalogInstance()?.Find(wanted.Bare) is not null)
            {
                await InstallPhononVoiceAsync(writer, request, VoiceId.ForPhonon(wanted.Bare), token);
                return;
            }
            if (BlueTtsCatalogInstance()?.Find(wanted.Bare) is not null)
            {
                await InstallBlueTtsVoiceAsync(writer, request, VoiceId.ForBlueTts(wanted.Bare), token);
                return;
            }
        }

        if (Catalog() is not { } catalog)
        {
            await WriteAsync(writer, Response.Fail(
                $"no {PiperCatalog.FileName} beside {LinuxDataPaths.BaseDir} — " +
                "this install has no catalog to download from"));
            return;
        }

        if (catalog.Find(wanted.Bare) is not { } voice)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{wanted.Bare}' is not in the catalog. `vst-ctl voices` lists what is."));
            return;
        }

        // Trap 7, enforced rather than documented. The daemon has no screen, so
        // what it can insist on is that the client claims to have shown one — and
        // the refusal names the terms so a script can accept them deliberately
        // rather than by discovering a flag.
        if (request.AcceptLicence != true)
        {
            await WriteAsync(writer, Response.Fail(
                $"{voice.Id} is licensed \"{voice.Licence.Name}\"" +
                (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                (voice.Licence.IsNonCommercial ? " — NON-COMMERCIAL USE ONLY" : "") +
                ". Re-send with acceptLicence to download it."));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install is already running"));
            return;
        }

        try
        {
            var installer = Installer();

            // Progress is written from the downloader's thread, and a StreamWriter
            // is not thread-safe. One writer, one lock, and the terminal reply
            // takes the same one.
            //
            // INLINE, NOT Progress<T>. Progress<T> posts each report to the thread
            // pool (there is no SynchronizationContext here), so a report could run
            // after the terminal reply, after the client read it and hung up, and
            // after ServeAsync disposed the stream: ObjectDisposedException in a
            // pool work item ends the daemon. Inline also keeps the lines in order.
            var writeLock = new object();
            var log = new InlineProgress<string>(line =>
            {
                lock (writeLock)
                {
                    try
                    {
                        writer.WriteLine(Protocol.Encode(new Response
                        {
                            Ok = true,
                            VoiceProgress = new VoiceProgress(voice.Id, Message: line),
                        }));
                    }
                    catch (IOException) { /* the client went away; the install continues */ }
                    catch (ObjectDisposedException) { }
                }
            });

            var bytes = new InlineProgress<DownloadProgress>(p =>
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
                                voice.Id, Path.GetFileName(p.Path), received, total),
                        }));
                    }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
            });

            long downloadBytes = catalog.EstimatedDownloadBytes(voice, _config.ModelsRoot);
            Log($"voice install: {voice.Id} ({downloadBytes / (1024 * 1024)} MB, {voice.Licence.Name})");

            VoiceInstallResult result;
            try
            {
                result = await installer.InstallAsync(voice, log, bytes, token, catalog);
            }
            catch (OperationCanceledException)
            {
                Log($"voice install: {voice.Id} cancelled");
                WriteLocked(writer, writeLock, Response.Fail($"{voice.Id} install cancelled"));
                return;
            }

            if (!result.Ok)
            {
                Log($"voice install: {result.Message}");
                WriteLocked(writer, writeLock, new Response
                {
                    Ok = false,
                    Error = result.Message,
                    Voice = new VoiceActionPayload(voice.Id, false, result.Path, result.Message),
                });
                return;
            }

            // THE STORE MUST SEE IT BEFORE ANYTHING ASKS. The download lands two
            // files INSIDE piper/<id>/, which does not change piper/'s own
            // timestamp — so a scan that ran during the download cached the set
            // without this voice and had no reason to look again.
            //
            // Invalidate both stores BEFORE reading Config(voice.Id) so the
            // reply's "calibrating" claim is made against a store that can
            // already see the newly installed voice.
            _engines?.InvalidateStores();
            _config.PiperVoices.Invalidate();
            _config.PiperVoices.Config(voice.Id);

            bool calibrating = _engines?.StartCalibration(
                voice.Id, line => Log($"calibrate: {line}")) ?? false;

            Log($"voice install: {result.Message}" + (calibrating ? "; calibrating" : ""));

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(
                    voice.Id, true, result.Path, result.Message, calibrating),
                Notice = calibrating
                    ? "measuring this voice's rate curve in the background — until it finishes, " +
                      "a requested rate is served by the uncalibrated reciprocal"
                    : null,
            });
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }
    }

    private async Task InstallSupertonicVoiceAsync(StreamWriter writer, Request request, VoiceId wanted, CancellationToken token)
    {
        if (SupertonicManifestInstance() is not { } manifest)
        {
            await WriteAsync(writer, Response.Fail(
                $"no {SupertonicVoiceInstaller.ManifestFileName} beside {LinuxDataPaths.BaseDir} — " +
                "this install has no Supertonic manifest to download from"));
            return;
        }

        if (SupertonicVoiceInstaller.FindVoice(manifest, wanted.Bare) is not { } voice)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{wanted.Bare}' is not in the Supertonic manifest. `vst-ctl voices` lists what is."));
            return;
        }

        if (request.AcceptLicence != true)
        {
            await WriteAsync(writer, Response.Fail(
                $"{voice.Qualified()} is licensed \"{SupertonicVoiceInstaller.LicenceName}\" " +
                $"({SupertonicVoiceInstaller.LicenceUrl}). Re-send with acceptLicence to download it."));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install is already running"));
            return;
        }

        try
        {
            var installer = SupertonicInstaller();
            string qualifiedId = voice.Qualified().ToString();
            var writeLock = new object();
            var log = CreateInstallLogProgress(writer, writeLock, qualifiedId);
            var bytes = CreateInstallByteProgress(writer, writeLock, qualifiedId);

            long downloadBytes = installer.EstimatedDownloadBytes(manifest, voice);
            Log($"voice install: {qualifiedId} ({FormatBytesShort(downloadBytes)}, {SupertonicVoiceInstaller.LicenceName})");

            VoiceInstallResult result;
            try
            {
                result = await installer.InstallAsync(voice, manifest, log: log, bytes: bytes, ct: token);
            }
            catch (OperationCanceledException)
            {
                Log($"voice install: {qualifiedId} cancelled");
                WriteLocked(writer, writeLock, Response.Fail($"{qualifiedId} install cancelled"));
                return;
            }

            if (!result.Ok)
            {
                Log($"voice install: {result.Message}");
                WriteLocked(writer, writeLock, new Response
                {
                    Ok = false,
                    Error = result.Message,
                    Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
                });
                return;
            }

            _engines?.InvalidateStores();
            Log($"voice install: {result.Message}");

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(qualifiedId, true, result.Path, result.Message),
            });
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }
    }

    private async Task InstallKokoroVoiceAsync(StreamWriter writer, Request request, VoiceId wanted, CancellationToken token)
    {
        if (KokoroCatalogInstance() is not { } catalog)
        {
            await WriteAsync(writer, Response.Fail(
                $"no {KokoroCatalog.FileName} beside {LinuxDataPaths.BaseDir} — " +
                "this install has no Kokoro catalog to download from"));
            return;
        }

        if (catalog.Find(wanted.Bare) is not { } voice)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{wanted.Bare}' is not in the Kokoro catalog. `vst-ctl voices` lists what is."));
            return;
        }

        if (request.AcceptLicence != true)
        {
            await WriteAsync(writer, Response.Fail(
                $"{voice.Qualified()} is licensed \"{voice.Licence.Name}\"" +
                (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                ". Re-send with acceptLicence to download it."));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install is already running"));
            return;
        }

        try
        {
            var installer = KokoroInstaller();
            string qualifiedId = voice.Qualified().ToString();
            string precision;
            lock (_configGate) precision = _config.PrecisionFor(qualifiedId);

            var writeLock = new object();
            var log = CreateInstallLogProgress(writer, writeLock, qualifiedId);
            var bytes = CreateInstallByteProgress(writer, writeLock, qualifiedId);

            long downloadBytes = catalog.EstimatedDownloadBytes(voice, precision: precision, modelsRoot: _config.ModelsRoot);
            Log($"voice install: {qualifiedId} ({FormatBytesShort(downloadBytes)}, {precision}, {voice.Licence.Name})");

            VoiceInstallResult result;
            try
            {
                result = await installer.InstallAsync(
                    voice, catalog, precision: precision, includeOptionalLexicon: false,
                    log: log, bytes: bytes, ct: token);
            }
            catch (OperationCanceledException)
            {
                Log($"voice install: {qualifiedId} cancelled");
                WriteLocked(writer, writeLock, Response.Fail($"{qualifiedId} install cancelled"));
                return;
            }

            if (!result.Ok)
            {
                Log($"voice install: {result.Message}");
                WriteLocked(writer, writeLock, new Response
                {
                    Ok = false,
                    Error = result.Message,
                    Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
                });
                return;
            }

            _engines?.InvalidateStores();
            _config.KokoroVoices.Invalidate();
            Log($"voice install: {result.Message}");

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(qualifiedId, true, result.Path, result.Message),
            });
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }
    }

    private async Task InstallPhononVoiceAsync(StreamWriter writer, Request request, VoiceId wanted, CancellationToken token)
    {
        if (PhononCatalogInstance() is not { } catalog)
        {
            await WriteAsync(writer, Response.Fail(
                $"no {PhononCatalog.FileName} beside {LinuxDataPaths.BaseDir} — " +
                "this install has no Phonon catalog to download from"));
            return;
        }

        if (catalog.Find(wanted.Bare) is not { } voice)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{wanted.Bare}' is not in the Phonon catalog. `vst-ctl voices` lists what is."));
            return;
        }

        if (request.AcceptLicence != true)
        {
            await WriteAsync(writer, Response.Fail(
                $"{voice.Qualified()} is licensed \"{voice.Licence.Name}\"" +
                (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                ". Re-send with acceptLicence to download it."));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install is already running"));
            return;
        }

        try
        {
            var installer = PhononInstaller();
            string qualifiedId = voice.Qualified().ToString();
            string precision;
            lock (_configGate) precision = _config.PrecisionFor(qualifiedId);

            var writeLock = new object();
            var log = CreateInstallLogProgress(writer, writeLock, qualifiedId);
            var bytes = CreateInstallByteProgress(writer, writeLock, qualifiedId);

            long downloadBytes = catalog.EstimatedDownloadBytes(voice, modelsRoot: _config.ModelsRoot, precision: precision);
            Log($"voice install: {qualifiedId} ({FormatBytesShort(downloadBytes)}, {precision}, {voice.Licence.Name})");

            VoiceInstallResult result;
            try
            {
                result = await installer.InstallAsync(
                    voice, catalog, log: log, bytes: bytes, ct: token, precision: precision);
            }
            catch (OperationCanceledException)
            {
                Log($"voice install: {qualifiedId} cancelled");
                WriteLocked(writer, writeLock, Response.Fail($"{qualifiedId} install cancelled"));
                return;
            }

            if (!result.Ok)
            {
                Log($"voice install: {result.Message}");
                WriteLocked(writer, writeLock, new Response
                {
                    Ok = false,
                    Error = result.Message,
                    Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
                });
                return;
            }

            _engines?.InvalidateStores();
            _config.PhononVoices.Invalidate();
            Log($"voice install: {result.Message}");

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(qualifiedId, true, result.Path, result.Message),
            });
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }
    }

    private async Task InstallBlueTtsVoiceAsync(StreamWriter writer, Request request, VoiceId wanted, CancellationToken token)
    {
        if (BlueTtsCatalogInstance() is not { } catalog)
        {
            await WriteAsync(writer, Response.Fail(
                $"no {BlueTtsCatalog.FileName} beside {LinuxDataPaths.BaseDir} — " +
                "this install has no BlueTTS catalog to download from"));
            return;
        }

        string bareLower = wanted.Bare.Trim().ToLowerInvariant();
        string? packId = bareLower switch
        {
            "hebrew" or "renikud" or "bluetts-hebrew" => BlueTtsCatalog.HebrewDependencyId,
            "cloner" or "reference_encoder" or "bluetts-cloner" => BlueTtsCatalog.ClonerDependencyId,
            "fp32" or "bluetts-fp32" => BlueTtsCatalog.Fp32DependencyId,
            "int8" or "bluetts-int8" => BlueTtsCatalog.Int8DependencyId,
            _ => null,
        };

        if (packId is not null)
        {
            if (!catalog.SharedDependencies.TryGetValue(packId, out var pack))
            {
                await WriteAsync(writer, Response.Fail($"BlueTTS catalog does not declare pack '{packId}'."));
                return;
            }

            string packLabel = VoiceId.ForBlueTts(wanted.Bare).ToString();
            if (request.AcceptLicence != true)
            {
                await WriteAsync(writer, Response.Fail(
                    $"{pack.Name} ({FormatBytesShort(pack.Bytes)}) is licensed \"{pack.Licence.Name}\"" +
                    (string.IsNullOrWhiteSpace(pack.Licence.Url) ? "" : $" ({pack.Licence.Url})") +
                    ". Re-send with acceptLicence to download it."));
                return;
            }

            if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
            {
                await WriteAsync(writer, Response.Fail("a voice install is already running"));
                return;
            }

            try
            {
                var installer = BlueTtsInstaller();
                var writeLock = new object();
                var log = CreateInstallLogProgress(writer, writeLock, packLabel);
                var bytes = CreateInstallByteProgress(writer, writeLock, packLabel);

                long missingBytes = catalog.MissingDependencyBytes(packId, _config.ModelsRoot);
                Log($"voice install: {packLabel} ({FormatBytesShort(missingBytes)}, {pack.Licence.Name})");

                VoiceInstallResult result;
                try
                {
                    result = packId switch
                    {
                        BlueTtsCatalog.HebrewDependencyId => await installer.InstallHebrewPackAsync(catalog, log, bytes, token),
                        BlueTtsCatalog.ClonerDependencyId => await installer.InstallClonerAsync(catalog, log, bytes, token),
                        _ => await installer.InstallSharedPackAsync(catalog, packId, log, bytes, token),
                    };
                }
                catch (OperationCanceledException)
                {
                    Log($"voice install: {packLabel} cancelled");
                    WriteLocked(writer, writeLock, Response.Fail($"{packLabel} install cancelled"));
                    return;
                }

                if (!result.Ok)
                {
                    Log($"voice install: {result.Message}");
                    WriteLocked(writer, writeLock, new Response
                    {
                        Ok = false,
                        Error = result.Message,
                        Voice = new VoiceActionPayload(packLabel, false, result.Path, result.Message),
                    });
                    return;
                }

                _engines?.InvalidateStores();
                _config.BlueTtsVoices.Invalidate();
                Log($"voice install: {result.Message}");

                WriteLocked(writer, writeLock, new Response
                {
                    Ok = true,
                    Voice = new VoiceActionPayload(packLabel, true, result.Path, result.Message),
                    Notice = packId == BlueTtsCatalog.HebrewDependencyId && installer.Installed().Count == 0
                        ? "Download any BlueTTS voice under AVAILABLE below to speak Hebrew with BlueTTS."
                        : null,
                });
            }
            finally
            {
                Interlocked.Exchange(ref _installing, 0);
            }
            return;
        }

        if (catalog.Find(wanted.Bare) is not { } voice)
        {
            await WriteAsync(writer, Response.Fail(
                $"'{wanted.Bare}' is not in the BlueTTS catalog. `vst-ctl voices` lists what is."));
            return;
        }

        if (request.AcceptLicence != true)
        {
            await WriteAsync(writer, Response.Fail(
                $"{voice.Qualified()} is licensed \"{voice.Licence.Name}\"" +
                (string.IsNullOrWhiteSpace(voice.Licence.Url) ? "" : $" ({voice.Licence.Url})") +
                ". Re-send with acceptLicence to download it."));
            return;
        }

        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a voice install is already running"));
            return;
        }

        try
        {
            var installer = BlueTtsInstaller();
            string qualifiedId = voice.Qualified().ToString();
            string precision;
            lock (_configGate) precision = _config.PrecisionFor(qualifiedId);
            bool includeHebrew = !string.IsNullOrWhiteSpace(request.Language)
                && string.Equals(BlueTtsAssets.NormalizeModelLanguage(request.Language), "he", StringComparison.OrdinalIgnoreCase);

            var writeLock = new object();
            var log = CreateInstallLogProgress(writer, writeLock, qualifiedId);
            var bytes = CreateInstallByteProgress(writer, writeLock, qualifiedId);

            long downloadBytes = catalog.EstimatedDownloadBytes(
                voice, modelsRoot: _config.ModelsRoot, precision: precision, includeHebrew: includeHebrew);
            Log($"voice install: {qualifiedId} ({FormatBytesShort(downloadBytes)}, {precision}" +
                $"{(includeHebrew ? ", +hebrew" : "")}, {voice.Licence.Name})");

            VoiceInstallResult result;
            try
            {
                result = await installer.InstallAsync(
                    voice, catalog, log: log, bytes: bytes, ct: token,
                    precision: precision, includeHebrew: includeHebrew);
            }
            catch (OperationCanceledException)
            {
                Log($"voice install: {qualifiedId} cancelled");
                WriteLocked(writer, writeLock, Response.Fail($"{qualifiedId} install cancelled"));
                return;
            }

            if (!result.Ok)
            {
                Log($"voice install: {result.Message}");
                WriteLocked(writer, writeLock, new Response
                {
                    Ok = false,
                    Error = result.Message,
                    Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
                });
                return;
            }

            _engines?.InvalidateStores();
            _config.BlueTtsVoices.Invalidate();
            Log($"voice install: {result.Message}");

            WriteLocked(writer, writeLock, new Response
            {
                Ok = true,
                Voice = new VoiceActionPayload(qualifiedId, true, result.Path, result.Message),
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

        string qualifiedId = VoiceId.ForBlueTts(bare).ToString();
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
        return Math.Max(1, CpuBudget.NonSupertonicIntraOpThreads(maxCpuPercent, Environment.ProcessorCount));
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
                VoiceEngine targetEngine = wanted.Engine;
                if (targetEngine == VoiceEngine.Unspecified)
                {
                    if (Installer().IsInstalled(wanted.Bare))
                        targetEngine = VoiceEngine.Piper;
                    else if (KokoroInstaller().IsInstalled(wanted.Bare)
                             || (KokoroAssets.VoicePathFor(_config.ModelsRoot, wanted.Bare) is { } kp && File.Exists(kp)))
                        targetEngine = VoiceEngine.Kokoro;
                    else if (PhononInstaller().IsInstalled(wanted.Bare)
                             || (PhononAssets.VoicePathFor(_config.ModelsRoot, wanted.Bare) is { } pp && File.Exists(pp)))
                        targetEngine = VoiceEngine.Phonon;
                    else if (BlueTtsInstaller().IsInstalled(wanted.Bare)
                             || (StorePath.IsSafeVoiceId(wanted.Bare)
                                 && StorePath.Under(BlueTtsAssets.VoicesDirectoryFor(_config.ModelsRoot), wanted.Bare + ".json") is { } bp
                                 && File.Exists(bp)))
                        targetEngine = VoiceEngine.BlueTts;
                    else if (SupertonicInstaller().HasStyleFile(wanted.Bare))
                        targetEngine = VoiceEngine.Supertonic;
                    else
                        targetEngine = VoiceEngine.Piper;
                }

                if (targetEngine is not (VoiceEngine.Supertonic or VoiceEngine.Piper or VoiceEngine.Kokoro or VoiceEngine.Phonon or VoiceEngine.BlueTts))
                {
                    return Response.Fail(
                        $"'{request.Voice.Trim()}' is a {EngineCapabilities.For(targetEngine).DisplayName} voice and cannot be removed with voice remove.");
                }

                string effectiveVoice;
                VoiceEngine defEngine;
                lock (_configGate)
                {
                    effectiveVoice = EffectiveVoice;
                    defEngine = _config.ResolveEngine(effectiveVoice);
                }
                var def = VoiceId.Parse(effectiveVoice);

                if (targetEngine == VoiceEngine.Supertonic)
                {
                    reply = RemoveSupertonicVoiceLocked(request, wanted, def, defEngine);
                }
                else if (targetEngine == VoiceEngine.Kokoro)
                {
                    reply = RemoveKokoroVoiceLocked(request, wanted, def, defEngine);
                }
                else if (targetEngine == VoiceEngine.Phonon)
                {
                    reply = RemovePhononVoiceLocked(request, wanted, def, defEngine);
                }
                else if (targetEngine == VoiceEngine.BlueTts)
                {
                    reply = RemoveBlueTtsVoiceLocked(request, wanted, def, defEngine);
                }
                else
                {
                    reply = RemovePiperVoiceLocked(request, wanted, def, defEngine);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _installing, 0);
        }

        if (configReloaded) ConfigReloaded?.Invoke();
        return reply;
    }

    private Response RemoveSupertonicVoiceLocked(Request request, VoiceId wanted, VoiceId def, VoiceEngine defEngine)
    {
        var installer = SupertonicInstaller();
        if (!installer.TryResolveStyleFile(wanted.Bare, out string? canonicalId, out _)
            || canonicalId is null)
        {
            return Response.Fail($"'{VoiceId.ForSupertonic(wanted.Bare)}' is not installed");
        }

        string qualifiedId = VoiceId.ForSupertonic(canonicalId).ToString();

        if (defEngine == VoiceEngine.Supertonic
            && string.Equals(def.Bare, canonicalId, StringComparison.OrdinalIgnoreCase)
            && !(request.Force ?? false))
        {
            return Response.Fail(
                $"'{qualifiedId}' is the configured default voice — choose another voice first, " +
                "or re-send with force.");
        }

        bool isLastVoice = SupertonicVoiceStore.InstalledStyles(_config.ModelsRoot)
            .All(s => string.Equals(s, canonicalId, StringComparison.OrdinalIgnoreCase));

        if (_engines?.IsEngineRendering(VoiceEngine.Supertonic) == true
            || (_engines?.ActiveEngine == VoiceEngine.Supertonic && _session.State != SpeechState.Idle))
        {
            return Response.Fail($"'{qualifiedId}' is speaking right now — stop it first");
        }

        _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: isLastVoice);
        var result = installer.Remove(canonicalId);
        if (result.Ok)
        {
            bool noneLeft = SupertonicVoiceStore.InstalledStyles(_config.ModelsRoot).Count == 0;
            if (noneLeft)
            {
                string cacheDir = OptCacheManager.CacheDirectoryFor(_config.ModelsRoot);
                OptCacheManager.PurgeOwner(cacheDir, "supertonic");
                VibeSuperTonic.Core.Install.StoreHygiene.PurgeLegacyOnnxOptimized(_config.ModelsRoot);
            }
            _engines?.InvalidateStores();
            _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: noneLeft);
            Log($"voice remove: {result.Message}");
        }

        return new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Message,
            Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
        };
    }

    private Response RemovePiperVoiceLocked(Request request, VoiceId wanted, VoiceId def, VoiceEngine defEngine)
    {
        var installer = Installer();
        if (!installer.IsInstalled(wanted.Bare))
            return Response.Fail($"'{wanted.Bare}' is not installed");

        if (defEngine == VoiceEngine.Piper
            && string.Equals(def.Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && !(request.Force ?? false))
        {
            return Response.Fail(
                $"'{wanted.Bare}' is the configured default voice — choose another voice first, " +
                "or re-send with force.");
        }

        if (_engines?.IsRendering(wanted.Bare) == true
            || _engines?.ActiveEngine == VoiceEngine.Piper
            && _engines.ActiveVoice is { } speaking
            && string.Equals(speaking, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && _session.State != SpeechState.Idle)
        {
            return Response.Fail($"'{wanted.Bare}' is speaking right now — stop it first");
        }

        // Cancel any background calibration and unload any held session
        // BEFORE deleting files on disk so calibration cannot write into
        // a vanishing directory or keep files open during removal.
        _engines?.ForgetCalibration(wanted.Bare);
        _engines?.UnloadVoice(VoiceId.ForPiper(wanted.Bare).ToString());

        var result = installer.Remove(wanted.Bare);
        if (result.Ok)
        {
            string cacheDir = OptCacheManager.CacheDirectoryFor(_config.ModelsRoot);
            OptCacheManager.PurgeOwner(cacheDir, "piper-" + wanted.Bare);
            if (!installer.HasAnyInstalledPhonikudVoice())
                OptCacheManager.PurgeOwner(cacheDir, PhonikudAssets.DependencyId);
            _engines?.InvalidateStores();
            _config.PiperVoices.Invalidate();
            // Re-run UnloadVoice AFTER removal & store invalidation so any concurrent
            // cold load that committed mid-remove cannot survive in EngineRegistry._slots.
            _engines?.UnloadVoice(VoiceId.ForPiper(wanted.Bare).ToString());
            Log($"voice remove: {result.Message}");
        }

        return new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Message,
            Voice = new VoiceActionPayload(wanted.Bare, false, result.Path, result.Message),
        };
    }

    private Response RemoveKokoroVoiceLocked(Request request, VoiceId wanted, VoiceId def, VoiceEngine defEngine)
    {
        var installer = KokoroInstaller();
        string qualifiedId = VoiceId.ForKokoro(wanted.Bare).ToString();
        string? voicePath = KokoroAssets.VoicePathFor(_config.ModelsRoot, wanted.Bare);
        if (voicePath is null || !File.Exists(voicePath))
            return Response.Fail($"'{qualifiedId}' is not installed");

        if (defEngine == VoiceEngine.Kokoro
            && string.Equals(def.Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && !(request.Force ?? false))
        {
            return Response.Fail(
                $"'{qualifiedId}' is the configured default voice — choose another voice first, " +
                "or re-send with force.");
        }

        bool isLastVoice = installer.Installed()
            .All(v => string.Equals(v, wanted.Bare, StringComparison.OrdinalIgnoreCase));

        if (_engines?.IsRendering(qualifiedId) == true
            || _engines?.ActiveEngine == VoiceEngine.Kokoro
            && _engines.ActiveVoice is { } speaking
            && string.Equals(speaking, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && _session.State != SpeechState.Idle
            || (isLastVoice && (_engines?.IsEngineRendering(VoiceEngine.Kokoro) == true
                                || (_engines?.ActiveEngine == VoiceEngine.Kokoro && _session.State != SpeechState.Idle))))
        {
            return Response.Fail($"'{qualifiedId}' is speaking right now — stop it first");
        }

        _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: isLastVoice);
        var result = installer.Remove(wanted.Bare);
        if (result.Ok)
        {
            bool noneLeft = installer.Installed().Count == 0;
            if (noneLeft)
            {
                string cacheDir = OptCacheManager.CacheDirectoryFor(_config.ModelsRoot);
                OptCacheManager.PurgeOwner(cacheDir, "kokoro-fp32");
                OptCacheManager.PurgeOwner(cacheDir, "kokoro-int8");
            }
            _engines?.InvalidateStores();
            _config.KokoroVoices.Invalidate();
            _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: noneLeft);
            Log($"voice remove: {result.Message}");
        }

        return new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Message,
            Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
        };
    }

    private Response RemovePhononVoiceLocked(Request request, VoiceId wanted, VoiceId def, VoiceEngine defEngine)
    {
        var installer = PhononInstaller();
        string qualifiedId = VoiceId.ForPhonon(wanted.Bare).ToString();
        string? voicePath = PhononAssets.VoicePathFor(_config.ModelsRoot, wanted.Bare);
        if (voicePath is null || !File.Exists(voicePath))
            return Response.Fail($"'{qualifiedId}' is not installed");

        if (defEngine == VoiceEngine.Phonon
            && string.Equals(def.Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && !(request.Force ?? false))
        {
            return Response.Fail(
                $"'{qualifiedId}' is the configured default voice — choose another voice first, " +
                "or re-send with force.");
        }

        bool isLastVoice = installer.Installed()
            .All(v => string.Equals(v, wanted.Bare, StringComparison.OrdinalIgnoreCase));

        if (_engines?.IsRendering(qualifiedId) == true
            || _engines?.ActiveEngine == VoiceEngine.Phonon
            && _engines.ActiveVoice is { } speaking
            && string.Equals(speaking, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && _session.State != SpeechState.Idle
            || (isLastVoice && (_engines?.IsEngineRendering(VoiceEngine.Phonon) == true
                                || (_engines?.ActiveEngine == VoiceEngine.Phonon && _session.State != SpeechState.Idle))))
        {
            return Response.Fail($"'{qualifiedId}' is speaking right now — stop it first");
        }

        _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: isLastVoice);
        var result = installer.Remove(wanted.Bare);
        if (result.Ok)
        {
            bool noneLeft = installer.Installed().Count == 0;
            if (noneLeft)
            {
                string cacheDir = OptCacheManager.CacheDirectoryFor(_config.ModelsRoot);
                OptCacheManager.PurgeOwner(cacheDir, "phonon-int8");
                OptCacheManager.PurgeOwner(cacheDir, "phonon-fp32");
            }
            _engines?.InvalidateStores();
            _config.PhononVoices.Invalidate();
            _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: noneLeft);
            Log($"voice remove: {result.Message}");
        }

        return new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Message,
            Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
        };
    }

    private Response RemoveBlueTtsVoiceLocked(Request request, VoiceId wanted, VoiceId def, VoiceEngine defEngine)
    {
        var installer = BlueTtsInstaller();
        string qualifiedId = VoiceId.ForBlueTts(wanted.Bare).ToString();
        string? voicePath = StorePath.IsSafeVoiceId(wanted.Bare)
            ? StorePath.Under(BlueTtsAssets.VoicesDirectoryFor(_config.ModelsRoot), wanted.Bare + ".json")
            : null;
        if (voicePath is null || !File.Exists(voicePath))
            return Response.Fail($"'{qualifiedId}' is not installed");

        if (defEngine == VoiceEngine.BlueTts
            && string.Equals(def.Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && !(request.Force ?? false))
        {
            return Response.Fail(
                $"'{qualifiedId}' is the configured default voice — choose another voice first, " +
                "or re-send with force.");
        }

        bool isLastVoice = installer.Installed()
            .All(v => string.Equals(v, wanted.Bare, StringComparison.OrdinalIgnoreCase));

        if (_engines?.IsRendering(qualifiedId) == true
            || _engines?.ActiveEngine == VoiceEngine.BlueTts
            && _engines.ActiveVoice is { } speaking
            && string.Equals(speaking, wanted.Bare, StringComparison.OrdinalIgnoreCase)
            && _session.State != SpeechState.Idle
            || (isLastVoice && (_engines?.IsEngineRendering(VoiceEngine.BlueTts) == true
                                || (_engines?.ActiveEngine == VoiceEngine.BlueTts && _session.State != SpeechState.Idle))))
        {
            return Response.Fail($"'{qualifiedId}' is speaking right now — stop it first");
        }

        _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: isLastVoice);
        var result = installer.Remove(wanted.Bare);
        if (result.Ok)
        {
            bool noneLeft = installer.Installed().Count == 0;
            if (noneLeft)
            {
                string cacheDir = OptCacheManager.CacheDirectoryFor(_config.ModelsRoot);
                OptCacheManager.PurgeOwner(cacheDir, "bluetts-int8");
                OptCacheManager.PurgeOwner(cacheDir, "bluetts-fp32");
                OptCacheManager.PurgeOwner(cacheDir, "bluetts-renikud");
            }
            _engines?.InvalidateStores();
            _config.BlueTtsVoices.Invalidate();
            _engines?.UnloadVoice(qualifiedId, unloadSharedSlot: noneLeft);
            Log($"voice remove: {result.Message}");
        }

        return new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Message,
            Voice = new VoiceActionPayload(qualifiedId, false, result.Path, result.Message),
        };
    }
}

/// <summary>
/// An <see cref="IProgress{T}"/> that runs the handler on the reporting thread,
/// in order, before Report returns. See VoiceInstall for why Progress&lt;T&gt;
/// cannot be used where the handler writes to a client socket.
/// </summary>
internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
