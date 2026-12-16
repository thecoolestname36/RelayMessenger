using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Controllers;

/// <summary>What the History controllers share: the caller from the token's claims and RFC 9457 errors with the <c>code</c> extension.</summary>
[ApiController]
public abstract class HistoryControllerBase : ControllerBase
{
    /// <summary>The proven key and node of the token (the policies guarantee there is one).</summary>
    protected HistoryCaller Caller => new(User.GetIdentityKey() ?? "", User.GetNode() ?? 0);

    protected ActionResult<T> From<T>(HistoryResult<T> result)
    {
        if (result.IsOk) return Ok(result.Value);
        var failure = result.Failure;
        var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, failure.Status, detail: failure.Detail);
        problem.Extensions[ServicesErrors.CodeExtension] = failure.Code;
        return new ObjectResult(problem) { StatusCode = failure.Status };
    }
}
