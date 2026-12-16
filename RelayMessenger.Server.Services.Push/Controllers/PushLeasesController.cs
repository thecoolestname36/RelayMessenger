using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Controllers;

/// <summary>Channel push leases. A lease carries the channel's sealed PSK; writes need an approved user.</summary>
[ApiController]
public sealed class PushLeasesController(IPushLeaseService leases) : ControllerBase
{
    [HttpGet(ServicesRoutes.PushLeases)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<LeaseListResponse> List(CancellationToken ct) => new(await leases.ListAsync(User.GetIdentityKey()!, ct));

    [HttpPost(ServicesRoutes.PushLeases)]
    [Authorize(Policy = ServicesAuth.Approved)]
    public async Task<IActionResult> Add(PushLeaseBody body, CancellationToken ct)
        => this.Result(await leases.AddAsync(body, User.GetIdentityKey()!, ct));

    /// <summary>Removes every push lease of the caller.</summary>
    [HttpDelete(ServicesRoutes.PushLeases)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<CountResponse> RemoveMine(CancellationToken ct) => new(await leases.RemoveAllOfAsync(User.GetIdentityKey()!, ct));

    /// <summary>Turns the channel's notifications off for everyone.</summary>
    [HttpDelete(ServicesRoutes.PushLease)]
    [Authorize(Policy = ServicesAuth.Approved)]
    public async Task<IActionResult> Remove(string conversation, CancellationToken ct)
        => this.Result(await leases.RemoveForEveryoneAsync(conversation, User.GetIdentityKey()!, ct));
}
