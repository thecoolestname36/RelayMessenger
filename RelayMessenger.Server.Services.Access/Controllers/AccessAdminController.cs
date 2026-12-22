using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>The admin's access section: list, approve, deny, revoke, clear requests.</summary>
[ApiController]
[Authorize(Policy = ServicesAuth.Admin)]
internal sealed class AccessAdminController(IAccessService access) : ControllerBase
{
    [HttpGet(ServicesRoutes.AccessAdmin)]
    public async Task<AccessAdminOverview> Overview(CancellationToken ct) => await access.OverviewAsync(ct);

    [HttpPost(ServicesRoutes.AccessAdminApprove)]
    public async Task<ActionResult<AccessAdminOverview>> Approve(AdminKeyBody body, CancellationToken ct)
        => Map(await access.ApproveAsync(User.GetNode()!.Value, body.Key, ct));

    [HttpPost(ServicesRoutes.AccessAdminDeny)]
    public async Task<ActionResult<AccessAdminOverview>> Deny(AdminKeyBody body, CancellationToken ct)
        => Map(await access.DenyAsync(body.Key, ct));

    [HttpPost(ServicesRoutes.AccessAdminRevoke)]
    public async Task<ActionResult<AccessAdminOverview>> Revoke(AdminKeyBody body, CancellationToken ct)
        => Map(await access.RevokeAsync(body.Key, ct));

    [HttpPost(ServicesRoutes.AccessAdminClearRequests)]
    public async Task<CountResponse> ClearRequests(CancellationToken ct) => new(await access.ClearRequestsAsync(ct));

    private ActionResult<AccessAdminOverview> Map(Outcome<AccessAdminOverview> outcome)
        => outcome.IsOk ? outcome.Value! : ServicesProblems.Problem(outcome.Status, outcome.Code!);
}
