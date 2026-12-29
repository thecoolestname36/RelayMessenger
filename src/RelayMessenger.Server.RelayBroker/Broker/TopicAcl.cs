using System.Text;
using MQTTnet.Packets;
using RelayMessenger.Server.RelayBroker.Access;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>
/// Topic access control for the relay, the one place that decides it. <c>msh/</c> (the Meshtastic namespace) is open to
/// every session for subscribing; a radio may publish anything there, a web session only mesh envelopes
/// (<see cref="MeshTopic"/>), a service account nothing. <c>web/</c> (docs/conversation-modes-plan.md §5.4) is for web sessions that
/// proved their key: a message only where that key stands in the topic, a Direct channel only with its member certificate
/// (<see cref="WebTopic"/> is the only parser, and knows the scopes and kinds). A service account takes exactly its service filters
/// and never publishes; a radio takes nothing there. Everything else (the old <c>relay/</c> request topics included) is refused.
/// Whether an admin has approved what a web app sends on <c>msh/</c> is not decided here (<see cref="IBroadcastApproval"/>).
/// </summary>
public static class TopicAcl
{
    public static bool IsAllowedTopic(string? topic) =>
        !string.IsNullOrWhiteSpace(topic) && topic.StartsWith(MeshTopic.Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this session may publish <paramref name="payloadLength"/> bytes to <paramref name="topic"/>. On <c>msh/</c> at most
    /// <see cref="MeshTopic.MaxPayloadLength"/> bytes, and a web session only an envelope topic: Meshtastic's JSON downlink
    /// (<c>msh/…/2/json/mqtt/…</c>) makes older firmware send the text as its own. On <c>web/</c> only a proven web session, only the
    /// exact form with its own key as <c>from</c>, at most <see cref="WebMessage.MaxPayloadLength"/> bytes, and in a Direct channel
    /// only while it holds that channel (<paramref name="held"/>; without it, none).
    /// </summary>
    public static bool MayPublish(ClientKind kind, RelayIdentity? identity, string? topic, long payloadLength, WebSubscriptions? held = null)
    {
        if (kind == ClientKind.Service || topic is null || !MeshTopic.IsPublishable(topic)) return false;
        if (IsAllowedTopic(topic))
            return payloadLength <= MeshTopic.MaxPayloadLength && (kind == ClientKind.Device || MeshTopic.IsEnvelope(topic));
        return kind == ClientKind.Web && identity is { Proven: true } &&
               WebTopic.TryParse(topic, out var web) && web.From == Convert.ToHexStringLower(identity.PublicKey) &&
               payloadLength <= WebMessage.MaxPayloadLength &&
               (web.IsMessage || (held is not null && held.HoldsChannel(web.Address)));
    }

    /// <summary>
    /// Whether this session may subscribe with <paramref name="filter"/>. On <c>web/</c> a proven web session takes exactly the filters
    /// of its own key (to me, from my other devices) and the filter of a Direct channel whose member certificate for that key is
    /// among the packet's <paramref name="properties"/>; a service account exactly one service filter for each scope and kind. No other
    /// filter, no wildcard in a key's place. Each certificate that is checked counts in <paramref name="held"/>.
    /// </summary>
    public static bool MaySubscribe(ClientKind kind, RelayIdentity? identity, string? filter, WebSubscriptions held, IReadOnlyList<MqttUserProperty>? properties)
    {
        if (IsAllowedTopic(filter)) return true;
        return kind switch
        {
            ClientKind.Web => identity is { Proven: true } &&
                              (filter == WebTopic.ToMeFilter(identity.PublicKey) || filter == WebTopic.FromMeFilter(identity.PublicKey) ||
                               (WebTopic.TryParseChannelFilter(filter, out var channel) && ShowsCertificate(channel, identity.PublicKey, held, properties))),
            ClientKind.Service => WebTopic.IsServiceFilter(filter),
            _ => false,
        };
    }

    /// <summary>True for a topic in the <c>web/</c> namespace, well formed or not.</summary>
    public static bool IsWebNamespace(string? topic) => topic is not null && topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether the packet's <c>member-proof</c> for this channel is the channel's certificate for the session's own proven key. There is
    /// one for each channel, so only the first is looked at. The packet's other proofs belong to its other filters.
    /// </summary>
    private static bool ShowsCertificate(string channelId, byte[] provenKey, WebSubscriptions held, IReadOnlyList<MqttUserProperty>? properties)
    {
        var start = Encoding.ASCII.GetBytes(channelId);
        var proof = properties?.FirstOrDefault(p => p.Name == RelayProtocol.MemberProofProperty && p.ValueBuffer.Span.StartsWith(start));
        return proof is not null && DirectChannel.TryParseMemberProof(Encoding.UTF8.GetString(proof.ValueBuffer.Span), out _, out var certificate)
               && held.TryCountCertificateCheck() && DirectChannel.VerifyMember(channelId, provenKey, certificate);
    }
}
