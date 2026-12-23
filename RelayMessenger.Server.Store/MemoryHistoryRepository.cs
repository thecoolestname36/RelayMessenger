using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Store;

/// <summary>
/// The one place stored history is held (docs/store-plan.md), in memory: a restart empties it and starts a new epoch. Each
/// bucket is a list sorted by relay time (sorted insert: two publishes can arrive swapped). When over
/// <c>maxPackets</c>, or over <see cref="BytesPerPacket"/> for each of them, one packet goes per new one: an unproven one first (the oldest, from the bucket with most unproven),
/// otherwise the oldest of the busiest sender in the biggest bucket, so a quiet conversation is not trimmed because a busy
/// one is busy. One lock; nothing scans all packets (only the buckets, a few hundred, and one bucket's senders).
/// Beside the packets each bucket has its readers' cursors (docs/dm-history-cursors-plan.md §2.2), which a bucket emptied by them
/// keeps and a purge drops, and the times its members joined (docs/conversation-modes-plan.md §7), which only
/// <see cref="ForgetAsync"/> drops. Eviction leaves both.
/// </summary>
public sealed class MemoryHistoryRepository(int maxPackets) : IHistoryRepository
{
    /// <summary>The memory a full store may take, per packet: most packets are some 200 bytes, the largest 4 KB.</summary>
    public const long BytesPerPacket = 1024;

    /// <summary>The most members a bucket remembers. An identity costs nothing to make, and any may join an unencrypted channel.</summary>
    public const int MaxJoined = 10_000;

    private sealed class Entry(StoredPacket packet)
    {
        public readonly StoredPacket Packet = packet;
        public readonly LinkedListNode<Entry> InSender = new(null!);
        public LinkedListNode<Entry>? InUnproven;
    }

    private sealed class Bucket
    {
        public readonly List<Entry> List = new(); // sorted by relay time, equal times in arrival order
        public readonly LinkedList<Entry> Unproven = new();
        public readonly Dictionary<uint, LinkedList<Entry>> Senders = new();
    }

    private readonly object _gate = new();
    private readonly Dictionary<ConversationId, Bucket> _buckets = new();
    private readonly Dictionary<(ConversationId, uint, uint), Entry> _byId = new(); // packets with an id
    private int _total;
    private long _bytes;
    private int _unprovenTotal;
    private long? _epochMs;
    private long? _newestMs; // the highest relay time ever stored, kept when that packet goes
    private readonly Dictionary<ConversationId, Dictionary<string, long>> _cursors = new(); // bucket → reader key → cursor
    private readonly Dictionary<ConversationId, Dictionary<string, long>> _joined = new(); // bucket → member key → when it joined

    public Task<bool> AddAsync(StoredPacket packet, IReadOnlyList<string>? readers = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        lock (_gate)
        {
            _epochMs ??= packet.RelayTimeMs; // no epoch yet: whoever fills this was not told it is new (the store restarted)
            if (readers is { Count: > 0 })
            {
                var cursors = TimesLocked(_cursors, packet.Bucket);
                foreach (var reader in readers) cursors.TryAdd(reader, 0);
            }
            var entry = new Entry(packet);
            if (packet.Id != 0 && !_byId.TryAdd((packet.Bucket, packet.From, packet.Id), entry))
            {
                // The sender's number and id are plain to read, so anybody can send junk under them. It must not keep the real packet out.
                var first = _byId[(packet.Bucket, packet.From, packet.Id)];
                if (first.Packet.Proven || !packet.Proven) return Task.FromResult(false);
                RemoveEntryLocked(packet.Bucket, _buckets[packet.Bucket], first);
                _byId.Add((packet.Bucket, packet.From, packet.Id), entry);
            }
            _newestMs = Math.Max(_newestMs ?? long.MinValue, packet.RelayTimeMs);
            if (!_buckets.TryGetValue(packet.Bucket, out var bucket)) _buckets[packet.Bucket] = bucket = new Bucket();
            entry.InSender.Value = entry;
            bucket.List.Insert(UpperBound(bucket.List, packet.RelayTimeMs), entry);
            if (!bucket.Senders.TryGetValue(packet.From, out var mine)) bucket.Senders[packet.From] = mine = new LinkedList<Entry>();
            mine.AddLast(entry.InSender);
            if (!packet.Proven)
            {
                entry.InUnproven = new LinkedListNode<Entry>(entry);
                bucket.Unproven.AddLast(entry.InUnproven);
                _unprovenTotal++;
            }
            _total++;
            _bytes += packet.Payload.Length;
            while ((_total > maxPackets || _bytes > maxPackets * BytesPerPacket) && RemoveOneLocked()) { }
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

    public Task<int> SetCursorsAsync(string key, IReadOnlyList<CursorMove> moves, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(moves);
        lock (_gate)
        {
            var removed = 0;
            foreach (var move in moves)
            {
                var cursors = TimesLocked(_cursors, move.Bucket);
                var upTo = Math.Max(0, Math.Min(move.UpToMs, _newestMs ?? 0)); // never past what was stored: later stamps are above it
                cursors[key] = Math.Max(cursors.GetValueOrDefault(key), upTo);
                removed += DeleteUnwaitedLocked(move.Bucket, cursors);
            }
            return Task.FromResult(removed);
        }
    }

    public Task<IReadOnlyList<long>> JoinAsync(string key, IReadOnlyList<ConversationId> buckets, long nowMs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(buckets);
        lock (_gate)
        {
            var times = new long[buckets.Count];
            for (var i = 0; i < times.Length; i++)
            {
                var joined = TimesLocked(_joined, buckets[i]);
                if (joined.TryGetValue(key, out times[i])) continue;
                times[i] = Math.Max(nowMs, _newestMs ?? nowMs); // whatever is here already was there before this member
                if (joined.Count < MaxJoined) joined.Add(key, times[i]);
            }
            return Task.FromResult<IReadOnlyList<long>>(times);
        }
    }

    public Task<int> PurgeAsync(ConversationId? bucket, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var removed = 0;
            foreach (var key in bucket is null ? _buckets.Keys.ToList() : [bucket]) removed += DropBucketLocked(key);
            if (bucket is null) _cursors.Clear();
            else _cursors.Remove(bucket);
            return Task.FromResult(removed);
        }
    }

    public Task<int> ForgetAsync(ConversationId bucket, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        lock (_gate)
        {
            _cursors.Remove(bucket);
            _joined.Remove(bucket);
            return Task.FromResult(DropBucketLocked(bucket));
        }
    }

    public Task<HistoryUsage> GetUsageAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var usage = _buckets.Keys.Union(_cursors.Keys).Union(_joined.Keys)
                .Select(id => _buckets.TryGetValue(id, out var b)
                    ? new BucketUsage(id, b.List.Count, b.Unproven.Count, b.List[0].Packet.RelayTimeMs, b.List[^1].Packet.RelayTimeMs)
                    : new BucketUsage(id, 0, 0, null, null))
                .OrderBy(u => u.Bucket.ToString(), StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult(new HistoryUsage(_total, maxPackets, usage));
        }
    }

    public Task<long?> GetNewestRelayTimeAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_newestMs);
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

    private static Dictionary<string, long> TimesLocked(Dictionary<ConversationId, Dictionary<string, long>> all, ConversationId bucket)
    {
        if (!all.TryGetValue(bucket, out var times)) all[bucket] = times = new Dictionary<string, long>(StringComparer.Ordinal);
        return times;
    }

    /// <summary>
    /// Deletes the bucket's packets that no reader waits for. With two readers or more, a packet above the highest cursor is
    /// waited for by a reader that did not send it, so only the list up to that cursor is looked at; a sole reader waits for
    /// nothing it sent itself.
    /// </summary>
    private int DeleteUnwaitedLocked(ConversationId key, Dictionary<string, long> cursors)
    {
        if (!_buckets.TryGetValue(key, out var bucket)) return 0;
        var end = cursors.Count == 1 ? bucket.List.Count : UpperBound(bucket.List, cursors.Values.Max());
        var gone = new HashSet<Entry>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < end; i++)
            if (!IsWaitedFor(bucket.List[i].Packet, cursors)) gone.Add(bucket.List[i]);
        if (gone.Count == 0) return 0;
        foreach (var e in gone)
        {
            var p = e.Packet;
            if (e.InUnproven is not null) { bucket.Unproven.Remove(e.InUnproven); _unprovenTotal--; }
            var senders = bucket.Senders[p.From];
            senders.Remove(e.InSender);
            if (senders.Count == 0) bucket.Senders.Remove(p.From);
            _byId.Remove((key, p.From, p.Id));
            _bytes -= p.Payload.Length;
        }
        bucket.List.RemoveAll(gone.Contains);
        _total -= gone.Count;
        if (bucket.List.Count == 0) _buckets.Remove(key);
        return gone.Count;
    }

    /// <summary>A reader other than its sender has not passed it yet.</summary>
    private static bool IsWaitedFor(StoredPacket p, Dictionary<string, long> cursors)
    {
        foreach (var (reader, cursor) in cursors)
            if (cursor < p.RelayTimeMs && !string.Equals(reader, p.SenderKey, StringComparison.Ordinal)) return true;
        return false;
    }

    private int DropBucketLocked(ConversationId id)
    {
        if (!_buckets.Remove(id, out var bucket)) return 0;
        foreach (var e in bucket.List)
        {
            _byId.Remove((id, e.Packet.From, e.Packet.Id));
            _bytes -= e.Packet.Payload.Length;
        }
        _total -= bucket.List.Count;
        _unprovenTotal -= bucket.Unproven.Count;
        return bucket.List.Count;
    }

    private bool RemoveOneLocked()
    {
        if (_total == 0) return false;
        Bucket? bucket = null;
        ConversationId? key = null;
        Entry victim;
        if (_unprovenTotal > 0)
        {
            var best = -1;
            foreach (var (k, b) in _buckets)
                if (b.Unproven.Count > best) { best = b.Unproven.Count; bucket = b; key = k; }
            victim = bucket!.Unproven.First!.Value;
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
        if (e.InUnproven is not null) { bucket.Unproven.Remove(e.InUnproven); _unprovenTotal--; }
        var list = bucket.Senders[p.From];
        list.Remove(e.InSender);
        if (list.Count == 0) bucket.Senders.Remove(p.From);
        _byId.Remove((key, p.From, p.Id));
        _bytes -= p.Payload.Length;
        _total--;
        if (bucket.List.Count == 0) _buckets.Remove(key);
    }
}
