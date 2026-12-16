using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Relay.UnitTests;

public class RelayTopicsTests
{
    [Theory]
    [InlineData(false, "web", "relay/req")]
    [InlineData(false, "web", "relay/resp")]
    [InlineData(false, "web", "relay/anything")]
    [InlineData(false, "web", "other/topic")]
    [InlineData(false, "radio", "relay/req")]
    [InlineData(false, "radio", "relay/resp")]
    [InlineData(true, "radio", "relay/req")]
    [InlineData(true, "radio", "$SYS/broker/x")]
    public async Task RelayTopicsArePublishRefused(bool asDevicePort, string who, string topic)
    {
        // The old relay answered JSON on relay/req; now nothing outside msh/ is accepted from anyone, and never delivered.
        await using var relay = await TestRelay.StartAsync(asDevicePort);
        var watcher = await relay.RadioAsync();
        await watcher.SubscribeAsync();
        var sender = who == "web" ? await relay.WebAsync() : await relay.RadioAsync(version: MqttProtocolVersion.V500);

        var result = await sender.Client.PublishBinaryAsync(topic, "{\"op\":\"history.stream\"}"u8.ToArray(), MqttQualityOfServiceLevel.AtLeastOnce);

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, result.ReasonCode);
        var other = who == "web" ? sender : await relay.RadioAsync();
        await relay.SentinelAsync(other, watcher);
        Assert.All(watcher.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
    }
}
