using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Ui.Services;

/// <summary>
/// Client-scoped shared state cache and invalidation hub attached to a
/// <see cref="DaemonClient"/> via <see cref="ConditionalWeakTable{TKey,TValue}"/>.
///
/// <para>Allows independent tabs constructed with <c>new Tab(client)</c> to share
/// live daemon state, measurement updates, and voice-list invalidations without
/// breaking 1-argument constructor compatibility.</para>
/// </summary>
public sealed class DaemonStateStore
{
    private static readonly ConditionalWeakTable<DaemonClient, DaemonStateStore> Registry = new();

    private readonly DaemonClient _client;
    private readonly object _gate = new();

    private ConfigPayload? _config;
    private VoicesPayload? _voices;
    private StatusPayload? _status;
    private bool _connected;

    private DaemonStateStore(DaemonClient client)
    {
        _client = client;
        _client.ConnectedChanged += OnConnectedChanged;
        _client.Snapshotted += OnSnapshotted;
    }

    public static DaemonStateStore For(DaemonClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return Registry.GetValue(client, static c => new DaemonStateStore(c));
    }

    public DaemonClient Client => _client;

    public ConfigPayload? CachedConfig
    {
        get { lock (_gate) return _config; }
    }

    public VoicesPayload? CachedVoices
    {
        get { lock (_gate) return _voices; }
    }

    public StatusPayload? CachedStatus
    {
        get { lock (_gate) return _status; }
    }

    public bool IsConnected
    {
        get { lock (_gate) return _connected; }
    }

    public event Action<ConfigPayload?>? ConfigChanged;
    public event Action<VoicesPayload?>? VoicesChanged;
    public event Action<StatusPayload?>? StatusChanged;
    public event Action<bool>? ConnectionChanged;

    public async Task<ConfigPayload?> GetConfigAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (!force)
        {
            var cached = CachedConfig;
            if (cached is not null) return cached;
        }

        var resp = await _client.SendAsync(new Request { Verb = RequestVerb.Config }, cancellationToken).ConfigureAwait(false);
        var cfg = resp is { Ok: true, Config: { } c } ? c : null;
        UpdateConfig(cfg);
        return cfg;
    }

    public async Task<VoicesPayload?> GetVoicesAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (!force)
        {
            var cached = CachedVoices;
            if (cached is not null) return cached;
        }

        var resp = await _client.SendAsync(new Request { Verb = RequestVerb.Voices }, cancellationToken).ConfigureAwait(false);
        var payload = resp is { Ok: true, Voices: { } v } ? v : null;
        UpdateVoices(payload);
        return payload;
    }

    public async Task<Response?> ReloadAndInvalidateAsync(CancellationToken cancellationToken = default)
    {
        var resp = await _client.SendAsync(new Request { Verb = RequestVerb.Reload }, cancellationToken).ConfigureAwait(false);
        InvalidateConfig();
        return resp;
    }

    public void UpdateConfig(ConfigPayload? config)
    {
        lock (_gate) _config = config;
        ConfigChanged?.Invoke(config);
    }

    public void UpdateVoices(VoicesPayload? voices)
    {
        lock (_gate) _voices = voices;
        VoicesChanged?.Invoke(voices);
    }

    public void InvalidateConfig()
    {
        lock (_gate) _config = null;
        ConfigChanged?.Invoke(null);
    }

    public void InvalidateVoices()
    {
        lock (_gate) _voices = null;
        VoicesChanged?.Invoke(null);
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _config = null;
            _voices = null;
        }
        ConfigChanged?.Invoke(null);
        VoicesChanged?.Invoke(null);
    }

    private void OnConnectedChanged(bool connected)
    {
        lock (_gate)
        {
            _connected = connected;
            if (!connected)
            {
                _config = null;
                _voices = null;
                _status = null;
            }
        }
        ConnectionChanged?.Invoke(connected);
        if (!connected)
        {
            ConfigChanged?.Invoke(null);
            VoicesChanged?.Invoke(null);
            StatusChanged?.Invoke(null);
        }
    }

    private void OnSnapshotted(StatusPayload status)
    {
        lock (_gate)
        {
            _connected = true;
            _status = status;
        }
        StatusChanged?.Invoke(status);
    }
}
