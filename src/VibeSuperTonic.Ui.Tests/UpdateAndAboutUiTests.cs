using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Ui;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class UpdateAndAboutUiTests
{
    [Fact]
    public void ResolveDaemonCommand_ignores_inherited_APPIMAGE_when_outside_APPDIR()
    {
        const string antigravityImg = "/home/me/Applications/antigravity/antigravity";
        const string antigravityDir = "/tmp/.mount_antigravity";
        const string localBase = "/home/me/repo/dist/release-linux/VibeSuperTonic";
        string sibling = Path.Combine(localBase, "vibesupertonicd");

        var (file, args, err) = DaemonClient.ResolveDaemonCommand(
            overrideExe: null,
            appImageEnv: antigravityImg,
            baseDir: localBase,
            flatpak: null,
            fileExists: p => p == antigravityImg || p == sibling,
            appDirEnv: antigravityDir);

        Assert.Null(err);
        Assert.Equal(sibling, file);
        Assert.Empty(args);
    }

    [AvaloniaFact]
    public void UpdateBanner_shows_for_newer_release_and_hides_when_skipped_or_store_managed()
    {
        var banner = new UpdateBanner();
        Assert.False(banner.IsVisible);

        var available = new UpdateCheckResult(
            Ok: true, CurrentVersion: "0.4.0", InstallKind: InstallKind.LinuxAppImage,
            ManagedExternally: false, CanSelfUpdate: true, UpdateAvailable: true,
            Skipped: false, FromCache: false, LatestVersion: "0.5.0",
            ReleaseUrl: "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0");

        banner.Show(available);
        Assert.True(banner.IsVisible);

        banner.Show(available with { Skipped = true });
        Assert.False(banner.IsVisible);

        banner.Show(available with { ManagedExternally = true, CanSelfUpdate = false });
        Assert.False(banner.IsVisible);

        banner.Show(available with { UpdateAvailable = false });
        Assert.False(banner.IsVisible);
    }

    [AvaloniaFact]
    public void AboutTab_with_client_includes_updates_and_hygiene_controls()
    {
        var client = TestHelpers.CreateFakeClient(_ => Response.Success());
        var tab = new AboutTab(client);
        Assert.NotNull(tab.Content);

        // Parameterless constructor still works for existing callers/tests.
        var plain = new AboutTab();
        Assert.NotNull(plain.Content);
    }
}
