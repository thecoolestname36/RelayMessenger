namespace RelayMessenger.Server.Services.Common.Access;

/// <summary>
/// A module that reacts to trust changes (registered as one of many <c>IAccessSubscriber</c>s; Access calls each). History:
/// revoke removes the key's leases and purges what only it kept. Push: revoke removes the key's push leases.
/// </summary>
public interface IAccessSubscriber
{
    Task OnApprovedAsync(string key, uint node, CancellationToken ct = default);

    Task OnRevokedAsync(string key, uint node, CancellationToken ct = default);
}
