using RelayMessenger.Server.Services.Common.Access;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>Revoke removes the key's leases and purges what only it kept. Approval needs nothing here: the client adds its leases itself.</summary>
public sealed class HistoryAccessSubscriber(IHistoryService history) : IAccessSubscriber
{
    public Task OnApprovedAsync(string key, uint node, CancellationToken ct = default) => Task.CompletedTask;

    public Task OnRevokedAsync(string key, uint node, CancellationToken ct = default) => history.OnRevokedAsync(key, ct);
}
