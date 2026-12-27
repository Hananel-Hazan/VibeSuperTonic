using Tmds.DBus.Protocol;

namespace VibeSuperTonic.Daemon.Tray;

/// <summary>
/// Safe reply helpers around <see cref="MethodContext"/> working around a pooling bug in
/// <c>Tmds.DBus.Protocol</c> 0.21.3: <c>MethodContext.Reply</c> checks
/// <c>if (ReplySent || NoReplyExpected)</c>, calls <c>message.ReturnToPool()</c>, and then
/// forgets to <c>return</c> when <see cref="MethodContext.NoReplyExpected"/> is true —
/// falling through to <c>Connection.TrySendMessage(message)</c> with a buffer already back in
/// <c>MessageBufferPool.Shared</c>. When the socket writer later finishes sending it and
/// returns it a second time (<c>Sequence.Reset()</c>), any concurrent <c>MessageWriter</c>
/// that rented the same buffer (such as <c>TrayMenu.ReplyLayout</c> or
/// <c>MprisController.ReplyGetAll</c>) throws
/// <c>InvalidOperationException("Cannot advance before acquiring memory.")</c> inside
/// <c>CreateMessage()</c>, and the corrupted wire bytes cause <c>dbus-daemon</c> to drop
/// the tray connection.
///
/// <para>Never call <see cref="MethodContext.Reply"/>, <see cref="MethodContext.ReplyError"/>,
/// or <see cref="MethodContext.ReplyIntrospectXml"/> directly when
/// <see cref="MethodContext.NoReplyExpected"/> may be set; always route through these helpers
/// (and skip allocating a reply <see cref="MessageWriter"/> altogether when no reply is
/// expected).</para>
/// </summary>
internal static class DbusReply
{
    public static bool ShouldReply(MethodContext context) =>
        !context.NoReplyExpected && !context.ReplySent;

    public static void Empty(MethodContext context)
    {
        if (!ShouldReply(context))
            return;
        using var writer = context.CreateReplyWriter("");
        context.Reply(writer.CreateMessage());
    }

    public static void Error(MethodContext context, string errorName, string? errorMsg = null)
    {
        if (!ShouldReply(context))
            return;
        context.ReplyError(errorName, errorMsg);
    }

    public static void IntrospectXml(MethodContext context, ReadOnlySpan<ReadOnlyMemory<byte>> xml)
    {
        if (!ShouldReply(context))
            return;
        context.ReplyIntrospectXml(xml);
    }
}
