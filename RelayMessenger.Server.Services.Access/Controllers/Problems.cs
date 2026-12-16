using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>An RFC 9457 ProblemDetails carrying a <see cref="ServicesErrors"/> code.</summary>
internal static class Problems
{
    public static ObjectResult Result(int status, string code)
    {
        var details = new ProblemDetails { Status = status };
        details.Extensions[ServicesErrors.CodeExtension] = code;
        return new ObjectResult(details) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}
