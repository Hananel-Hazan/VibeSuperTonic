using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher.Bench;

/// <summary>
/// Launcher-internal facade over <see cref="WindowsMachineFacts"/>.
/// </summary>
internal static class MachineFacts
{
    public static string ModelsRoot => WindowsDataPaths.ModelsRootFor(DataPaths.BaseDir);

    public static BenchmarkMachine Current(
        string modelsRoot,
        int totalStep,
        string voice,
        string language,
        double idleCpuPercent = 0) =>
        WindowsMachineFacts.Current(
            modelsRoot: modelsRoot,
            totalStep: totalStep,
            voice: voice,
            language: language,
            idleCpuPercent: idleCpuPercent);

    public static BenchmarkMachine Current(
        string modelsRoot,
        int totalStep,
        string voice,
        string language,
        string engine,
        string precision,
        double idleCpuPercent = 0) =>
        WindowsMachineFacts.Current(
            modelsRoot: modelsRoot,
            totalStep: totalStep,
            voice: voice,
            language: language,
            engine: engine,
            precision: precision,
            idleCpuPercent: idleCpuPercent);

    public static string MachineId() => WindowsMachineFacts.MachineId();
    public static string CpuName() => WindowsMachineFacts.CpuName();
    public static string PowerState() => WindowsMachineFacts.PowerState();

    public static Task<double> IdleCpuPercentAsync(
        int windowMs = 1000,
        CancellationToken cancellationToken = default) =>
        WindowsMachineFacts.IdleCpuPercentAsync(windowMs, cancellationToken);
}
