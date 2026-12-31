using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher;

/// <summary>
/// Launcher-internal facade over <see cref="WindowsDataPaths"/>.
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
    public static string MeasurementStateFilePath => Path.Combine(DataDir, MeasurementStateStore.FileName);
    public static string? RawDataDirOverride => WindowsDataPaths.RawDataDirOverride;
    public static string ResolveDataDir(string? raw, string baseDir) => WindowsDataPaths.ResolveDataDir(raw, baseDir);
    public static void SetDataDirOverride(string? raw) => WindowsDataPaths.SetDataDirOverride(raw);
    public static void EnsureExists() => WindowsDataPaths.EnsureExists();
}
