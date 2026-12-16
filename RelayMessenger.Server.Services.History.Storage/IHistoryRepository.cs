using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>
/// Where History keeps packets (docs/relay-services-plan.md, storage rules). Query-shaped and async so a disk store can
/// replace the memory one; the same contract tests run against every implementation. Eviction when full stays inside the
/// repository. It never decides who may read: History's service does. An implementation that cannot reach its packets
/// throws <see cref="StoreUnavailableException"/>.
/// </summary>
public interface IHistoryRepository
{
    /// <summary>Stores the packet unless its bucket already holds <c>(From, Id)</c> (id 0 is never a duplicate). False when it was a duplicate.</summary>
    Task<bool> AddAsync(StoredPacket packet, CancellationToken ct = default);

    /// <summary>
    /// The packets of these buckets, each strictly after its <see cref="PageSource.AfterMs"/> and at or before
    /// <paramref name="beforeMs"/> (null = no upper bound), newest first across the buckets, at most <paramref name="limit"/>.
    /// </summary>
    Task<PageResult> GetPageAsync(IReadOnlyList<PageSource> sources, long? beforeMs, int limit, CancellationToken ct = default);

    /// <summary>Deletes one bucket, or everything (null). Returns how many packets went.</summary>
    Task<int> PurgeAsync(ConversationId? bucket, CancellationToken ct = default);

    Task<HistoryUsage> GetUsageAsync(CancellationToken ct = default);

    /// <summary>The newest stored relay time, or null when empty.</summary>
    Task<long?> GetNewestRelayTimeAsync(CancellationToken ct = default);

    /// <summary>
    /// The epoch, in relay time: nothing older than it exists here. It is the first <paramref name="candidateMs"/> ever
    /// given, or the relay time of the first packet stored if that came first, and it lasts as long as the packets'
    /// memory does (a restart of whatever holds them starts a new one).
    /// </summary>
    Task<long> GetOrSetEpochAsync(long candidateMs, CancellationToken ct = default);
}
