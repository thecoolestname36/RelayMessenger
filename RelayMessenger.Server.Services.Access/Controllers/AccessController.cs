using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>A proven identity's own trust and its access request.</summary>
[ApiController]
[Authorize(Policy = ServicesAuth.Proven)]
internal sealed class AccessController(IAccessService access) : ControllerBase
{
    [HttpGet(ServicesRoutes.AccessMe)]
    public async Task<ActionResult<AccessMeResponse>> Me(CancellationToken ct)
        => await access.MeAsync(User.GetIdentityKey()!, ct);

    [HttpPost(ServicesRoutes.AccessRequests)]
    public async Task<ActionResult<AccessMeResponse>> FileRequest(AccessRequestBody body, CancellationToken ct)
    {
        var outcome = await access.RequestAsync(User.GetIdentityKey()!, User.GetNode()!.Value, body, ct);
        return outcome.IsOk ? outcome.Value! : ServicesProblems.Problem(outcome.Status, outcome.Code!);
    }
}
