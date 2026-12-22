using RelayMessenger.Server.Relay.Access;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// Topic access control for the relay, the one place that decides it. <c>msh/</c> (the Meshtastic namespace) is open to
/// every session for subscribing; a radio may publish anything there, a web session only mesh envelopes
/// (<see cref="MeshTopic"/>), a service account nothing. <c>web/</c> (Direct messages,
/// docs/direct-delivery-plan.md) is for web sessions that proved their key, and only where that key stands in the topic
/// (<see cref="WebTopic"/> is the only parser); a service account takes exactly its service filters and never publishes; a radio
/// takes nothing there. Everything else (the old <c>relay/</c> request topics included) is refused.
/// </summary>
public static class TopicAcl
{
    public static bool IsAllowedTopic(string? topic) =>
        !string.IsNullOrWhiteSpace(topic) && topic.StartsWith(MeshTopic.Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this session may publish <paramref name="payloadLength"/> bytes to <paramref name="topic"/>. On <c>msh/</c> at most
    /// <see cref="MeshTopic.MaxPayloadLength"/> bytes, and a web session only an envelope topic: Meshtastic's JSON downlink
    /// (<c>msh/…/2/json/mqtt/…</c>) makes older firmware send the text as its own. On <c>web/</c> only a proven web session, only the
    /// exact form with its own key as <c>from</c>, and at most <see cref="WebMessage.MaxPayloadLength"/> bytes.
    /// </summary>
    public static bool MayPublish(ClientKind kind, RelayIdentity? identity, string? topic, long payloadLength)
    {
        if (kind == ClientKind.Service || topic is null || !MeshTopic.IsPublishable(topic)) return false;
        if (IsAllowedTopic(topic))
            return payloadLength <= MeshTopic.MaxPayloadLength && (kind == ClientKind.Device || MeshTopic.IsEnvelope(topic));
        return kind == ClientKind.Web && identity is { Proven: true } &&
               WebTopic.TryParse(topic, out var web) && web.From == Convert.ToHexStringLower(identity.PublicKey) &&
               payloadLength <= WebMessage.MaxPayloadLength;
    }

    /// <summary>
    /// Whether this session may subscribe with <paramref name="filter"/>. On <c>web/</c> exactly the filters of its own proven
    /// key (to me, from my other devices), or for a service account the four service filters: no other filter, no wildcard
    /// in a key's place.
    /// </summary>
    public static bool MaySubscribe(ClientKind kind, RelayIdentity? identity, string? filter)
    {
        if (IsAllowedTopic(filter)) return true;
        return kind switch
        {
            ClientKind.Web => identity is { Proven: true } &&
                              (filter == WebTopic.ToMeFilter(identity.PublicKey) || filter == WebTopic.FromMeFilter(identity.PublicKey)),
            ClientKind.Service => filter is WebTopic.ServiceTextFilter or WebTopic.ServiceModeFilter or WebTopic.ServiceAckFilter or WebTopic.ServiceReactFilter,
            _ => false,
        };
    }

    /// <summary>True for a topic in the <c>web/</c> namespace, well formed or not.</summary>
    public static bool IsWebNamespace(string? topic) => topic is not null && topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal);
}
