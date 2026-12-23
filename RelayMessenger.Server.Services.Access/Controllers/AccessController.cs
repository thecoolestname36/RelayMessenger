using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>A proven identity's own trust: an admin, or not.</summary>
[ApiController]
[Authorize(Policy = ServicesAuth.Proven)]
internal sealed class AccessController(ITrustedUsers trusted) : ControllerBase
{
    [HttpGet(ServicesRoutes.AccessMe)]
    public async Task<AccessMeResponse> Me(CancellationToken ct)
        => new(await trusted.GetTrustAsync(User.GetIdentityKey()!, ct) == TrustLevel.Admin ? ServicesAccess.Admin : ServicesAccess.Anonymous);
}
