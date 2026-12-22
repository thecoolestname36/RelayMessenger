namespace RelayMessenger.Server.Services.Common.Access;

/// <summary>
/// A module that reacts when a key is no longer trusted (registered as one of many <c>IAccessSubscriber</c>s; Access calls each).
/// An approval needs nothing: what a key may do is asked each time. History:
/// revoke removes the key's leases and purges what only it kept.
/// </summary>
public interface IAccessSubscriber
{
    Task OnRevokedAsync(string key, CancellationToken ct = default);
}
