using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Server.Services.History.Services;

namespace RelayMessenger.Server.Services.History.Controllers;

/// <summary>What the History controllers share: the caller from the token's claims and RFC 9457 errors with the <c>code</c> extension.</summary>
[ApiController]
internal abstract class HistoryControllerBase : ControllerBase
{
    /// <summary>The proven key of the token (the policies guarantee there is one).</summary>
    protected HistoryCaller Caller => new(User.GetIdentityKey() ?? "");

    protected ActionResult<T> From<T>(HistoryResult<T> result) => result.IsOk ? Ok(result.Value) : Failed(result.Failure);

    /// <summary>204 with no body, or the failure.</summary>
    protected ActionResult NoContentFrom<T>(HistoryResult<T> result) => result.IsOk ? NoContent() : Failed(result.Failure);

    private static ObjectResult Failed(HistoryFailure failure) => ServicesProblems.Problem(failure.Status, failure.Code, failure.Detail);
}
