using MQTTnet.Protocol;
using MQTTnet.Server;
using RelayMessenger.Server.RelayBroker.Access;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>
/// What the relay tells every subscriber about a publish (docs/relay-services-plan.md section 1). Every client-sent
/// property is removed first, so what a subscriber reads is the relay's own. On <c>msh/…/2/e/…</c>
/// envelopes it then sets <c>relay-time-ms</c> and <c>relay-src</c>: <c>radio</c> (a logged-in device), <c>web-proven</c>
/// (a web session whose proven key's node equals the envelope's <c>from</c>, plus <c>relay-key</c>) or <c>web</c>.
/// <para>
/// <c>relay-src</c> and <c>relay-key</c> reach every subscriber (public keys are public). MQTTnet does build one packet per
/// receiver, but the packets share one property list, so the relay changes a receiver's list only by giving that packet a
/// new one (<see cref="AppHeaderFilter"/>, for the app headers); a second injected copy would be a second dispatch toward
/// radios. MQTT 3.1.1 receivers (most radios) never see user properties; the payload is untouched. Service accounts cannot
/// publish, so they never get a stamp.
/// </para>
/// <para>
/// Of everything else a client sent, nothing stays, but the app headers of a proven web session on the topics they belong on
/// (<see cref="AppHeaderFilter.Accepted"/>). A publish is never refused for one.
/// </para>
/// <para>
/// Everything on <c>web/</c>, a message or a Direct channel's, gets <c>relay-time-ms</c>, <c>relay-src: web-proven</c> and
/// <c>relay-key</c> the same way: only a proven session may publish there (<see cref="TopicAcl"/>), under its own key.
/// </para>
/// </summary>
public static class RelayStamp
{
    /// <summary>
    /// Removes everything a client sent besides topic and payload (but its accepted app headers) and, for an envelope topic,
    /// adds the relay's. MQTTnet copies the other publish properties to every receiver as they came, so one that cannot be
    /// encoded again would end every subscriber's connection.
    /// </summary>
    public static void Apply(InterceptingPublishEventArgs args, RelayClock clock)
    {
        var message = args.ApplicationMessage;
        var kind = ClientKinds.Get(args.SessionItems);
        var identity = RelayIdentities.Get(args.SessionItems);
        var fromProvenWeb = kind == ClientKind.Web && identity is { Proven: true };
        message.UserProperties = AppHeaderFilter.Accepted(message.UserProperties, message.Topic, fromProvenWeb);
        message.ContentType = null;
        message.ResponseTopic = null;
        message.CorrelationData = null;
        message.MessageExpiryInterval = 0;
        message.PayloadFormatIndicator = MqttPayloadFormatIndicator.Unspecified;
        if (TopicAcl.IsWebNamespace(message.Topic))
        {
            if (kind != ClientKind.Web || identity is not { Proven: true }) return; // the ACL has refused it already
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Time, clock.Next()));
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Source, RelayProperties.SourceWebProven));
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Key, Convert.ToBase64String(identity.PublicKey)));
            return;
        }
        if (!MeshTopic.IsEnvelope(message.Topic)) return;

        message.UserProperties.Add(RelayWire.Property(RelayProperties.Time, clock.Next()));
        if (kind == ClientKind.Device)
        {
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Source, RelayProperties.SourceRadio));
            return;
        }

        if (identity is { Proven: true } &&
            MeshEnvelope.TryReadHeader(message.Topic, System.Buffers.BuffersExtensions.ToArray(message.Payload), out var header) &&
            header.From == identity.Node)
        {
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Source, RelayProperties.SourceWebProven));
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Key, Convert.ToBase64String(identity.PublicKey)));
            return;
        }
        message.UserProperties.Add(RelayWire.Property(RelayProperties.Source, RelayProperties.SourceWeb));
    }
}
