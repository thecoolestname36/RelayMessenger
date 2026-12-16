using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>In-memory <see cref="IPushLeaseRepository"/>; <see cref="JsonPushLeaseRepository"/> adds the file.</summary>
public class MemoryPushLeaseRepository : IPushLeaseRepository
{
    private readonly Lock _gate = new();
    private readonly List<PushLease> _leases = [];
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    /// <summary>Called inside the lock after every change.</summary>
    protected virtual void Persist(IReadOnlyList<PushLease> leases, IReadOnlyDictionary<string, byte[]> keys) { }

    /// <summary>Fills the repository before use (a subclass loading its file).</summary>
    protected void Seed(IEnumerable<PushLease> leases, IEnumerable<ChannelKeyEntry> keys)
    {
        lock (_gate)
        {
            _leases.AddRange(leases);
            foreach (var key in keys) _keys[key.Conversation] = key.Key;
        }
    }

    public Task<bool> AddLeaseAsync(PushLease lease, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_leases.Any(l => l.Conversation == lease.Conversation && l.OwnerKey == lease.OwnerKey)) return Task.FromResult(false);
            _leases.Add(lease);
            Persist(_leases, _keys);
            return Task.FromResult(true);
        }
    }

    public Task<int> CountByOwnerAsync(string ownerKey, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_leases.Count(l => l.OwnerKey == ownerKey));
    }

    public Task<IReadOnlyList<PushLease>> GetByOwnerAsync(string ownerKey, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<PushLease>>([.. _leases.Where(l => l.OwnerKey == ownerKey)]);
    }

    public Task<IReadOnlyList<PushLease>> GetByConversationAsync(string conversation, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<PushLease>>([.. _leases.Where(l => l.Conversation == conversation)]);
    }

    public Task<IReadOnlyList<PushLease>> GetAllAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<PushLease>>([.. _leases]);
    }

    public Task<bool> RemoveLeaseAsync(string conversation, string ownerKey, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var removed = _leases.RemoveAll(l => l.Conversation == conversation && l.OwnerKey == ownerKey) > 0;
            if (removed) Persist(_leases, _keys);
            return Task.FromResult(removed);
        }
    }

    public Task<IReadOnlyList<string>> RemoveByOwnerAsync(string ownerKey, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var conversations = _leases.Where(l => l.OwnerKey == ownerKey).Select(l => l.Conversation).Distinct().ToArray();
            if (conversations.Length > 0)
            {
                _leases.RemoveAll(l => l.OwnerKey == ownerKey);
                Persist(_leases, _keys);
            }
            return Task.FromResult<IReadOnlyList<string>>(conversations);
        }
    }

    public Task<int> RemoveByConversationAsync(string conversation, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var count = _leases.RemoveAll(l => l.Conversation == conversation);
            if (count > 0) Persist(_leases, _keys);
            return Task.FromResult(count);
        }
    }

    public Task<IReadOnlyList<string>> GetLeasedConversationsAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<string>>([.. _leases.Select(l => l.Conversation).Distinct()]);
    }

    public Task SetKeyAsync(string conversation, byte[] key, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _keys[conversation] = [.. key];
            Persist(_leases, _keys);
            return Task.CompletedTask;
        }
    }

    public Task<byte[]?> GetKeyAsync(string conversation, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_keys.TryGetValue(conversation, out var key) ? (byte[]?)[.. key] : null);
    }

    public Task<IReadOnlyList<ChannelKeyEntry>> GetKeysByNameAsync(string name, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var found = new List<ChannelKeyEntry>();
            foreach (var (conversation, key) in _keys)
                if (KeyedConversationId.TryParse(conversation, out var id) && !id.IsDirect && id.ChannelName == name)
                    found.Add(new ChannelKeyEntry(conversation, [.. key]));
            return Task.FromResult<IReadOnlyList<ChannelKeyEntry>>(found);
        }
    }

    public Task<bool> RemoveKeyAsync(string conversation, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var removed = _keys.Remove(conversation);
            if (removed) Persist(_leases, _keys);
            return Task.FromResult(removed);
        }
    }
}
