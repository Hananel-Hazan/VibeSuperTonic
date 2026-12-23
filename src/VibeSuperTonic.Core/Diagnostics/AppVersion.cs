using System.Reflection;

namespace VibeSuperTonic.Core.Diagnostics;

/// <summary>
/// Single source of truth for reading the build's semantic version from the
/// entry assembly's <see cref="AssemblyInformationalVersionAttribute"/> (with
/// any <c>+commit</c> build metadata stripped).
/// </summary>
public static class AppVersion
{
    public static string Current(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly();
        string? raw = asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            int plus = raw.IndexOf('+');
            return plus >= 0 ? raw[..plus] : raw;
        }
        return asm?.GetName().Version?.ToString(3) ?? "unknown";
    }
}
