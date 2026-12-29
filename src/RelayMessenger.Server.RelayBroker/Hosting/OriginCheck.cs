using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.Hosting;

/// <summary>
/// Rejects browser requests to the MQTT endpoint whose <c>Origin</c> is not allowed (403, before MQTTnet sees them).
/// Browsers do not apply CORS to WebSockets, so this is the only browser-side protection. NOTE: non-browser clients can
/// forge the Origin header, so this only stops other websites from using visitors' browsers against the relay; a request
/// without an Origin (not a browser) is let through.
/// </summary>
public sealed class OriginCheckMiddleware(RequestDelegate next, string path, string[] allowedOrigins, ILogger<OriginCheckMiddleware> logger)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (allowedOrigins.Length == 0 || !IsMqttPath(context.Request.Path)) return next(context);

        var origin = context.Request.Headers.Origin.ToString();
        // No Origin: not a browser (browsers always send one on a WebSocket), e.g. the Meshtastic phone app forwarding a
        // radio. The check only exists to stop other websites using visitors' browsers; such clients could fake it anyway.
        if (string.IsNullOrEmpty(origin) || OriginRule.IsAllowed(origin, allowedOrigins)) return next(context);

        logger.LogInformation("Refused a request to {Path} from origin '{Origin}' (not in RelayAuth:Web:AllowedOrigins).", path, origin);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    // Every request, not only one with an Upgrade header: over HTTP/2 a WebSocket has none. Routing also takes "/msh/" there.
    private bool IsMqttPath(PathString requested) => string.Equals(requested.Value?.TrimEnd('/'), path, StringComparison.OrdinalIgnoreCase);
}

public static class OriginCheckExtensions
{
    public static IApplicationBuilder UseWebOriginCheck(this IApplicationBuilder app, string path, string[] allowedOrigins)
        => app.UseMiddleware<OriginCheckMiddleware>(path, allowedOrigins);
}
