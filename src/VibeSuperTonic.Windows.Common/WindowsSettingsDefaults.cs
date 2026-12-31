namespace VibeSuperTonic.Windows.Common;

/// <summary>
/// Canonical Windows-specific defaults for host settings files shared between
/// <c>VibeSuperTonic.Engine</c> and <c>VibeSuperTonic.Launcher</c>.
/// </summary>
public static class WindowsSettingsDefaults
{
    public const bool DefaultUseDirectMl = true;
    public const bool DefaultGpuOnBattery = false;
    public const int DefaultDirectMlDeviceId = 0;
    public const int DefaultTailSilenceMs = -1;
}
