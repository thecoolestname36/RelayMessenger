using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// History's rules, transport-free: what the controllers call. Conversations come as their text form
/// (<see cref="KeyedConversationId"/>). Sync, status and page are where a member joins a channel: at the first of them that names a
/// side of it while its history is approved.
/// </summary>
public interface IHistoryService
{
    /// <summary>
    /// Statuses of the asked conversations the caller is a member of plus every stored message conversation that names the caller's key,
    /// and the epoch. The caller becomes a reader of each of those (a cursor at 0 unless it has one). 503 before History's first CONNACK.
    /// </summary>
    Task<HistoryResult<HistorySyncResponse>> SyncAsync(HistoryCaller caller, HistorySyncRequest request, CancellationToken ct = default);

    /// <summary>Statuses of the asked conversations the caller is a member of. 503 when one is a channel the caller cannot join now: no store, no CONNACK yet.</summary>
    Task<HistoryResult<HistoryStatusResponse>> StatusAsync(HistoryCaller caller, HistoryStatusRequest request, CancellationToken ct = default);

    /// <summary>
    /// One page of a hole, newest first across the conversations. The caller must be a member of every conversation (the call is
    /// stateless), and gets nothing of a channel from before it joined, or from before the link was made that it came with.
    /// </summary>
    Task<HistoryResult<HistoryPageResponse>> PageAsync(HistoryCaller caller, HistoryPageRequest request, CancellationToken ct = default);

    /// <summary>
    /// The caller came with a link that has history (<see cref="HistoryLink"/>): served from when it was made on, unless it is served more
    /// already. Whoever has made a link asks too, to learn that it works.
    /// </summary>
    Task<HistoryResult<bool>> UseLinkAsync(HistoryCaller caller, HistoryLinkRequest request, CancellationToken ct = default);

    /// <summary>
    /// The caller's device has these message conversations up to these relay times: its cursor moves on each stored one's two buckets, and
    /// what every reader has is deleted (docs/dm-history-cursors-plan.md §2.4). The caller must be one of the two keys of every entry.
    /// </summary>
    Task<HistoryResult<bool>> SetCursorsAsync(HistoryCaller caller, HistoryCursorsRequest request, CancellationToken ct = default);

    // ---- Admin (the controller's Admin policy) ----

    Task<HistoryResult<HistoryAdminOverview>> OverviewAsync(CancellationToken ct = default);

    /// <summary>
    /// Deletes the packets of one bucket, as the overview lists it (a message conversation by keys: with the bucket of its two nodes), or
    /// everything. The approvals stand, and so do the times the members joined.
    /// </summary>
    Task<HistoryResult<CountResponse>> PurgeAsync(AdminPurgeBody body, CancellationToken ct = default);

    /// <summary>
    /// Deletes what is not approved, if any may be left: from before this process started, or after a deletion the store
    /// did not answer. Does nothing once that is done.
    /// </summary>
    Task TidyAsync(CancellationToken ct = default);
}
