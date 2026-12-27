using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Where an AppImage keeps 383 MB of models, 200 KB of settings and the
/// benchmark profile — which is the one question Phase 9 could get wrong in a
/// way a user would report as data loss rather than as a bug.
///
/// <para>Driven through <see cref="LinuxDataPaths.ResolveStore"/>'s injected
/// probes rather than against a real filesystem: the interesting cases are a
/// read-only directory, a store that exists in one of two places, and a file
/// that has been moved since it last ran, and building those for real would
/// make the test slower than the thing it tests and dependent on the machine
/// running it.</para>
/// </summary>
public sealed class AppImageStoreTests
{
    private const string AppImage = "/home/me/Apps/VibeSuperTonic-0.2.9-x86_64.AppImage";
    private const string Beside = "/home/me/Apps/VibeSuperTonic";
    private const string Xdg = "/home/me/.local/share/vibesupertonic";

    private static LinuxDataPaths.StorePick Resolve(
        string? appImage = AppImage,
        string baseDir = "/tmp/.mount_abc123",
        IEnumerable<string>? existing = null,
        bool writable = true)
    {
        var dirs = new HashSet<string>(existing ?? []);
        return LinuxDataPaths.ResolveStore(
            appImage, baseDir,
            xdgDataHome: "/home/me/.local/share",
            home: "/home/me",
            dirExists: dirs.Contains,
            canCreateIn: _ => writable);
    }

    [Fact]
    public void An_ordinary_install_keeps_everything_beside_the_executable()
    {
        // The portability story, unchanged. Every install that is not an
        // AppImage must take this branch and never look at $HOME — a portable
        // folder on a stick that reads settings from the home directory is the
        // exact defect Phase 4b's own documentation records fixing.
        var pick = Resolve(appImage: null, baseDir: "/media/stick/VibeSuperTonic");

        Assert.Equal("/media/stick/VibeSuperTonic", pick.Root);
    }

    [Fact]
    public void A_fresh_appimage_creates_its_store_beside_the_file()
    {
        var pick = Resolve();

        Assert.Equal(Beside, pick.Root);
        Assert.Contains("beside", pick.Reason);
    }

    [Fact]
    public void An_appimage_in_an_unwritable_directory_falls_back_to_xdg()
    {
        // /opt, a read-only medium, someone else's home. The product must start
        // rather than refuse: a daemon that will not start is a hotkey that
        // silently does nothing (R-5).
        var pick = Resolve(writable: false);

        Assert.Equal(Xdg, pick.Root);
    }

    [Fact]
    public void An_existing_store_beside_the_file_wins()
    {
        var pick = Resolve(existing: [Beside + "/models"]);

        Assert.Equal(Beside, pick.Root);
    }

    [Fact]
    public void An_existing_xdg_store_wins_when_there_is_none_beside_the_file()
    {
        // The upgrade path for anyone whose first run landed in XDG because the
        // directory was not writable then. Preferring "beside" here would strand
        // the store they already have and re-download 383 MB.
        var pick = Resolve(existing: [Xdg + "/data"]);

        Assert.Equal(Xdg, pick.Root);
    }

    [Fact]
    public void Data_alone_counts_as_a_store_and_so_does_models_alone()
    {
        // A first run interrupted after the settings were written and before the
        // download finished leaves data/ with no models/; changing a setting
        // before downloading leaves the same. Requiring both halves would
        // discard a store in the two states a person is most likely to be in.
        Assert.Equal(Beside, Resolve(existing: [Beside + "/data"]).Root);
        Assert.Equal(Beside, Resolve(existing: [Beside + "/models"]).Root);
    }

    [Fact]
    public void A_moved_appimage_finds_the_store_that_moved_with_it()
    {
        // The failure this whole rule exists for, in its second form: the file
        // and its store are moved together — which is what "portable" means —
        // and the mount path is different on every start anyway, so nothing may
        // be remembered from last time.
        var moved = Resolve(
            appImage: "/media/stick/VibeSuperTonic-0.2.9-x86_64.AppImage",
            baseDir: "/tmp/.mount_zzz999",
            existing: ["/media/stick/VibeSuperTonic/models"]);

        Assert.Equal("/media/stick/VibeSuperTonic", moved.Root);
    }

    [Fact]
    public void The_store_never_lands_inside_the_read_only_mount()
    {
        // The mount is gone at the next start and read-only in the meantime.
        // Asserted for every branch rather than for the interesting one, because
        // this is the invariant, not a case.
        foreach (var pick in new[]
        {
            Resolve(),
            Resolve(writable: false),
            Resolve(existing: [Beside + "/models"]),
            Resolve(existing: [Xdg + "/data"]),
        })
        {
            Assert.DoesNotContain("/.mount_", pick.Root);
        }
    }

