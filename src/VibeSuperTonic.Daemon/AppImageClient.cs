using VibeSuperTonic.Core.IO;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The copy of <c>vst-ctl</c> that lives outside the AppImage, and the file that
/// tells it where the AppImage went.
///
/// <para><b>Why a copy at all.</b> <c>vst-ctl</c> is NativeAOT for one reason,
/// and the packer asserts it in as many words: a managed apphost works perfectly
/// and costs ~100 ms of runtime startup on every hotkey press, against a 150 ms
/// press-to-feedback budget. Binding the key at the AppImage instead costs a
/// squashfs mount per press — measured at +14.7 ms, which passes, but is still
/// 14.7 ms paid forever for a 4 MB file copy. The copy is a complete client
/// rather than a shim, because a static binary has nothing to be separated
/// from.</para>
///
/// <para><b>Why it is re-checked on every start.</b> A copy is a thing that goes
/// stale. Upgrading means replacing one <c>.AppImage</c> file, and nothing in
/// that gesture touches <c>~/.local/bin</c> — so without this, a user who
/// upgrades keeps talking to their new daemon through last month's client, which
/// is exactly the mismatch the packer's version-agreement assertion exists to
/// prevent, arriving through the one door the packer cannot see. Both the daemon
/// and the window call this at startup, so any way of waking the product up
/// repairs it.</para>
///
/// <para><b>The sidecar.</b> A copied <c>vst-ctl</c> has no <c>vibesupertonicd</c>
/// beside it, and autostarting the daemon on the first press is
/// [R-5](docs/LINUX-PORT-ARCHIVE.md#r-5) — the rule that keeps a hotkey from
/// silently doing nothing. So the copy is accompanied by one line of text naming
/// the AppImage it came from, which the client runs as
/// <c>&lt;image&gt; daemon</c>.</para>
/// </summary>
internal static class AppImageClient
{
    /// <summary>
    /// <c>~/.local/bin</c> — on the default <c>PATH</c> of every desktop
    /// distribution this targets, and writable without asking for a password.
    /// </summary>
    public static string BinDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

    public static string ClientPath => Path.Combine(BinDir, "vst-ctl");

    /// <summary>One absolute path, one newline. Read by <c>vst-ctl</c> itself.</summary>
    public static string SidecarPath => Path.Combine(BinDir, "vst-ctl.appimage");

    /// <summary>
    /// Install or refresh the client, and say what happened — or null when
    /// nothing needed doing, which is every start after the first.
    /// </summary>
    /// <param name="appImageFile">The <c>.AppImage</c> this process is running from.</param>
    /// <param name="payloadDir">Where <c>vst-ctl</c> sits inside the mounted image.</param>
    /// <param name="version">What this build reports, to compare against the copy.</param>
    public static string? EnsureInstalled(
        string appImageFile,
        string payloadDir,
        string version,
        string? realHome = null)
    {
        string source = Path.Combine(payloadDir, "vst-ctl");
        if (!File.Exists(source)) return null;              // not an install we composed

        string? installed = TryVersionOf(ClientPath);
        bool sidecarCurrent = ReadSidecar() == appImageFile;

        string? mainNote = null;
        if (installed != version || !sidecarCurrent)
        {
            string? temp = null;
            try
            {
                Directory.CreateDirectory(BinDir);

                // Temp-and-rename, in the same directory so the rename cannot cross
                // a filesystem and degrade into a copy.
                temp = Path.Combine(BinDir, $".vst-ctl.{Environment.ProcessId}.{Guid.NewGuid():N}");
                File.Copy(source, temp, overwrite: true);
                File.SetUnixFileMode(temp,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                File.Move(temp, ClientPath, overwrite: true);
                temp = null;

                AtomicFile.WriteAllText(SidecarPath, appImageFile + "\n");

                mainNote = installed is null
                    ? $"installed {ClientPath} ({version}) for the hotkeys"
                    : installed != version
                        ? $"replaced {ClientPath}: it reported {installed}, this build is {version}"
                        : $"repointed {ClientPath} at {appImageFile}";
            }
            catch (Exception ex)
            {
                if (temp is not null)
                    try { File.Delete(temp); } catch { }
                return $"could not install {ClientPath}: {ex.GetType().Name}: {ex.Message}. " +
                       "The hotkeys still work if they are bound to the AppImage itself.";
            }
        }

        // Under a portable home, keep any existing real-home ~/.local/bin/vst-ctl
        // that belongs to this AppImage linked to the portable home's copy so
        // terminal invocations never drift behind after an upgrade.
        string? syncNote = null;
        if (!string.IsNullOrWhiteSpace(realHome))
        {
            string userHome = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
            string cleanReal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(realHome));
            if (!string.Equals(userHome, cleanReal, StringComparison.Ordinal))
                syncNote = SyncRealHomeClient(appImageFile, ClientPath, cleanReal);
        }

        if (mainNote is not null && syncNote is not null) return $"{mainNote}; {syncNote}";
        return mainNote ?? syncNote;
    }

