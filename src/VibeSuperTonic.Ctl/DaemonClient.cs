using System.Diagnostics;
using System.Net.Sockets;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Ctl;

/// <summary>
/// Unix domain socket client and detached daemon auto-starter for <c>vst-ctl</c>.
///
/// <para>Warm runs call <see cref="UdsDaemonClient.Connect"/> directly with zero
/// shell or process overhead. Only when no daemon is listening does this class
/// spawn <c>/bin/sh</c> with <c>exec "$0" "$@" &lt;/dev/null &gt;/dev/null 2&gt;&amp;1</c>
/// and all three stdio redirection flags disabled, so the autostarted daemon
/// holds zero pipes to <c>vst-ctl</c> and cannot hit <c>EPIPE</c>/<c>SIGPIPE</c>
/// after <c>vst-ctl</c> exits.</para>
/// </summary>
internal static class DaemonClient
{
    public static Socket? Connect(string path) => UdsDaemonClient.Connect(path);

    public static Socket? ConnectOrStart(
        string? socketPath,
        bool autoStart,
        out string? error,
        out string? appImageHint,
        string? daemonBinaryPath = null,
        string? baseDirectory = null,
        int timeoutMs = UdsDaemonClient.DefaultAutoStartCeilingMs,
        CancellationToken cancellationToken = default,
        Func<bool>? shouldAbort = null)
    {
        string path = string.IsNullOrWhiteSpace(socketPath) ? Protocol.SocketPath() : socketPath;
        if (UdsDaemonClient.Connect(path) is { } existing)
        {
            error = null;
            appImageHint = null;
            return existing;
        }

        if (!autoStart)
        {
            error = $"no daemon listening on {path}";
            appImageHint = null;
            return null;
        }

        if (cancellationToken.IsCancellationRequested || shouldAbort?.Invoke() == true)
        {
            error = "cancelled";
            appImageHint = null;
            return null;
        }

        if (!TryStartDetachedDaemon(
                out string startError,
                out string? startedFrom,
                out var started,
                daemonBinaryPath,
                baseDirectory))
        {
            error = $"no daemon listening on {path} and could not start one: {startError}";
            appImageHint = null;
            return null;
        }

        using var startedProcess = started;
        var socket = UdsDaemonClient.WaitForDaemon(
            path,
            startedProcess,
            out string waitOutcome,
            ceilingMs: timeoutMs,
            cancellationToken: cancellationToken,
            shouldAbort: shouldAbort);

        if (socket is null)
        {
            error = $"started a daemon but it never accepted a connection: {waitOutcome}";
            appImageHint = startedFrom is { } image ? UdsDaemonClient.AppImageStartHint(image) : null;
            return null;
        }

        error = null;
        appImageHint = null;
        return socket;
    }

    internal static bool TryStartDetachedDaemon(
        out string error,
        out string? startedFrom,
        out Process? started,
        string? daemonBinaryPath = null,
        string? baseDirectory = null)
    {
        startedFrom = null;
        started = null;

        string baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        string exe;
        string? appImage = null;
        bool named;
        var arguments = new List<string>();

        if (!string.IsNullOrWhiteSpace(daemonBinaryPath))
        {
            exe = daemonBinaryPath;
            named = true;
        }
        else
        {
            string envDaemon = Environment.GetEnvironmentVariable("VST_DAEMON") ?? "";
            appImage = envDaemon.Length == 0 ? UdsDaemonClient.ReadAppImageSidecar(baseDir) : null;

            if (envDaemon.Length > 0)
            {
                exe = envDaemon;
                named = true;
            }
            else if (appImage is not null)
            {
                exe = appImage;
                startedFrom = appImage;
                arguments.Add("daemon");
                named = true;
            }
            else
            {
                exe = Path.Combine(baseDir, "vibesupertonicd");
                named = false;
            }
        }

        if (!File.Exists(exe))
        {
            error = appImage is not null
                ? $"{exe} is recorded in {UdsDaemonClient.SidecarPath(baseDir)} but is not there any more — " +
                  "the AppImage was moved or deleted. Run `<AppImage> bind` again from where it is now."
                : $"{exe} not found (set VST_DAEMON to override)";
            return false;
        }

        var (fileName, launchArguments) = named
            ? (exe, (IReadOnlyList<string>)arguments)
            : DaemonLaunch.Plan(exe, arguments, FlatpakPeer.Current);

        try
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("exec \"$0\" \"$@\" </dev/null >/dev/null 2>&1");
            psi.ArgumentList.Add(fileName);
            foreach (string argument in launchArguments)
                psi.ArgumentList.Add(argument);

            var proc = Process.Start(psi);
            if (proc is null)
            {
                error = "Process.Start returned null";
                return false;
            }

            started = proc;
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }
}
