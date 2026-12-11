using System.Text;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using RelayMessenger.Shared;
using RelayMessenger.Server.Broker;

namespace RelayMessenger.Server.History;

/// <summary>
/// The <see cref="ISessionSink"/> of one web session over MQTTnet: history packets and stream markers are put straight into
/// that session's send queue (<see cref="MqttSessionStatus.TryEnqueueApplicationMessage"/>), never published through the
/// broker, so no other client (above all no radio) can receive them.
/// RADIO SAFETY (fundamental): this class is the only way a <see cref="HistoryStreamer"/> reaches a client, and it holds one
/// session.
/// </summary>
internal sealed class MqttSessionSink(MqttServer server, MqttSessionStatus session, ILogger logger) : ISessionSink
{
    /// <summary>How many streamed packets the session has not acknowledged yet (set by the owner of the streamer).</summary>
    public Func<int>? InFlight { get; set; }

    public ushort? EnqueuePacket(string topic, byte[] payload, long relayTimeMs, string holeTag)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce) // the client's PUBACK paces the stream
            .WithUserProperty(RelayProtocol.RelayTimeProperty, RelayWire.Property(RelayProtocol.RelayTimeProperty, relayTimeMs).ValueBuffer)
            .WithUserProperty(RelayProtocol.ReplayFlagProperty, RelayWire.Property(RelayProtocol.ReplayFlagProperty, 1).ValueBuffer)
            .WithUserProperty(RelayProtocol.HoleProperty, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(holeTag))
            .Build();
        try
        {
            return session.TryEnqueueApplicationMessage(message, out var result) ? result.PacketIdentifier : null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not stream to {Client} (already gone?).", session.Id);
            return null;
        }
    }

    public bool EnqueueMarker(RelayResponse marker)
    {
        try { return session.TryEnqueueApplicationMessage(RelayRequestHandler.ResponseMessage(marker), out _); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not send a stream marker to {Client} (already gone?).", session.Id);
            return false;
        }
    }

    public void Disconnect(int reasonCode, string reason)
    {
        // Not awaited: the streamer calls this with its lock held, from the client's own packet loop or a timer.
        var id = session.Id;
        _ = Task.Run(async () =>
        {
            // A client that sees the connection close without its DISCONNECT gets "normal disconnection" instead of the
            // reason: MQTTnet writes the DISCONNECT straight to the connection while its send loop may still be writing
            // queued packets, and closing a socket that still has acknowledgments arriving resets the connection, which
            // can discard what the client has not read yet. So let the queue drain and the packets in flight be
            // acknowledged first (bounded: a client that is not acknowledging is cut off anyway).
            for (var i = 0; i < 100 && (session.PendingApplicationMessagesCount > 0 || InFlight?.Invoke() > 0); i++) await Task.Delay(10).ConfigureAwait(false);
            try { await server.DisconnectClientAsync(id, new MqttServerClientDisconnectOptions { ReasonCode = (MqttDisconnectReasonCode)reasonCode, ReasonString = reason }).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogDebug(ex, "Disconnecting {Client} failed (already gone?).", id); }
        });
    }
}
