using RelayMessenger.Server.Services.Common.Access;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>Revoke removes the key's leases and purges what only it kept.</summary>
public sealed class HistoryAccessSubscriber(IHistoryService history) : IAccessSubscriber
{
    public Task OnRevokedAsync(string key, CancellationToken ct = default) => history.OnRevokedAsync(key, ct);
}
