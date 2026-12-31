using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Where this install reads and writes. **Portable by default** — everything
/// lives under the directory of the executable, so the folder can be copied to
/// a USB stick or another machine and resume with every setting intact.
///
/// <para>This is the <c>IHostConfig</c> row of the seam table, and the Linux
/// counterpart of the engine's
/// <c>VibeSuperTonic.Engine.Settings.DataPaths</c>. It lives in the daemon
/// rather than in Core for the same reason the registry reader does not:
/// [R-12] keeps platform path policy out of Core, and Core is not allowed to
/// express a platform at all.</para>
///
/// <para><b>The layout mirrors the shipped Windows one exactly</b>, because it
/// is the same product and a user moving between them should not have to learn
/// a second one. Taken from a real portable install rather than from the
/// packer:</para>
///
/// <code>
///   VibeSuperTonic/
///     vibesupertonicd            &lt;- BaseDir is this directory
///     vst-ctl
///     models/onnx/               &lt;- ModelsDir
///     models/voice_styles/
///     data/settings.json         &lt;- DataDir
///     data/pronunciations.json
///     data/logs/
/// </code>
///
/// <para><b>The plan was wrong about this and is corrected here.</b> Phase 4b
/// as written specified <c>$XDG_CONFIG_HOME/vibesupertonic</c> and
/// <c>$XDG_DATA_HOME/vibesupertonic</c>. Those are the right answer for a
/// distro-packaged application and the wrong answer for this one: state under
/// <c>$HOME</c> does not travel with the folder, so a portable install would
/// silently lose every setting the moment it moved to another machine — which
/// is the whole point of the product. XDG paths are not used anywhere.</para>
///
/// <para>The daemon's previous default was worse still and is also gone: models
/// defaulted to
/// <c>Environment.SpecialFolder.LocalApplicationData/vibesupertonic/models</c>,
/// i.e. <c>~/.local/share</c>, so a portable folder carrying 383 MB of models
/// beside the binary would have ignored them and looked in the home directory.</para>
/// </summary>
internal static class LinuxDataPaths
{
    public const string DefaultFolderName = "data";

    /// <summary>
    /// The folder that holds <c>models/</c> and <c>data/</c> when the product is
    /// an AppImage and cannot put them beside its executable. Named for the
    /// product rather than for the file, so renaming
    /// <c>VibeSuperTonic-0.2.9-x86_64.AppImage</c> to <c>tts.AppImage</c> does not
    /// orphan 383 MB of models.
    /// </summary>
    public const string AppImageStoreFolderName = "VibeSuperTonic";

    /// <summary>Where the store went, and the sentence <c>config</c> reports.</summary>
    public sealed record StorePick(string Root, string Reason);

    private static StorePick? _store;

    /// <summary>
    /// The <c>.AppImage</c> file this process was started from, or null for an
    /// ordinary install.
    ///
    /// <para>The AppImage runtime exports <c>$APPIMAGE</c>. It is validated
    /// rather than trusted — an absolute path to a file that exists — because
    /// this variable decides where 383 MB of models are written, it is inherited
    /// by every child process, and a daemon started by <c>vst-ctl</c> from a
    /// shell that once ran an AppImage would otherwise adopt a store belonging
    /// to something else.</para>
    /// </summary>
    public static string? AppImageFile { get; } = ReadAppImageFile();

    /// <summary>True when <see cref="BaseDir"/> is a read-only squashfs mount.</summary>
    public static bool IsAppImage => AppImageFile is not null;

