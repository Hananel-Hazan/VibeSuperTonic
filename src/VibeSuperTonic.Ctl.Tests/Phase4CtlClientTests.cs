using System.IO.Compression;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Ctl;
using Xunit;

[assembly: SupportedOSPlatform("linux")]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace VibeSuperTonic.Ctl.Tests;

public sealed class Phase4CtlClientTests : IDisposable
{
    private readonly string _tempDir;

    public Phase4CtlClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vst-ctl-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    [Fact]
    public void TryStartDetachedDaemon_RedirectsStdioToDevNull_WithZeroPipesToParent()
    {
        string reportPath = Path.Combine(_tempDir, "fds.txt");
        string scriptPath = Path.Combine(_tempDir, "fake-daemon.sh");
        File.WriteAllText(scriptPath, $$"""
            #!/bin/sh
            pid=$$
            fd0=$(readlink /proc/$pid/fd/0)
            fd1=$(readlink /proc/$pid/fd/1)
            fd2=$(readlink /proc/$pid/fd/2)
            {
              echo "fd0=$fd0"
              echo "fd1=$fd1"
              echo "fd2=$fd2"
              echo "args=$*"
            } > "{{reportPath}}"
            """);
        File.SetUnixFileMode(scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        bool started = DaemonClient.TryStartDetachedDaemon(
            out string error,
            out string? startedFrom,
            out var proc,
            daemonBinaryPath: scriptPath);

        Assert.True(started, error);
        Assert.Null(startedFrom);
        Assert.NotNull(proc);
        using (proc!)
        {
            Assert.True(proc.WaitForExit(5000));
            Assert.Equal(0, proc.ExitCode);
        }

        string[] lines = File.ReadAllLines(reportPath);
        Assert.Contains("fd0=/dev/null", lines);
        Assert.Contains("fd1=/dev/null", lines);
        Assert.Contains("fd2=/dev/null", lines);
        Assert.DoesNotContain(lines, l => l.Contains("pipe:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConnectOrStart_WarmSocket_ConnectsDirectlyWithoutSpawningDaemon()
    {
        string sockPath = Path.Combine(_tempDir, "warm.sock");
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        server.Bind(Protocol.EndPoint(sockPath));
        server.Listen(2);

        var acceptedTask = server.AcceptAsync();
        using var client = DaemonClient.ConnectOrStart(
            sockPath,
            autoStart: true,
            out string? error,
            out string? hint,
            daemonBinaryPath: Path.Combine(_tempDir, "does-not-exist"));

        Assert.NotNull(client);
        Assert.Null(error);
        Assert.Null(hint);
        using var accepted = await acceptedTask;
        Assert.NotNull(accepted);
    }

    [Fact]
    public void ConnectOrStart_ColdMissingSocket_AutoStartFalse_ReturnsClearError()
    {
        string sockPath = Path.Combine(_tempDir, "missing.sock");

        var client = DaemonClient.ConnectOrStart(
            sockPath,
            autoStart: false,
            out string? error,
            out string? hint);

        Assert.Null(client);
        Assert.Contains("no daemon listening", error);
        Assert.Null(hint);
    }

    [Fact]
    public void ConnectOrStart_ColdMissingBinary_ReturnsNotFoundError()
    {
        string sockPath = Path.Combine(_tempDir, "missing2.sock");
        string missingExe = Path.Combine(_tempDir, "nonexistent-daemon");

        var client = DaemonClient.ConnectOrStart(
            sockPath,
            autoStart: true,
            out string? error,
            out string? hint,
            daemonBinaryPath: missingExe);

        Assert.Null(client);
        Assert.Contains("could not start one", error);
        Assert.Contains("not found", error);
        Assert.Null(hint);
    }

    [Fact]
    public void TryStartDetachedDaemon_MissingAppImageSidecarTarget_MentionsMovedAppImage()
    {
        string baseDir = Path.Combine(_tempDir, "sidecar-base");
        Directory.CreateDirectory(baseDir);
        string missingAppImage = Path.Combine(_tempDir, "Moved.AppImage");
        File.WriteAllText(UdsDaemonClient.SidecarPath(baseDir), missingAppImage + "\n");

        string? prevEnv = Environment.GetEnvironmentVariable("VST_DAEMON");
        Environment.SetEnvironmentVariable("VST_DAEMON", null);
        try
        {
            bool ok = DaemonClient.TryStartDetachedDaemon(
                out string error,
                out _,
                out var proc,
                baseDirectory: baseDir);

            Assert.False(ok);
            Assert.Null(proc);
            Assert.Contains("moved or deleted", error);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VST_DAEMON", prevEnv);
        }
    }

    [Fact]
    public void DaemonClientSource_DoesNotCallBlockingUdsConnectOrStart()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(repoRoot);
        string daemonClientPath = Path.Combine(repoRoot!, "src", "VibeSuperTonic.Ctl", "DaemonClient.cs");
        string source = File.ReadAllText(daemonClientPath);

        Assert.Contains("UdsDaemonClient.Connect(", source);
        Assert.Contains("UdsDaemonClient.WaitForDaemon(", source);
        Assert.Contains("DaemonLaunch.Plan(", source);
        Assert.DoesNotContain("UdsDaemonClient.ConnectOrStart", source);
        Assert.DoesNotContain("UdsDaemonClient.TryStartDaemon", source);
        Assert.Contains("RedirectStandardOutput = false", source);
        Assert.Contains("RedirectStandardError = false", source);
        Assert.Contains("RedirectStandardInput = false", source);
    }

    [Fact]
    public void Formatters_FormatSize_FormatsKbAndMb()
    {
        Assert.Equal("1 KB", Formatters.FormatSize(10));
        Assert.Equal("512 KB", Formatters.FormatSize(512 * 1024));
        Assert.Equal("2 MB", Formatters.FormatSize(2 * 1024 * 1024));
    }

    [Fact]
    public void Formatters_PrintVoices_FormatsInstalledAvailableAndPacks()
    {
        var payload = new VoicesPayload(
            Installed:
            [
                new VoiceEntry(
                    Id: "supertonic:M1",
                    Engine: "supertonic",
                    Name: "M1",
                    Installed: true,
                    IsDefault: true,
                    SampleRate: 44100,
                    Bytes: 4 * 1024 * 1024,
                    Licence: "MIT",
                    Speakers: 5,
                    Calibrated: false,
                    EstimatedRamMb: 450),
            ],
            Available:
            [
                new VoiceEntry(
                    Id: "piper:en_US-lessac-medium",
                    Engine: "piper",
                    Name: "lessac",
                    Installed: false,
                    IsDefault: false,
                    Language: "English",
                    Quality: "medium",
                    SampleRate: 22050,
                    Bytes: 63 * 1024 * 1024,
                    Licence: "MIT",
                    LicenceClass: "nc"),
            ],
            StoreRoot: "/tmp/store",
            CatalogRevision: "rev-1",
            Notes: ["catalog ok"],
            BlueTtsHebrewInstalled: false,
            BlueTtsClonerInstalled: true);

        using var sw = new StringWriter();
        Formatters.PrintVoices(payload, sw);
        string text = sw.ToString();

        Assert.Contains("INSTALLED", text);
        Assert.Contains("* supertonic:M1", text);
        Assert.Contains("5 styles", text);
        Assert.Contains("not yet calibrated", text);
        Assert.Contains("AVAILABLE (1, pinned to rev-1)", text);
        Assert.Contains("NON-COMMERCIAL", text);
        Assert.Contains("store: /tmp/store", text);
        Assert.Contains("voice cloner installed", text);
        Assert.Contains("note:  catalog ok", text);
    }

    [Fact]
    public void Formatters_PrintUpdateCheckAndHygiene_FormatExpectedLines()
    {
        var upd = new UpdateCheckResult(
            Ok: true,
            CurrentVersion: "0.4.0",
            InstallKind: InstallKind.LinuxAppImage,
            ManagedExternally: false,
            CanSelfUpdate: true,
            UpdateAvailable: true,
            Skipped: false,
            FromCache: false,
            LatestVersion: "0.5.0",
            ReleaseUrl: "https://example.invalid/releases/0.5.0",
            Prerelease: true,
            Asset: new ReleaseAssetInfo("Vibe.AppImage", "https://example.invalid/v.AppImage", 10 * 1024 * 1024, "abcd"),
            StatusMessage: "update available");

        using var outSw = new StringWriter();
        using var errSw = new StringWriter();
        Formatters.PrintUpdateCheck(upd, outSw, errSw);
        string updOut = outSw.ToString();
        Assert.Contains("current    0.4.0 (LinuxAppImage)", updOut);
        Assert.Contains("latest     0.5.0 (pre-release)", updOut);
        Assert.Contains("sha256 verified", updOut);

        var hygiene = new HygieneReport(
            DryRun: true,
            Items: [new HygieneItem("cache", "/tmp/x", 2048, false, "stale")],
            TotalBytes: 2048,
            Summary: "1 item (2 KB)");

        using var hygSw = new StringWriter();
        Formatters.PrintHygiene(hygiene, hygSw);
        string hygOut = hygSw.ToString();
        Assert.Contains("1 item (2 KB)", hygOut);
        Assert.Contains("[would remove] /tmp/x (2 KB) — stale", hygOut);
    }

    [Fact]
    public void StreamRunners_RunBenchmark_StreamsProgressAndWritesJsonResult()
    {
        var profile = new BenchmarkProfile(
            Threads: 4,
            Provider: "cpu",
            MeasuredUtc: "2026-12-31T00:00:00Z",
            Machine: new BenchmarkMachine("m1", "TestCPU", 8, "ms", 6, "M1", "en", "ac", 1.2, "supertonic", "fp32"),
            Table:
            [
                new BenchmarkRow("2", 2, "cpu", 250, 0.25, 2.0, 0.5),
                new BenchmarkRow("4", 4, "cpu", 180, 0.18, 3.8, 0.7),
                new BenchmarkRow("8", 8, "cpu", 0, 0, 0, 0, Failed: true, Error: "timeout"),
            ],
            NotVaried: ["InterOpThreads"],
            SampleSeconds: 4.0);

        var lines = new[]
        {
            Protocol.Encode(new Response { Ok = true, Progress = new BenchmarkProgress(1, 3, profile.Table[0]) }),
            Protocol.Encode(new Response { Ok = true, Progress = new BenchmarkProgress(3, 3, profile.Table[2]) }),
            Protocol.Encode(new Response
            {
                Ok = true,
                Benchmark = new BenchmarkPayload(profile, Saved: true, Path: "/tmp/bench.json", AppliesNow: true, Notes: ["ok"]),
            }),
        };

        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n")));
        using var outSw = new StringWriter();
        using var errSw = new StringWriter();

        int rc = StreamRunners.RunBenchmark(reader, outSw, errSw);

        Assert.Equal(0, rc);
        string err = errSw.ToString();
        Assert.Contains("[1/3] 2", err);
        Assert.Contains("failed: timeout", err);
        Assert.Contains("<- picked", err);
        Assert.Contains("TotalStep 6", err);
        Assert.Contains("saved to /tmp/bench.json", err);
        Assert.NotNull(Protocol.TryDecode<BenchmarkProfile>(outSw.ToString().Trim()));
    }

    [Fact]
    public void StreamRunners_RunVoiceInstallAndUpdateApply_HandleSuccessAndDisconnect()
    {
        var installLines = new[]
        {
            Protocol.Encode(new Response { Ok = true, VoiceProgress = new VoiceProgress("piper:en", File: "model.onnx", BytesReceived: 512 * 1024, BytesTotal: 1024 * 1024) }),
            Protocol.Encode(new Response { Ok = true, VoiceProgress = new VoiceProgress("piper:en", Message: "verifying") }),
            Protocol.Encode(new Response { Ok = true, Voice = new VoiceActionPayload("piper:en", true, Message: "installed piper:en"), Notice = "calibrating" }),
        };

        using var installReader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', installLines) + "\n")));
        using var installErr = new StringWriter();
        int installRc = StreamRunners.RunVoiceInstall(installReader, installErr, isErrorRedirected: true);
        Assert.Equal(0, installRc);
        Assert.Contains("model.onnx", installErr.ToString());
        Assert.Contains("verifying", installErr.ToString());
        Assert.Contains("installed piper:en", installErr.ToString());
        Assert.Contains("calibrating", installErr.ToString());

        var updateFailLines = new[]
        {
            Protocol.Encode(new Response { Ok = true, UpdateProgress = new UpdateProgress("download", BytesReceived: 1024 * 1024, BytesTotal: 4 * 1024 * 1024) }),
            Protocol.Encode(new Response { Ok = false, Error = "checksum mismatch" }),
        };

        using var updateReader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', updateFailLines) + "\n")));
        using var updateErr = new StringWriter();
        int updateRc = StreamRunners.RunUpdateApply(updateReader, updateErr, isErrorRedirected: true);
        Assert.Equal(1, updateRc);
        Assert.Contains("checksum mismatch", updateErr.ToString());

        using var eofReader = new StreamReader(new MemoryStream());
        using var eofErr = new StringWriter();
        Assert.Equal(1, StreamRunners.RunVoiceInstall(eofReader, eofErr, isErrorRedirected: true));
        Assert.Contains("closed the connection", eofErr.ToString());
    }

    [Fact]
    public void StreamRunners_RunDiagnosticsBundle_WritesZipBundle()
    {
        string bundlePath = Path.Combine(_tempDir, "diag-bundle.zip");
        var responses = new[]
        {
            Protocol.Encode(new Response { Ok = true, Diagnostics = new SessionSnapshot { VoiceId = "supertonic:M1", Provider = "cpu" } }),
            Protocol.Encode(new Response { Ok = true, Status = new StatusPayload(SpeechState.Idle, false, true, "supertonic:M1", "en", "0.4.0") }),
            Protocol.Encode(new Response { Ok = true, Config = new ConfigPayload(_tempDir, _tempDir, _tempDir, true, false, false, 0, false, "supertonic:M1", "en", 6, 300, 20, 150, []) }),
        };

        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', responses) + "\n")));
        using var writerMem = new MemoryStream();
        using var writer = new StreamWriter(writerMem, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var outSw = new StringWriter();
        using var errSw = new StringWriter();

        int rc = StreamRunners.RunDiagnosticsBundle(reader, writer, bundlePath, outSw, errSw);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(bundlePath));
        using var zip = ZipFile.OpenRead(bundlePath);
        Assert.NotEmpty(zip.Entries);
        Assert.Contains(Path.GetFullPath(bundlePath), outSw.ToString());
    }
}
