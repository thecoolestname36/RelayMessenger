namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>In-memory <see cref="ISubscriptionRepository"/>; <see cref="JsonSubscriptionRepository"/> adds the file.</summary>
public class MemorySubscriptionRepository : ISubscriptionRepository
{
    private readonly Lock _gate = new();
    private readonly List<Subscription> _all = [];

    protected virtual void Persist(IReadOnlyList<Subscription> all) { }

    protected void Seed(IEnumerable<Subscription> subscriptions)
    {
        lock (_gate) _all.AddRange(subscriptions);
    }

    public Task<bool> ReplaceAsync(Subscription subscription, int maxEndpointsPerKey, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var keep = subscription.Channels.Length > 0 || subscription.AllDirects;
            if (keep && _all.Count(s => s.Key == subscription.Key && s.Endpoint != subscription.Endpoint) >= maxEndpointsPerKey)
                return Task.FromResult(false);
            var removed = _all.RemoveAll(s => s.Endpoint == subscription.Endpoint);
            if (keep) _all.Add(subscription);
            else if (removed == 0) return Task.FromResult(true);
            Persist(_all);
            return Task.FromResult(true);
        }
    }

    public Task RemoveAsync(string key, string endpoint, CancellationToken ct = default)
    {
        lock (_gate) if (_all.RemoveAll(s => s.Key == key && s.Endpoint == endpoint) > 0) Persist(_all);
        return Task.CompletedTask;
    }

    public Task DropEndpointAsync(string endpoint, CancellationToken ct = default)
    {
        lock (_gate) if (_all.RemoveAll(s => s.Endpoint == endpoint) > 0) Persist(_all);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Subscription>> GetForChannelAsync(string conversation, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Subscription>>([.. _all.Where(s => s.Channels.Any(c => c.Conversation == conversation))]);
    }

    public Task<IReadOnlyList<Subscription>> GetForDirectsAsync(uint node, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Subscription>>([.. _all.Where(s => s.AllDirects && s.Node() == node)]);
    }

    public Task<IReadOnlyList<Subscription>> GetByKeyAsync(string key, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Subscription>>([.. _all.Where(s => s.Key == key)]);
    }

    public Task<int> CountAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_all.Count);
    }
}
