using System.Diagnostics;
using System.Net.Sockets;

namespace VibeSuperTonic.Core.Ipc;

/// <summary>
/// Lightweight, NativeAOT-clean Unix domain socket client and daemon auto-starter
/// shared by <c>vst-ctl</c> and <c>vst-speechd</c>.
/// </summary>
public static class UdsDaemonClient
{
    public const int DefaultAutoStartCeilingMs = 30_000;
    public const int DefaultAfterExitGraceMs = 1_500;
    private const int TransientConnectRetries = 5;

    /// <summary>
    /// Connect to the daemon socket, retrying transient busy errors (such as EAGAIN
    /// under an accept backlog). Returns <c>null</c> only when no daemon is listening.
    /// </summary>
    public static Socket? Connect(string path)
    {
        if (!Protocol.IsAbstract(path) && !File.Exists(path)) return null;

        for (int attempt = 0; ; attempt++)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Connect(Protocol.EndPoint(path));
                return socket;
            }
            catch (SocketException ex)
            {
                socket.Dispose();

                if (ex.SocketErrorCode == SocketError.ConnectionRefused) return null;
                if (attempt >= TransientConnectRetries) return null;
                Thread.Sleep(10 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// Connect to the daemon at <paramref name="socketPath"/> (or <see cref="Protocol.SocketPath()"/>),
    /// optionally starting the daemon if nothing is listening.
    /// </summary>
    public static Socket? ConnectOrStart(
        string? socketPath,
        bool autoStart,
        out string? error,
        out string? appImageHint,
        string? daemonBinaryPath = null,
        string? baseDirectory = null,
        int timeoutMs = DefaultAutoStartCeilingMs,
        CancellationToken cancellationToken = default,
        Func<bool>? shouldAbort = null)
    {
        string path = string.IsNullOrWhiteSpace(socketPath) ? Protocol.SocketPath() : socketPath;
        if (Connect(path) is { } existing)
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

        if (!TryStartDaemon(out string startError, out string? startedFrom, out var started,
                daemonBinaryPath, baseDirectory))
        {
            error = $"no daemon listening on {path} and could not start one: {startError}";
            appImageHint = null;
            return null;
        }

        using var startedProcess = started;
        var socket = WaitForDaemon(
            path,
            startedProcess,
            out string waitOutcome,
            ceilingMs: timeoutMs,
            cancellationToken: cancellationToken,
            shouldAbort: shouldAbort);

        if (socket is null)
        {
            error = $"started a daemon but it never accepted a connection: {waitOutcome}";
            appImageHint = startedFrom is { } image ? AppImageStartHint(image) : null;
            return null;
        }

        error = null;
        appImageHint = null;
        return socket;
    }

    /// <summary>
    /// One absolute path written by <c>&lt;AppImage&gt; bind</c> beside the client binary.
    /// </summary>
    public static string SidecarPath(string? baseDirectory = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        return Path.Combine(baseDir, "vst-ctl.appimage");
    }

    public static string? ReadAppImageSidecar(string? baseDirectory = null)
    {
        try
        {
            string path = SidecarPath(baseDirectory);
            if (!File.Exists(path)) return null;
            string value = File.ReadAllText(path).Trim();
            return value.Length > 0 ? value : null;
        }
        catch
        {
            return null;
        }
    }

    public static string AppImageStartHint(string image)
    {
        if (File.Exists("/dev/fuse"))
            return $"The daemon is started from {image}. Run `{image} daemon` in a terminal to see why it stopped.";

        return $"/dev/fuse is not present, so {image} cannot be mounted and nothing inside it can run.\n" +
               "Install FUSE — libfuse2 on Debian and Ubuntu — or start the daemon once with:\n" +
               $"    {image} --appimage-extract-and-run daemon &\n" +
               "which unpacks to /tmp instead. That is four times slower to start and leaves\n" +
               "about 125 MB there, so it is a way through rather than a way to live.";
    }

    public static bool TryStartDaemon(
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
            appImage = envDaemon.Length == 0 ? ReadAppImageSidecar(baseDir) : null;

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
                ? $"{exe} is recorded in {SidecarPath(baseDir)} but is not there any more — " +
                  "the AppImage was moved or deleted. Run `<AppImage> bind` again from where it is now."
                : $"{exe} not found (set VST_DAEMON to override)";
            return false;
        }

        var (fileName, launchArguments) = named
            ? (exe, (IReadOnlyList<string>)arguments)
            : DaemonLaunch.Plan(exe, arguments, FlatpakPeer.Current);

        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (string argument in launchArguments)
                psi.ArgumentList.Add(argument);

            var proc = Process.Start(psi);
            if (proc is null)
            {
                error = "Process.Start returned null";
                return false;
            }

            started = proc;
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, _) => { };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public static Socket? WaitForDaemon(
        string path,
        Process? started,
        out string outcome,
        int ceilingMs = DefaultAutoStartCeilingMs,
        int afterExitGraceMs = DefaultAfterExitGraceMs,
        CancellationToken cancellationToken = default,
        Func<bool>? shouldAbort = null)
    {
        long begin = Environment.TickCount64;
        long ceiling = begin + ceilingMs;
        long? exitedAt = null;

        while (true)
        {
            if (cancellationToken.IsCancellationRequested || shouldAbort?.Invoke() == true)
            {
                outcome = "cancelled";
                return null;
            }

            if (Connect(path) is { } socket)
            {
                outcome = "";
                return socket;
            }

            long now = Environment.TickCount64;

            if (started is not null && started.HasExited)
            {
                exitedAt ??= now;
                if (now - exitedAt.Value >= afterExitGraceMs)
                {
                    outcome = $"it exited with code {started.ExitCode} after " +
                              $"{(exitedAt.Value - begin) / 1000.0:0.0} s without listening on {path}";
                    return null;
                }
            }

            if (now >= ceiling)
            {
                outcome = $"still not listening on {path} after {ceilingMs / 1000} s";
                return null;
            }

            if (cancellationToken.CanBeCanceled)
            {
                if (cancellationToken.WaitHandle.WaitOne(50))
                {
                    outcome = "cancelled";
                    return null;
                }
            }
            else
            {
                Thread.Sleep(50);
            }
        }
    }
}
