using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// ViewModel for <see cref="ShortcutsTab"/> managing shortcuts state and serialized mode updates.
/// </summary>
public sealed class ShortcutsViewModel : ViewModelBase, IDisposable
{
    private readonly DaemonClient _client;
    private readonly DaemonStateStore _store;
    private readonly AsyncOperationGate _gate = new();

    public ShortcutsViewModel(DaemonClient client)
    {
        _client = client;
        _store = DaemonStateStore.For(client);
    }

    public string? SettingsPath { get; private set; }

    public async Task<(bool Current, bool DaemonOffline, ShortcutsPayload? Payload, string? Error)> RefreshAsync()
    {
        var lease = _gate.Begin();
        try
        {
            var cfg = await _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            if (!_gate.IsCurrent(lease.Sequence)) return (false, false, null, null);
            if (cfg is null) return (true, true, null, null);

            if (cfg.Config is { DataDir: { Length: > 0 } dir })
            {
                _store.UpdateConfig(cfg.Config);
                SettingsPath = Path.Combine(dir, "settings.json");
            }

            var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Shortcuts }, lease.Token);
            if (!_gate.IsCurrent(lease.Sequence)) return (false, false, null, null);
            return (true, false, reply?.Shortcuts, reply?.Error);
        }
        catch (OperationCanceledException)
        {
            return (false, false, null, null);
        }
    }

    public async Task SaveModeAsync(string mode)
    {
        if (string.IsNullOrWhiteSpace(SettingsPath))
            throw new InvalidOperationException("daemon did not report data directory.");

        await SettingsStore.UpdateAsync(SettingsPath, root =>
        {
            SettingsFile.Set(root, SettingsSchema.ShortcutsModeKey, JsonValue.Create(mode));
            return true;
        });

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
        _store.InvalidateConfig();
    }

    public void Dispose() => _gate.Dispose();
}
