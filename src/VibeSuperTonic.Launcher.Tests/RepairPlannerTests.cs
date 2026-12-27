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

    [Fact]
    public async Task ExecuteAllAsync_RefreshesAfterPrerequisiteInstall_AndRunsNewlyUnlockedRegistrationOnceBeforeBenchmark()
    {
        bool x86Installed = false;
        var executed = new List<string>();

        IReadOnlyList<CheckResult> BuildChecks() =>
        [
            new CheckResult(
                ".NET 10 Runtime (x86)", CheckSeverity.Error, Ok: x86Installed,
                x86Installed ? "installed" : "missing", null,
                Repair: (_, _) => { executed.Add("dotnet-x86"); x86Installed = true; return Task.FromResult(true); },
                NeedsConsent: true, RepairKey: "dotnet-x86"),
            new CheckResult(
                "COM CLSID InprocServer32 (x86)", CheckSeverity.Warning, Ok: !x86Installed,
                x86Installed ? "missing" : "skipped", null,
                Repair: (_, _) => { executed.Add("register-clsid"); return Task.FromResult(true); },
                RepairKey: "register"),
            new CheckResult(
                "32-bit SAPI clients", CheckSeverity.Error, Ok: false,
                x86Installed ? "missing tokens" : "runtime missing", null,
                Repair: x86Installed
                    ? (_, _) => { executed.Add("register-sapi32"); return Task.FromResult(true); }
                    : null,
                RepairKey: x86Installed ? "register" : null),
            new CheckResult(
                "Machine benchmark", CheckSeverity.Warning, Ok: false, "never measured", null,
                Repair: (_, _) => { executed.Add("benchmark"); return Task.FromResult(true); },
                RepairKey: "benchmark"),
        ];

        var logs = new List<string>();
        await RepairPlanner.ExecuteAllAsync(
            initialChecks: BuildChecks(),
            refreshChecks: BuildChecks,
            confirmConsent: _ => true,
            log: logs.Add,
            progress: null,
            ct: CancellationToken.None);

        // dotnet-x86 ran first, unlocked 32-bit registration, registration ran ONCE
        // (deduplicated across COM CLSID + 32-bit SAPI rows), and benchmark ran last.
        Assert.Equal(new[] { "dotnet-x86", "register-clsid", "benchmark" }, executed);
    }

    [Fact]
    public async Task ExecuteAllAsync_DeclinedPrerequisite_IsNotRePrompted_AndRemainingRepairsContinue()
    {
        int consentPrompts = 0;
        var executed = new List<string>();

        var checks = new[]
        {
            new CheckResult(
                ".NET 10 Runtime (x86)", CheckSeverity.Error, Ok: false, "missing", null,
                Repair: (_, _) => { executed.Add("dotnet-x86"); return Task.FromResult(true); },
                NeedsConsent: true, RepairKey: "dotnet-x86"),
            new CheckResult(
                "HKLM voice tokens", CheckSeverity.Error, Ok: false, "missing", null,
                Repair: (_, _) => { executed.Add("register"); return Task.FromResult(true); },
                RepairKey: "register"),
        };

        var logs = new List<string>();
        await RepairPlanner.ExecuteAllAsync(
            initialChecks: checks,
            refreshChecks: () => checks,
            confirmConsent: _ => { consentPrompts++; return false; },
            log: logs.Add,
            progress: null,
            ct: CancellationToken.None);

        Assert.Equal(1, consentPrompts);
        Assert.Equal(new[] { "register" }, executed);
        Assert.Contains(logs, l => l.Contains("Skipped: .NET 10 Runtime (x86)"));
    }
}
