using Microsoft.Extensions.Options;
using RelayMessenger.Shared;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.History;

/// <summary>One stored packet: the raw, still-encrypted <c>ServiceEnvelope</c> exactly as it was published.</summary>
/// <param name="Trusted">Set once, when the packet arrived, from the delivering session; it decides what is removed first when full.</param>
public sealed record StoredPacket(string Topic, byte[] Payload, DateTime ReceivedUtc, uint From, uint Id, ConversationId Conversation, bool Trusted, bool Background = false);

/// <summary>
/// In-memory store of encrypted mesh packets, one bucket per conversation, for the conversations the relay was asked to
/// keep. The relay has no keys, so it sorts packets only by what is plain on the wire (channel name and hash, sender, id,
/// and for direct messages the two node numbers). It never sends anything; callers decide who may read a bucket.
/// Thread-safe (one lock).
/// </summary>
/// <remarks>
/// <see cref="Add"/> runs inside the broker's publish path, so nothing scans all packets: each bucket keeps a time-ordered
/// list, a list of its untrusted packets and a list per sender, all sharing the same entries, so any packet can be
/// unlinked in O(1). Choosing what to remove only scans the buckets (a few hundred) and one bucket's senders.
/// </remarks>
public sealed class ConversationStore
{
    /// <summary>Largest <see cref="ConversationStatus.Newer"/> reported (an activity dot, not a count).</summary>
    public const int MaxNewer = 999;

    private sealed class Entry(StoredPacket packet)
    {
        public readonly StoredPacket Packet = packet;
        public readonly LinkedListNode<Entry> InAll = new(null!);
        public readonly LinkedListNode<Entry> InSender = new(null!);
        public LinkedListNode<Entry>? InUntrusted;
    }

    private sealed class Bucket
    {
        public readonly LinkedList<Entry> All = new();          // oldest first
        public readonly LinkedList<Entry> Untrusted = new();    // oldest first
        public readonly Dictionary<uint, LinkedList<Entry>> Senders = new();
    }

    private readonly HistoryOptions _options;
    private readonly RelayStateStore _state;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<ConversationId, Bucket> _buckets = new();
    private readonly HashSet<(uint From, uint Id)> _keys = new(); // the same packet via several gateways is stored once
    private int _total;
    private int _untrustedTotal;

    public ConversationStore(IOptions<HistoryOptions> options, RelayStateStore state, TimeProvider? time = null)
    {
        _options = options.Value;
        _state = state;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The configured cap on pending access requests (not yet validated).</summary>
    public int ConfiguredMaxAccessRequests => _options.MaxAccessRequests;

    /// <summary>The state file behind this store (kept channels, approvals, leases).</summary>
    public RelayStateStore State => _state;

    /// <summary>Raised (outside the lock) when a conversation's stored state, kept flag or leases changed (keep, unkeep, purge, lease changes).</summary>
    public event Action<ConversationId>? StatusChanged;

    /// <summary>The server's clock, which is also the clock clients' sync cursors are expressed in.</summary>
    public DateTime NowUtc => _time.GetUtcNow().UtcDateTime;

    private long _lastStampMs;

    /// <summary>
    /// The relay time to give a packet arriving now: whole milliseconds (the unit clients see, in <c>relay-time-ms</c>,
    /// seen times and paging bounds) and strictly increasing, so no two packets share a time. Clients page and compare
    /// with strict before/after on these values; a sub-millisecond remainder would make the newest packet always look
    /// "newer" than the seen time saved from it, and a shared millisecond would let paging skip packets.
    /// </summary>
    public DateTime NextStamp()
    {
        var ms = new DateTimeOffset(NowUtc).ToUnixTimeMilliseconds();
        long last, next;
        do
        {
            last = Interlocked.Read(ref _lastStampMs);
            next = Math.Max(ms, last + 1);
        } while (Interlocked.CompareExchange(ref _lastStampMs, next, last) != last);
        return DateTimeOffset.FromUnixTimeMilliseconds(next).UtcDateTime;
    }

    /// <summary>
    /// Stores a published packet (the store keeps <paramref name="payload"/>; do not modify it afterwards) when its
    /// conversation is stored, it is readable and it is not a duplicate. When over <see cref="HistoryOptions.MaxPackets"/>
    /// one packet is removed per new one: an untrusted one first (the oldest, from the conversation with most untrusted),
    /// otherwise the oldest of the busiest sender in the biggest conversation, so a quiet conversation is not trimmed
    /// because a busy one is busy.
    /// </summary>
    public bool Add(string topic, byte[] payload, bool trusted, DateTime? receivedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!MeshEnvelope.TryRead(topic, payload, out var conversation, out var from, out var id)) return false;
        var now = receivedUtc ?? NowUtc;

        lock (_gate)
        {
            if (!_state.IsStored(conversation)) return false; // only kept channels and leased conversations are stored
            if (id != 0 && !_keys.Add((from, id))) return false;

            if (!_buckets.TryGetValue(conversation, out var bucket)) _buckets[conversation] = bucket = new Bucket();
            var entry = new Entry(new StoredPacket(topic, payload, now, from, id, conversation, trusted, MeshEnvelope.IsBackground(payload)));
            entry.InAll.Value = entry;
            entry.InSender.Value = entry;
            bucket.All.AddLast(entry.InAll);
            if (!bucket.Senders.TryGetValue(from, out var mine)) bucket.Senders[from] = mine = new LinkedList<Entry>();
            mine.AddLast(entry.InSender);
            if (!trusted)
            {
                entry.InUntrusted = new LinkedListNode<Entry>(entry);
                bucket.Untrusted.AddLast(entry.InUntrusted);
                _untrustedTotal++;
            }
            _total++;

            while (_total > _options.MaxPackets && RemoveOneLocked()) { }
        }
        return true;
    }

