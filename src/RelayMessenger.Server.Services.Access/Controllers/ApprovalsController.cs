using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>What a member does: ask, see how far it is, take the request back, name a channel's other side, end a message's history.</summary>
[ApiController]
[Authorize(Policy = ServicesAuth.Proven)]
internal sealed class ApprovalsController(IApprovalService approvals) : ControllerBase
{
    [HttpPost(ServicesRoutes.ApprovalRequests)]
    public async Task<ActionResult<ApprovalStatus>> Ask(ApprovalRequestBody body, CancellationToken ct)
        => (await approvals.RequestAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();

    [HttpPost(ServicesRoutes.ApprovalSides)]
    public async Task<ActionResult<ApprovalStatus>> NameSides(ApprovalSidesBody body, CancellationToken ct)
        => (await approvals.NameSidesAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();

    [HttpPost(ServicesRoutes.ApprovalStatus)]
    public async Task<ActionResult<ApprovalStatusResponse>> Status(ApprovalStatusRequest body, CancellationToken ct)
        => (await approvals.StatusAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();

    [HttpPost(ServicesRoutes.ApprovalRequestsWithdraw)]
    public async Task<ActionResult<ApprovalStatus>> Withdraw(ApprovalBody body, CancellationToken ct)
        => (await approvals.WithdrawRequestAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();

    [HttpPost(ServicesRoutes.ApprovalEnd)]
    public async Task<ActionResult<ApprovalStatus>> End(ApprovalBody body, CancellationToken ct)
        => (await approvals.EndAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();
}