    /// <summary>
    /// The AppImage runtime's "portable home" if one is in use — a directory
    /// named <c>&lt;image&gt;.home</c>, which makes it set <c>$HOME</c> there —
    /// and null otherwise.
    ///
    /// <para><b>Detected because it used to break the hotkeys silently, and the
    /// detection is what fixed it.</b> <c>kglobalshortcutsrc</c> and the launcher
    /// <c>.desktop</c> follow <c>$HOME</c>, so under a portable home they landed
    /// inside it, where the desktop never looks — binding reported success and no
    /// key did anything. <c>appimage-bind.sh</c> now uses this to write those two
    /// files to the real home (recovered from the passwd database, which an
    /// AppImage cannot redirect) while leaving everything else where
    /// <c>$HOME</c> points.</para>
    ///
    /// <para><b>It is not a reason to remove the directory, and saying so was a
    /// bug of its own.</b> A portable home is where the standard portable
    /// arrangement puts the store — the XDG fallback in
    /// <see cref="ResolveStore"/> resolves into it — so "rename or remove it to
    /// bind keys", which is what the daemon and the bind script both used to
    /// print, orphans the store and returns the user to the first-run screen with
    /// their models sitting in a directory nothing looks at.</para>
    ///
    /// <para>Compared as an exact path rather than by prefix: a person whose real
    /// home happens to sit beside the image is not using a portable home, and
    /// telling them they are would be worse than saying nothing.</para>
    /// </summary>
    public static string? PortableHome => DetectPortableHome(
        AppImageFile, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>Pure, for the test that pins the shape of this.</summary>
    public static string? DetectPortableHome(string? appImageFile, string? home)
    {
        if (appImageFile is null || string.IsNullOrWhiteSpace(home)) return null;

        string expected = appImageFile + ".home";
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)),
                             expected, StringComparison.Ordinal)
            ? expected
            : null;
    }

    private static string? ReadAppImageFile() => DetectAppImageFile(
        Environment.GetEnvironmentVariable("APPIMAGE"),
        Environment.GetEnvironmentVariable("APPDIR"),
        BaseDir,
        File.Exists);

    /// <summary>
    /// Validate <c>$APPIMAGE</c> against <c>$APPDIR</c> and <see cref="BaseDir"/>.
    ///
    /// <para>When another AppImage (for example an IDE or terminal host) spawns a
    /// non-AppImage build of <c>vibesupertonicd</c>, the child inherits both
    /// <c>$APPIMAGE</c> and <c>$APPDIR</c>. Checking that <paramref name="baseDir"/>
    /// actually lives inside <paramref name="appDirEnv"/> (when set) prevents a
    /// tarball or local dev binary from adopting another application's directory as
    /// its store — the exact same containment rule <see cref="DetectSandbox"/> uses
    /// for <c>$SNAP</c>.</para>
    /// </summary>
    public static string? DetectAppImageFile(
        string? appImageEnv,
        string? appDirEnv,
        string baseDir,
        Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(appImageEnv)) return null;

        try
        {
            string full = Path.GetFullPath(appImageEnv.Trim());
            if (!fileExists(full)) return null;

            if (!string.IsNullOrWhiteSpace(appDirEnv) && !string.IsNullOrWhiteSpace(baseDir))
            {
                string appDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirEnv.Trim()));
                string cleanBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
                bool inside = string.Equals(cleanBase, appDir, StringComparison.Ordinal)
                    || cleanBase.StartsWith(appDir + "/", StringComparison.Ordinal);
                if (!inside) return null;
            }

            return full;
        }
        catch { return null; }
    }

    /// <summary>
    /// Where <c>models/</c> and <c>data/</c> live, with the reason it is there.
    ///
    /// <para>For an ordinary install this is <see cref="BaseDir"/> and always was:
    /// everything beside the executable, which is the whole portability
    /// story.</para>
    /// </summary>
    public static StorePick Store => _store ??= Sandbox is { } sandbox
        ? new StorePick(sandbox.StoreRoot, sandbox.StoreReason)
        : ResolveStore(
            AppImageFile,
            BaseDir,
            Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Directory.Exists,
            CanCreateIn);

    public static string StoreRoot => Store.Root;

    // ------------------------------------------------------------- sandboxes

    /// <summary>Which store-distributed package this process is running inside.</summary>
    public enum SandboxKind { Snap, Flatpak }

    /// <summary>
    /// A snap or a Flatpak, and the four facts that differ inside one.
    /// </summary>
    /// <param name="Kind">Which sandbox.</param>
    /// <param name="Id">The snap's instance name, or the Flatpak app id.</param>
    /// <param name="StoreRoot">Where <c>models/</c> and <c>data/</c> go — never
    /// <see cref="BaseDir"/>, which is read-only in both.</param>
    /// <param name="StoreReason">The sentence <c>config</c> reports.</param>
    /// <param name="StableBaseDir">What the install check records instead of
    /// <see cref="BaseDir"/>. See <see cref="LinuxDataPaths.StableBaseDir"/>.</param>
    /// <param name="RealHome">The user's home as the desktop sees it.</param>
    public sealed record SandboxPick(
        SandboxKind Kind, string Id, string StoreRoot, string StoreReason,
        string StableBaseDir, string RealHome);

    /// <summary>
    /// The snap or Flatpak this process runs inside, or null for the tarball and
    /// the AppImage.
    ///
    /// <para><b>Both sandboxes make <see cref="BaseDir"/> read-only</b>, so the
    /// portable rule — everything beside the executable — cannot hold there:
    /// the first settings save fails, and the first model download has nowhere
    /// to go. Each sandbox names one directory that is the app's own, writable
    /// and kept across updates, and the store goes there.</para>
    ///
    /// <para><b>Validated rather than trusted</b>, for the reason
    /// <see cref="AppImageFile"/> is: these variables are inherited by every
    /// child process, and they decide where 383 MB of models are written. A
    /// sandbox counts only when the executable really is inside it.</para>
    /// </summary>
    public static SandboxPick? Sandbox { get; } = DetectSandbox(
        Environment.GetEnvironmentVariable, BaseDir, File.Exists);

    /// <summary>
    /// The rule, pure, for the tests that pin it.
    ///
    /// <para><b>Snap.</b> The store goes in <c>$SNAP_USER_COMMON</c>
    /// (<c>~/snap/&lt;name&gt;/common</c>), not <c>$SNAP_USER_DATA</c>. The
    /// latter is per revision, and snapd copies it on every refresh, which for a
    /// store of several hundred MB of models is a copy per update and a second
    /// copy kept for rollback. <c>common</c> is neither copied nor rolled back.</para>
    ///
    /// <para>snapd also points <c>$HOME</c> at <c>$SNAP_USER_DATA</c>, so it
    /// changes on every refresh too. That is why <see cref="SandboxPick.RealHome"/>
    /// comes from <c>$SNAP_REAL_HOME</c>, and why the install check records
    /// <c>/snap/&lt;name&gt;/current</c> rather than the revision directory: an
    /// install check that compared either would tell every snap user "the
    /// program moved" after every update. That is the same failure 2026-08-28
    /// found for the AppImage's mount directory.</para>
    ///
    /// <para><b>Flatpak.</b> The store goes in <c>$XDG_DATA_HOME</c>, which a
    /// Flatpak points at <c>~/.var/app/&lt;id&gt;/data</c>: the app's own
    /// directory, kept across updates, and removed by
    /// <c>flatpak uninstall --delete-data</c>. <c>/app</c> is the same path on
    /// every update, and <c>$HOME</c> is the real home.</para>
    /// </summary>
    public static SandboxPick? DetectSandbox(
        Func<string, string?> env, string baseDir, Func<string, bool> fileExists)
    {
        string dir = Path.TrimEndingDirectorySeparator(baseDir);

        string? snap = env("SNAP");
        string? snapName = NonEmpty(env("SNAP_INSTANCE_NAME")) ?? NonEmpty(env("SNAP_NAME"));
        string? common = env("SNAP_USER_COMMON");
        if (IsAbsolute(snap) && snapName is not null && IsAbsolute(common)
            && IsUnder(dir, Path.TrimEndingDirectorySeparator(snap!)))
        {
            string home = FirstAbsolute(env("SNAP_REAL_HOME"), env("HOME")) ?? "";
            return new SandboxPick(
                SandboxKind.Snap, snapName, common!,
                "inside the snap's common data, which is kept across refreshes",
                $"/snap/{snapName}/current", home);
        }

        string? flatpakId = NonEmpty(env("FLATPAK_ID"));
        if (flatpakId is not null && fileExists("/.flatpak-info") && IsUnder(dir, "/app"))
        {
            string home = FirstAbsolute(env("HOME")) ?? "";
            string data = FirstAbsolute(env("XDG_DATA_HOME"))
                ?? Path.Combine(home.Length > 0 ? home : "/tmp", ".var", "app", flatpakId, "data");
            return new SandboxPick(
                SandboxKind.Flatpak, flatpakId, Path.Combine(data, "vibesupertonic"),
                "inside the Flatpak's own data directory, which is kept across updates",
                dir, home);
        }

        return null;

        static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        static bool IsAbsolute(string? s) => !string.IsNullOrWhiteSpace(s) && s.StartsWith('/');
        static string? FirstAbsolute(params string?[] values) =>
            values.FirstOrDefault(IsAbsolute)?.Trim();
        static bool IsUnder(string path, string root) =>
            string.Equals(path, root, StringComparison.Ordinal)
            || path.StartsWith(root + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// The command that connects this install to the desktop, run on the host
    /// because a sandbox cannot. See <c>build/sandbox-setup.sh</c>, which prints
    /// the same thing when run inside.
    /// </summary>
    public static string SetupCommand(SandboxPick sandbox, string verb) =>
        sandbox.Kind == SandboxKind.Snap
            ? $"bash /snap/{sandbox.Id}/current/sandbox-setup.sh {verb}"
            : $"bash \"$(flatpak info --show-location {sandbox.Id})/files/lib/vibesupertonic/sandbox-setup.sh\" {verb}";

    /// <summary>
    /// <see cref="BaseDir"/> as the install check should remember it. It differs
    /// only inside a snap, whose revision directory changes on every refresh
    /// while <c>/snap/&lt;name&gt;/current</c> does not. See
    /// <see cref="DetectSandbox"/>.
    /// </summary>
    public static string StableBaseDir => Sandbox?.StableBaseDir ?? BaseDir;

    private static string? _realHome;

    /// <summary>
    /// The home directory the desktop reads its configuration from, which is
    /// not <c>$HOME</c> inside a snap or an AppImage portable home
    /// (<c>&lt;image&gt;.home</c>). See <see cref="DetectSandbox"/> and
    /// <see cref="PortableHome"/>.
    /// </summary>
    public static string RealHome => _realHome ??= ResolveRealHome(
        Sandbox,
        PortableHome,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ReadCurrentUserPasswdHome,
        Directory.Exists);

    /// <summary>Pure, for unit testing portable-home and sandbox home resolution.</summary>
    public static string ResolveRealHome(
        SandboxPick? sandbox,
        string? portableHome,
        string? userProfile,
        Func<string?> readPasswdHome,
        Func<string, bool> dirExists)
    {
        if (sandbox?.RealHome is { Length: > 0 } real)
            return real;

        if (!string.IsNullOrWhiteSpace(portableHome))
        {
            string? passwdHome = readPasswdHome();
            if (!string.IsNullOrWhiteSpace(passwdHome)
                && passwdHome.StartsWith('/')
                && dirExists(passwdHome))
            {
                string cleanPasswd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(passwdHome));
                string cleanPortable = Path.TrimEndingDirectorySeparator(Path.GetFullPath(portableHome));
                if (!string.Equals(cleanPasswd, cleanPortable, StringComparison.Ordinal))
                    return cleanPasswd;
            }
        }

        return userProfile ?? "";
    }

    /// <summary>Extract the home directory for <paramref name="uid"/> from <c>/etc/passwd</c> contents.</summary>
    public static string? ParsePasswdHome(string passwdContents, uint uid)
    {
        if (string.IsNullOrEmpty(passwdContents)) return null;
        foreach (string rawLine in passwdContents.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            string[] parts = line.Split(':');
            if (parts.Length < 6) continue;
            if (!uint.TryParse(parts[2], out uint lineUid) || lineUid != uid) continue;
            string home = parts[5].Trim();
            return home.StartsWith('/') ? home : null;
        }
        return null;
    }

    private static string? ReadCurrentUserPasswdHome()
    {
        try
        {
            if (!File.Exists("/etc/passwd")) return null;
            return ParsePasswdHome(File.ReadAllText("/etc/passwd"), geteuid());
        }
        catch
        {
            return null;
        }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    /// <summary>
    /// The rule, as a pure function so it can be tested without an AppImage, a
    /// home directory or a read-only mount.
    ///
    /// <para><b>An existing store beats a preferred location, and that is the
    /// whole subtlety.</b> The obvious implementation picks "beside the AppImage
    /// if writable, else XDG" and is wrong in a way nobody would report as a
    /// bug: move the file from <c>~/Downloads</c> to <c>~/Apps</c> — which is
    /// exactly what a person does after trying it — and the models, the settings,
    /// the pronunciation rules and the benchmark profile all vanish, the
    /// first-run screen returns, and 383 MB downloads again into the new
    /// location. Looking for a store that already exists before choosing where a
    /// new one goes costs two <c>stat</c> calls and removes that failure
    /// entirely.</para>
    ///
    /// <para>Beside the file comes first when neither exists, because that is the
    /// portable promise the tarball makes and the reason this product resolves
    /// everything from its own directory: an AppImage on a USB stick with its
    /// store beside it still travels. XDG is the fallback for the case that
    /// cannot work — a read-only medium, or a directory owned by someone
    /// else.</para>
    /// </summary>
    public static StorePick ResolveStore(
        string? appImageFile,
        string baseDir,
        string? xdgDataHome,
        string? home,
        Func<string, bool> dirExists,
        Func<string, bool> canCreateIn)
    {
        if (appImageFile is null)
            return new StorePick(baseDir, "beside the executable");

        string beside = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(appImageFile)) ?? "/",
            AppImageStoreFolderName);

        string xdgRoot = !string.IsNullOrWhiteSpace(xdgDataHome)
            ? xdgDataHome!
            : Path.Combine(string.IsNullOrWhiteSpace(home) ? "/tmp" : home!, ".local", "share");
        string xdg = Path.Combine(xdgRoot, "vibesupertonic");

        // Existing first, in both places, before either is created.
        if (HasStore(beside, dirExists)) return new StorePick(beside, "beside the AppImage");
        if (HasStore(xdg, dirExists))    return new StorePick(xdg, "under XDG data — nothing beside the AppImage");

        return canCreateIn(beside)
            ? new StorePick(beside, "new, beside the AppImage")
            : new StorePick(xdg, "new, under XDG data — the AppImage's own directory is not writable");
    }

    /// <summary>
    /// A directory counts as a store when it holds either half of one. Models
    /// alone happens on a fresh install whose first run was interrupted before
    /// anything was saved; data alone happens whenever someone changes a setting
    /// before downloading. Requiring both would discard a store in exactly the
    /// two states a person is most likely to be in.
    /// </summary>
    private static bool HasStore(string root, Func<string, bool> dirExists) =>
        dirExists(Path.Combine(root, "models")) || dirExists(Path.Combine(root, DefaultFolderName));

    /// <summary>
    /// Whether <paramref name="dir"/> could be created and written. Probes the
    /// nearest existing ancestor, because the store itself usually does not exist
    /// yet — asking whether a non-existent directory is writable always answers
    /// no, which would send every fresh AppImage to XDG.
    /// </summary>
    private static bool CanCreateIn(string dir)
    {
        try
        {
            string? probe = Directory.Exists(dir) ? dir : Path.GetDirectoryName(dir);
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
                probe = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(probe)) return false;

            string file = Path.Combine(probe, $".vst-write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
            File.WriteAllText(file, "");
            File.Delete(file);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Directory holding the daemon executable — the anchor for everything
    /// else, and the reason this install is portable.
    ///
    /// <para><see cref="AppContext.BaseDirectory"/> rather than
    /// <c>Environment.CurrentDirectory</c>: the daemon is started from a
    /// hotkey, from <c>vst-ctl</c>'s autostart, or from a shell sitting in an
    /// unrelated directory, so the working directory is whatever it happened to
    /// inherit and is never a safe anchor.</para>
    /// </summary>
    public static string BaseDir => AppContext.BaseDirectory.TrimEnd('/');

    /// <summary>
    /// Pure resolution, so a caller can show the user where a setting will land
    /// before committing to it. Same rules as the Windows side: empty means
    /// <c>&lt;BaseDir&gt;/data</c>, a rooted path is taken at face value, and a
    /// relative one anchors against <see cref="BaseDir"/> so portable moves
    /// stay portable. <c>$VAR</c> and <c>~</c> are expanded.
    /// </summary>
    public static string ResolveDataDir(string? raw, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Path.Combine(baseDir, DefaultFolderName);

        string expanded = Expand(raw.Trim());
        if (!Path.IsPathRooted(expanded))
            expanded = Path.Combine(baseDir, expanded);
        return Path.GetFullPath(expanded);
    }

    /// <summary>
    /// Expands <c>~</c> and <c>$VAR</c> / <c>${VAR}</c>. .NET has no Unix
    /// equivalent of <c>ExpandEnvironmentVariables</c>' behaviour here, and a
    /// path handed to us by a user who typed <c>~/somewhere</c> in a config
    /// file would otherwise be created as a literal directory named "~".
    /// </summary>
    private static string Expand(string s)
    {
        if (s == "~" || s.StartsWith("~/", StringComparison.Ordinal))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
                s = s.Length == 1 ? home : Path.Combine(home, s[2..]);
        }

        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '$') { sb.Append(s[i]); continue; }

            int start = i + 1;
            bool braced = start < s.Length && s[start] == '{';
            if (braced) start++;

            int end = start;
            while (end < s.Length && (char.IsLetterOrDigit(s[end]) || s[end] == '_')) end++;

            if (end == start) { sb.Append('$'); continue; }

            string name = s[start..end];
            sb.Append(Environment.GetEnvironmentVariable(name) ?? "");
            i = (braced && end < s.Length && s[end] == '}') ? end : end - 1;
        }
        return sb.ToString();
    }

    /// <summary>
    /// <c>models/</c> under <see cref="StoreRoot"/> — which is
    /// <see cref="BaseDir"/> for every install that is not an AppImage, so this
    /// is unchanged for the tarball and for a portable folder on a stick.
    /// </summary>
    public static string DefaultModelsDir => Path.Combine(StoreRoot, "models");

    public static string SettingsFile(string dataDir) => Path.Combine(dataDir, "settings.json");
    public static string PronunciationsFile(string dataDir) => Path.Combine(dataDir, "pronunciations.json");
    public static string LogsDir(string dataDir) => Path.Combine(dataDir, "logs");

    /// <summary>
    /// What <c>vst-ctl benchmark</c> measured about this machine. Beside the
    /// other two rather than under <c>logs/</c>: it is state the daemon reads
    /// back on every start, not a record of something that happened.
    ///
    /// <para>The filename comes from <see cref="BenchmarkStore"/> as of
    /// 2026-08-19 — the Windows Control Panel writes the same file into the same
    /// portable data directory, and two literals is how one platform ends up
    /// reading a file the other never wrote.</para>
    /// </summary>
    public static string BenchmarkFile(string dataDir) =>
        Path.Combine(dataDir, VibeSuperTonic.Core.Synthesis.BenchmarkStore.FileName);

    /// <summary>
    /// What each execution provider has actually cost on this machine, measured
    /// from the user's own utterances. Beside <see cref="BenchmarkFile"/> and for
    /// the same reason — it is state that is read back and acted on, not a record
    /// of something that happened — and separate from it because the sweep and
    /// the observations answer different questions. See <see cref="UsageStats"/>.
    /// </summary>
    public static string UsageStatsFile(string dataDir) =>
        Path.Combine(dataDir, "usage-stats.json");

    private static readonly ConcurrentDictionary<string, bool> WritableByDir = new(StringComparer.Ordinal);

    internal static void InvalidateWritableCacheForTest() => WritableByDir.Clear();

    /// <summary>
    /// Best effort, and deliberately not fatal. A portable folder can sit on a
    /// read-only mount, a CD, or a directory owned by root — in which case the
    /// settings that are already there still load and still apply, and only
    /// saving is unavailable. Refusing to start would turn a read-only install
    /// into a hotkey that does nothing, which is the failure
    /// <see cref="Program"/> already refuses to have for missing models.
    ///
    /// <para>Probed once per canonical directory (unless <paramref name="force"/> is
    /// set or the directory does not exist yet), eliminating per-reload probe file
    /// writes on <see cref="HostConfig.Reload"/>.</para>
    /// </summary>
    /// <returns>True if the data directory exists and is writable.</returns>
    public static bool TryEnsureWritable(string dataDir) => TryEnsureWritable(dataDir, force: false);

    public static bool TryEnsureWritable(string dataDir, bool force)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
            return false;

        string canonical;
        try { canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir)); }
        catch { return false; }

        if (!force && WritableByDir.TryGetValue(canonical, out bool cached))
        {
            if (!cached || Directory.Exists(canonical))
                return cached;
        }

        bool writable = ProbeWritable(canonical);
        WritableByDir[canonical] = writable;
        return writable;
    }

    private static bool ProbeWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
