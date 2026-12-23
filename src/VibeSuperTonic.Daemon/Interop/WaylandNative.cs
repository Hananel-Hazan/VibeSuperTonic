using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace VibeSuperTonic.Daemon.Interop;

/// <summary>
/// The ext-data-control-v1 protocol, by hand.
///
/// <para>This file is the protocol only — connect, ask, read bytes. Every policy
/// decision (which selection, how much of it, what to tell the user when it is
/// not there) lives in <see cref="WaylandSelectionSource"/>, the same split
/// <see cref="X11Native"/> and <c>X11SelectionSource</c> already use.</para>
///
/// <para><b>Why this protocol.</b> <c>zwp_primary_selection_device_manager_v1</c>
/// is what an ordinary application uses, and it only delivers a selection to the
/// client holding KEYBOARD FOCUS — which a background daemon never has, so it
/// would always read nothing. ext-data-control-v1 exists for exactly the
/// unfocused, privileged case: clipboard managers, and us. It is the successor to
/// <c>wlr-data-control-unstable-v1</c>; KWin advertises it and dropped the older
/// name, which is why <c>wl-paste</c> from wl-clipboard 2.2.1 falls back to
/// spawning an invisible surface and stealing focus. Measured on Plasma 6.6.6,
/// 2026-08-22. Do not imitate that fallback: it would pull focus off the user's
/// application on every hotkey press.</para>
///
/// <para><b>Why the code looks like this.</b> libwayland has no ABI for a
/// protocol it does not define. <c>wayland-scanner</c> normally reads the XML and
/// generates the <c>wl_interface</c>/<c>wl_message</c> descriptor tables as C.
/// There is no scanner in this build, so the tables are constructed in unmanaged
/// memory below, transcribed from the published protocol XML rather than
/// guessed. Two things follow, and both have teeth:</para>
/// <list type="number">
///   <item>A wrong offset or signature is a <b>SIGSEGV inside libwayland</b>, not
///   a managed exception — no stack trace, no log line. This was built and proven
///   in <c>spike/wayland-selection</c> before it came near the daemon, for that
///   reason.</item>
///   <item>Descriptors must outlive every proxy referencing them, so they are
///   built <b>once per process</b> and never freed. Building them per capture
///   would leak steadily in a process designed to run for a week.</item>
/// </list>
///
/// <para>Opcodes are array positions: the wire carries an index, never a name, so
/// reordering any array below silently calls a different request.</para>
/// </summary>
internal static unsafe class WaylandNative
{
    private const string WL = "libwayland-client.so.0";

    [DllImport(WL)] internal static extern IntPtr wl_display_connect(string? name);
    [DllImport(WL)] internal static extern void   wl_display_disconnect(IntPtr display);
    [DllImport(WL)] internal static extern int    wl_display_roundtrip(IntPtr display);
    [DllImport(WL)] internal static extern int    wl_display_flush(IntPtr display);
    [DllImport(WL)] internal static extern uint   wl_proxy_get_version(IntPtr proxy);
    [DllImport(WL)] internal static extern int    wl_proxy_add_listener(IntPtr proxy, IntPtr impl, IntPtr data);
    [DllImport(WL)] internal static extern void   wl_proxy_destroy(IntPtr proxy);
    [DllImport(WL)] internal static extern IntPtr wl_proxy_marshal_array_flags(
        IntPtr proxy, uint opcode, IntPtr iface, uint version, uint flags, IntPtr args);

    [DllImport("libc", SetLastError = true)] private static extern int pipe2(int* fds, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte* buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int poll(PollFd* fds, nuint nfds, int timeoutMs);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int Fd; public short Events; public short Revents; }

    private const short POLLIN = 0x001;
    private const int EINTR = 4;
    private const int O_CLOEXEC = 0x80000;
    private const int MaxReceiveBytes = WaylandSelectionSource.MaxChars * 4 + 65536;
    private const uint WlDisplayGetRegistry = 1;
    private const uint WlRegistryBind = 0;

    private static readonly string[] TextMimeOrder =
    [
        "text/plain;charset=utf-8", "text/plain;charset=UTF-8",
        "UTF8_STRING", "text/plain", "STRING", "TEXT",
    ];

