using System.Buffers;
using System.Collections.Concurrent;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using RelayMessenger.Shared;

namespace RelayMessenger.Push.UnitTests;

/// <summary>
/// The assumption the service rests on (docs/push-notifications-poc-plan.md "How the service reads the relay"): the relay's
/// own guards let a session with the auth method, no username and no identity hello subscribe to a channel topic and
/// receive what a radio publishes there.
/// </summary>
public class AnonymousSubscriptionSpikeTests
{
    [Fact]
    public async Task AnonymousWebSession_WithNoHello_ReceivesARadiosChannelPacket()
    {
        await using var relay = await TestRelay.StartAsync();
        var received = new ConcurrentQueue<(string Topic, byte[] Payload)>();
        using var client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += e =>
        {
            received.Enqueue((e.ApplicationMessage.Topic, e.ApplicationMessage.Payload.ToArray()));
            return Task.CompletedTask;
        };

        var ack = await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithWebSocketServer(o => o.WithUri(relay.Url))
            .WithClientId("spike")
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithEnhancedAuthentication(RelayProtocol.AuthMethod, [])
            .Build());
        Assert.Equal(MqttClientConnectResultCode.Success, ack.ResultCode);
        Assert.Equal(RelayAccess.Anonymous, ack.UserProperties?.FirstOrDefault(p => p.Name == RelayProtocol.AccessProperty)?.ReadValueAsString());
        var subscribed = await client.SubscribeAsync("msh/US/2/e/MediumFast/#");
        Assert.All(subscribed.Items, i => Assert.Equal(MqttClientSubscribeResultCode.GrantedQoS0, i.ResultCode));

        using var radio = await relay.ConnectRadioAsync();
        await radio.PublishBinaryAsync("msh/US/2/e/Other/!0000aaaa", new byte[] { 9 });
        await radio.PublishBinaryAsync("msh/US/2/e/MediumFast/!0000aaaa", new byte[] { 1, 2, 3 });

        await Wait.UntilAsync(() => !received.IsEmpty, "the radio's packet");
        var (topic, payload) = Assert.Single(received);
        Assert.Equal("msh/US/2/e/MediumFast/!0000aaaa", topic);
        Assert.Equal([1, 2, 3], payload);
        Assert.True(client.IsConnected);
    }
}
