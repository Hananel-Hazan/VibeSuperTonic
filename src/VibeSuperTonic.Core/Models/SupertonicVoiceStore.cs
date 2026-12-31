using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Models;

/// <summary>
/// Discovers installed Supertonic voice styles under a models root.
///
/// <para>Shared by the daemon (<c>voices</c> verb) and the Speech Dispatcher
/// module (<c>LIST VOICES</c>) so both surfaces enumerate <c>voice_styles/*.json</c>
/// by the exact same rule.</para>
/// </summary>
public static class SupertonicVoiceStore
{
    public const string StylesFolderName = "voice_styles";

    /// <summary>Create a stamp-cached voice store for Supertonic under <paramref name="modelsRoot"/>.</summary>
    public static StampCachedVoiceStore CreateStore(string modelsRoot) =>
        new(modelsRoot, EngineCapabilities.Supertonic);

    /// <summary>Read a snapshot of the Supertonic store under <paramref name="modelsRoot"/>. Never throws.</summary>
    public static VoiceStoreSnapshot Snapshot(string modelsRoot)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot))
        {
            return new VoiceStoreSnapshot(
                StampHash: long.MinValue,
                Generation: 0,
                HasModel: false,
                InstalledVoices: Array.Empty<string>(),
                VoicePaths: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                RawVoiceIds: Array.Empty<string>());
        }

        try
        {
            return CreateStore(modelsRoot).Snapshot();
        }
        catch
        {
            return new VoiceStoreSnapshot(
                StampHash: long.MinValue,
                Generation: 0,
                HasModel: false,
                InstalledVoices: Array.Empty<string>(),
                VoicePaths: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                RawVoiceIds: Array.Empty<string>());
        }
    }

    /// <summary>
    /// Ordered style names from <c>&lt;modelsRoot&gt;/voice_styles/*.json</c>,
    /// or empty if the folder is missing or unreadable. Never throws.
    /// </summary>
    public static IReadOnlyList<string> InstalledStyles(string modelsRoot) =>
        Snapshot(modelsRoot).RawVoiceIds;
}