    // x86-64 layouts.
    //   wl_message   { char *name; char *signature; wl_interface **types; }      24
    //   wl_interface { char *name; int version; int method_count;
    //                  wl_message *methods; int event_count; wl_message *events } 40
    // Offsets: name 0, version 8, method_count 12, methods 16, event_count 24,
    // (4 bytes padding), events 32.
    private const int MessageSize = 24;
    private const int InterfaceSize = 40;

    private static readonly object Gate = new();
    private static bool _built;
    private static IntPtr _ifaceManager, _ifaceDevice, _ifaceOffer, _wlRegistryIface, _wlSeatIface;
    private static IntPtr _registryListener, _deviceListener, _offerListener;

    // Callback state. Static because [UnmanagedCallersOnly] cannot capture; guarded
    // by Gate, which a Session holds for its whole life: one session at a time,
    // true rather than hoped.
    private static uint _managerName, _managerVersion, _seatName, _seatVersion;
    private static bool _sawManager, _sawSeat, _finished;
    private static readonly OfferTracker LiveOffers = new(offer => DestroyRequest(offer, OfferDestroy));

    /// <summary>
    /// Tracks Wayland <c>ext_data_control_offer_v1</c> lifetimes across multi-turn
    /// compositor roundtrips (#109). An unassigned <c>data_offer</c> is kept until
    /// <c>selection</c> or <c>primary_selection</c> arrives; an offer is queued for
    /// destruction only when a subsequent selection event overwrites it.
    /// </summary>
    internal sealed class OfferTracker(Action<IntPtr> destroyOffer)
    {
        private readonly HashSet<IntPtr> _replaced = new();
        public IntPtr PrimaryOffer { get; private set; }
        public IntPtr ClipboardOffer { get; private set; }
        public Dictionary<IntPtr, List<string>> Offers { get; } = new();

        public void Reset()
        {
            PrimaryOffer = ClipboardOffer = IntPtr.Zero;
            Offers.Clear();
            _replaced.Clear();
        }

        public void ReleaseAll()
        {
            foreach (IntPtr offer in Offers.Keys)
                destroyOffer(offer);
            Reset();
        }

        public void OnDataOffer(IntPtr offer)
        {
            Offers[offer] = new List<string>();
            _replaced.Remove(offer);
        }

        public void OnOfferMime(IntPtr offer, string mime)
        {
            if (Offers.TryGetValue(offer, out var list)) list.Add(mime);
        }

        public void OnSelection(IntPtr offer)
        {
            IntPtr previous = ClipboardOffer;
            ClipboardOffer = offer;
            if (offer != IntPtr.Zero) _replaced.Remove(offer);
            if (previous != IntPtr.Zero && previous != offer && previous != PrimaryOffer)
                _replaced.Add(previous);
        }

        public void OnPrimarySelection(IntPtr offer)
        {
            IntPtr previous = PrimaryOffer;
            PrimaryOffer = offer;
            if (offer != IntPtr.Zero) _replaced.Remove(offer);
            if (previous != IntPtr.Zero && previous != offer && previous != ClipboardOffer)
                _replaced.Add(previous);
        }

        public void DestroyReplacedOffers()
        {
            if (_replaced.Count == 0) return;
            foreach (IntPtr offer in _replaced.ToArray())
            {
                if (offer != PrimaryOffer && offer != ClipboardOffer)
                {
                    if (Offers.Remove(offer))
                        destroyOffer(offer);
                }
                _replaced.Remove(offer);
            }
        }
    }

    internal static int PollWithRetry(Func<int, (int Ready, int Errno)> pollCall, int allowedMs)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            int elapsed = (int)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            int remaining = Math.Max(0, allowedMs - elapsed);
            var (ready, errno) = pollCall(remaining);
            if (ready < 0 && errno == EINTR)
            {
                if (remaining == 0 && allowedMs > 0) return 0;
                continue;
            }
            return ready;
        }
    }

    /// <summary>What a capture attempt saw at the protocol level.</summary>
    internal readonly record struct WaylandCapture(
        bool Connected, bool ProtocolPresent, bool HadOffer, string? Text, string? Error,
        bool TimedOut = false);

