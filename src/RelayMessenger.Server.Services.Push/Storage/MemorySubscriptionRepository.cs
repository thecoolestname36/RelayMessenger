namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>In-memory <see cref="ISubscriptionRepository"/>; <see cref="JsonSubscriptionRepository"/> adds the file.</summary>
/// <param name="maxSubscriptions">The most endpoints of all keys together: identities cost nothing to make, and each change writes the whole file.</param>
public class MemorySubscriptionRepository(int maxSubscriptions = MemorySubscriptionRepository.DefaultMaxSubscriptions) : ISubscriptionRepository
{
    public const int DefaultMaxSubscriptions = 10_000;

    /// <summary>The same registration again is written only when the one kept is older than this: every app start sends it.</summary>
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(1);

    private readonly Lock _gate = new();
    private List<Subscription> _all = []; // never changed in place

    /// <summary>Saves the whole list before a change takes effect; memory has nothing to do.</summary>
    protected virtual void Persist(IReadOnlyList<Subscription> all) { }

    protected void Seed(IEnumerable<Subscription> subscriptions)
    {
        lock (_gate) _all = [.. subscriptions];
    }

    public Task<bool> ReplaceAsync(Subscription subscription, int maxEndpointsPerKey, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_all.Find(s => s.Endpoint == subscription.Endpoint) is { } held && held.SaysTheSameAs(subscription) && subscription.Added - held.Added < RefreshAfter)
                return Task.FromResult(true);
            var next = _all.FindAll(s => s.Endpoint != subscription.Endpoint);
            if (subscription.Channels.Length > 0 || subscription.AllDirects)
            {
                var mine = next.Where(s => s.Key == subscription.Key).OrderBy(s => s.Added).ToArray();
                foreach (var oldest in mine.Take(mine.Length - maxEndpointsPerKey + 1)) next.Remove(oldest);
                if (next.Count >= maxSubscriptions) return Task.FromResult(false);
                next.Add(subscription);
            }
            else if (next.Count == _all.Count) return Task.FromResult(true); // nothing to remove
            Commit(next);
            return Task.FromResult(true);
        }
    }

    public Task RemoveAsync(string key, string endpoint, CancellationToken ct = default) => RemoveAsync(s => s.Key == key && s.Endpoint == endpoint);

    public Task DropEndpointAsync(string endpoint, CancellationToken ct = default) => RemoveAsync(s => s.Endpoint == endpoint);

    private Task RemoveAsync(Predicate<Subscription> gone)
    {
        lock (_gate)
            if (_all.Exists(gone)) Commit(_all.FindAll(s => !gone(s)));
        return Task.CompletedTask;
    }

    private void Commit(List<Subscription> next)
    {
        Persist(next); // first: not saved = not changed, so it can be tried again
        _all = next;
    }

    public Task<IReadOnlyList<Subscription>> GetForChannelAsync(string conversation, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Subscription>>(_all.FindAll(s => s.Channels.Contains(conversation)));
    }

    public Task<IReadOnlyList<Subscription>> GetByKeyAsync(string key, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Subscription>>(_all.FindAll(s => s.Key == key));
    }

    public Task<int> CountAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_all.Count);
    }
}
