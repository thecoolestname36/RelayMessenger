using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Controllers;

/// <summary>What is stored, and deleting it (admin keys only). What is approved for history is Access's.</summary>
[Authorize(Policy = ServicesAuth.Admin)]
internal sealed class HistoryAdminController(IHistoryService history) : HistoryControllerBase
{
    [HttpGet(ServicesRoutes.HistoryAdmin)]
    public async Task<ActionResult<HistoryAdminOverview>> Overview(CancellationToken ct)
        => From(await history.OverviewAsync(ct));

    [HttpPost(ServicesRoutes.HistoryAdminPurge)]
    public async Task<ActionResult<CountResponse>> Purge(AdminPurgeBody body, CancellationToken ct)
        => From(await history.PurgeAsync(body, ct));
}