    /// <summary>
    /// Under a portable home, convert an owned duplicate <c>vst-ctl</c> copy in
    /// <paramref name="realHome"/>/<c>.local/bin</c> into a symlink pointing at
    /// <paramref name="portableClientPath"/> and remove its redundant sidecar.
    /// Never touches unrelated binaries.
    /// </summary>
    internal static string? SyncRealHomeClient(
        string appImageFile,
        string portableClientPath,
        string realHome)
    {
        if (string.IsNullOrWhiteSpace(appImageFile)
            || string.IsNullOrWhiteSpace(portableClientPath)
            || string.IsNullOrWhiteSpace(realHome)
            || !File.Exists(portableClientPath))
        {
            return null;
        }

        try
        {
            string realBin = Path.Combine(realHome, ".local", "bin");
            if (!Directory.Exists(realBin)) return null;

            string realClient = Path.Combine(realBin, "vst-ctl");
            string realSidecar = Path.Combine(realBin, "vst-ctl.appimage");
            var clientInfo = new FileInfo(realClient);
            bool clientExists = clientInfo.Exists || clientInfo.LinkTarget is not null;

            // Prune stale backup sidecars left by old manual upgrades (e.g. vst-ctl.appimage.bak-0.2.11).
            foreach (string bak in Directory.EnumerateFiles(realBin, "vst-ctl.appimage.bak-*"))
            {
                try { File.Delete(bak); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            if (!clientExists) return null;

            // Already a symlink to our portable client: drop any leftover redundant sidecar.
            if (clientInfo.LinkTarget is { Length: > 0 } linkTarget)
            {
                string resolvedTarget = Path.IsPathRooted(linkTarget)
                    ? Path.GetFullPath(linkTarget)
                    : Path.GetFullPath(Path.Combine(realBin, linkTarget));
                if (string.Equals(resolvedTarget, Path.GetFullPath(portableClientPath), StringComparison.Ordinal))
                {
                    if (File.Exists(realSidecar) && SidecarMatches(realSidecar, appImageFile))
                    {
                        try { File.Delete(realSidecar); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    return null;
                }
                return null; // symlink to somewhere else; leave untouched
            }

            // Regular file: only replace when a companion sidecar proves it belongs to this AppImage.
            if (!File.Exists(realSidecar) || !SidecarMatches(realSidecar, appImageFile))
                return null;

            string tempLink = Path.Combine(realBin, $".vst-ctl-link.{Environment.ProcessId}.{Guid.NewGuid():N}");
            try
            {
                File.CreateSymbolicLink(tempLink, portableClientPath);
                File.Move(tempLink, realClient, overwrite: true);
                tempLink = "";
                try { File.Delete(realSidecar); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return $"linked {realClient} -> {portableClientPath} so terminal vst-ctl stays in sync";
            }
            finally
            {
                if (tempLink.Length > 0)
                    try { File.Delete(tempLink); } catch { }
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool SidecarMatches(string sidecarPath, string appImageFile)
    {
        try
        {
            string recorded = File.ReadAllText(sidecarPath).Trim();
            return recorded.Length > 0
                && string.Equals(Path.GetFullPath(recorded), Path.GetFullPath(appImageFile), StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static string? ReadSidecar()
    {
        try { return File.Exists(SidecarPath) ? File.ReadAllText(SidecarPath).Trim() : null; }
        catch { return null; }
    }

    /// <summary>
    /// What the installed copy says it is, or null when there is not one or it
    /// cannot answer. Asked of the binary rather than inferred from its size or
    /// its timestamp, because the question is exactly "would this client agree
    /// with this daemon".
    /// </summary>
    private static string? TryVersionOf(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                ArgumentList = { "--version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (p is null) return null;

            // Read ASYNCHRONOUSLY, then wait. ReadToEnd() returns when the
            // child closes the pipe, so calling it first hands a wedged binary
            // the power to block a daemon start forever and makes the timeout
            // below decorative — it would not be reached. Draining stderr as
            // well, because a child that fills that pipe blocks in write() and
            // never exits, which is the same hang wearing a different hat.
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(2000)) { try { p.Kill(true); } catch { } return null; }

            string output = stdout.Wait(500) ? stdout.Result.Trim() : "";
            stderr.Wait(500);
            return p.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch { return null; }
    }
}
