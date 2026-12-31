using Microsoft.Win32;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Windows.Common;

/// <summary>
/// Single unified Windows path &amp; Registry64/32 probe shared across
/// <c>VibeSuperTonic.Engine</c>, <c>VibeSuperTonic.Launcher</c>,
/// <c>VibeSuperTonic.RenderHost</c>, and <c>VibeSuperTonic.TestHarness</c>.
/// </summary>
public static class WindowsDataPaths
{
    public const string DefaultFolderName = "data";
    public const string RegRoot = @"SOFTWARE\VibeSuperTonic";

    public static string BaseDir => RegisteredBaseDir() ?? AppContext.BaseDirectory.TrimEnd('\\');

    public static string ModelsRootFor(string baseDir) => Path.Combine(baseDir, "models");

    public static string ModelsRoot => ModelsRootFor(BaseDir);

    /// <summary>
    /// Registered install folder: HKCU first, then HKLM (64-bit and 32-bit views)
    /// so an all-users install works consistently across every account and bitness.
    /// </summary>
    public static string? RegisteredBaseDir()
    {
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var k = baseKey.OpenSubKey(RegRoot);
                if (k?.GetValue("BaseDir") is string s && !string.IsNullOrWhiteSpace(s) && Directory.Exists(s))
                    return s.TrimEnd('\\');
            }
            catch { }
        }
        return null;
    }

    public static string? RawDataDirOverride => ReadDataDirRegistryValue();

    public static string DataDir => ResolveDataDir(ReadDataDirRegistryValue(), BaseDir);

    public static string LogsDir => Path.Combine(DataDir, "logs");

    public static string SessionsDir => Path.Combine(DataDir, "sessions");

    public static string SettingsFilePath => Path.Combine(DataDir, "settings.json");

    public static string BenchmarkFilePath => Path.Combine(DataDir, BenchmarkStore.FileName);

    public static string ResolveDataDir(string? raw, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Path.Combine(baseDir, DefaultFolderName);

        string expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
        if (!Path.IsPathRooted(expanded))
            expanded = Path.Combine(baseDir, expanded);
        return Path.GetFullPath(expanded);
    }

    public static void SetDataDirOverride(string? raw)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RegRoot, writable: true);
        if (string.IsNullOrWhiteSpace(raw))
        {
            try { k.DeleteValue("DataDir", throwOnMissingValue: false); } catch { }
        }
        else
        {
            k.SetValue("DataDir", raw.Trim(), RegistryValueKind.String);
        }
    }

    public static void EnsureExists()
    {
        try { Directory.CreateDirectory(DataDir); } catch { }
        try { Directory.CreateDirectory(LogsDir); } catch { }
        try { Directory.CreateDirectory(SessionsDir); } catch { }
    }

    private static string? ReadDataDirRegistryValue()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RegRoot);
            return k?.GetValue("DataDir") as string;
        }
        catch { return null; }
    }
}
