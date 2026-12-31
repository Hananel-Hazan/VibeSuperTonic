using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Models;

/// <summary>One installed engine and its discovered voice store snapshot.</summary>
public sealed record InstalledEngineInfo(
    EngineDescriptor Descriptor,
    VoiceStoreSnapshot Snapshot);

/// <summary>
/// Cross-platform discovery of which engines have usable models and voices installed under a
/// <c>models/</c> root, iterating <see cref="EngineCapabilities.All"/> and
/// <see cref="StampCachedVoiceStore"/> with zero per-engine branches.
/// </summary>
public static class EngineInstallState
{
    /// <summary>
    /// True when at least one registered engine (built-in or test-registered) has complete
    /// required assets and at least one installed voice under <paramref name="modelsRoot"/>.
    /// </summary>
    public static bool HasAnyInstalledEngine(string modelsRoot)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot))
            return false;

        foreach (var descriptor in EngineCapabilities.All)
        {
            var store = new StampCachedVoiceStore(modelsRoot, descriptor);
            if (store.Snapshot().InstalledVoices.Count > 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Discover all installed engines and their voice snapshots under <paramref name="modelsRoot"/>.
    /// </summary>
    public static IReadOnlyList<InstalledEngineInfo> DiscoverInstalled(string modelsRoot)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot))
            return Array.Empty<InstalledEngineInfo>();

        var installed = new List<InstalledEngineInfo>();
        foreach (var descriptor in EngineCapabilities.All)
        {
            var store = new StampCachedVoiceStore(modelsRoot, descriptor);
            var snapshot = store.Snapshot();
            if (snapshot.InstalledVoices.Count > 0)
                installed.Add(new InstalledEngineInfo(descriptor, snapshot));
        }

        return installed;
    }
}
