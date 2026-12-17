using MQTTnet.Packets;
using MQTTnet.Server;
using RelayMessenger.Server.Relay.Access;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// What the relay tells every subscriber about a publish (docs/relay-services-plan.md section 1). Every client-sent
/// <c>relay-*</c> property is removed first, so what a subscriber reads is the relay's own. On <c>msh/…/2/e/…</c>
/// envelopes it then sets <c>relay-time-ms</c> and <c>relay-src</c>: <c>radio</c> (a logged-in device), <c>web-proven</c>
/// (a web session whose proven key's node equals the envelope's <c>from</c>, plus <c>relay-key</c>) or <c>web</c>.
/// <para>
/// <c>relay-src</c> and <c>relay-key</c> reach every subscriber (public keys are public): MQTTnet cannot change a message
/// per receiver, and a second injected copy would be a second dispatch toward radios. MQTT 3.1.1 receivers (most radios)
/// never see user properties; the payload is untouched. Service accounts cannot publish, so they never get a stamp.
/// </para>
/// <para>
/// A <c>web/</c> message gets <c>relay-time-ms</c>, <c>relay-src: web-proven</c> and <c>relay-key</c> the same way: only a
/// proven session may publish there (<see cref="TopicAcl"/>), under its own key.
/// </para>
/// </summary>
public static class RelayStamp
{
    /// <summary>True for the envelope topics (<c>msh/{region}/2/e/{channel}/{gateway}</c>).</summary>
    public static bool IsEnvelopeTopic(string? topic)
        => topic is not null && topic.StartsWith("msh/", StringComparison.Ordinal) && topic.Contains("/2/e/", StringComparison.Ordinal);

    /// <summary>Removes the relay-owned properties a client sent and, for an envelope topic, adds the relay's.</summary>
    public static void Apply(InterceptingPublishEventArgs args, RelayClock clock)
    {
        var message = args.ApplicationMessage;
        message.UserProperties ??= new List<MqttUserProperty>();
        message.UserProperties.RemoveAll(p => p.Name is not null && p.Name.StartsWith(RelayProperties.Prefix, StringComparison.OrdinalIgnoreCase));
        var kind = ClientKinds.Get(args.SessionItems);
        var identity = RelayIdentities.Get(args.SessionItems);
        if (TopicAcl.IsWebNamespace(message.Topic))
        {
            if (kind != ClientKind.Web || identity is not { Proven: true }) return; // the ACL has refused it already
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Time, clock.Next()));
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Source, RelayProperties.SourceWebProven));
            message.UserProperties.Add(RelayWire.Property(RelayProperties.Key, Convert.ToBase64String(identity.PublicKey)));
            return;
        }
        if (!IsEnvelopeTopic(message.Topic)) return;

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
