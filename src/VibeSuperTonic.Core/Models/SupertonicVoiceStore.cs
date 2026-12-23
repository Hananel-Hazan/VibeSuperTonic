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

    /// <summary>
    /// Ordered style names from <c>&lt;modelsRoot&gt;/voice_styles/*.json</c>,
    /// or empty if the folder is missing or unreadable. Never throws.
    /// </summary>
    public static IReadOnlyList<string> InstalledStyles(string modelsRoot)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot)) return Array.Empty<string>();
        try
        {
            string dir = Path.Combine(modelsRoot, StylesFolderName);
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            return Directory.GetFiles(dir, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(s => !string.IsNullOrEmpty(s))
                .Select(s => s!)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
