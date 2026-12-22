using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>A repository in another process: while <see cref="Down"/>, every call fails as the remote one does.</summary>
internal sealed class FlakyRepository(IHistoryRepository inner) : IHistoryRepository
{
    public bool Down { get; set; }

    /// <summary>How often a page was read, to show that one request reads the store once.</summary>
    public int PageReads { get; private set; }

    private IHistoryRepository Inner => Down ? throw new StoreUnavailableException("The store cannot be reached.") : inner;

    public async Task<bool> AddAsync(StoredPacket packet, IReadOnlyList<string>? readers = null, CancellationToken ct = default) => await Inner.AddAsync(packet, readers, ct);
    public async Task<int> SetCursorsAsync(string key, IReadOnlyList<CursorMove> moves, CancellationToken ct = default) => await Inner.SetCursorsAsync(key, moves, ct);
    public async Task<PageResult> GetPageAsync(IReadOnlyList<PageSource> sources, long? beforeMs, int limit, CancellationToken ct = default)
    {
        PageReads++;
        return await Inner.GetPageAsync(sources, beforeMs, limit, ct);
    }
    public async Task<int> PurgeAsync(ConversationId? bucket, CancellationToken ct = default) => await Inner.PurgeAsync(bucket, ct);
    public async Task<HistoryUsage> GetUsageAsync(CancellationToken ct = default) => await Inner.GetUsageAsync(ct);
    public async Task<long?> GetNewestRelayTimeAsync(CancellationToken ct = default) => await Inner.GetNewestRelayTimeAsync(ct);
    public async Task<long> GetOrSetEpochAsync(long candidateMs, CancellationToken ct = default) => await Inner.GetOrSetEpochAsync(candidateMs, ct);
}
