using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// ViewModel for <see cref="StatusTab"/> managing daemon status/config/voices queries.
/// </summary>
public sealed class StatusViewModel : ViewModelBase, IDisposable
{
    private readonly DaemonClient _client;
    private readonly DaemonStateStore _store;
    private readonly AsyncOperationGate _gate = new();

    public StatusViewModel(DaemonClient client)
    {
        _client = client;
        _store = DaemonStateStore.For(client);
    }

    public async Task<(bool StillCurrent, StatusPayload? Status, ConfigPayload? Config, VoicesPayload? Voices)> FetchSnapshotAsync()
    {
        var lease = _gate.Begin();
        try
        {
            var status = await _client.SendAsync(new Request { Verb = RequestVerb.Status }, lease.Token);
            if (!_gate.IsCurrent(lease.Sequence)) return (false, null, null, null);

            if (status?.Status is not { } s)
                return (true, null, null, null);

            var configTask = _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            var voicesTask = _client.SendAsync(new Request { Verb = RequestVerb.Voices }, lease.Token);
            await Task.WhenAll(configTask, voicesTask);
            if (!_gate.IsCurrent(lease.Sequence)) return (false, null, null, null);

            var cfg = configTask.Result?.Config;
            var voices = voicesTask.Result?.Voices;
            if (cfg is not null) _store.UpdateConfig(cfg);
            if (voices is not null) _store.UpdateVoices(voices);
            return (true, s, cfg, voices);
        }
        catch (OperationCanceledException)
        {
            return (false, null, null, null);
        }
    }

    public void Dispose() => _gate.Dispose();
}
