using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>
/// Memory-only <see cref="IHistoryRepository"/> (a restart empties it and starts a new epoch; kept conversations survive in
/// History's keep store). Runs inside History, or inside the store process (docs/store-plan.md). Each
/// bucket is a list sorted by relay time (sorted insert: two publishes can arrive swapped). When over
/// <c>maxPackets</c> one packet goes per new one: an untrusted one first (the oldest, from the bucket with most untrusted),
/// otherwise the oldest of the busiest sender in the biggest bucket, so a quiet conversation is not trimmed because a busy
/// one is busy. One lock; nothing scans all packets (only the buckets, a few hundred, and one bucket's senders).
/// </summary>
public sealed class MemoryHistoryRepository(int maxPackets) : IHistoryRepository
{
    private sealed class Entry(StoredPacket packet)
    {
        public readonly StoredPacket Packet = packet;
        public readonly LinkedListNode<Entry> InSender = new(null!);
        public LinkedListNode<Entry>? InUntrusted;
    }

    private sealed class Bucket
    {
        public readonly List<Entry> List = new(); // sorted by relay time, equal times in arrival order
        public readonly LinkedList<Entry> Untrusted = new();
        public readonly Dictionary<uint, LinkedList<Entry>> Senders = new();
    }

    private readonly object _gate = new();
    private readonly Dictionary<ConversationId, Bucket> _buckets = new();
    private readonly HashSet<(ConversationId, uint, uint)> _keys = new();
    private int _total;
    private int _untrustedTotal;
    private long? _epochMs;

    public Task<bool> AddAsync(StoredPacket packet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        lock (_gate)
        {
            _epochMs ??= packet.RelayTimeMs; // no epoch yet: whoever fills this was not told it is new (the store restarted)
            if (packet.Id != 0 && !_keys.Add((packet.Bucket, packet.From, packet.Id))) return Task.FromResult(false);
            if (!_buckets.TryGetValue(packet.Bucket, out var bucket)) _buckets[packet.Bucket] = bucket = new Bucket();
            var entry = new Entry(packet);
            entry.InSender.Value = entry;
            bucket.List.Insert(UpperBound(bucket.List, packet.RelayTimeMs), entry);
            if (!bucket.Senders.TryGetValue(packet.From, out var mine)) bucket.Senders[packet.From] = mine = new LinkedList<Entry>();
            mine.AddLast(entry.InSender);
            if (!packet.Trusted)
            {
                entry.InUntrusted = new LinkedListNode<Entry>(entry);
                bucket.Untrusted.AddLast(entry.InUntrusted);
                _untrustedTotal++;
            }
            _total++;
            while (_total > maxPackets && RemoveOneLocked()) { }
        }
        return Task.FromResult(true);
    }

    public Task<PageResult> GetPageAsync(IReadOnlyList<PageSource> sources, long? beforeMs, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        var found = new List<StoredPacket>();
        lock (_gate)
        {
            foreach (var source in sources.DistinctBy(s => s.Bucket))
            {
                if (!_buckets.TryGetValue(source.Bucket, out var bucket)) continue;
                var start = beforeMs is { } before ? UpperBound(bucket.List, before) : bucket.List.Count; // first index above `before`
                var taken = 0;
                for (var i = start - 1; i >= 0 && taken <= limit; i--)
                {
                    var p = bucket.List[i].Packet;
                    if (p.RelayTimeMs <= source.AfterMs) break;
                    found.Add(p);
                    taken++;
                }
            }
        }
        found.Sort((a, b) => b.RelayTimeMs.CompareTo(a.RelayTimeMs));
        var more = found.Count > limit;
        if (more) found.RemoveRange(limit, found.Count - limit);
        return Task.FromResult(new PageResult(found, more));
    }

    public Task<int> PurgeAsync(ConversationId? bucket, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var removed = 0;
            foreach (var key in bucket is null ? _buckets.Keys.ToList() : [bucket]) removed += DropBucketLocked(key);
            return Task.FromResult(removed);
        }
    }

    public Task<HistoryUsage> GetUsageAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var usage = _buckets
                .Select(b => new BucketUsage(b.Key, b.Value.List.Count, b.Value.Untrusted.Count,
                    b.Value.List[0].Packet.RelayTimeMs, b.Value.List[^1].Packet.RelayTimeMs))
                .OrderBy(u => u.Bucket.ToString(), StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult(new HistoryUsage(_total, maxPackets, usage));
        }
    }

    public Task<long?> GetNewestRelayTimeAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            long? newest = null;
            foreach (var b in _buckets.Values) newest = Math.Max(newest ?? long.MinValue, b.List[^1].Packet.RelayTimeMs);
            return Task.FromResult(newest);
        }
    }

    public Task<long> GetOrSetEpochAsync(long candidateMs, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_epochMs ??= candidateMs);
    }

    /// <summary>The first index whose relay time is greater than <paramref name="ms"/> (equal times sort after the existing ones).</summary>
    private static int UpperBound(List<Entry> list, long ms)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (list[mid].Packet.RelayTimeMs <= ms) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private int DropBucketLocked(ConversationId id)
    {
        if (!_buckets.Remove(id, out var bucket)) return 0;
        foreach (var e in bucket.List) _keys.Remove((id, e.Packet.From, e.Packet.Id));
        _total -= bucket.List.Count;
        _untrustedTotal -= bucket.Untrusted.Count;
        return bucket.List.Count;
    }

    private bool RemoveOneLocked()
    {
        if (_total == 0) return false;
        Bucket? bucket = null;
        ConversationId? key = null;
        Entry victim;
        if (_untrustedTotal > 0)
        {
            var best = -1;
            foreach (var (k, b) in _buckets)
                if (b.Untrusted.Count > best) { best = b.Untrusted.Count; bucket = b; key = k; }
            victim = bucket!.Untrusted.First!.Value;
        }
        else
        {
            var best = -1;
            foreach (var (k, b) in _buckets)
                if (b.List.Count > best) { best = b.List.Count; bucket = b; key = k; }
            LinkedList<Entry>? senderList = null;
            var most = -1;
            foreach (var list in bucket!.Senders.Values)
                if (list.Count > most) { most = list.Count; senderList = list; }
            victim = senderList!.First!.Value;
        }
        RemoveEntryLocked(key!, bucket!, victim);
        return true;
    }

    private void RemoveEntryLocked(ConversationId key, Bucket bucket, Entry e)
    {
        var p = e.Packet;
        var at = UpperBound(bucket.List, p.RelayTimeMs) - 1; // the last entry with this time; equal times are few
        while (at >= 0 && !ReferenceEquals(bucket.List[at], e)) at--;
        if (at >= 0) bucket.List.RemoveAt(at);
        if (e.InUntrusted is not null) { bucket.Untrusted.Remove(e.InUntrusted); _untrustedTotal--; }
        var list = bucket.Senders[p.From];
        list.Remove(e.InSender);
        if (list.Count == 0) bucket.Senders.Remove(p.From);
        _keys.Remove((key, p.From, p.Id));
        _total--;
        if (bucket.List.Count == 0) _buckets.Remove(key);
    }
}
