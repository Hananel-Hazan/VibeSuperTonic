using System.Collections.Concurrent;
using System.Diagnostics;
using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Daemon.Tray;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class MprisControllerTests
{
    [Fact]
    public void BusName_matches_sandbox_contract()
    {
        Assert.Equal(MprisController.DefaultBusName, MprisController.BusNameFor(null));
        Assert.Equal(
            MprisController.DefaultBusName,
            MprisController.BusNameFor(new LinuxDataPaths.SandboxPick(
                LinuxDataPaths.SandboxKind.Snap, "vibesupertonic", "/tmp", "snap", "/snap/vibesupertonic/current", "/home/u")));
        Assert.Equal(
            MprisController.FlatpakBusName,
            MprisController.BusNameFor(new LinuxDataPaths.SandboxPick(
                LinuxDataPaths.SandboxKind.Flatpak, "io.github.hananel_hazan.VibeSuperTonic", "/tmp", "flatpak", "/app", "")));
    }

    [Fact]
    public void BuildTitle_is_privacy_first_by_default_and_sanitizes_opt_in_snippet()
    {
        Assert.Equal("Reading aloud", MprisController.BuildTitle("Secret banking password", showSnippet: false));
        Assert.Equal("Reading aloud", MprisController.BuildTitle("   \n\t  ", showSnippet: true));
        Assert.Equal("Hello world from text", MprisController.BuildTitle("  Hello\n\tworld   from text  ", showSnippet: true));

        string longText = new string('a', 80);
        string title = MprisController.BuildTitle(longText, showSnippet: true);
        Assert.Equal(60, title.Length);
        Assert.EndsWith("…", title);
    }

    [Fact]
    public void RateToSteps_maps_and_clamps_to_protocol_bounds()
    {
        Assert.Equal(0, MprisController.RateToSteps(1.0));
        Assert.Equal(0, MprisController.RateToSteps(double.NaN));
        Assert.Equal(0, MprisController.RateToSteps(0));
        Assert.Equal(2, MprisController.RateToSteps(1.21));
        Assert.Equal(-2, MprisController.RateToSteps(1.0 / 1.21));
        Assert.Equal(Protocol.MaxRateSteps, MprisController.RateToSteps(5.0));
        Assert.Equal(-Protocol.MaxRateSteps, MprisController.RateToSteps(0.1));
    }

    [Fact]
    public void TrayIcon_reflects_Paused_and_Resumed_events()
    {
        using var tray = new TrayIcon(_ => Response.Success(), () => false, _ => { });
        var pauseRow = tray.Rows().Single(r => r.Id == 6);

        tray.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Preparing, Text = "One. Two." });
        tray.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Speaking });
        Assert.Equal("Pause reading", pauseRow.Label());
        Assert.Contains("speaking 2 sentences", tray.ToolTip());

        tray.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.Paused });
        Assert.Equal("Resume reading", pauseRow.Label());
        Assert.Contains("paused (2 sentences)", tray.ToolTip());

        tray.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.Resumed });
        Assert.Equal("Pause reading", pauseRow.Label());
        Assert.Contains("speaking 2 sentences", tray.ToolTip());
    }

    [Fact]
    public async Task Private_dbus_daemon_lifecycle_controls_and_debounce()
    {
        using var bus = PrivateSessionBus.Start();
        var received = new ConcurrentQueue<Request>();
        int raiseCount = 0;
        bool enabled = true;
        bool showSnippet = false;
        double currentRate = 1.0;

        using var mpris = new MprisController(
            req =>
            {
                received.Enqueue(req);
                if (req.Verb == RequestVerb.Rate && req.RateSteps is int s)
                    currentRate = Protocol.RateScale(s);
                return Response.Success();
            },
            () => Interlocked.Increment(ref raiseCount),
            () => enabled,
            () => showSnippet,
            () => currentRate,
            _ => { },
            busName: MprisController.DefaultBusName,
            busAddress: bus.Address,
            idleReleaseDelay: TimeSpan.FromMilliseconds(250));

        await mpris.StartAsync();

        using var client = new Connection(bus.Address);
        await client.ConnectAsync();

        // 1. Idle at startup: bus name must NOT be owned.
        Assert.Null(await GetNameOwnerAsync(client, mpris.BusName));
        Assert.False(mpris.IsOwned);

        // 2. Preparing: bus name is claimed; default metadata hides text.
        mpris.OnSessionEvent(new SessionEvent
        {
            Kind = SessionEventKind.StateChanged,
            State = SpeechState.Preparing,
            Text = "Private draft email content",
        });
        await WaitUntilAsync(async () => await GetNameOwnerAsync(client, mpris.BusName) is not null && mpris.IsOwned);
        Assert.True(mpris.IsOwned);

        Assert.Equal("Playing", await GetStringPropertyAsync(client, mpris.BusName, MprisController.PlayerInterface, "PlaybackStatus"));
        Assert.Equal("VibeSuperTonic", await GetStringPropertyAsync(client, mpris.BusName, MprisController.MediaPlayer2Interface, "Identity"));
        Assert.Equal("Reading aloud", await GetMetadataTitleAsync(client, mpris.BusName));

        // 3. Opt-in text snippet updates Metadata title.
        showSnippet = true;
        mpris.OnConfigChanged();
        Assert.Equal("Private draft email content", await GetMetadataTitleAsync(client, mpris.BusName));

        // 4. Paused retains bus name and reports Paused.
        mpris.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.Paused });
        Assert.Equal("Paused", await GetStringPropertyAsync(client, mpris.BusName, MprisController.PlayerInterface, "PlaybackStatus"));
        Assert.NotNull(await GetNameOwnerAsync(client, mpris.BusName));

        mpris.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.Resumed });
        Assert.Equal("Playing", await GetStringPropertyAsync(client, mpris.BusName, MprisController.PlayerInterface, "PlaybackStatus"));

        // 5. Short (<250 ms) Idle -> Preparing (Seek / StepRate) must NOT release the bus name.
        string? ownerBeforeSeek = await GetNameOwnerAsync(client, mpris.BusName);
        mpris.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Idle });
        await Task.Delay(60);
        mpris.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Preparing, Text = "Next sentence" });
        await Task.Delay(260);
        Assert.Equal(ownerBeforeSeek, await GetNameOwnerAsync(client, mpris.BusName));
        Assert.True(mpris.IsOwned);

        // 6. Media control methods drive DaemonServer verbs.
        await CallVoidAsync(client, mpris.BusName, MprisController.PlayerInterface, "PlayPause");
        await CallVoidAsync(client, mpris.BusName, MprisController.PlayerInterface, "Next");
        await CallVoidAsync(client, mpris.BusName, MprisController.PlayerInterface, "Previous");
        await CallVoidAsync(client, mpris.BusName, MprisController.PlayerInterface, "Stop");
        await CallVoidAsync(client, mpris.BusName, MprisController.MediaPlayer2Interface, "Raise");
        await SetDoublePropertyAsync(client, mpris.BusName, MprisController.PlayerInterface, "Rate", 1.21);

        await WaitUntilAsync(() => Task.FromResult(received.Count >= 5 && Volatile.Read(ref raiseCount) == 1));
        var list = received.ToArray();
        Assert.Contains(list, r => r.Verb == RequestVerb.PauseToggle);
        Assert.Contains(list, r => r.Verb == RequestVerb.Seek && r.Sentences == 1);
        Assert.Contains(list, r => r.Verb == RequestVerb.Seek && r.Sentences == -1);
        Assert.Contains(list, r => r.Verb == RequestVerb.Stop);
        Assert.Contains(list, r => r.Verb == RequestVerb.Rate && r.RateSteps == 2 && r.RateAbsolute == true);
        Assert.Equal(1, Volatile.Read(ref raiseCount));

        // 7. Sustained Idle past debounce releases the bus name completely.
        mpris.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Idle });
        await WaitUntilAsync(async () => await GetNameOwnerAsync(client, mpris.BusName) is null);
        Assert.False(mpris.IsOwned);

        // 8. Re-acquire, then disabling MprisEnabled releases immediately.
        mpris.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Preparing, Text = "Again" });
        await WaitUntilAsync(async () => await GetNameOwnerAsync(client, mpris.BusName) is not null);
        enabled = false;
        mpris.OnConfigChanged();
        await WaitUntilAsync(async () => await GetNameOwnerAsync(client, mpris.BusName) is null);
        Assert.False(mpris.IsOwned);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (await predicate()) return;
            await Task.Delay(25);
        }
        Assert.True(await predicate(), $"Condition not met within {timeoutMs} ms.");
    }

    private static async Task<string?> GetNameOwnerAsync(Connection client, string name)
    {
        MessageBuffer Build()
        {
            using var w = client.GetMessageWriter();
            w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "s");
            w.WriteString(name);
            return w.CreateMessage();
        }
        try { return await client.CallMethodAsync(Build(), (Message m, object? _) => m.GetBodyReader().ReadString()); }
        catch (DBusException) { return null; }
    }

    private static Task<string> GetStringPropertyAsync(Connection client, string dest, string iface, string prop)
    {
        MessageBuffer Build()
        {
            using var w = client.GetMessageWriter();
            w.WriteMethodCallHeader(dest, MprisController.ObjectPath, MprisController.PropertiesInterface, "Get", "ss");
            w.WriteString(iface);
            w.WriteString(prop);
            return w.CreateMessage();
        }
        return client.CallMethodAsync(Build(), (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetString());
    }

    private static Task<string> GetMetadataTitleAsync(Connection client, string dest)
    {
        MessageBuffer Build()
        {
            using var w = client.GetMessageWriter();
            w.WriteMethodCallHeader(dest, MprisController.ObjectPath, MprisController.PropertiesInterface, "Get", "ss");
            w.WriteString(MprisController.PlayerInterface);
            w.WriteString("Metadata");
            return w.CreateMessage();
        }
        return client.CallMethodAsync(Build(), (Message m, object? _) =>
        {
            var r = m.GetBodyReader();
            r.ReadSignature();
            var dict = r.ReadDictionaryOfStringToVariantValue();
            return dict.TryGetValue("xesam:title", out var v) ? v.GetString() : "";
        });
    }

    [Fact]
    public async Task NoReplyExpected_calls_do_not_corrupt_dbus_buffer_pool_or_drop_connection()
    {
        // Regression for Tmds.DBus.Protocol 0.21.3 MethodContext.Reply bug: calling
        // context.Reply on a NO_REPLY_EXPECTED request returned the MessageBuffer to
        // MessageBufferPool.Shared and still sent it to the socket, triggering a double
        // ReturnToPool() / Sequence.Reset() underneath concurrent TrayMenu.GetLayout and
        // MprisController.GetAll writers ("Cannot advance before acquiring memory.") and
        // dropping the tray session-bus connection.
        using var bus = PrivateSessionBus.Start();
        var errors = new ConcurrentQueue<string>();
        int activates = 0;
        int menuClicks = 0;
        int mprisStops = 0;

        using var trayConn = new Connection(bus.Address);
        await trayConn.ConnectAsync();

        var item = new StatusNotifierItem(
            () => new TrayView(TrayState.Idle, false, "Idle"),
            () => Interlocked.Increment(ref activates),
            () => { },
            msg => errors.Enqueue(msg));
        var menu = new TrayMenu(
            [
                new MenuRow(1, () => "Read selection", () => Interlocked.Increment(ref menuClicks)),
                new MenuRow(2, () => "Stop", () => { }),
                new MenuRow(3, () => "", () => { }, IsSeparator: true),
                new MenuRow(4, () => "Open window", () => { }),
            ],
            msg => errors.Enqueue(msg));
        trayConn.AddMethodHandler(item);
        trayConn.AddMethodHandler(menu);

        using var mpris = new MprisController(
            req =>
            {
                if (req.Verb == RequestVerb.Stop) Interlocked.Increment(ref mprisStops);
                return Response.Success();
            },
            () => { },
            () => true,
            () => false,
            () => 1.0,
            msg => errors.Enqueue(msg),
            busName: MprisController.DefaultBusName,
            busAddress: bus.Address,
            idleReleaseDelay: TimeSpan.FromSeconds(5));
        using var client = new Connection(bus.Address);
        await client.ConnectAsync();

        await mpris.StartAsync();
        mpris.OnSessionEvent(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Speaking, Text = "Testing D-Bus replies" });
        await WaitUntilAsync(async () => await GetNameOwnerAsync(client, mpris.BusName) is not null && mpris.IsOwned);

        string trayDest = trayConn.UniqueName!;

        // Send a burst of NO_REPLY_EXPECTED calls across all three handlers interleaved
        // with normal large dictionary/struct replies (GetLayout, GetAll).
        for (int i = 0; i < 40; i++)
        {
            SendNoReplyActivate(client, trayDest);
            SendNoReplyMenuEvent(client, trayDest, 1, "clicked");
            SendNoReplyMprisStop(client);

            // Also verify normal large replies remain intact and never hit Sequence corruption.
            uint rev = await client.CallMethodAsync(
                BuildGetLayout(client, trayDest),
                (Message m, object? _) => m.GetBodyReader().ReadUInt32()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(rev >= 1);

            var props = await GetAllMprisAsync(client, MprisController.DefaultBusName, MprisController.PlayerInterface)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Playing", props["PlaybackStatus"].GetString());

            var itemProps = await client.CallMethodAsync(
                BuildGetAllItem(client, trayDest),
                (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue())
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("vibesupertonic", itemProps["Id"].GetString());
        }

        await WaitUntilAsync(() => Task.FromResult(
            Volatile.Read(ref activates) == 40
            && Volatile.Read(ref menuClicks) == 40
            && Volatile.Read(ref mprisStops) == 40));

        Assert.Equal(40, Volatile.Read(ref activates));
        Assert.Equal(40, Volatile.Read(ref menuClicks));
        Assert.Equal(40, Volatile.Read(ref mprisStops));
        Assert.DoesNotContain(errors, m =>
            m.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || m.Contains("lost", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Exception", StringComparison.OrdinalIgnoreCase));
    }

    private static void SendNoReplyActivate(Connection conn, string dest)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(
            destination: dest,
            path: StatusNotifierItem.ItemPath,
            @interface: "org.kde.StatusNotifierItem",
            member: "Activate",
            signature: "ii",
            flags: MessageFlags.NoReplyExpected);
        w.WriteInt32(0);
        w.WriteInt32(0);
        conn.TrySendMessage(w.CreateMessage());
    }

    private static void SendNoReplyMenuEvent(Connection conn, string dest, int id, string eventId)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(
            destination: dest,
            path: TrayMenu.MenuPath,
            @interface: "com.canonical.dbusmenu",
            member: "Event",
            signature: "isvu",
            flags: MessageFlags.NoReplyExpected);
        w.WriteInt32(id);
        w.WriteString(eventId);
        w.WriteVariant(VariantValue.String(""));
        w.WriteUInt32(0);
        conn.TrySendMessage(w.CreateMessage());
    }

    private static void SendNoReplyMprisStop(Connection conn)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(
            destination: MprisController.DefaultBusName,
            path: MprisController.ObjectPath,
            @interface: MprisController.PlayerInterface,
            member: "Stop",
            signature: "",
            flags: MessageFlags.NoReplyExpected);
        conn.TrySendMessage(w.CreateMessage());
    }

    private static Task<Dictionary<string, VariantValue>> GetAllMprisAsync(Connection client, string dest, string iface)
    {
        MessageBuffer Build()
        {
            using var w = client.GetMessageWriter();
            w.WriteMethodCallHeader(dest, MprisController.ObjectPath, MprisController.PropertiesInterface, "GetAll", "s");
            w.WriteString(iface);
            return w.CreateMessage();
        }
        return client.CallMethodAsync(Build(), (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue());
    }

    private static MessageBuffer BuildGetLayout(Connection client, string dest)
    {
        using var w = client.GetMessageWriter();
        w.WriteMethodCallHeader(dest, TrayMenu.MenuPath, "com.canonical.dbusmenu", "GetLayout", "iias");
        w.WriteInt32(0);
        w.WriteInt32(-1);
        w.WriteArray(Array.Empty<string>());
        return w.CreateMessage();
    }

    private static MessageBuffer BuildGetAllItem(Connection client, string dest)
    {
        using var w = client.GetMessageWriter();
        w.WriteMethodCallHeader(dest, StatusNotifierItem.ItemPath, MprisController.PropertiesInterface, "GetAll", "s");
        w.WriteString("org.kde.StatusNotifierItem");
        return w.CreateMessage();
    }

    private static Task CallVoidAsync(Connection client, string dest, string iface, string member)
    {
        MessageBuffer Build()
        {
            using var w = client.GetMessageWriter();
            w.WriteMethodCallHeader(dest, MprisController.ObjectPath, iface, member, "");
            return w.CreateMessage();
        }
        return client.CallMethodAsync(Build());
    }

    private static Task SetDoublePropertyAsync(Connection client, string dest, string iface, string prop, double value)
    {
        MessageBuffer Build()
        {
            using var w = client.GetMessageWriter();
            w.WriteMethodCallHeader(dest, MprisController.ObjectPath, MprisController.PropertiesInterface, "Set", "ssv");
            w.WriteString(iface);
            w.WriteString(prop);
            w.WriteVariant(VariantValue.Double(value));
            return w.CreateMessage();
        }
        return client.CallMethodAsync(Build());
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
            string dir = Path.Combine(Path.GetTempPath(), $"vst-mpris-bus-{Guid.NewGuid():N}");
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
