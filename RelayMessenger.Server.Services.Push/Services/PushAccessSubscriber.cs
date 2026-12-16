using RelayMessenger.Server.Services.Common.Access;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Access tells Push about trust changes: a revoked key's push leases go (a channel left with none stops alerting everyone).</summary>
public sealed class PushAccessSubscriber(IPushLeaseService leases) : IAccessSubscriber
{
    public Task OnApprovedAsync(string key, uint node, CancellationToken ct = default) => Task.CompletedTask;

    public Task OnRevokedAsync(string key, uint node, CancellationToken ct = default) => leases.OnRevokedAsync(key, ct);
}
