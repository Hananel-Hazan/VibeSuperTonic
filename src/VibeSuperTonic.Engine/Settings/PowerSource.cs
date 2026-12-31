using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Engine.Settings;

/// <summary>
/// Engine-internal facade over <see cref="WindowsMachineFacts.PowerState"/>.
/// </summary>
internal static class PowerSource
{
    public static string Read() => WindowsMachineFacts.PowerState();
}
