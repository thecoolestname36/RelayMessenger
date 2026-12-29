using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// History's rules, transport-free: what the controllers call. Conversations come as their text form
/// (<see cref="KeyedConversationId"/>). Sync is where a member gets their stamp for a channel, which every page asks for.
/// </summary>
public interface IHistoryService
{
    /// <summary>
    /// Statuses of the asked conversations the caller is a member of plus every stored message conversation that names the caller's key,
    /// and the epoch, and the caller's own stamp for every channel among them (<see cref="HistoryStamps"/>). The caller becomes a reader of each of those
    /// message conversations (a cursor at 0 unless it has one). 503 before History's first CONNACK.
    /// </summary>
    Task<HistoryResult<HistorySyncResponse>> SyncAsync(HistoryCaller caller, HistorySyncRequest request, CancellationToken ct = default);

    /// <summary>Statuses of the asked conversations the caller is a member of.</summary>
    Task<HistoryResult<HistoryStatusResponse>> StatusAsync(HistoryCaller caller, HistoryStatusRequest request, CancellationToken ct = default);

    /// <summary>
    /// One page of a hole, newest first across the conversations. The caller must be a member of every conversation (the call is
    /// stateless), and gets nothing of a channel from before the time in their stamp for it.
    /// </summary>
    Task<HistoryResult<HistoryPageResponse>> PageAsync(HistoryCaller caller, HistoryPageRequest request, CancellationToken ct = default);

    /// <summary>
    /// The stamp for a link the caller made: from their own word in the channel on (<see cref="WebTopic.Share"/>), which the store has a moment after they
    /// said it. 404 until then.
    /// </summary>
    Task<HistoryResult<HistoryLinkResponse>> LinkAsync(HistoryCaller caller, HistoryLinkRequest request, CancellationToken ct = default);

    /// <summary>
    /// The caller's device has these message conversations up to these relay times: its cursor moves on each stored one's two buckets, and
    /// what every reader has is deleted (docs/dm-history-cursors-plan.md §2.4). The caller must be one of the two keys of every entry.
    /// </summary>
    Task<HistoryResult<bool>> SetCursorsAsync(HistoryCaller caller, HistoryCursorsRequest request, CancellationToken ct = default);

    // ---- Admin (the controller's Admin policy) ----

    Task<HistoryResult<HistoryAdminOverview>> OverviewAsync(CancellationToken ct = default);

    /// <summary>
    /// Deletes the packets of one bucket, as the overview lists it (a message conversation by keys: with the bucket of its two nodes), or
    /// everything. The approvals stand.
    /// </summary>
    Task<HistoryResult<CountResponse>> PurgeAsync(AdminPurgeBody body, CancellationToken ct = default);

    /// <summary>
    /// Deletes what is not approved, if any may be left: from before this process started, or after a deletion the store
    /// did not answer. Does nothing once that is done.
    /// </summary>
    Task TidyAsync(CancellationToken ct = default);
}
