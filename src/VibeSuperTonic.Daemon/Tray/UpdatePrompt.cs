using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Daemon.Tray;

/// <summary>
/// The desktop notification that asks whether to apply a snap update now or
/// later. See <see cref="SnapUpdateWatch"/> for why it exists.
///
/// <para><b>"Later" is the default, and it is also what ignoring it does.</b>
/// Nothing happens until the user picks "Update now", here or in the tray menu,
/// which keeps the item for as long as the update waits. snapd applies it by
/// itself after 14 days, and the text says so, because that restart is the
/// one surprise we cannot prevent.</para>
///
/// <para>org.freedesktop.Notifications, which the snap's <c>desktop</c> plug
/// allows. A server without actions (some minimal ones) still shows the text,
/// and the tray menu is the way to act.</para>
/// </summary>
internal sealed class UpdatePrompt : IDisposable
{
    private const string Service = "org.freedesktop.Notifications";
    private const string ObjectPath = "/org/freedesktop/Notifications";
    internal const string ActionUpdate = "update-now";
    internal const string ActionLater = "later";

    private readonly Connection _connection;
    private readonly Action _updateNow;
    private readonly Action? _githubUpdateNow;
    private readonly Action? _openWindow;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private IDisposable? _subscription;
    private uint _id;
    private bool _activeIsGitHub;
    private bool _activeGitHubSelfUpdate;
    private bool _disposed;

    public UpdatePrompt(
        Connection connection,
        Action updateNow,
        Action<string> log,
        Action? githubUpdateNow = null,
        Action? openWindow = null)
    {
        _connection = connection;
        _updateNow = updateNow;
        _githubUpdateNow = githubUpdateNow;
        _openWindow = openWindow;
        _log = log;
    }

    /// <summary>The words, pure, so a test can read them.</summary>
    internal static (string Summary, string Body) Text(int revision) =>
        ("VibeSuperTonic has an update",
         $"Revision {revision} is ready. Updating closes VibeSuperTonic for a moment; " +
         "the next hotkey press takes a few seconds longer while the voice loads, and a " +
         "screen reader uses its default voice until you next log in, or until you run " +
         $"{SnapUpdateMarker.RestoreCommand}. " +
         "Choose Later to keep working: the tray menu keeps the option, and the system " +
         "applies the update by itself within 14 days.");

    internal static (string Summary, string Body) GitHubText(string version, bool canSelfUpdate) =>
        canSelfUpdate
            ? ($"VibeSuperTonic {version} is available",
               $"Version {version} is ready on GitHub. Choose Update now to download, verify, " +
               "install, and restart VibeSuperTonic automatically, or Later to keep working.")
            : ($"VibeSuperTonic {version} is available",
               $"Version {version} is out on GitHub. Open the window to view release notes and download it.");

    public Task ShowAsync(int revision)
    {
        var (summary, body) = Text(revision);
        return ShowCoreAsync(summary, body, "Update now", isGitHub: false, canSelfUpdate: false);
    }

    public Task ShowGitHubAsync(string version, bool canSelfUpdate)
    {
        var (summary, body) = GitHubText(version, canSelfUpdate);
        string actionLabel = canSelfUpdate ? "Update now" : "Open window";
        return ShowCoreAsync(summary, body, actionLabel, isGitHub: true, canSelfUpdate: canSelfUpdate);
    }

    private async Task ShowCoreAsync(
        string summary, string body, string primaryLabel, bool isGitHub, bool canSelfUpdate)
    {
        try
        {
            bool needSub;
            lock (_lock)
            {
                if (_disposed) return;
                needSub = _subscription is null;
            }

            if (needSub)
            {
                var sub = await _connection.AddMatchAsync(
                    new MatchRule
                    {
                        Type = MessageType.Signal,
                        Interface = Service,
                        Member = "ActionInvoked",
                        Path = ObjectPath,
                    },
                    (Message m, object? _) =>
                    {
                        var r = m.GetBodyReader();
                        return (r.ReadUInt32(), r.ReadString());
                    },
                    (Exception? ex, (uint Id, string Action) e, object? _, object? _) =>
                    {
                        if (ex is not null) return;
                        uint answered;
                        bool gh;
                        bool selfUpd;
                        lock (_lock)
                        {
                            if (e.Id != _id || _id == 0) return;
                            answered = _id;
                            _id = 0;
                            gh = _activeIsGitHub;
                            selfUpd = _activeGitHubSelfUpdate;
                        }
                        // Closed by us, whichever button: Plasma keeps a notification
                        // on screen after an action unless the sender closes it.
                        _ = CloseAsync(answered);
                        if (e.Action == ActionUpdate)
                        {
                            if (gh)
                            {
                                Action? act = selfUpd ? _githubUpdateNow : _openWindow;
                                if (act is not null) _ = Task.Run(act);
                            }
                            else
                            {
                                _ = Task.Run(_updateNow);
                            }
                        }
                        else
                        {
                            _log("update: the user chose Later");
                        }
                    },
                    flags: ObserverFlags.None,
                    emitOnCapturedContext: false).ConfigureAwait(false);

                bool keep = false;
                lock (_lock)
                {
                    if (!_disposed && _subscription is null)
                    {
                        _subscription = sub;
                        keep = true;
                    }
                }
                if (!keep) sub.Dispose();
            }

            uint replaceId;
            lock (_lock)
            {
                if (_disposed) return;
                replaceId = _id;
                _activeIsGitHub = isGitHub;
                _activeGitHubSelfUpdate = canSelfUpdate;
            }
            uint newId = await _connection.CallMethodAsync(
                Build(summary, body, primaryLabel, replaceId),
                (Message m, object? _) => m.GetBodyReader().ReadUInt32()).ConfigureAwait(false);
            lock (_lock) _id = newId;
        }
        catch (Exception ex)
        {
            // The tray menu still offers it. A missing notification server is
            // not a reason for the daemon to complain louder than the log.
            _log($"update: could not show the notification: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // MessageWriter is a ref struct; see TrayIcon for why this is a separate method.
    private MessageBuffer Build(string summary, string body, string primaryLabel, uint replaceId)
    {
        using var writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: Service,
            path: ObjectPath,
            @interface: Service,
            member: "Notify",
            signature: "susssasa{sv}i");
        writer.WriteString("VibeSuperTonic");
        writer.WriteUInt32(replaceId);                   // replaces the last one, if any
        writer.WriteString("audio-speakers");
        writer.WriteString(summary);
        writer.WriteString(body);
        writer.WriteArray(new[] { ActionUpdate, primaryLabel, ActionLater, "Later" });
        // Not "resident": that hint keeps it on screen after a button is
        // pressed, which reads as the button not working.
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["urgency"] = (byte)1,
        });
        writer.WriteInt32(0);                            // no timeout
        return writer.CreateMessage();
    }

    private async Task CloseAsync(uint id)
    {
        try { await _connection.CallMethodAsync(BuildClose(id)); }
        catch (Exception ex) { _log($"update: could not close the notification: {ex.GetType().Name}: {ex.Message}"); }
    }

    private MessageBuffer BuildClose(uint id)
    {
        using var writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: Service,
            path: ObjectPath,
            @interface: Service,
            member: "CloseNotification",
            signature: "u");
        writer.WriteUInt32(id);
        return writer.CreateMessage();
    }

    public void Dispose()
    {
        IDisposable? sub;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            sub = _subscription;
            _subscription = null;
        }
        sub?.Dispose();
    }
}
