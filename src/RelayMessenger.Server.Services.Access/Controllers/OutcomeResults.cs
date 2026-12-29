using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Controllers;

/// <summary>An <see cref="Outcome{T}"/> as the answer of an endpoint.</summary>
internal static class OutcomeResults
{
    public static ActionResult<T> ToActionResult<T>(this Outcome<T> outcome)
    {
        if (outcome.IsOk) return outcome.Value!;
        var problem = ServicesProblems.Problem(outcome.Status, outcome.Code!);
        if (outcome.Side is { } side) ((ProblemDetails)problem.Value!).Extensions[ServicesErrors.SideExtension] = side;
        return problem;
    }
}
