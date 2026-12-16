using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Controllers;

/// <summary>Maps a service's <see cref="PushFailure"/> to an RFC 9457 <c>ProblemDetails</c> with the <c>code</c> extension.</summary>
public static class PushProblems
{
    public static ObjectResult ProblemFor(this ControllerBase controller, PushFailure failure)
    {
        var details = new ProblemDetails { Status = failure.Status, Title = failure.Code, Detail = failure.Detail };
        details.Extensions[ServicesErrors.CodeExtension] = failure.Code;
        var result = new ObjectResult(details) { StatusCode = failure.Status };
        result.ContentTypes.Add("application/problem+json");
        return result;
    }

    public static IActionResult Result<T>(this ControllerBase controller, PushResult<T> result)
        => result.Failure is { } failure ? controller.ProblemFor(failure) : controller.Ok(result.Value);
}
