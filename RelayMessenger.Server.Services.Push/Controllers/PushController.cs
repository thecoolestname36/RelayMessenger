using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Controllers;

/// <summary>Browser registration: VAPID key, subscribe, unsubscribe, check. Binds, authorises, calls a service, maps the result.</summary>
[ApiController]
public sealed class PushController(Vapid vapid, ISubscriptionService subscriptions) : ControllerBase
{
    [HttpGet(ServicesRoutes.PushVapid)]
    [AllowAnonymous]
    public ActionResult<VapidResponse> GetVapid() => new VapidResponse(vapid.PublicKey);

    [HttpPost(ServicesRoutes.PushSubscribe)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<IActionResult> Subscribe(PushRegistration body, CancellationToken ct)
        => this.Result(await subscriptions.RegisterAsync(body, User.GetIdentityKey()!, ct));

    [HttpPost(ServicesRoutes.PushUnsubscribe)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<IActionResult> Unsubscribe(PushUnregisterBody body, CancellationToken ct)
    {
        await subscriptions.UnsubscribeAsync(User.GetIdentityKey()!, body.Endpoint, ct);
        return NoContent();
    }

    [HttpPost(ServicesRoutes.PushCheck)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<IActionResult> Check(PushCheckBody body, CancellationToken ct)
        => this.Result(await subscriptions.CheckAsync(body, User.GetIdentityKey()!, ct));
}
