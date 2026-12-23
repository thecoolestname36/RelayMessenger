using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.Origin;

/// <summary>
/// Refuses a request whose <c>Origin</c> is not in <c>Services:AllowedOrigins</c> with 403, <c>/hub</c> included (CORS alone
/// refuses nothing and does not cover WebSocket upgrades). An empty list refuses every browser. A request without an
/// <c>Origin</c> is not a browser and passes; the header can be forged by non-browser clients, so this only stops other
/// websites using visitors' browsers (as the relay's <c>OriginCheckMiddleware</c>).
/// <para>
/// No browser belongs on <see cref="InternalPath"/>, where one server asks another (<see cref="BroadcastCheck"/>): there every
/// <c>Origin</c> is refused, an allowed one and a preflight too.
/// </para>
/// </summary>
internal sealed class OriginCheckMiddleware(RequestDelegate next, IOptions<ServicesOptions> options, ILogger<OriginCheckMiddleware> log)
{
    /// <summary>Where every route between servers is.</summary>
    private const string InternalPath = "/internal";

    public Task InvokeAsync(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        var isInternal = context.Request.Path.StartsWithSegments(InternalPath);
        if (origin.Length == 0 || (!isInternal && OriginRule.IsAllowed(origin, options.Value.AllowedOrigins))) return next(context);

        if (isInternal) log.LogInformation("Refused a request from origin '{Origin}': no browser may call {Path}.", origin, InternalPath);
        else log.LogInformation("Refused a request from origin '{Origin}' (not in Services:AllowedOrigins).", origin);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
