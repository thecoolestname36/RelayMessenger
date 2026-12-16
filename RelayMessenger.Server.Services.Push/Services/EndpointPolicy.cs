namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>
/// Where a push may be sent: the browser vendors' push services only, plus the origins in <c>Push:ExtraEndpointOrigins</c>
/// (empty by default; for a local regression run's fake push service only). The endpoint is client-supplied, so this is the
/// SSRF guard.
/// </summary>
public static class EndpointPolicy
{
    public static bool IsAllowed([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? endpoint, IReadOnlyCollection<string>? extraOrigins = null)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || endpoint!.Length > 1024) return false;
        if (extraOrigins is { Count: > 0 } && extraOrigins.Any(o => IsOrigin(uri, o))) return true;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        return host == "fcm.googleapis.com" || host.EndsWith(".push.apple.com", StringComparison.Ordinal) || host == "web.push.apple.com" ||
               host.EndsWith(".push.services.mozilla.com", StringComparison.Ordinal) || host.EndsWith(".notify.windows.com", StringComparison.Ordinal);
    }

    /// <summary>The endpoint's scheme, host and port equal the configured origin's exactly (no path, no wildcard).</summary>
    private static bool IsOrigin(Uri endpoint, string origin)
        => Uri.TryCreate(origin, UriKind.Absolute, out var allowed) && allowed.AbsolutePath == "/" &&
           string.Equals(endpoint.Scheme, allowed.Scheme, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(endpoint.IdnHost, allowed.IdnHost, StringComparison.OrdinalIgnoreCase) && endpoint.Port == allowed.Port;
}
