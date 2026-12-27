using MQTTnet.Packets;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// The app headers on the relay's two sides (docs/no-server-keys-plan.md §2.4, §2.6). In: of everything a client sent, only
/// the app headers of a proven web session stay, at most one each, within their longest length, and each on the topics it belongs on:
/// an envelope of a channel or PKI, or a member's word on <c>web/</c> that they made a link (<see cref="WebTopic.Share"/>). Out: no
/// session but a service account is handed an <c>app-*</c> property.
/// The relay verifies nothing here and keeps no state.
/// </summary>
public static class AppHeaderFilter
{
    /// <summary>
    /// The properties a publish keeps: a new list of the accepted app headers when <paramref name="accept"/> is true, else
    /// an empty one. The client's own list is never reused.
    /// </summary>
    public static List<MqttUserProperty> Accepted(IReadOnlyList<MqttUserProperty>? sent, string topic, bool accept)
    {
        var kept = new List<MqttUserProperty>();
        if (!accept || sent is not { Count: > 0 } || PlaceOf(topic) is not { } place) return kept;
        var counts = new Dictionary<string, int>(4, StringComparer.Ordinal); // one pass: a name repeated many times costs no more
        foreach (var property in sent)
            if (BelongsOn(property.Name, place)) counts[property.Name] = counts.GetValueOrDefault(property.Name) + 1;
        foreach (var property in sent)
        {
            if (!BelongsOn(property.Name, place) || counts[property.Name] != 1) continue; // repeated: every copy goes
            if (property.ValueBuffer.Length > AppHeaders.MaxLengthOf(property.Name)) continue;
            kept.Add(property);
        }
        return kept;
    }

    /// <summary>The list for a receiver: the same list when it has no app header, else a new one without them. Never edits <paramref name="properties"/>.</summary>
    public static List<MqttUserProperty> WithoutAppHeaders(List<MqttUserProperty> properties)
        => properties.Exists(p => AppHeaders.IsAppOwned(p.Name)) ? properties.FindAll(p => !AppHeaders.IsAppOwned(p.Name)) : properties;

    private enum Place { Channel, Pki, Share }

    private static Place? PlaceOf(string topic)
        => MeshTopic.TryParse(topic, out var channel) ? channel.SequenceEqual(MeshTopic.PkiChannel) ? Place.Pki : Place.Channel
            : WebTopic.TryParse(topic, out var web) && web.Kind == WebTopic.Share ? Place.Share
            : null;

    private static bool BelongsOn(string? name, Place place) => name switch
    {
        AppHeaders.Kind => place is Place.Channel or Place.Pki,
        AppHeaders.Channel or AppHeaders.Signature => place is Place.Channel,
        AppHeaders.To => place is Place.Pki,
        AppHeaders.Link => place is Place.Share,
        _ => false,
    };
}
