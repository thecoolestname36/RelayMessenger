using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using RelayMessenger.Shared;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Broker;

namespace RelayMessenger.Server.History;

/// <summary>
/// Connects the conversation store and the relay request handler to a broker's events. Shared by the app and the tests.
/// MUST be attached after <see cref="RelayGuards.Attach"/>: handlers run in registration order and a packet is stored
/// only while <c>ProcessPublish</c> is still true, so a rejected publish is never stored.
/// <para>
/// RADIO SAFETY (fundamental): nothing is ever sent on connect or subscribe. History leaves the store only in answer to
/// a <c>history.stream</c> from a web session (<see cref="RelayRequestHandler"/>, <see cref="HistoryStreamer"/>),
/// straight into that session's queue, QoS 1 for a stream, paced by the client's PUBACKs.
/// Relay requests are never forwarded, and devices may not send them.
/// </para>
/// </summary>
public static class HistoryWiring
{
    public static void Attach(MqttServer server, ConversationStore store, RelayRequestHandler handler, ILogger logger)
    {
        // The store is in memory only, so nothing older than this process exists: the relay epoch (docs/history-sync-plan.md
        // section 4). Taken on the store's clock, the one relay times come from.
        var epochMs = RelayWire.ToUnixMs(store.NowUtc);

        // MQTT 5 clients learn the server clock and the relay epoch from the CONNACK, so their time handling does not depend on their own clock.
        server.ValidatingConnectionAsync += e =>
        {
            if (e.ReasonCode != MqttConnectReasonCode.Success) return Task.CompletedTask; // refused by an earlier guard
            e.ResponseUserProperties ??= new List<MqttUserProperty>();
            e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.ServerTimeProperty, RelayWire.ToUnixMs(store.NowUtc)));
            e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.RelayEpochProperty, epochMs));
            return Task.CompletedTask;
        };

        server.InterceptingPublishAsync += args =>
        {
            var message = args.ApplicationMessage;
            if (!args.ProcessPublish) return Task.CompletedTask; // refused by a guard

            if (message.Topic == RelayProtocol.RequestTopic)
            {
                args.ProcessPublish = false; // a relay request is never forwarded, to anyone
                if (ClientKinds.Get(args.SessionItems) == ClientKind.Device)
                {
                    logger.LogWarning("Dropped a relay request from device {Client}: radios may not use the relay API.", args.ClientId);
                    return Task.CompletedTask;
                }
                handler.Post(server, args.ClientId, args.SessionItems, System.Buffers.BuffersExtensions.ToArray(message.Payload));
                return Task.CompletedTask;
            }

            if (!IsEnvelopeTopic(message.Topic)) return Task.CompletedTask;

            // Keep a copy of every readable mesh envelope of a stored conversation (still encrypted) and stamp it with
            // the relay's time, so clients can order history. MQTT 3.1.1 receivers (Meshtastic devices) never see user
            // properties; the payload is untouched.
            var now = store.NextStamp(); // whole, unique milliseconds: see NextStamp
            var payload = System.Buffers.BuffersExtensions.ToArray(message.Payload);
            MeshEnvelope.TryRead(message.Topic, payload, out _, out var from, out _);
            store.Add(message.Topic, payload, RelayIdentities.IsTrustedSource(args.SessionItems, from), now);
            message.UserProperties ??= new List<MqttUserProperty>();
            message.UserProperties.RemoveAll(p => p.Name is RelayProtocol.RelayTimeProperty or RelayProtocol.ReplayFlagProperty);
            message.UserProperties.Add(RelayWire.Property(RelayProtocol.RelayTimeProperty, RelayWire.ToUnixMs(now)));
            return Task.CompletedTask;
        };

        server.ClientDisconnectedAsync += args =>
        {
            handler.OnDisconnected(args.ClientId);
            return Task.CompletedTask;
        };

        // A history packet streamed to a web session is QoS 1: its PUBACK frees room in that session's window.
        server.ClientAcknowledgedPublishPacketAsync += args =>
        {
            handler.OnAcknowledged(args.ClientId, args.AcknowledgePacket.PacketIdentifier);
            return Task.CompletedTask;
        };

        store.StatusChanged += id => handler.OnStatusChanged(id);
    }

    /// <summary>True for the encrypted-envelope topics (<c>msh/{region}/2/e/{channel}/{gateway}</c>).</summary>
    public static bool IsEnvelopeTopic(string? topic)
        => topic is not null && topic.StartsWith("msh/", StringComparison.Ordinal) && topic.Contains("/2/e/", StringComparison.Ordinal);
}
