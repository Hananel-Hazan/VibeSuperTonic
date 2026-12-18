using VibeSuperTonic.Launcher.Integrity;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class RepairPlannerTests
{
    private static Task<bool> DummyRepair(IProgress<string>? _, CancellationToken __) => Task.FromResult(true);

    [Fact]
    public void Deduplicate_RunsEachRepairKeyAtMostOnce_PreservingOrder()
    {
        var checks = new[]
        {
            new CheckResult("Install location", CheckSeverity.Info, Ok: true, "ok", null, null),
            new CheckResult("Visual C++ runtime (x86)", CheckSeverity.Error, Ok: false, "missing", null, DummyRepair, NeedsConsent: true, RepairKey: "vcpp-x86"),
            new CheckResult("HKLM voice tokens", CheckSeverity.Error, Ok: false, "missing", null, DummyRepair, RepairKey: "register"),
            new CheckResult("COM CLSID (x64)", CheckSeverity.Error, Ok: false, "missing", null, DummyRepair, RepairKey: "register"),
            new CheckResult("COM CLSID (x86)", CheckSeverity.Error, Ok: false, "missing", null, DummyRepair, RepairKey: "register"),
            new CheckResult("32-bit SAPI clients", CheckSeverity.Error, Ok: false, "missing", null, DummyRepair, NeedsConsent: true, RepairKey: "vcpp-x86"),
            new CheckResult("BaseDir tracking", CheckSeverity.Warning, Ok: false, "stale", null, DummyRepair, RepairKey: "register"),
            new CheckResult("ONNX models", CheckSeverity.Error, Ok: false, "missing", null, DummyRepair, RepairKey: "models"),
            new CheckResult("Unfixable row", CheckSeverity.Error, Ok: false, "manual", null, null),
            new CheckResult("Custom null-key 1", CheckSeverity.Warning, Ok: false, "d1", null, DummyRepair, RepairKey: null),
            new CheckResult("Custom null-key 2", CheckSeverity.Warning, Ok: false, "d2", null, DummyRepair, RepairKey: null),
        };

        var plan = RepairPlanner.Deduplicate(checks);

        Assert.Equal(
            new[]
            {
                "Visual C++ runtime (x86)",
                "HKLM voice tokens",
                "ONNX models",
                "Custom null-key 1",
                "Custom null-key 2",
            },
            plan.Select(c => c.Title).ToArray());
    }
}
