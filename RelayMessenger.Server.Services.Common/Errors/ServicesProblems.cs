using Microsoft.AspNetCore.Http;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Errors;

/// <summary>Every error is an RFC 9457 <c>ProblemDetails</c> whose <c>code</c> extension is a <see cref="ServicesErrors"/> value.</summary>
internal static class ServicesProblems
{
    public static IResult Result(int status, string code, string? detail = null)
        => Results.Problem(statusCode: status, detail: detail, extensions: new Dictionary<string, object?> { [ServicesErrors.CodeExtension] = code });

    /// <summary>The code of an error that carries none yet (a framework 404, a 400 from model validation), by status.</summary>
    public static string? CodeFor(int? status) => status switch
    {
        StatusCodes.Status400BadRequest => ServicesErrors.BadRequest,
        StatusCodes.Status401Unauthorized => ServicesErrors.NotProven,
        StatusCodes.Status403Forbidden => ServicesErrors.Forbidden,
        StatusCodes.Status413PayloadTooLarge => ServicesErrors.TooLarge,
        StatusCodes.Status429TooManyRequests => ServicesErrors.Busy,
        StatusCodes.Status503ServiceUnavailable => ServicesErrors.NotReady,
        _ => null,
    };
}
