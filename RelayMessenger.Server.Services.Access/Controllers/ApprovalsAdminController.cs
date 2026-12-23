using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>The admin's inbox and what was answered: approve, deny, take back, forget a no.</summary>
[ApiController]
[Authorize(Policy = ServicesAuth.Admin)]
internal sealed class ApprovalsAdminController(IApprovalService approvals) : ControllerBase
{
    [HttpGet(ServicesRoutes.ApprovalsAdmin)]
    public async Task<ApprovalsOverview> Overview(CancellationToken ct) => await approvals.OverviewAsync(ct);

    [HttpPost(ServicesRoutes.ApprovalsAdminApprove)]
    public async Task<ActionResult<ApprovalsOverview>> Approve(ApprovalBody body, CancellationToken ct)
        => (await approvals.ApproveAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();

    [HttpPost(ServicesRoutes.ApprovalsAdminDeny)]
    public async Task<ActionResult<ApprovalsOverview>> Deny(ApprovalBody body, CancellationToken ct)
        => (await approvals.DenyAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();

    [HttpPost(ServicesRoutes.ApprovalsAdminWithdraw)]
    public async Task<ActionResult<ApprovalsOverview>> Withdraw(ApprovalBody body, CancellationToken ct)
        => (await approvals.TakeBackAsync(User.GetIdentityKey()!, body, ct)).ToActionResult();

    [HttpPost(ServicesRoutes.ApprovalsAdminForget)]
    public async Task<ActionResult<ApprovalsOverview>> Forget(ApprovalBody body, CancellationToken ct)
        => (await approvals.ForgetAsync(body, ct)).ToActionResult();
}
