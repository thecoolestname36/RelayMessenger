using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// History's rules, transport-free: what the controllers call. Conversations come as their text form
/// (<see cref="KeyedConversationId"/>). With <c>History:Enabled</c> false every call answers 503 <c>not-ready</c>.
/// </summary>
public interface IHistoryService
{
    /// <summary>Statuses of the asked conversations plus every stored DM with the caller's node, and the epoch. 503 before History's first CONNACK.</summary>
    Task<HistoryResult<HistorySyncResponse>> SyncAsync(HistoryCaller caller, HistorySyncRequest request, CancellationToken ct = default);

    Task<HistoryResult<HistoryStatusResponse>> StatusAsync(HistoryCaller caller, HistoryStatusRequest request, CancellationToken ct = default);

    /// <summary>One page of a hole, newest first across the conversations. Every conversation is checked here (the call is stateless).</summary>
    Task<HistoryResult<HistoryPageResponse>> PageAsync(HistoryCaller caller, HistoryPageRequest request, CancellationToken ct = default);

    Task<HistoryResult<LeaseListResponse>> ListLeasesAsync(HistoryCaller caller, CancellationToken ct = default);

    /// <summary>Adds the caller's lease (the caller is approved: the controller's policy). 409 for a keyless channel or a name another key keeps.</summary>
    Task<HistoryResult<HistoryStatus>> AddLeaseAsync(HistoryCaller caller, string conversation, CancellationToken ct = default);

    Task<HistoryResult<HistoryStatus>> RemoveLeaseAsync(HistoryCaller caller, string conversation, CancellationToken ct = default);

    Task<HistoryResult<CountResponse>> RemoveAllLeasesAsync(HistoryCaller caller, CancellationToken ct = default);

    // ---- Admin (the controller's Admin policy) ----

    Task<HistoryResult<HistoryAdminOverview>> OverviewAsync(CancellationToken ct = default);

    Task<HistoryResult<HistoryStatus>> KeepAsync(HistoryCaller admin, string conversation, CancellationToken ct = default);

    Task<HistoryResult<HistoryStatus>> UnkeepAsync(HistoryCaller admin, string conversation, CancellationToken ct = default);

    /// <summary>Deletes a conversation's packets (its whole bucket), or everything when null.</summary>
    Task<HistoryResult<CountResponse>> PurgeAsync(string? conversation, CancellationToken ct = default);

    Task<HistoryResult<CountResponse>> ClearLeaseAsync(string conversation, string? key, CancellationToken ct = default);

    /// <summary>A key was revoked: its leases go and what only it kept is purged.</summary>
    Task OnRevokedAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Deletes packets nobody keeps, if any may be left: from before this process started, or after a purge the store
    /// did not answer. Does nothing once that is done.
    /// </summary>
    Task TidyAsync(CancellationToken ct = default);
}
