using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Controllers;

/// <summary>The Admin section's push data: how many devices are registered.</summary>
[ApiController]
[Authorize(Policy = ServicesAuth.Admin)]
internal sealed class PushAdminController(ISubscriptionRepository subscriptions) : ControllerBase
{
    [HttpGet(ServicesRoutes.PushAdmin)]
    public async Task<PushAdminOverview> Overview(CancellationToken ct) => new(await subscriptions.CountAsync(ct));
}