    /// <summary>
    /// The newest <paramref name="limit"/> (clamped to 1..<see cref="RelayProtocol.MaxFetchLimit"/>) packets stored after
    /// <paramref name="sinceUtc"/> and before <paramref name="beforeUtc"/>, oldest first. <paramref name="more"/> is true
    /// when older matching packets remain. Walks back from the newest packet, so it costs about what it returns.
    /// </summary>
    public IReadOnlyList<StoredPacket> Fetch(ConversationId id, DateTime? sinceUtc, DateTime? beforeUtc, int limit, out bool more)
    {
        limit = Math.Clamp(limit, 1, RelayProtocol.MaxFetchLimit);
        more = false;
        lock (_gate)
        {
            var result = new List<StoredPacket>();
            if (!_buckets.TryGetValue(id, out var bucket)) return result;
            for (var n = bucket.All.Last; n is not null; n = n.Previous)
            {
                var p = n.Value.Packet;
                if (sinceUtc is { } since && p.ReceivedUtc <= since) break; // everything older is older still
                if (beforeUtc is { } before && p.ReceivedUtc >= before) continue;
                if (result.Count == limit) { more = true; break; }
                result.Add(p);
            }
            result.Reverse();
            return result;
        }
    }

    /// <summary>
    /// What the relay holds for a conversation; <c>Newer</c> counts packets after <paramref name="seenUtc"/> (all when null).
    /// <paramref name="ownerKey"/> (canonical base64, only for a proven identity) decides <c>Mine</c>; the caller supplies the
    /// asker's <paramref name="request"/> state because requests live outside the store. <c>Newer</c> leaves out packets
    /// from <paramref name="ownNode"/> (the asker's own node, only for a proven identity): your own messages are never news
    /// to you, so they never light an activity dot; neither does background traffic (NodeInfo, positions), which is not a message.
    /// </summary>
    public ConversationStatus Status(ConversationId id, DateTime? seenUtc, string? ownerKey = null, string? request = null, uint? ownNode = null)
    {
        var kept = _state.IsKept(id);
        var stored = kept || _state.IsStored(id);
        var mine = ownerKey is not null && _state.HasLease(id, ownerKey);
        lock (_gate)
        {
            var newer = 0;
            long? newest = null;
            if (_buckets.TryGetValue(id, out var bucket))
            {
                if (bucket.All.Last is { } last) newest = ToMs(last.Value.Packet.ReceivedUtc);
                for (var n = bucket.All.Last; n is not null && newer < MaxNewer; n = n.Previous)
                {
                    if (seenUtc is { } seen && n.Value.Packet.ReceivedUtc <= seen) break;
                    if (n.Value.Packet.From != ownNode && !n.Value.Packet.Background) newer++;
                }
            }
            return new ConversationStatus(id.ToString(), stored, kept, newer, newest, mine, request);
        }
    }

    /// <summary>Keeps a channel (history is stored for it until unkept). False when already kept or not a channel.</summary>
    public bool Keep(ConversationId channel, string byNode)
    {
        if (!_state.AddKept(channel, byNode)) return false;
        StatusChanged?.Invoke(channel);
        return true;
    }

    /// <summary>Stops keeping a channel; its packets are deleted at once unless a lease still keeps it. False when it was not kept.</summary>
    public bool Unkeep(ConversationId channel)
    {
        if (!_state.RemoveKept(channel)) return false;
        PurgeIfOrphaned(channel);
        StatusChanged?.Invoke(channel);
        return true;
    }

