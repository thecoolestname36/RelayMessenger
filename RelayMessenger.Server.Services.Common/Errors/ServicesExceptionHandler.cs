using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Errors;

/// <summary>The one exception handler: a request body over the cap is 413, other bad requests 400, anything else a 500 that logs the exception but never shows it.</summary>
internal sealed class ServicesExceptionHandler(IProblemDetailsService problems, ILogger<ServicesExceptionHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested) return true;

        int status;
        if (exception is BadHttpRequestException bad) status = bad.StatusCode;
        else
        {
            status = StatusCodes.Status500InternalServerError;
            log.LogError(exception, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path.Value);
        }
        context.Response.StatusCode = status;
        var details = new ProblemDetailsContext { HttpContext = context, ProblemDetails = { Status = status } };
        if (ServicesProblems.CodeFor(status) is { } code) details.ProblemDetails.Extensions[ServicesErrors.CodeExtension] = code;
        return await problems.TryWriteAsync(details);
    }
}