    [Fact]
    public void The_reason_is_always_sayable()
    {
        // config reports it and the Status tab prints it. An empty string there
        // is a user asking "where are my models" and getting a blank.
        foreach (var pick in new[] { Resolve(appImage: null), Resolve(), Resolve(writable: false) })
            Assert.False(string.IsNullOrWhiteSpace(pick.Reason));
    }

    [Fact]
    public void A_portable_home_is_detected_because_binding_has_to_route_around_it()
    {
        // <image>.home makes the runtime point $HOME there, and kglobalshortcutsrc
        // and the launcher .desktop follow $HOME — so binding used to write two
        // shortcuts that no desktop would ever read. appimage-bind.sh keys off
        // this to send those two files to the real home instead, which is why the
        // detection has to stay exact rather than becoming a warning nobody acts on.
        Assert.Equal(AppImage + ".home",
            LinuxDataPaths.DetectPortableHome(AppImage, AppImage + ".home"));
    }

    [Fact]
    public void An_ordinary_home_is_not_mistaken_for_a_portable_one()
    {
        // Including the case that makes a prefix test wrong: a real home
        // directory that happens to sit beside the image. Telling that person
        // their hotkeys will not bind would be worse than saying nothing.
        Assert.Null(LinuxDataPaths.DetectPortableHome(AppImage, "/home/me"));
        Assert.Null(LinuxDataPaths.DetectPortableHome(AppImage, "/home/me/Apps"));
        Assert.Null(LinuxDataPaths.DetectPortableHome(null, "/home/me"));
    }

    [Fact]
    public void A_store_inside_a_portable_home_goes_invisible_the_moment_XDG_DATA_HOME_is_set()
    {
        // THE CONSTRAINT appimage-bind.sh CANNOT EXPRESS, pinned where it can be.
        //
        // Binding under a portable home means exporting $XDG_CONFIG_HOME and
        // $XDG_DATA_HOME at the real home, so the desktop's registration lands
        // where the desktop reads it. But $XDG_DATA_HOME is also the first thing
        // this function consults, and the standard portable arrangement keeps the
        // store inside the portable home — reached through the $HOME fallback.
        // Export those variables too early and the store below stops being
        // findable: the daemon creates an empty one beside the image, shows the
        // first-run screen, and re-downloads the models while the real store sits
        // untouched. So the script must run --ensure-client BEFORE the export.
        string portableHome = AppImage + ".home";
        string storeInside = portableHome + "/.local/share/vibesupertonic";

        var withoutExport = LinuxDataPaths.ResolveStore(
            AppImage, "/tmp/.mount_abc123",
            xdgDataHome: null,
            home: portableHome,
            dirExists: d => d.StartsWith(storeInside + "/", StringComparison.Ordinal),
            canCreateIn: _ => true);

        Assert.Equal(storeInside, withoutExport.Root);

        var withExport = LinuxDataPaths.ResolveStore(
            AppImage, "/tmp/.mount_abc123",
            xdgDataHome: "/home/me/.local/share",
            home: portableHome,
            dirExists: d => d.StartsWith(storeInside + "/", StringComparison.Ordinal),
            canCreateIn: _ => true);

        Assert.NotEqual(storeInside, withExport.Root);
        Assert.Equal(Beside, withExport.Root);
        Assert.Contains("new", withExport.Reason);
    }

    [Fact]
    public void RealHome_recovers_passwd_home_under_portable_home_so_desktop_shortcuts_are_seen()
    {
        const string passwd = """
            root:x:0:0:root:/root:/bin/bash
            # comment
            me:x:1000:1000:Me:/home/me:/bin/bash
            other:x:1001:1001:Other:/home/other:/bin/bash
            """;

        Assert.Equal("/home/me", LinuxDataPaths.ParsePasswdHome(passwd, 1000));
        Assert.Equal("/root", LinuxDataPaths.ParsePasswdHome(passwd, 0));
        Assert.Null(LinuxDataPaths.ParsePasswdHome(passwd, 9999));

        string portableHome = AppImage + ".home";
        Assert.Equal("/home/me", LinuxDataPaths.ResolveRealHome(
            sandbox: null,
            portableHome: portableHome,
            userProfile: portableHome,
            readPasswdHome: () => LinuxDataPaths.ParsePasswdHome(passwd, 1000),
            dirExists: d => d == "/home/me"));

        // Without portable home, UserProfile stays unchanged.
        Assert.Equal("/home/me", LinuxDataPaths.ResolveRealHome(
            sandbox: null,
            portableHome: null,
            userProfile: "/home/me",
            readPasswdHome: () => "/should/not/be/used",
            dirExists: _ => true));

        // Missing passwd home falls back safely to UserProfile.
        Assert.Equal(portableHome, LinuxDataPaths.ResolveRealHome(
            sandbox: null,
            portableHome: portableHome,
            userProfile: portableHome,
            readPasswdHome: () => null,
            dirExists: _ => true));
    }
}
