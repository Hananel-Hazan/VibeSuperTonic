using VibeSuperTonic.Engine.Synth;

namespace VibeSuperTonic.Engine.Synth;

/// <summary>
/// Thin compatibility shim preserving the internal reflection targets used by
/// <c>VibeSuperTonic.TestHarness</c> and <c>Phase1WindowsContractTests</c>.
/// All ONNX session lifetime, DirectML device-loss recovery, and watchdog state
/// now live in <see cref="WindowsExecutionCoordinator"/> and <see cref="WindowsEngineManager"/>.
/// </summary>
internal sealed class SupertonicAdapter
{
    internal const int SynthCallWatchdogMs = WindowsExecutionCoordinator.SynthCallWatchdogMs;
    internal const int CpuReloadBudgetMs = WindowsExecutionCoordinator.CpuReloadBudgetMs;

    internal static volatile bool _useDmlLatchedOff;
    internal static int _resetRequestedFlag;
    internal static int _testInjectDeviceLossOnNextCall;
    internal static int _testInjectHangOnNextCall;
    internal static readonly ManualResetEventSlim _testHangRelease = new(false);

    public static int DeviceLossCount => WindowsExecutionCoordinator.DeviceLossCount;
    public static string LastDeviceEvent => WindowsExecutionCoordinator.LastDeviceEvent;
    public static bool DmlLatchedOff => _useDmlLatchedOff;

    public static void RequestReset() => WindowsExecutionCoordinator.RequestReset();
    public static void RequestSessionRebuild() => WindowsExecutionCoordinator.RequestSessionRebuild();
}
