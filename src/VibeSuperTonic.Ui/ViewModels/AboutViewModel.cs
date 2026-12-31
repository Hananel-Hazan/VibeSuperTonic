using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// ViewModel for <see cref="AboutTab"/> managing updates, file hygiene, and
/// serialized update preferences in <c>settings.json</c>.
/// </summary>
public sealed class AboutViewModel : ViewModelBase, IDisposable
{
    private readonly DaemonClient? _client;
    private readonly DaemonStateStore? _store;
    private readonly AsyncOperationGate _gate = new();

    public AboutViewModel(DaemonClient? client)
    {
        _client = client;
        _store = client is not null ? DaemonStateStore.For(client) : null;
    }

    public string? SettingsPath { get; private set; }

    public async Task<(bool Current, JsonObject? Root, UpdateCheckResult? CachedUpdate)> LoadAsync()
    {
        if (_client is null) return (false, null, null);
        var lease = _gate.Begin();
        try
        {
            var configResp = await _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            if (!_gate.IsCurrent(lease.Sequence)) return (false, null, null);

            JsonObject? root = null;
            if (configResp?.Config is { } cfg)
            {
                _store?.UpdateConfig(cfg);
                if (!string.IsNullOrWhiteSpace(cfg.DataDir))
                {
                    SettingsPath = Path.Combine(cfg.DataDir, "settings.json");
                    try { root = await SettingsStore.ReadAsync(SettingsPath, lease.Token); }
                    catch { root = null; }
                    if (!_gate.IsCurrent(lease.Sequence)) return (false, null, null);
                }
            }

            var cached = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Text = "cached" }, lease.Token);
            if (!_gate.IsCurrent(lease.Sequence)) return (false, null, null);

            return (true, root, cached?.Update);
        }
        catch (OperationCanceledException)
        {
            return (false, null, null);
        }
    }

    public async Task SaveOptionsAsync(Func<JsonObject, bool> mutate)
    {
        if (_client is null || string.IsNullOrWhiteSpace(SettingsPath)) return;
        await SettingsStore.UpdateAsync(SettingsPath, mutate);
        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        _store?.InvalidateConfig();
    }

    public void Dispose() => _gate.Dispose();
}
