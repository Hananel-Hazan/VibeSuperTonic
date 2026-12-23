using Tmds.DBus.Protocol;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Shared D-Bus session-bus and XDG Desktop Portal helpers used by
/// <see cref="PortalShortcuts"/>, <see cref="PortalBackground"/>,
/// <see cref="PortalCopyKey"/>, <see cref="Tray.TrayIcon"/>, and
/// <see cref="Tray.MprisController"/>.
/// </summary>
internal static class PortalDbus
{
    public const string PortalService = "org.freedesktop.portal.Desktop";
    public const string PortalPath = "/org/freedesktop/portal/desktop";
    public const string RequestInterface = "org.freedesktop.portal.Request";
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private static long _requestCounter;

    /// <summary>
    /// Runs one XDG portal request/response round-trip, subscribing to the
    /// <c>org.freedesktop.portal.Request.Response</c> signal BEFORE sending the
    /// method call so a fast response can never be missed. Cancels the timeout
    /// timer cleanly on completion via <see cref="Task.WaitAsync(CancellationToken)"/>.
    /// </summary>
    public static async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(
        Connection connection,
        string tokenPrefix,
        string member,
        Func<string, MessageBuffer> build,
        TimeSpan patience,
        CancellationToken cancellationToken = default)
    {
        string sender = connection.UniqueName![1..].Replace('.', '_');
        string token = $"{tokenPrefix}{Environment.ProcessId}_{Interlocked.Increment(ref _requestCounter)}";
        string requestPath = $"/org/freedesktop/portal/desktop/request/{sender}/{token}";

        var answer = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using var subscription = await connection.AddMatchAsync(
            new MatchRule
            {
                Type = MessageType.Signal,
                Interface = RequestInterface,
                Member = "Response",
                Path = requestPath,
            },
            (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                uint code = r.ReadUInt32();
                var results = r.ReadDictionaryOfStringToVariantValue();
                return (code, results);
            },
            (Exception? ex, (uint Code, Dictionary<string, VariantValue> Results) e, object? _, object? _) =>
            {
                if (ex is not null) answer.TrySetException(ex);
                else answer.TrySetResult(e);
            },
            flags: ObserverFlags.None,
            emitOnCapturedContext: false).ConfigureAwait(false);

        await connection.CallMethodAsync(build(token)).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(patience);
        try
        {
            return await answer.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{member}: no answer within {patience.TotalSeconds:0} s");
        }
    }

    public static Task<uint> RequestNameAsync(Connection connection, string name, uint flags = 0u)
    {
        return connection.CallMethodAsync(Build(), (Message m, object? _) => m.GetBodyReader().ReadUInt32());

        MessageBuffer Build()
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "RequestName",
                signature: "su");
            writer.WriteString(name);
            writer.WriteUInt32(flags);
            return writer.CreateMessage();
        }
    }

    public static Task<uint> ReleaseNameAsync(Connection connection, string name)
    {
        return connection.CallMethodAsync(Build(), (Message m, object? _) => m.GetBodyReader().ReadUInt32());

        MessageBuffer Build()
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "ReleaseName",
                signature: "s");
            writer.WriteString(name);
            return writer.CreateMessage();
        }
    }

    /// <summary>Who owns a bus name, or null when nobody does.</summary>
    public static async Task<string?> OwnerOfAsync(Connection connection, string name)
    {
        MessageBuffer Build()
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "GetNameOwner",
                signature: "s");
            writer.WriteString(name);
            return writer.CreateMessage();
        }

        try
        {
            return await connection.CallMethodAsync(Build(), (Message m, object? _) => m.GetBodyReader().ReadString())
                .ConfigureAwait(false);
        }
        catch (DBusException)
        {
            return null;
        }
    }
}