/// <summary>
/// How long to wait on the application that owns the selection, split into the
/// two questions that are actually being asked.
/// </summary>
/// <param name="FirstByteMs">
/// Wait for the owner to write ANYTHING. This is "is this application going to
/// answer at all", and it is the one that has to tolerate a busy event loop: a
/// responsive owner answers in 15-35 ms (measured), while Firefox and VS Code
/// stall for hundreds of milliseconds under load.
/// </param>
/// <param name="IdleMs">
/// Once it is talking, how long a gap between chunks is still "working". Shorter
/// than the first-byte wait because an owner that has started writing has its
/// data ready.
/// </param>
/// <param name="TotalMs">
/// The ceiling on the whole transfer, so an owner that trickles bytes forever
/// cannot hold the press open. R-9's 100 KB cap bounds the size; this bounds the
/// time.
/// </param>
internal readonly record struct ReceiveBudget(int FirstByteMs, int IdleMs, int TotalMs)
{
    /// <summary>
    /// The shipped budget.
    ///
    /// <para><b>2 s for the first byte, measured rather than guessed.</b> The
    /// value this replaces was 300 ms for the entire transfer, and freezing a
    /// selection owner's event loop showed a 0.5 s stall was already enough to
    /// lose the press. Browsers and Electron apps routinely stall that long. Two
    /// seconds covers them while still failing in a time a person will sit
    /// through — and it costs nothing in the ordinary case, which returns in
    /// tens of milliseconds.</para>
    /// </summary>
    public static ReceiveBudget Default { get; } = new(
        FirstByteMs: SelectionWait.OwnerReplyMs,
        IdleMs: SelectionWait.BetweenChunksMs,
        TotalMs: SelectionWait.TotalMs);
}

