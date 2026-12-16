using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Controllers;

/// <summary>The Admin section's push data. Channel keys are never returned.</summary>
[ApiController]
[Authorize(Policy = ServicesAuth.Admin)]
public sealed class PushAdminController(IPushLeaseService leases) : ControllerBase
{
    [HttpGet(ServicesRoutes.PushAdmin)]
    public Task<PushAdminOverview> Overview(CancellationToken ct) => leases.AdminOverviewAsync(ct);

    [HttpPost(ServicesRoutes.PushAdminClearLease)]
    public async Task<IActionResult> ClearLease(AdminClearLeaseBody body, CancellationToken ct) => this.Result(await leases.AdminClearAsync(body, ct));
}
