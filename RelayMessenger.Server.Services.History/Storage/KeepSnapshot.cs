using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>
/// An immutable view of what is kept and leased, with the lookups the rules need. A store hands out a new one after every
/// change, so readers (the ingest path asks for every packet) never lock. Stored = kept or leased.
/// </summary>
public sealed class KeepSnapshot
{
    public static readonly KeepSnapshot Empty = new([], []);

    private readonly HashSet<KeyedConversationId> _stored = [];
    private readonly HashSet<ConversationId> _storedBuckets = [];
    private readonly HashSet<KeyedConversationId> _kept = [];
    private readonly Dictionary<string, int> _leaseCounts = [];
    private readonly HashSet<(KeyedConversationId, string)> _leaseKeys = [];

    public KeepSnapshot(IReadOnlyList<KeptChannel> kept, IReadOnlyList<Lease> leases)
    {
        Kept = kept;
        Leases = leases;
        foreach (var k in kept) { _kept.Add(k.Conversation); Index(k.Conversation); }
        foreach (var l in leases)
        {
            _leaseKeys.Add((l.Conversation, l.OwnerKey));
            _leaseCounts[l.OwnerKey] = _leaseCounts.GetValueOrDefault(l.OwnerKey) + 1;
            Index(l.Conversation);
        }
    }

    // A stored DM owns its key-pair bucket and the node-pair bucket of its two keys (where a radio's packets of it are filed).
    private void Index(KeyedConversationId c)
    {
        _stored.Add(c);
        _storedBuckets.Add(c.Bucket);
        if (c.Bucket.NodeBucket is { } nodes) _storedBuckets.Add(nodes);
    }

    /// <summary>Kept channels, oldest first.</summary>
    public IReadOnlyList<KeptChannel> Kept { get; }

    public IReadOnlyList<Lease> Leases { get; }

    /// <summary>An admin keeps this channel (exact name, hash and key id).</summary>
    public bool IsKept(KeyedConversationId c) => _kept.Contains(c);

    /// <summary>Kept, or at least one lease: packets of this exact conversation are stored.</summary>
    public bool IsStored(KeyedConversationId c) => _stored.Contains(c);

    /// <summary>Any conversation owns this bucket (any key id of a channel, or a DM's key pair or node pair): ingest keeps the packet.</summary>
    public bool IsBucketStored(ConversationId bucket) => _storedBuckets.Contains(bucket);

    public bool HasLease(KeyedConversationId c, string ownerKey) => _leaseKeys.Contains((c, ownerKey));

    public int LeaseCount(string ownerKey) => _leaseCounts.GetValueOrDefault(ownerKey);

    /// <summary>The conversations this owner leases, sorted by text.</summary>
    public IReadOnlyList<KeyedConversationId> LeasesOf(string ownerKey)
        => Leases.Where(l => l.OwnerKey == ownerKey).Select(l => l.Conversation).OrderBy(c => c.ToString(), StringComparer.Ordinal).ToArray();

    /// <summary>Every stored DM that names <paramref name="key"/> (32 bytes; distinct, sorted by text).</summary>
    public IReadOnlyList<KeyedConversationId> StoredDirects(ReadOnlySpan<byte> key)
    {
        var found = new List<KeyedConversationId>();
        foreach (var c in _stored) if (c.IncludesKey(key)) found.Add(c);
        return found.OrderBy(c => c.ToString(), StringComparer.Ordinal).ToArray();
    }

    /// <summary>Every stored conversation that owns this bucket (a DM owns its key pair and its node pair).</summary>
    public IReadOnlyList<KeyedConversationId> StoredIn(ConversationId bucket)
        => _stored.Where(c => c.Bucket == bucket || c.Bucket.NodeBucket == bucket).ToArray();

    /// <summary>
    /// True when another key id already keeps this channel's <c>(name, hash)</c> (a keep or a lease): one key per bucket,
    /// so the new keep is refused with <see cref="ServicesErrors.NameTaken"/>. Never true for a DM.
    /// </summary>
    public bool IsBucketTakenByAnotherKey(KeyedConversationId c)
        => !c.IsDirect && _stored.Any(s => s.Bucket == c.Bucket && s.KeyId != c.KeyId);
}
