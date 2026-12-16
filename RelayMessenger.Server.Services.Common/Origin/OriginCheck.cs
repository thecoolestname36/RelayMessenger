namespace RelayMessenger.Server.Services.Common.Origin;

/// <summary>Which web app origins may call Services (<c>Services:AllowedOrigins</c>).</summary>
internal static class OriginCheck
{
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
