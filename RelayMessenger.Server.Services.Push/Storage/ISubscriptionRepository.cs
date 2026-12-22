namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>The registered browser endpoints (<c>subscriptions.json</c>).</summary>
public interface ISubscriptionRepository
{
    /// <summary>
    /// Replaces the registration of (key, endpoint); one with no channels and no <c>AllDirects</c> removes the endpoint. An
    /// endpoint belongs to one key, so it is taken from every other. When the key then has more than
    /// <paramref name="maxEndpointsPerKey"/>, the one registered longest ago goes: apps register again at every start, so that
    /// browser is most likely gone. False, changing nothing, when there is no room for a new endpoint at all.
    /// </summary>
    Task<bool> ReplaceAsync(Subscription subscription, int maxEndpointsPerKey, CancellationToken ct = default);

    Task RemoveAsync(string key, string endpoint, CancellationToken ct = default);

    /// <summary>The push service says this endpoint is gone.</summary>
    Task DropEndpointAsync(string endpoint, CancellationToken ct = default);

    /// <summary>Registrations that hold this conversation among their channels.</summary>
    Task<IReadOnlyList<Subscription>> GetForChannelAsync(string conversation, CancellationToken ct = default);

    Task<IReadOnlyList<Subscription>> GetByKeyAsync(string key, CancellationToken ct = default);

    Task<int> CountAsync(CancellationToken ct = default);
}
