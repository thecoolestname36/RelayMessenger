using MQTTnet.Packets;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// The app headers on the relay's two sides (docs/no-server-keys-plan.md §2.4, §2.6). In: of everything a client sent, only
/// the app headers of a proven web session on an envelope topic stay, at most one each, within their longest length, and
/// each on the kind of channel it belongs to. Out: no session but a service account is handed an <c>app-*</c> property.
/// The relay verifies nothing here and keeps no state.
/// </summary>
public static class AppHeaderFilter
{
    private const string PkiChannel = "PKI";

    /// <summary>
    /// The properties a publish keeps: a new list of the accepted app headers when <paramref name="accept"/> is true, else
    /// an empty one. The client's own list is never reused.
    /// </summary>
    public static List<MqttUserProperty> Accepted(IReadOnlyList<MqttUserProperty>? sent, string topic, bool accept)
    {
        var kept = new List<MqttUserProperty>();
        if (!accept || sent is not { Count: > 0 }) return kept;
        var channel = ChannelOf(topic);
        if (channel is null) return kept;
        var pki = string.Equals(channel, PkiChannel, StringComparison.Ordinal);
        var counts = new Dictionary<string, int>(4, StringComparer.Ordinal); // one pass: a name repeated many times costs no more
        foreach (var property in sent)
            if (BelongsOn(property.Name, pki)) counts[property.Name] = counts.GetValueOrDefault(property.Name) + 1;
        foreach (var property in sent)
        {
            if (!BelongsOn(property.Name, pki) || counts[property.Name] != 1) continue; // repeated: every copy goes
            if (property.ValueBuffer.Length > AppHeaders.MaxLengthOf(property.Name)) continue;
            kept.Add(property);
        }
        return kept;
    }

    /// <summary>The list for a receiver: the same list when it has no app header, else a new one without them. Never edits <paramref name="properties"/>.</summary>
    public static List<MqttUserProperty> WithoutAppHeaders(List<MqttUserProperty> properties)
        => properties.Exists(p => AppHeaders.IsAppOwned(p.Name)) ? properties.FindAll(p => !AppHeaders.IsAppOwned(p.Name)) : properties;

    private static bool BelongsOn(string? name, bool pki) => name switch
    {
        AppHeaders.Kind => true,
        AppHeaders.Channel or AppHeaders.Signature => !pki,
        AppHeaders.To => pki,
        _ => false,
    };

    // msh/{region...}/2/e/{channel}/{gateway}
    private static string? ChannelOf(string topic)
    {
        const string marker = "/2/e/";
        var at = topic.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = topic.AsSpan(at + marker.Length);
        var end = rest.IndexOf('/');
        return (end < 0 ? rest : rest[..end]).ToString();
    }
}
