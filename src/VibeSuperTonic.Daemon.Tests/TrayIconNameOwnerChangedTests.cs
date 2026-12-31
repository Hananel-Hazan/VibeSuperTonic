using System.Collections.Concurrent;
using System.Diagnostics;
using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Daemon.Tray;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class TrayIconNameOwnerChangedTests
{
    [Fact]
    public async Task DbusSessionHub_creates_single_shared_connection_across_consumers_and_disposes_only_on_hub_dispose()
    {
        using var bus = PrivateSessionBus.Start();
        string tmpData = Path.Combine(Path.GetTempPath(), $"vst-hub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpData);
        try
        {
            using var hub = new DbusSessionHub(_ => { }, bus.Address);
            Assert.Equal(0, hub.ConnectionCreateCount);

            var bg = new PortalBackground(_ => { }, busAddress: bus.Address, dataDir: tmpData, dbusHub: hub);
            var shortcuts = new PortalShortcuts(
                _ => Response.Success(), () => "off", bg, _ => { }, busAddress: bus.Address, dbusHub: hub);
            var copyKey = new PortalCopyKey(tmpData, _ => { }, dbusHub: hub);
            var mpris = new MprisController(
                _ => Response.Success(), () => { }, () => true, () => false, () => 1.0,
                _ => { }, busName: MprisController.DefaultBusName, busAddress: bus.Address, dbusHub: hub);
            var tray = new TrayIcon(
                _ => Response.Success(), () => false, _ => { }, dbusHub: hub);

            await tray.StartAsync();
            await mpris.StartAsync();
            Connection? sharedConn = await hub.GetConnectionAsync();
            Assert.NotNull(sharedConn);
            Assert.Equal(1, hub.ConnectionCreateCount);

            // Disposing individual consumers must NOT dispose the hub's shared connection.
            tray.Dispose();
            mpris.Dispose();
            shortcuts.Dispose();
            copyKey.Dispose();

            Connection? stillOpen = await hub.GetConnectionAsync();
            Assert.Same(sharedConn, stillOpen);
            Assert.Equal(1, hub.ConnectionCreateCount);

            string busId = await stillOpen!.CallMethodAsync(
                BuildGetId(stillOpen),
                (Message m, object? _) => m.GetBodyReader().ReadString()).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(string.IsNullOrWhiteSpace(busId));

            // Disposing the hub itself closes the shared connection.
            hub.Dispose();
            Assert.Null(await hub.GetConnectionAsync());
        }
        finally
        {
            try { Directory.Delete(tmpData, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("org.kde.StatusNotifierWatcher")]
    [InlineData("org.x.StatusNotifierWatcher")]
    public async Task HandleWatcherNameOwnerChangedAsync_reregisters_immediately_for_kde_and_x_watchers(
        string watcherName)
    {
        using var tray = new TrayIcon(_ => Response.Success(), () => false, _ => { });
        tray.Registered(watcherName, "org.kde.StatusNotifierItem-test-1", ":1.10");

        var registeredWatchers = new List<string>();
        Task<string?> FakeRegister(string preferred)
        {
            registeredWatchers.Add(preferred);
            return Task.FromResult<string?>(preferred);
        }

        // Watcher vanishes -> marks lost, does not call register.
        await tray.HandleWatcherNameOwnerChangedAsync(watcherName, "", FakeRegister);
        Assert.Empty(registeredWatchers);
        Assert.Contains("left the session bus", tray.Status);

        // Watcher returns with a new owner -> re-registers immediately.
        var sw = Stopwatch.StartNew();
        await tray.HandleWatcherNameOwnerChangedAsync(watcherName, ":1.42", FakeRegister);
        sw.Stop();

        Assert.Equal(new[] { watcherName }, registeredWatchers);
        Assert.Contains($"registered with {watcherName}", tray.Status);
        Assert.True(sw.ElapsedMilliseconds < 250, $"Unexpected delay: {sw.ElapsedMilliseconds} ms");

        // Owner changes directly (restart without prior empty signal) -> also re-registers immediately.
        await tray.HandleWatcherNameOwnerChangedAsync(watcherName, ":1.99", FakeRegister);
        Assert.Equal(new[] { watcherName, watcherName }, registeredWatchers);
    }

    [Fact]
    public async Task TrayIcon_on_private_dbus_reregisters_immediately_when_kde_then_x_watcher_appears()
    {
        using var bus = PrivateSessionBus.Start();
        using var hub = new DbusSessionHub(_ => { }, bus.Address);
        using var tray = new TrayIcon(_ => Response.Success(), () => false, _ => { }, dbusHub: hub);

        // Start with NO watcher on the bus yet.
        await tray.StartAsync();
        Assert.Contains("no tray icon", tray.Status);

        // 1. A KDE watcher joins -> NameOwnerChanged triggers immediate RegisterStatusNotifierItem (< 3 s, no 15 s poll).
        var kdeRegistrations = new ConcurrentQueue<string>();
        using (var kdeWatcherConn = new Connection(bus.Address))
        {
            await kdeWatcherConn.ConnectAsync();
            kdeWatcherConn.AddMethodHandler(new FakeWatcherHandler(item => kdeRegistrations.Enqueue(item)));
            await RequestNameAsync(kdeWatcherConn, "org.kde.StatusNotifierWatcher");

            await WaitUntilAsync(
                () => Task.FromResult(!kdeRegistrations.IsEmpty && tray.Status.Contains("org.kde.StatusNotifierWatcher")),
                timeoutMs: 3000);
            Assert.False(kdeRegistrations.IsEmpty);
        }

        // Wait until TrayIcon processes the KDE watcher disconnect.
        await WaitUntilAsync(
            () => Task.FromResult(tray.Status.Contains("left the session bus", StringComparison.OrdinalIgnoreCase)),
            timeoutMs: 3000);

        // 2. An XApp watcher (org.x.StatusNotifierWatcher) joins -> NameOwnerChanged triggers immediate re-registration.
        var xRegistrations = new ConcurrentQueue<string>();
        using (var xWatcherConn = new Connection(bus.Address))
        {
            await xWatcherConn.ConnectAsync();
            xWatcherConn.AddMethodHandler(new FakeWatcherHandler(item => xRegistrations.Enqueue(item)));
            await RequestNameAsync(xWatcherConn, "org.x.StatusNotifierWatcher");

            await WaitUntilAsync(
                () => Task.FromResult(!xRegistrations.IsEmpty && tray.Status.Contains("org.x.StatusNotifierWatcher")),
                timeoutMs: 3000);
            Assert.False(xRegistrations.IsEmpty);
        }
    }

    private sealed class FakeWatcherHandler(Action<string> onRegister) : IMethodHandler
    {
        public string Path => "/StatusNotifierWatcher";
        public bool RunMethodHandlerSynchronously(Message message) => true;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var req = context.Request;
            if (req.InterfaceAsString == "org.kde.StatusNotifierWatcher"
                && req.MemberAsString == "RegisterStatusNotifierItem")
            {
                string item = req.GetBodyReader().ReadString();
                onRegister(item);
                if (!context.NoReplyExpected)
                {
                    using var w = context.CreateReplyWriter("");
                    context.Reply(w.CreateMessage());
                }
                return ValueTask.CompletedTask;
            }

            if (!context.NoReplyExpected)
            {
                context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", "Unknown method");
            }
            return ValueTask.CompletedTask;
        }
    }

    private static MessageBuffer BuildGetId(Connection conn)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId", "");
        return w.CreateMessage();
    }

    private static Task RequestNameAsync(Connection conn, string busName)
    {
        MessageBuffer Build()
        {
            using var w = conn.GetMessageWriter();
            w.WriteMethodCallHeader(
                "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", "su");
            w.WriteString(busName);
            w.WriteUInt32(0);
            return w.CreateMessage();
        }
        return conn.CallMethodAsync(Build());
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (await predicate()) return;
            await Task.Delay(25);
        }
        Assert.True(await predicate(), $"Condition not met within {timeoutMs} ms.");
    }

    private sealed class PrivateSessionBus : IDisposable
    {
        private readonly Process _process;
        private readonly string _dir;

        public string Address { get; }

        private PrivateSessionBus(Process process, string dir, string address)
        {
            _process = process;
            _dir = dir;
            Address = address;
        }

        public static PrivateSessionBus Start()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"vst-tray-bus-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            string sock = Path.Combine(dir, "bus");
            string addr = $"unix:path={sock}";

            var psi = new ProcessStartInfo("dbus-daemon")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("--session");
            psi.ArgumentList.Add($"--address={addr}");
            psi.ArgumentList.Add("--nofork");
            psi.ArgumentList.Add("--print-address");

            var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dbus-daemon.");
            string? printed = proc.StandardOutput.ReadLine();
            if (string.IsNullOrWhiteSpace(printed))
                throw new InvalidOperationException("dbus-daemon did not print its address.");
            return new PrivateSessionBus(proc, dir, printed.Trim());
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            try { _process.WaitForExit(1000); } catch { }
            _process.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }
}
