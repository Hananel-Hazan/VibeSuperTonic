using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Engine.Settings;

/// <summary>
/// Engine-internal facade over <see cref="WindowsDataPaths"/> so engine modules
/// share the exact Registry64/32 probe and <c>&lt;BaseDir&gt;\data</c> resolution
/// with <c>VibeSuperTonic.Launcher</c> and <c>VibeSuperTonic.RenderHost</c>.
/// </summary>
internal static class DataPaths
{
    public const string DefaultFolderName = WindowsDataPaths.DefaultFolderName;

    public static string BaseDir => WindowsDataPaths.BaseDir;
    public static string? RegisteredBaseDir() => WindowsDataPaths.RegisteredBaseDir();
    public static string DataDir => WindowsDataPaths.DataDir;
    public static string LogsDir => WindowsDataPaths.LogsDir;
    public static string SessionsDir => WindowsDataPaths.SessionsDir;
    public static string SettingsFilePath => WindowsDataPaths.SettingsFilePath;
    public static string BenchmarkFilePath => WindowsDataPaths.BenchmarkFilePath;
    public static string ResolveDataDir(string? raw, string baseDir) => WindowsDataPaths.ResolveDataDir(raw, baseDir);
    public static void EnsureExists() => WindowsDataPaths.EnsureExists();
}
