using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Controllers;

/// <summary>The caller's history leases. Adding needs an approved user; listing and removing need only a proven key (a revoked user may still remove).</summary>
public sealed class LeasesController(IHistoryService history) : HistoryControllerBase
{
    [HttpGet(ServicesRoutes.HistoryLeases)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult<LeaseListResponse>> List(CancellationToken ct)
        => From(await history.ListLeasesAsync(Caller, ct));

    [HttpPost(ServicesRoutes.HistoryLeases)]
    [Authorize(Policy = ServicesAuth.Approved)]
    public async Task<ActionResult<HistoryStatus>> Add(LeaseBody body, CancellationToken ct)
        => From(await history.AddLeaseAsync(Caller, body.Conversation, ct));

    [HttpDelete(ServicesRoutes.HistoryLeases)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult<CountResponse>> RemoveAll(CancellationToken ct)
        => From(await history.RemoveAllLeasesAsync(Caller, ct));

    [HttpDelete(ServicesRoutes.HistoryLease)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult<HistoryStatus>> Remove(string conversation, CancellationToken ct)
        => From(await history.RemoveLeaseAsync(Caller, conversation, ct));
}
