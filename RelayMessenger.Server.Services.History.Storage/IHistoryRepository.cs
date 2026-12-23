using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>
/// Where History keeps packets (docs/relay-services-plan.md, storage rules): in the store, which holds them, and which Relay Services
/// reaches through <see cref="Remote.RemoteHistoryRepository"/>. Query-shaped and async so a disk store can replace the memory one; the
/// same contract tests run against every implementation. Eviction when full stays inside the repository. It never decides who may read:
/// History's service does. An implementation that cannot reach its packets throws <see cref="StoreUnavailableException"/>.
/// </summary>
public interface IHistoryRepository
{
    /// <summary>
    /// Stores the packet unless its bucket already holds <c>(From, Id)</c> (id 0 is never a duplicate). False when it was a duplicate.
    /// A proven packet takes the place of an unproven one with its number and id.
    /// Each of <paramref name="readers"/> (public identity keys, base64) that is not yet a reader of the bucket becomes one with
    /// cursor 0, duplicate or not. An add deletes nothing.
    /// </summary>
    Task<bool> AddAsync(StoredPacket packet, IReadOnlyList<string>? readers = null, CancellationToken ct = default);

    /// <summary>
    /// Moves <paramref name="key"/>'s cursor on each bucket (a reader with no cursor starts from 0): to
    /// <c>max(cursor, min(UpToMs, newest))</c>, so it never goes back and never passes what was stored. Then every packet of
    /// the bucket that no reader waits for is deleted: a reader waits for a packet above its cursor that it did not send
    /// (<see cref="StoredPacket.SenderKey"/>). Returns how many packets went in all. Cursors are kept apart from the packets: a
    /// bucket with no packets keeps them until it is purged.
    /// </summary>
    Task<int> SetCursorsAsync(string key, IReadOnlyList<CursorMove> moves, CancellationToken ct = default);

    /// <summary>
    /// When <paramref name="key"/> (a member's public identity key, base64) joined each of these buckets, in relay time and in their
    /// order: a page for that member starts after it (docs/conversation-modes-plan.md §7). Who is not known in a bucket yet joins it
    /// now, at <paramref name="nowMs"/> or at the newest time stored so far, whichever is later, so nothing that is there already is
    /// theirs. The time then stays until the bucket is forgotten. A bucket remembers a limited number of members: past it a new one is
    /// not remembered and joins anew at every call.
    /// </summary>
    Task<IReadOnlyList<long>> JoinAsync(string key, IReadOnlyList<ConversationId> buckets, long nowMs, CancellationToken ct = default);

    /// <summary>
    /// The packets of these buckets, each strictly after its <see cref="PageSource.AfterMs"/> and at or before
    /// <paramref name="beforeMs"/> (null = no upper bound), newest first across the buckets, at most <paramref name="limit"/>.
    /// </summary>
    Task<PageResult> GetPageAsync(IReadOnlyList<PageSource> sources, long? beforeMs, int limit, CancellationToken ct = default);

    /// <summary>
    /// Deletes the packets and cursors of one bucket, or of all (null). Who joined it, and when, stays: they are members still. Returns
    /// how many packets went.
    /// </summary>
    Task<int> PurgeAsync(ConversationId? bucket, CancellationToken ct = default);

    /// <summary>Deletes everything of a bucket, the joined times too: its conversation is stored no longer. Returns how many packets went.</summary>
    Task<int> ForgetAsync(ConversationId bucket, CancellationToken ct = default);

    Task<HistoryUsage> GetUsageAsync(CancellationToken ct = default);

    /// <summary>
    /// The highest relay time ever stored here, or null when nothing was: remembered apart from the packets, so deleting the
    /// newest packet never lets a later one be stamped at or below a cursor.
    /// </summary>
    Task<long?> GetNewestRelayTimeAsync(CancellationToken ct = default);

    /// <summary>
    /// The epoch, in relay time: nothing older than it exists here. It is the first <paramref name="candidateMs"/> ever
    /// given, or the relay time of the first packet stored if that came first, and it lasts as long as the packets'
    /// memory does (a restart of whatever holds them starts a new one).
    /// </summary>
    Task<long> GetOrSetEpochAsync(long candidateMs, CancellationToken ct = default);
}
