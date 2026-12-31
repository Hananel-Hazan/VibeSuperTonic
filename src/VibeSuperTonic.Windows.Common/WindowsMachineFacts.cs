using System.Runtime.InteropServices;
using Microsoft.Win32;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Windows.Common;

/// <summary>
/// Unified Windows hardware, OS, and power-state probe used by both
/// <c>VibeSuperTonic.Engine</c> and <c>VibeSuperTonic.Launcher</c> when
/// writing or evaluating multi-engine <see cref="BenchmarkProfile"/> entries.
/// </summary>
public static class WindowsMachineFacts
{
    private static string? _cachedMachineId;
    private static string? _cachedCpuName;

    public static BenchmarkMachine Current(
        string modelsRoot,
        int totalStep,
        string voice,
        string language,
        string engine = "",
        string precision = "",
        double idleCpuPercent = 0)
    {
        string resolvedEngine = "";
        string resolvedPrecision = "";
        string modelSet;

        if (!string.IsNullOrWhiteSpace(engine) && EngineCapabilities.TryGet(engine, out var desc))
        {
            resolvedEngine = desc.Key;
            resolvedPrecision = desc.ResolvePrecision(precision);
            modelSet = ModelSet.FingerprintFor(modelsRoot, desc, voice);
        }
        else
        {
            modelSet = ModelSet.Fingerprint(modelsRoot);
            if (!string.IsNullOrWhiteSpace(engine))
                resolvedEngine = engine.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(precision))
                resolvedPrecision = precision.Trim().ToLowerInvariant();
        }

        return new BenchmarkMachine(
            MachineId: MachineId(),
            Cpu: CpuName(),
            LogicalProcessors: Environment.ProcessorCount,
            ModelSet: modelSet,
            TotalStep: totalStep,
            Voice: voice,
            Language: language,
            PowerState: PowerState(),
            IdleCpuPercent: idleCpuPercent,
            Engine: resolvedEngine,
            Precision: resolvedPrecision);
    }

    public static string MachineId()
    {
        if (_cachedMachineId is { } cached) return cached;

        string? raw = ReadRegistry(
                          RegistryHive.LocalMachine,
                          RegistryView.Registry64,
                          @"SOFTWARE\Microsoft\Cryptography",
                          "MachineGuid")
                      ?? SafeMachineName();

        string id = BenchmarkMachine.HashMachineId(raw);
        _cachedMachineId = id;
        return id;
    }

    public static string CpuName()
    {
        if (_cachedCpuName is { } cached) return cached;
        string name = ReadRegistry(
            RegistryHive.LocalMachine,
            RegistryView.Registry64,
            @"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
            "ProcessorNameString")?.Trim() is { Length: > 0 } found
            ? found
            : "unknown";
        _cachedCpuName = name;
        return name;
    }

    private const long PowerStateCacheTtlMs = 3_000;
    private static readonly object _powerGate = new();
    private static string? _cachedPowerState;
    private static long _cachedPowerTicks;

    public static string PowerState()
    {
        if (Environment.GetEnvironmentVariable("VST_POWER") is { Length: > 0 } forced)
            return forced.Trim().ToLowerInvariant();

        long now = Environment.TickCount64;
        lock (_powerGate)
        {
            if (_cachedPowerState is not null && (now - _cachedPowerTicks) < PowerStateCacheTtlMs)
                return _cachedPowerState;
        }

        string state = ReadPowerStateFromOs();
        now = Environment.TickCount64;
        lock (_powerGate)
        {
            _cachedPowerState = state;
            _cachedPowerTicks = now;
        }
        return state;
    }

    internal static void ClearPowerStateCacheForTest()
    {
        lock (_powerGate)
        {
            _cachedPowerState = null;
            _cachedPowerTicks = 0;
        }
    }

    private static string ReadPowerStateFromOs()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status)) return PowerStates.Unknown;
            return PowerStates.FromAcLineStatus(status.ACLineStatus);
        }
        catch { return PowerStates.Unknown; }
    }

    public static async Task<double> IdleCpuPercentAsync(
        int windowMs = 1000,
        CancellationToken cancellationToken = default)
    {
        var first = ReadSystemTimes();
        if (first is null) return -1;

        await Task.Delay(windowMs, cancellationToken).ConfigureAwait(false);

        var second = ReadSystemTimes();
        if (second is null) return -1;

        double total = second.Value.Total - first.Value.Total;
        double idle = second.Value.Idle - first.Value.Idle;
        if (total <= 0) return -1;

        return Math.Clamp((total - idle) / total * 100.0, 0, 100);
    }

    private static (double Total, double Idle)? ReadSystemTimes()
    {
        try
        {
            if (!GetSystemTimes(out long idle, out long kernel, out long user)) return null;
            double total = kernel + (double)user;
            return total > 0 ? (total, idle) : null;
        }
        catch { return null; }
    }

    private static string? ReadRegistry(RegistryHive hive, RegistryView view, string subKey, string name)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey);
            return key?.GetValue(name) as string;
        }
        catch { return null; }
    }

    private static string? SafeMachineName()
    {
        try { return Environment.MachineName; }
        catch { return null; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }
}
