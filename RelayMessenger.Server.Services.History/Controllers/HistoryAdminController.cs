using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Controllers;

/// <summary>The Admin section's history operations (admin keys only).</summary>
[Authorize(Policy = ServicesAuth.Admin)]
public sealed class HistoryAdminController(IHistoryService history) : HistoryControllerBase
{
    [HttpGet(ServicesRoutes.HistoryAdmin)]
    public async Task<ActionResult<HistoryAdminOverview>> Overview(CancellationToken ct)
        => From(await history.OverviewAsync(ct));

    [HttpPost(ServicesRoutes.HistoryAdminKeep)]
    public async Task<ActionResult<HistoryStatus>> Keep(AdminConversationBody body, CancellationToken ct)
        => From(await history.KeepAsync(Caller, body.Conversation, ct));

    [HttpPost(ServicesRoutes.HistoryAdminUnkeep)]
    public async Task<ActionResult<HistoryStatus>> Unkeep(AdminConversationBody body, CancellationToken ct)
        => From(await history.UnkeepAsync(Caller, body.Conversation, ct));

    [HttpPost(ServicesRoutes.HistoryAdminPurge)]
    public async Task<ActionResult<CountResponse>> Purge(AdminPurgeBody? body, CancellationToken ct)
        => From(await history.PurgeAsync(body?.Conversation, ct));

    [HttpPost(ServicesRoutes.HistoryAdminClearLease)]
    public async Task<ActionResult<CountResponse>> ClearLease(AdminClearLeaseBody body, CancellationToken ct)
        => From(await history.ClearLeaseAsync(body.Conversation, body.Key, ct));
}