/// <summary>
/// What one transfer produced, and <b>whether it finished</b>.
///
/// <para>The distinction is the point. The loop this comes from used to
/// <c>break</c> on a timeout exactly as it did on end-of-file, so a caller could
/// not tell an abandoned transfer from a complete one: nothing arriving was
/// reported as "the owner closed", and a partial read was reported as a
/// success.</para>
/// </summary>
internal readonly record struct ReceiveResult(string Text, bool TimedOut, bool SawEof);

    /// <summary>
    /// Read one selection. <paramref name="primary"/> false reads the clipboard.
    /// One connection for one read; a press that reads more than once opens a
    /// <see cref="Session"/> instead.
    /// </summary>
    internal static WaylandCapture Capture(bool primary, ReceiveBudget budget)
    {
        using var session = Session.Open();
        return session.Read(primary, budget);
    }

    /// <summary>
    /// One connection to the compositor, held for one press and then closed.
    ///
    /// <para><b>Per press, not per daemon.</b> A long-lived handle to a compositor
    /// that can restart is a stale handle waiting to happen, so nothing outlives
    /// the press. But one press can read many times: AutoCopy reads the clipboard
    /// before Ctrl+C and then polls it every 40 ms for up to a second, and until
    /// 2026-11-20 each of those reads connected, walked the registry and bound the
    /// manager and the seat anew, 25 connections for one key (review item 86).</para>
    ///
    /// <para><b>Every proxy is destroyed before the disconnect</b> (review item 57).
    /// <c>wl_display_disconnect</c> frees the display and not the proxies created
    /// on it, so each capture used to leave the registry, the seat, the manager,
    /// the device and every offer behind. Measured over 1,000 live captures on
    /// Plasma 6, 2026-11-20: the malloc heap grew 4.1 MB, about 4 kB a capture.
    /// Offers the compositor replaces while the session is open are destroyed as
    /// they are replaced, which the protocol asks of a client anyway.</para>
    ///
    /// <para>Holds <see cref="Gate"/> from <see cref="Open"/> to
    /// <see cref="Dispose"/>, because the event handlers write static state. Open
    /// and dispose it on one thread, with a <c>using</c>.</para>
    /// </summary>
    internal sealed class Session : IDisposable
    {
        private IntPtr _display, _registry, _seat, _manager, _device;
        private readonly WaylandCapture? _failed;
        private int _reads;
        private bool _disposed;

        private Session(WaylandCapture? failed) => _failed = failed;

        /// <summary>Connect, bind and get the data device. A failure is kept and every read returns it.</summary>
        public static Session Open()
        {
            Monitor.Enter(Gate);
            Session? s = null;
            try
            {
                IntPtr display = wl_display_connect(null);
                if (display == IntPtr.Zero)
                    return new Session(new WaylandCapture(false, false, false, null, null));

                s = new Session(null) { _display = display };
                var failed = s.Bind();
                return failed is null ? s : s.Fail(failed.Value);
            }
            catch
            {
                s?.Release();
                Monitor.Exit(Gate);
                throw;
            }
        }

        /// <summary>Tear down what <see cref="Bind"/> built and keep only the reason.</summary>
        private Session Fail(WaylandCapture why)
        {
            Release();
            return new Session(why);
        }

        private WaylandCapture? Bind()
        {
            Build();
            ResetState();

            IntPtr* regArgs = stackalloc IntPtr[1];
            regArgs[0] = IntPtr.Zero;
            _registry = wl_proxy_marshal_array_flags(
                _display, WlDisplayGetRegistry, _wlRegistryIface,
                wl_proxy_get_version(_display), 0, (IntPtr)regArgs);
            if (_registry == IntPtr.Zero)
                return new WaylandCapture(true, false, false, null, "no wl_registry");

            wl_proxy_add_listener(_registry, _registryListener, IntPtr.Zero);
            wl_display_roundtrip(_display);

            if (!_sawManager || !_sawSeat)
                return new WaylandCapture(true, false, false, null, null);

            _manager = WaylandNative.Bind(_registry, _managerName, _ifaceManager,
                                          "ext_data_control_manager_v1", Math.Min(_managerVersion, 1u));
            _seat = WaylandNative.Bind(_registry, _seatName, _wlSeatIface, "wl_seat", Math.Min(_seatVersion, 1u));
            if (_manager == IntPtr.Zero || _seat == IntPtr.Zero)
                return new WaylandCapture(true, true, false, null, "bind failed");

            // device = manager.get_data_device(seat)  — opcode 1, "no"
            IntPtr* devArgs = stackalloc IntPtr[2];
            devArgs[0] = IntPtr.Zero;                           // new_id placeholder
            devArgs[1] = _seat;
            _device = wl_proxy_marshal_array_flags(
                _manager, 1, _ifaceDevice, wl_proxy_get_version(_manager), 0, (IntPtr)devArgs);
            if (_device == IntPtr.Zero)
                return new WaylandCapture(true, true, false, null, "get_data_device returned null");

            wl_proxy_add_listener(_device, _deviceListener, IntPtr.Zero);
            return null;
        }

        /// <summary>
        /// The selection as it is now. Later reads in the same session see every
        /// change the compositor has announced since the previous one.
        /// </summary>
        public WaylandCapture Read(bool primary, ReceiveBudget budget)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed is { } failed) return failed;

            // The first read: two roundtrips. The first carries data_offer and the
            // burst of `offer` events naming its MIME types, the second guarantees
            // the selection/primary_selection event that says which offer is
            // current has arrived. One is usually enough, and "usually" is not a
            // property worth shipping in the path behind a hotkey. A later read
            // needs one: the compositor sends a change as one burst, before the
            // reply to our sync.
            int trips = _reads++ == 0 ? 2 : 1;
            for (int i = 0; i < trips; i++)
                if (wl_display_roundtrip(_display) < 0)
                    return new WaylandCapture(true, true, false, null,
                        "the connection to the compositor failed");

            if (_finished)
                return new WaylandCapture(true, true, false, null,
                    "another data-control client took over the seat");

            LiveOffers.DestroyReplacedOffers();

            IntPtr chosen = primary ? LiveOffers.PrimaryOffer : LiveOffers.ClipboardOffer;
            if (chosen == IntPtr.Zero)
                return new WaylandCapture(true, true, false, null, null);

            var offered = LiveOffers.Offers.TryGetValue(chosen, out var m) ? m : new List<string>();
            string? mime = PickTextMime(offered);
            if (mime is null)
                return new WaylandCapture(true, true, true, null,
                    offered.Count == 0
                        ? "the selection offered no types at all"
                        : $"the selection offers no text type (offered: {string.Join(", ", offered)})");

            var received = Receive(_display, chosen, mime, budget);
            return new WaylandCapture(true, true, true, received.Text, null, received.TimedOut);
        }

        /// <summary>
        /// Every proxy this session created, children first, then the connection.
        /// The destroy requests free the client's side; the compositor drops its
        /// side when the connection closes, so they need not be flushed.
        /// </summary>
        private void Release()
        {
            if (_display == IntPtr.Zero) return;

            LiveOffers.ReleaseAll();

            if (_device != IntPtr.Zero) DestroyRequest(_device, DeviceDestroy);
            if (_manager != IntPtr.Zero) DestroyRequest(_manager, ManagerDestroy);
            // wl_seat is bound at version 1, which has no release request, and
            // wl_registry has none at all: both are freed on the client side only.
            if (_seat != IntPtr.Zero) wl_proxy_destroy(_seat);
            if (_registry != IntPtr.Zero) wl_proxy_destroy(_registry);
            _device = _manager = _seat = _registry = IntPtr.Zero;

            wl_display_disconnect(_display);
            _display = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { Release(); }
            finally { Monitor.Exit(Gate); }
        }
    }

    // Destructor opcodes, by array position in the tables Build() fills in.
    private const uint OfferDestroy = 1, DeviceDestroy = 1, ManagerDestroy = 2;
    private const uint WlMarshalFlagDestroy = 1;

    /// <summary>A protocol destroy request, which also frees the proxy (WL_MARSHAL_FLAG_DESTROY).</summary>
    private static void DestroyRequest(IntPtr proxy, uint opcode)
    {
        IntPtr* none = stackalloc IntPtr[1];
        none[0] = IntPtr.Zero;
        wl_proxy_marshal_array_flags(proxy, opcode, IntPtr.Zero, wl_proxy_get_version(proxy),
                                     WlMarshalFlagDestroy, (IntPtr)none);
    }

    /// <summary>
    /// Is there a Wayland compositor to talk to at all? Cheap, and used to decide
    /// which selection source the daemon builds.
    ///
    /// <para><b>A MISSING libwayland-client IS AN ANSWER, NOT AN ERROR.</b> This
    /// is asked once, from the daemon's startup path, and the P/Invoke below
    /// throws <see cref="DllNotFoundException"/> when the machine has no
    /// <c>libwayland-client.so.0</c> — which killed the daemon outright, before
    /// it had bound its socket, with a stack trace about a shared library.</para>
    ///
    /// <para>Every desktop that could possibly run Wayland has that library, so
    /// this was invisible until something asked without one: a container, a
    /// minimal X11-only install, a server. Found 2026-08-27 by
    /// <c>build/smoke-test.sh</c> inside a bare <c>ubuntu:22.04</c>, which is the
    /// first machine to run this product that did not already have a desktop on
    /// it.</para>
    ///
    /// <para>The honest reading of "the Wayland client library is not installed"
    /// is <c>false</c> — there is no compositor here — and the daemon then builds
    /// the X11 source and says so in its log, which is what it does on any X11
    /// session anyway.</para>
    /// </summary>
    internal static bool CanConnect()
    {
        IntPtr d;
        try
        {
            d = wl_display_connect(null);
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            // A libwayland-client.so.0 that exists and is not one — stub
            // packages and ABI-renamed forks both turn up in the wild.
            return false;
        }

        if (d == IntPtr.Zero) return false;
        wl_display_disconnect(d);
        return true;
    }

    // ------------------------------------------------------------- internals

    private static void ResetState()
    {
        _sawManager = _sawSeat = _finished = false;
        _managerName = _managerVersion = _seatName = _seatVersion = 0;
        LiveOffers.Reset();
    }

    private static IntPtr Bind(IntPtr registry, uint name, IntPtr iface, string ifaceName, uint version)
    {
        // wl_registry.bind is the one request whose new_id carries an explicit
        // interface name and version on the wire — signature "usun".
        IntPtr* args = stackalloc IntPtr[4];
        IntPtr nameStr = Utf8(ifaceName);
        try
        {
            args[0] = IntPtr.Zero;
            *(uint*)&args[0] = name;
            args[1] = nameStr;
            args[2] = IntPtr.Zero;
            *(uint*)&args[2] = version;
            args[3] = IntPtr.Zero;
            return wl_proxy_marshal_array_flags(registry, WlRegistryBind, iface, version, 0, (IntPtr)args);
        }
        finally
        {
            Marshal.FreeHGlobal(nameStr);
        }
    }

    /// <summary>
    /// Most specific first. The X11-era names are still offered by toolkits
    /// bridging out of Xwayland, and accepting them costs nothing — KWin bridges
    /// XWayland selections into Wayland, so this source sees legacy clients too,
    /// which is what makes it a replacement for the X11 one rather than a peer.
    /// </summary>
    private static string? PickTextMime(List<string> offered)
    {
        foreach (string want in TextMimeOrder)
            foreach (string have in offered)
                if (string.Equals(have, want, StringComparison.OrdinalIgnoreCase))
                    return have;
        return null;
    }

    private static ReceiveResult Receive(IntPtr display, IntPtr offer, string mime, ReceiveBudget budget)
    {
        int* fds = stackalloc int[2];
        if (pipe2(fds, O_CLOEXEC) != 0) return new ReceiveResult("", TimedOut: false, SawEof: false);

        bool writeClosed = false;
        try
        {
            IntPtr* args = stackalloc IntPtr[2];
            IntPtr mimeStr = Utf8(mime);
            try
            {
                args[0] = mimeStr;
                args[1] = IntPtr.Zero;
                *(int*)&args[1] = fds[1];
                wl_proxy_marshal_array_flags(offer, 0, IntPtr.Zero, wl_proxy_get_version(offer), 0, (IntPtr)args);
            }
            finally
            {
                Marshal.FreeHGlobal(mimeStr);
            }

            // Flush BEFORE closing our write end, so the request is on the socket.
            // Then close it: while this process holds the write end open, the read
            // below never sees EOF and the capture hangs for as long as the daemon
            // lives. libwayland has sent its own copy of the descriptor by now.
            int flushed = wl_display_flush(display);
            close(fds[1]);
            writeClosed = true;
            if (flushed < 0)
                return new ReceiveResult("", TimedOut: false, SawEof: false);

            var buf = new byte[16 * 1024];
            var text = new Utf8PipeDecoder();
            int totalBytes = 0;

            fixed (byte* p = buf)
            {
                byte* pinned = p;
                return Pump(
                    budget,
                    allowedMs =>
                    {
                        if (totalBytes >= MaxReceiveBytes)
                            return new ChunkResult(ChunkOutcome.Eof, 0);

                        int ready = PollWithRetry(ms =>
                        {
                            PollFd pfd = new() { Fd = fds[0], Events = POLLIN };
                            int r = poll(&pfd, 1, ms);
                            return (r, r < 0 ? Marshal.GetLastPInvokeError() : 0);
                        }, allowedMs);
                        if (ready == 0) return new ChunkResult(ChunkOutcome.Timeout, 0);
                        if (ready < 0) return new ChunkResult(ChunkOutcome.Error, 0);

                        int want = Math.Min(buf.Length, MaxReceiveBytes - totalBytes);
                        nint n;
                        do
                        {
                            n = read(fds[0], pinned, (nuint)want);
                        }
                        while (n < 0 && Marshal.GetLastPInvokeError() == EINTR);
                        if (n == 0) return new ChunkResult(ChunkOutcome.Eof, 0);
                        if (n < 0) return new ChunkResult(ChunkOutcome.Error, 0);

                        int got = (int)n;
                        totalBytes += got;
                        text.Feed(buf, got);
                        return new ChunkResult(ChunkOutcome.Data, got);
                    },
                    () => text.Finish());
            }
        }
        finally
        {
            if (!writeClosed) close(fds[1]);
            close(fds[0]);
        }
    }

    /// <summary>What one attempt at reading from the owner produced.</summary>
    internal enum ChunkOutcome { Data, Eof, Timeout, Error }

    internal readonly record struct ChunkResult(ChunkOutcome Outcome, int Bytes);

    /// <summary>Read once, blocking at most <c>allowedMs</c>.</summary>
    internal delegate ChunkResult ReadChunk(int allowedMs);

    /// <summary>
    /// The transfer loop: TWO DEADLINES, NOT ONE, AND THAT IS THE WHOLE FIX.
    ///
    /// <para><b>Reported 2026-09-06:</b> "I hit the hotkey on text in Firefox or
    /// VS Code and it is not read... then I copy it to Kate, select all, press,
    /// and it reads it." Handing over a selection is a round trip through the
    /// OTHER application's event loop, and a browser or an Electron app stalls
    /// that loop for hundreds of milliseconds — rendering, GC, an extension host
    /// — while Kate answers in about 15 ms every time.</para>
    ///
    /// <para>The single 300 ms budget this replaces was a deadline for the WHOLE
    /// transfer, so a busy owner blew it and the press did nothing. Measured by
    /// freezing an owner's event loop: a 0.5 s stall was already enough.</para>
    ///
    /// <para>So: wait <see cref="ReceiveBudget.FirstByteMs"/> for the owner to
    /// say anything at all, then <see cref="ReceiveBudget.IdleMs"/> between
    /// chunks once it is talking, under an overall ceiling. A slow but working
    /// owner completes; a wedged one still fails in bounded time.</para>
    ///
    /// <para><b>And a timeout is not an end of file.</b> The loop this replaces
    /// used one <c>break</c> for both, so the caller got whatever had arrived
    /// with no way to tell a finished transfer from an abandoned one: nothing was
    /// reported as "the owner closed" and a partial read as a complete success.
    /// </para>
    /// </summary>
    /// <param name="clock">Injected so the deadlines are testable without sleeping.</param>
    internal static ReceiveResult Pump(
        ReceiveBudget budget, ReadChunk read, Func<string> finish, Func<long>? clock = null)
    {
        clock ??= () => Environment.TickCount64;

        long begin = clock();
        long ceiling = begin + budget.TotalMs;
        long next = begin + budget.FirstByteMs;

        while (true)
        {
            long deadline = Math.Min(next, ceiling);
            int remaining = (int)(deadline - clock());
            if (remaining <= 0) return new ReceiveResult(finish(), TimedOut: true, SawEof: false);

            var chunk = read(remaining);
            switch (chunk.Outcome)
            {
                case ChunkOutcome.Data:
                    // It is talking. Each chunk earns the next idle window, still
                    // under the overall ceiling.
                    next = clock() + budget.IdleMs;
                    continue;

                case ChunkOutcome.Eof:
                    return new ReceiveResult(finish(), TimedOut: false, SawEof: true);

                case ChunkOutcome.Timeout:
                    return new ReceiveResult(finish(), TimedOut: true, SawEof: false);

                default:
                    return new ReceiveResult(finish(), TimedOut: false, SawEof: false);
            }
        }
    }

    // ------------------------------------------------- descriptor construction

    private static IntPtr Utf8(string s)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        IntPtr p = Marshal.AllocHGlobal(b.Length + 1);
        Marshal.Copy(b, 0, p, b.Length);
        Marshal.WriteByte(p, b.Length, 0);
        return p;
    }

    private static IntPtr Zeroed(int bytes)
    {
        IntPtr p = Marshal.AllocHGlobal(bytes);
        for (int i = 0; i < bytes; i++) Marshal.WriteByte(p, i, 0);
        return p;
    }

    private static IntPtr TypeList(params IntPtr[] types)
    {
        IntPtr p = Zeroed(IntPtr.Size * Math.Max(types.Length, 1));
        for (int i = 0; i < types.Length; i++) Marshal.WriteIntPtr(p, i * IntPtr.Size, types[i]);
        return p;
    }

    private static IntPtr Messages(params (string Name, string Sig, IntPtr Types)[] msgs)
    {
        IntPtr block = Zeroed(MessageSize * Math.Max(msgs.Length, 1));
        for (int i = 0; i < msgs.Length; i++)
        {
            IntPtr m = block + i * MessageSize;
            Marshal.WriteIntPtr(m, 0, Utf8(msgs[i].Name));
            Marshal.WriteIntPtr(m, 8, Utf8(msgs[i].Sig));
            Marshal.WriteIntPtr(m, 16, msgs[i].Types);
        }
        return block;
    }

    private static void Build()
    {
        if (_built) return;

        IntPtr lib = NativeLibrary.Load(WL);
        // Exported DATA symbols. Referenced rather than rebuilt: a hand-built
        // wl_seat that disagreed with libwayland's own would corrupt every seat
        // message, and there is no reason to have two definitions of it.
        _wlRegistryIface = NativeLibrary.GetExport(lib, "wl_registry_interface");
        _wlSeatIface = NativeLibrary.GetExport(lib, "wl_seat_interface");

        // Allocated before the message tables that point at them — the device and
        // offer interfaces reference each other (get_data_device, data_offer), so
        // both addresses must exist before either table is filled in.
        _ifaceManager = Zeroed(InterfaceSize);
        _ifaceDevice = Zeroed(InterfaceSize);
        _ifaceOffer = Zeroed(InterfaceSize);

        Fill(_ifaceManager, "ext_data_control_manager_v1", 1,
            3, Messages(
                ("create_data_source", "n",  TypeList(IntPtr.Zero)),
                ("get_data_device",    "no", TypeList(_ifaceDevice, _wlSeatIface)),
                ("destroy",            "",   TypeList())),
            0, IntPtr.Zero);

        Fill(_ifaceDevice, "ext_data_control_device_v1", 1,
            3, Messages(
                ("set_selection",         "?o", TypeList(IntPtr.Zero)),
                ("destroy",               "",   TypeList()),
                ("set_primary_selection", "?o", TypeList(IntPtr.Zero))),
            4, Messages(
                ("data_offer",        "n",  TypeList(_ifaceOffer)),
                ("selection",         "?o", TypeList(_ifaceOffer)),
                ("finished",          "",   TypeList()),
                ("primary_selection", "?o", TypeList(_ifaceOffer))));

        Fill(_ifaceOffer, "ext_data_control_offer_v1", 1,
            2, Messages(
                ("receive", "sh", TypeList(IntPtr.Zero, IntPtr.Zero)),
                ("destroy", "",   TypeList())),
            1, Messages(
                ("offer", "s", TypeList(IntPtr.Zero))));

        _registryListener = Zeroed(IntPtr.Size * 2);
        Marshal.WriteIntPtr(_registryListener, 0,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, IntPtr, uint, void>)&OnGlobal);
        Marshal.WriteIntPtr(_registryListener, IntPtr.Size,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, void>)&OnGlobalRemove);

        _deviceListener = Zeroed(IntPtr.Size * 4);
        Marshal.WriteIntPtr(_deviceListener, 0,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnDataOffer);
        Marshal.WriteIntPtr(_deviceListener, IntPtr.Size,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnSelection);
        Marshal.WriteIntPtr(_deviceListener, IntPtr.Size * 2,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnFinished);
        Marshal.WriteIntPtr(_deviceListener, IntPtr.Size * 3,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnPrimarySelection);

        _offerListener = Zeroed(IntPtr.Size);
        Marshal.WriteIntPtr(_offerListener, 0,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnOfferMime);

        _built = true;

        static void Fill(IntPtr i, string name, int version, int mc, IntPtr m, int ec, IntPtr e)
        {
            Marshal.WriteIntPtr(i, 0, Utf8(name));
            Marshal.WriteInt32(i, 8, version);
            Marshal.WriteInt32(i, 12, mc);
            Marshal.WriteIntPtr(i, 16, m);
            Marshal.WriteInt32(i, 24, ec);
            Marshal.WriteIntPtr(i, 32, e);
        }
    }

    // ---------------------------------------------------------- event handlers
    // Every [UnmanagedCallersOnly] callback swallows managed exceptions so
    // nothing can unwind across libwayland's C ABI boundary and abort the process.

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnGlobal(IntPtr data, IntPtr registry, uint name, IntPtr iface, uint version)
    {
        try
        {
            string? s = Marshal.PtrToStringUTF8(iface);
            if (s == "ext_data_control_manager_v1") { _managerName = name; _managerVersion = version; _sawManager = true; }
            else if (s == "wl_seat" && !_sawSeat)   { _seatName = name;    _seatVersion = version;    _sawSeat = true; }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnGlobalRemove(IntPtr data, IntPtr registry, uint name) { }

    // The MIME types of an offer arrive as a burst on the new offer proxy BEFORE
    // the event that says which offer is current, so the listener goes on the
    // moment the proxy exists and the types accumulate against its address.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDataOffer(IntPtr data, IntPtr device, IntPtr offer)
    {
        try
        {
            LiveOffers.OnDataOffer(offer);
            wl_proxy_add_listener(offer, _offerListener, IntPtr.Zero);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnOfferMime(IntPtr data, IntPtr offer, IntPtr mime)
    {
        try
        {
            string? s = Marshal.PtrToStringUTF8(mime);
            if (s is not null) LiveOffers.OnOfferMime(offer, s);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSelection(IntPtr data, IntPtr device, IntPtr offer)
    {
        try { LiveOffers.OnSelection(offer); } catch { }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnPrimarySelection(IntPtr data, IntPtr device, IntPtr offer)
    {
        try { LiveOffers.OnPrimarySelection(offer); } catch { }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnFinished(IntPtr data, IntPtr device) => _finished = true;
}
