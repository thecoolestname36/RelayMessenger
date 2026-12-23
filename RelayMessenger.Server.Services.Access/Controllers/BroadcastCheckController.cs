using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Access.Auth;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>
/// The relay's question (docs/approvals-contract.md §3): may this web app's packet be on <c>msh/</c>? A yes puts it on the air. Answered from the
/// saved approvals alone. It is there only with <c>Access:RelayKey</c> set (<see cref="AccessModule"/>).
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = RelayKeyHandler.SchemeName)]
internal sealed class BroadcastCheckController(ApprovalBook book) : ControllerBase
{
    [HttpPost(BroadcastCheck.Route)]
    public async Task<ActionResult<BroadcastAnswer>> Check(BroadcastQuestion question, CancellationToken ct)
        => await book.MayBroadcastAsync(question, ct) is { } allowed
            ? new BroadcastAnswer(allowed)
            : ServicesProblems.Problem(StatusCodes.Status400BadRequest, ServicesErrors.BadRequest);
}
