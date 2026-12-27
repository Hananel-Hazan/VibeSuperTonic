using VibeSuperTonic.Core.Ipc;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class PortalShortcutsTests
{
    [Theory]
    [InlineData("off", 2, false, false, ShortcutsBackend.Off)]
    [InlineData("off", 2, true, true, ShortcutsBackend.Off)]
    [InlineData("portal", 2, true, false, ShortcutsBackend.Portal)]
    [InlineData("portal", 1, false, true, ShortcutsBackend.Portal)]
    [InlineData("portal", 0, false, false, ShortcutsBackend.Unavailable)]
    [InlineData("desktop", 2, false, false, ShortcutsBackend.Desktop)]
    [InlineData("auto", 2, true, false, ShortcutsBackend.Desktop)]   // mutual exclusion: existing desktop bindings win unsandboxed
    [InlineData("auto", 2, false, false, ShortcutsBackend.Portal)]   // fresh install: portal v2 wins
    [InlineData("auto", 1, false, true, ShortcutsBackend.Portal)]    // sandboxed with portal v1: portal wins
    [InlineData("auto", 0, false, true, ShortcutsBackend.Desktop)]   // sandboxed without portal: desktop/sandbox-setup fallback
    [InlineData("invalid-mode", 2, false, false, ShortcutsBackend.Portal)]
    public void DecideBackend_enforces_mutual_exclusion(
        string mode, int portalVersion, bool hasDesktop, bool sandboxed, ShortcutsBackend expected)
    {
        Assert.Equal(expected, PortalShortcuts.DecideBackend(mode, portalVersion, hasDesktop, sandboxed));
    }

    [Theory]
    [InlineData("CTRL+grave", "Ctrl+`")]
    [InlineData("CTRL+SHIFT+grave", "Ctrl+Shift+`")]
    [InlineData("CTRL+ALT+Page_Down", "Ctrl+Alt+PgDn")]
    [InlineData("CTRL+ALT+Page_Up", "Ctrl+Alt+PgUp")]
    [InlineData("CTRL+ALT+equal", "Ctrl+Alt+=")]
    [InlineData("CTRL+ALT+minus", "Ctrl+Alt+-")]
    [InlineData("LOGO+SHIFT+asciitilde", "Super+Shift+~")]
    [InlineData("Ctrl+Alt+`", "Ctrl+Alt+`")]
    [InlineData("", "Not set")]
    [InlineData(null, "Not set")]
    public void FormatTriggerForDisplay_formats_xdg_and_human_triggers(string? input, string expected)
    {
        Assert.Equal(expected, PortalShortcuts.FormatTriggerForDisplay(input));
    }

    [Fact]
    public void HasDesktopBindings_detects_kglobalshortcutsrc_and_desktop_files()
    {
        string home = Path.Combine(Path.GetTempPath(), $"vst-kb-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        try
        {
            Assert.False(PortalShortcuts.HasDesktopBindings(home));

            string cfgDir = Path.Combine(home, ".config");
            Directory.CreateDirectory(cfgDir);
            File.WriteAllText(Path.Combine(cfgDir, "kglobalshortcutsrc"), "[vibesupertonic-read.desktop]\n_launch=Ctrl+`\n");
            Assert.True(PortalShortcuts.HasDesktopBindings(home));

            File.Delete(Path.Combine(cfgDir, "kglobalshortcutsrc"));
            Assert.False(PortalShortcuts.HasDesktopBindings(home));

            string appsDir = Path.Combine(home, ".local", "share", "applications");
            Directory.CreateDirectory(appsDir);
            File.WriteAllText(Path.Combine(appsDir, "vibesupertonic-read.desktop"), "[Desktop Entry]\n");
            Assert.True(PortalShortcuts.HasDesktopBindings(home));

            File.Delete(Path.Combine(appsDir, "vibesupertonic-read.desktop"));
            File.WriteAllText(Path.Combine(appsDir, "vibesupertonic.desktop"), "[Desktop Entry]\nName=VibeSuperTonic\n");
            Assert.False(PortalShortcuts.HasDesktopBindings(home));

            File.WriteAllText(Path.Combine(appsDir, "vibesupertonic.desktop"),
                "[Desktop Entry]\nName=VibeSuperTonic\n\n[Desktop Action Read]\nExec=vst-ctl read\n");
            Assert.True(PortalShortcuts.HasDesktopBindings(home));
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PortalBackground_manages_xdg_autostart_entry_when_unsandboxed()
    {
        string home = Path.Combine(Path.GetTempPath(), $"vst-bg-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        try
        {
            var bg = new PortalBackground(
                _ => { },
                sandbox: () => null,
                homeDir: () => home,
                execCommand: () => "\"/opt/vst/vibesupertonicd\" --preload");

            Assert.Equal("xdg-desktop", bg.BackendName);
            Assert.False(bg.IsEnabled());

            var enabled = PortalBackground.SetXdgAutostart(home, "\"/opt/vst/vibesupertonicd\" --preload", true);
            Assert.True(enabled.Ok);
            Assert.True(enabled.Enabled);
            Assert.True(bg.IsEnabled());
            string content = File.ReadAllText(PortalBackground.AutostartPath(home));
            Assert.Contains("Exec=\"/opt/vst/vibesupertonicd\" --preload", content);

            var disabled = PortalBackground.SetXdgAutostart(home, "\"/opt/vst/vibesupertonicd\" --preload", false);
            Assert.True(disabled.Ok);
            Assert.False(disabled.Enabled);
            Assert.False(bg.IsEnabled());
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Snapshot_reports_all_eight_actions_and_sandbox_setup_hint()
    {
        var snap = new LinuxDataPaths.SandboxPick(
            LinuxDataPaths.SandboxKind.Snap, "vibesupertonic", "/tmp", "snap", "/snap/vibesupertonic/current", "/home/u");
        var bg = new PortalBackground(_ => { }, sandbox: () => snap);
        using var ps = new PortalShortcuts(
            _ => Response.Success(),
            () => "auto",
            bg,
            _ => { },
            sandbox: () => snap,
            desktopEnv: () => "KDE",
            busAddress: "");

        var payload = ps.Snapshot();
        Assert.Equal(8, payload.Bindings.Count);
        Assert.Equal("snap", payload.SandboxKind);
        Assert.Equal("kde", payload.Desktop);
        Assert.Equal("portal", payload.AutostartBackend);
        Assert.Contains("sandbox-setup.sh", payload.SetupCommand ?? "");
    }
}
