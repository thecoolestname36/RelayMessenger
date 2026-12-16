namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>The registered browser endpoints (<c>subscriptions.json</c>).</summary>
public interface ISubscriptionRepository
{
    /// <summary>
    /// Replaces the registration of (key, endpoint); one with no channels and no <c>AllDirects</c> removes the endpoint. An
    /// endpoint belongs to one key, so it is taken from every other. False, changing nothing, when the key already has
    /// <paramref name="maxEndpointsPerKey"/> other endpoints.
    /// </summary>
    Task<bool> ReplaceAsync(Subscription subscription, int maxEndpointsPerKey, CancellationToken ct = default);

    Task RemoveAsync(string key, string endpoint, CancellationToken ct = default);

    /// <summary>The push service says this endpoint is gone.</summary>
    Task DropEndpointAsync(string endpoint, CancellationToken ct = default);

    /// <summary>Registrations that hold this conversation among their channels.</summary>
    Task<IReadOnlyList<Subscription>> GetForChannelAsync(string conversation, CancellationToken ct = default);

    /// <summary>Registrations with <c>AllDirects</c> whose key's node is <paramref name="node"/>.</summary>
    Task<IReadOnlyList<Subscription>> GetForDirectsAsync(uint node, CancellationToken ct = default);

    Task<IReadOnlyList<Subscription>> GetByKeyAsync(string key, CancellationToken ct = default);

    Task<int> CountAsync(CancellationToken ct = default);
}
