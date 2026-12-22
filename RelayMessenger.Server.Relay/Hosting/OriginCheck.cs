namespace RelayMessenger.Server.Relay.Hosting;

/// <summary>
/// Rejects browser WebSocket upgrades on the MQTT endpoint whose <c>Origin</c> is not allowed (403, before MQTTnet sees them).
/// Browsers do not apply CORS to WebSockets, so this is the only browser-side protection. NOTE: non-browser clients can
/// forge the Origin header, so this only stops other websites from using visitors' browsers against the relay; a request
/// without an Origin (not a browser) is let through.
/// </summary>
public sealed class OriginCheckMiddleware(RequestDelegate next, string path, string[] allowedOrigins, ILogger<OriginCheckMiddleware> logger)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (allowedOrigins.Length == 0 || !IsWebSocketUpgrade(context, path)) return next(context);

        var origin = context.Request.Headers.Origin.ToString();
        // No Origin: not a browser (browsers always send one on a WebSocket), e.g. the Meshtastic phone app forwarding a
        // radio. The check only exists to stop other websites using visitors' browsers; such clients could fake it anyway.
        if (string.IsNullOrEmpty(origin) || IsAllowed(origin, allowedOrigins)) return next(context);

        logger.LogInformation("Refused WebSocket upgrade from origin '{Origin}' (not in RelayAuth:Web:AllowedOrigins).", origin);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    // Routing also takes "/msh/" to the MQTT endpoint, so a trailing slash must not skip the check.
    private static bool IsWebSocketUpgrade(HttpContext context, string path)
        => string.Equals(context.Request.Path.Value?.TrimEnd('/'), path, StringComparison.OrdinalIgnoreCase)
           && context.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);

    /// <summary>Case-insensitive exact match, or <c>*.example.com</c> (any subdomain, any scheme/port) against the origin's host.</summary>
    public static bool IsAllowed(string? origin, IEnumerable<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        Uri.TryCreate(origin, UriKind.Absolute, out var uri);
        foreach (var entry in allowed)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            if (string.Equals(entry.TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return true;
            if (uri is not null && entry.StartsWith("*.", StringComparison.Ordinal)
                && uri.Host.EndsWith(entry[1..], StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

public static class OriginCheckExtensions
{
    public static IApplicationBuilder UseWebOriginCheck(this IApplicationBuilder app, string path, string[] allowedOrigins)
        => app.UseMiddleware<OriginCheckMiddleware>(path, allowedOrigins);
}
