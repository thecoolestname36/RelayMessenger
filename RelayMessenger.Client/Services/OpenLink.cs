namespace RelayMessenger.Client.Services;

/// <summary>
/// The address a tapped notification opens when no app window exists (<c>service-worker.js</c> calls
/// <c>openWindow('./#open=' + encodeURIComponent(id))</c>): the fragment <c>#open=&lt;conversation id&gt;</c>, with the id
/// as <c>MessageTombstones.ConversationId</c> writes it (<c>c:Name</c> or <c>d:node</c>, which a <c>dm</c> push opens: the sender's thread). Taken out of the address on first
/// render like a channel invite, so a reload does not open it again.
/// </summary>
public static class OpenLink
{
    /// <summary>
    /// The conversation id of the thread with the sender of a <c>dm</c> push (<c>from</c> = <c>!xxxxxxxx</c>): <c>d:&lt;node number&gt;</c>,
    /// as the service worker builds it; null when <paramref name="from"/> is not a node id.
    /// </summary>
    public static string? DirectId(string? from)
        => from is { Length: > 1 and <= 9 } && from[0] == '!' && uint.TryParse(from.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var node)
            ? $"d:{node}"
            : null;

    /// <summary>The fragment parameter that carries the conversation id.</summary>
    public const string Param = "open";

    /// <summary>
    /// Takes <c>open=&lt;id&gt;</c> out of the fragment of <paramref name="uri"/>. <paramref name="clean"/> is the address
    /// without it (other fragment parameters and the query are kept); it is <paramref name="uri"/> itself when nothing was taken.
    /// An empty value is not a link and is left alone.
    /// </summary>
    public static bool TryTake(string uri, out string id, out string clean)
    {
        id = string.Empty;
        clean = uri;
        if (string.IsNullOrEmpty(uri)) return false;

        var hash = uri.IndexOf('#');
        if (hash < 0) return false;
        var fragment = uri[(hash + 1)..];
        if (fragment.Length == 0) return false;

        var parts = fragment.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            var key = eq >= 0 ? parts[i][..eq] : parts[i];
            if (!string.Equals(key, Param, StringComparison.OrdinalIgnoreCase)) continue;

            var value = Uri.UnescapeDataString(eq >= 0 ? parts[i][(eq + 1)..] : string.Empty);
            if (value.Length == 0) return false;

            id = value;
            var rest = string.Join('&', parts.Where((_, j) => j != i));
            clean = uri[..hash] + (rest.Length > 0 ? "#" + rest : string.Empty);
            return true;
        }
        return false;
    }
}