    /// <summary>Starts a lease for this owner (an approved or admin key, see the request handler). False when it already holds it.</summary>
    public bool AddLease(ConversationId id, string ownerKey)
    {
        if (!_state.AddLease(id, ownerKey)) return false;
        StatusChanged?.Invoke(id);
        return true;
    }

    /// <summary>Withdraws one owner's lease; packets nothing else keeps are deleted at once. False when there was none.</summary>
    public bool RemoveLease(ConversationId id, string ownerKey) => ClearLeases(id, ownerKey) > 0;

    /// <summary>Withdraws every lease of one owner. Returns how many.</summary>
    public int RemoveLeasesOf(string ownerKey) => AfterLeasesRemoved(_state.RemoveLeasesOf(ownerKey));

    /// <summary>Clears one owner's lease on a conversation, or every lease on it (owner null). Returns how many.</summary>
    public int ClearLeases(ConversationId id, string? ownerKey) => AfterLeasesRemoved(_state.RemoveLeases(id, ownerKey));

    private int AfterLeasesRemoved(IReadOnlyList<Lease> removed)
    {
        foreach (var id in removed.Select(l => l.Conversation).Distinct())
        {
            PurgeIfOrphaned(id);
            StatusChanged?.Invoke(id);
        }
        return removed.Count;
    }

    /// <summary>When the last keeper of a conversation goes, its packets go at once.</summary>
    private void PurgeIfOrphaned(ConversationId id)
    {
        if (_state.IsStored(id)) return;
        lock (_gate) DropBucketLocked(id);
    }

    /// <summary>Deletes the packets of one conversation, or of all (null). Returns how many were removed.</summary>
    public int Purge(ConversationId? id)
    {
        var affected = new List<ConversationId>();
        var removed = 0;
        lock (_gate)
        {
            var targets = id is null ? _buckets.Keys.ToList() : new List<ConversationId> { id };
            foreach (var t in targets)
            {
                var n = DropBucketLocked(t);
                if (n > 0) { removed += n; affected.Add(t); }
            }
        }
        foreach (var a in affected) StatusChanged?.Invoke(a);
        return removed;
    }

    /// <summary>The Admin section's data: limits, kept channels, approved identities, leases and what each stored conversation uses (the pending requests live in <see cref="AccessRequests"/>).</summary>
    public AdminOverview Overview()
    {
        var kept = _state.Kept.Select(k => new KeptChannelInfo(k.Conversation.ToString(), k.By, ToMs(k.AtUtc))).ToArray();
        lock (_gate)
        {
            var usage = _buckets
                .Select(b => new ConversationUsage(
                    b.Key.ToString(), b.Value.All.Count, b.Value.Untrusted.Count,
                    b.Value.All.First is { } f ? ToMs(f.Value.Packet.ReceivedUtc) : null,
                    b.Value.All.Last is { } l ? ToMs(l.Value.Packet.ReceivedUtc) : null))
                .OrderBy(u => u.Conversation, StringComparer.Ordinal)
                .ToArray();
            var approved = _state.Approved.Select(a => new ApprovedInfo(a.Key, a.Node, a.Label, a.By, ToMs(a.AtUtc), _state.LeaseCount(a.Key))).ToArray();
            var leases = _state.Leases.Select(l => new LeaseInfo(l.Conversation.ToString(), l.Owner, l.OwnerKey, ToMs(l.AtUtc))).ToArray();
            return new AdminOverview(_options.MaxPackets, _total, kept, usage, null, approved, leases);
        }
    }

    private static long ToMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private int DropBucketLocked(ConversationId id)
    {
        if (!_buckets.Remove(id, out var bucket)) return 0;
        foreach (var e in bucket.All) _keys.Remove((e.Packet.From, e.Packet.Id));
        _total -= bucket.All.Count;
        _untrustedTotal -= bucket.Untrusted.Count;
        return bucket.All.Count;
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
                if (b.All.Count > best) { best = b.All.Count; bucket = b; key = k; }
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
        bucket.All.Remove(e.InAll);
        if (e.InUntrusted is not null) { bucket.Untrusted.Remove(e.InUntrusted); _untrustedTotal--; }
        var list = bucket.Senders[p.From];
        list.Remove(e.InSender);
        if (list.Count == 0) bucket.Senders.Remove(p.From);
        _keys.Remove((p.From, p.Id));
        _total--;
        if (bucket.All.Count == 0) _buckets.Remove(key);
    }
}
