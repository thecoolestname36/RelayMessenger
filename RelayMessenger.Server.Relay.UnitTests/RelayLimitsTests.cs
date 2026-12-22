using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>What one connection may cost everybody else: sizes, properties, topics, subscriptions and time.</summary>
public class RelayLimitsTests
{
    private static readonly string Topic = TestRelay.TopicOf();

    private static async Task<Probe> WatcherAsync(TestRelay relay)
    {
        var watcher = await relay.WebAsync();
        await watcher.SubscribeAsync();
        return watcher;
    }

    [Fact]
    public async Task NoPublishPropertyOfAClient_ReachesASubscriber()
    {
        // MQTTnet copies these to every receiver: invalid UTF-8 grows when it is encoded again and then no longer fits, which
        // would end every subscriber's connection.
        await using var relay = await TestRelay.StartAsync();
        MqttApplicationMessage? seen = null;
        var watcher = await relay.WebAsync(beforeConnect: c => c.ApplicationMessageReceivedAsync += e => { seen = e.ApplicationMessage; return Task.CompletedTask; });
        await watcher.SubscribeAsync();
        using var sender = await RawMqttClient.ConnectAsync(relay.Port, "web-raw");

        await sender.PublishAsync(Topic, TestEnvelope.Build(1, 1), properties:
        [
            0x01, 1,                                                          // payload format indicator
            0x02, 0, 0, 0, 9,                                                 // message expiry interval
            .. RawMqttClient.StringProperty(0x03, Enumerable.Repeat((byte)0xFF, 22_000).ToArray()), // content type
            .. RawMqttClient.StringProperty(0x08, "msh/answer"u8.ToArray()),  // response topic
            .. RawMqttClient.StringProperty(0x09, [1, 2, 3]),                 // correlation data
        ]);
        await watcher.WaitForMeshAsync(1);

        Assert.True(watcher.Client.IsConnected);
        Assert.True(string.IsNullOrEmpty(seen!.ContentType));
        Assert.True(string.IsNullOrEmpty(seen.ResponseTopic));
        Assert.Null(seen.CorrelationData);
        Assert.Equal(0u, seen.MessageExpiryInterval);
        Assert.Equal(MqttPayloadFormatIndicator.Unspecified, seen.PayloadFormatIndicator);
    }

    [Theory, InlineData("web"), InlineData("radio")]
    public async Task AMeshPacketLargerThanAnyRadioSends_IsRefused(string who)
    {
        await using var relay = await TestRelay.StartAsync();
        var watcher = await WatcherAsync(relay);
        var sender = who == "web" ? await relay.WebAsync() : await relay.RadioAsync(version: MqttProtocolVersion.V500);

        Task<MqttClientPublishResult> Send(int length) => sender.Client.PublishBinaryAsync(Topic, new byte[length], MqttQualityOfServiceLevel.AtLeastOnce);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await Send(MeshTopic.MaxPayloadLength + 1)).ReasonCode);
        Assert.True((await Send(MeshTopic.MaxPayloadLength)).IsSuccess);

        await watcher.WaitForMeshAsync(1);
        Assert.Equal(MeshTopic.MaxPayloadLength, Assert.Single(watcher.Mesh()).Payload.Length);
    }

    [Theory]
    [InlineData("web", "msh/US/2/json/mqtt/!a1b2c3d4", false)] // older firmware sends such JSON out as its own text
    [InlineData("web", "msh/US/2/map/", false)]
    [InlineData("web", "msh/US/anything", false)]
    [InlineData("web", "msh/US/2/e/LongFast", false)]
    [InlineData("web", "msh/US/2/e/LongFast/", false)]
    [InlineData("web", "MSH/US/2/e/LongFast/!a1b2c3d4", false)]
    [InlineData("web", "msh/US/2/e/+/!a1b2c3d4", false)]
    [InlineData("web", "msh/US/2/e/LongFast/#", false)]
    [InlineData("web", "msh/US/2/e/Long\nFast/!a1b2c3d4", false)]
    [InlineData("web", "msh/US/CO/Denver/2/e/LongFast/!a1b2c3d4", true)]
    [InlineData("radio", "msh/US/2/json/LongFast/!a1b2c3d4", true)] // firmware uplinks these itself
    [InlineData("radio", "msh/US/2/map/", true)]
    [InlineData("radio", "msh/US/2/e/+/!a1b2c3d4", false)]
    public async Task AWebSession_PublishesOnlyMeshEnvelopes_AndNobodyAWildcard(string who, string topic, bool accepted)
    {
        await using var relay = await TestRelay.StartAsync();
        var watcher = await WatcherAsync(relay);
        using var sender = who == "web" ? await RawMqttClient.ConnectAsync(relay.Port, "web-raw")
            : await RawMqttClient.ConnectAsync(relay.Port, "!a1b2c3d4", TestRelay.DeviceUser, TestRelay.DevicePassword);

        await sender.PublishAsync(topic, TestEnvelope.Build(1, 1), qos: 1);
        var (_, ack) = await sender.ReadAsync();
        await relay.SentinelAsync(await relay.RadioAsync(), watcher);

        Assert.Equal(accepted, ack.Length < 3 || ack[2] == 0);
        Assert.Equal(accepted ? 1 : 0, watcher.Mesh().Count(m => m.Topic != TestRelay.TopicOf("Sentinel")));
    }

    [Fact]
    public async Task RefusedPublishes_CountAgainstTheLimit_AndNeverFillTheLog()
    {
        await using var relay = await TestRelay.StartAsync(limits: new RateLimitOptions { Web = new RateLimitRule { PermitsPerSecond = 0.05, Burst = 3 } });
        using var sender = await RawMqttClient.ConnectAsync(relay.Port, "web-raw");
        try { for (var i = 0; i < 50; i++) await sender.PublishAsync("other/" + new string('x', 5_000) + "\nforged line", [1]); }
        catch (IOException) { /* cut off while sending */ }

        Assert.True(await sender.IsClosedWithinAsync(5_000));
        var lines = relay.Log.Snapshot().Select(l => l.Text).ToArray();
        Assert.InRange(lines.Count(l => l.Contains("unauthorized publish", StringComparison.Ordinal)), 1, 3);
        Assert.All(lines, l => { Assert.True(l.Length < 500, $"a log line of {l.Length} characters"); Assert.DoesNotContain('\n', l); });
    }

    [Fact]
    public async Task APacketARadioSendsAgain_WithTheDuplicateFlag_IsDelivered()
    {
        // MQTTnet hands a publish with DUP set to nobody (its receivers drop it), but acknowledges it: the packet would be lost.
        await using var relay = await TestRelay.StartAsync();
        var watcher = await WatcherAsync(relay);
        using var radio = await RawMqttClient.ConnectAsync(relay.Port, "!a1b2c3d4", TestRelay.DeviceUser, TestRelay.DevicePassword);

        await radio.PublishAsync(Topic, TestEnvelope.Build(1, 1), qos: 1, dup: true);
        await watcher.WaitForMeshAsync(1);
    }

    [Fact]
    public async Task TopicAliases_AreNotOffered_AndOneSentAnywayEndsTheConnection()
    {
        // Each alias would keep a topic of up to 64 KB in memory, 65,535 of them for one connection.
        await using var relay = await TestRelay.StartAsync();
        var options = await relay.WebAsync();
        Assert.Equal(0, options.Ack.TopicAliasMaximum);
        using var sender = await RawMqttClient.ConnectAsync(relay.Port, "web-raw");

        await sender.PublishAsync(Topic, TestEnvelope.Build(1, 1), properties: [0x23, 0, 1]);

        Assert.True(await sender.IsClosedWithinAsync(5_000));
    }

    [Fact]
    public async Task AWebSession_HoldsOnlyAFewSubscriptions()
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        for (var i = 0; i < RelayGuards.MaxWebSubscriptions; i++) await web.SubscribeAsync($"msh/{i}/#");
        await web.SubscribeAsync("msh/0/#"); // the same one again is not another
        await web.Client.UnsubscribeAsync("msh/0/#");
        await web.SubscribeAsync("msh/another/#");
        Assert.True(web.Client.IsConnected);

        Assert.True(await web.SubscribeClosesAsync("msh/one-too-many/#"));

        var radio = await relay.RadioAsync(); // a radio subscribes per channel, and logged in
        for (var i = 0; i < RelayGuards.MaxWebSubscriptions + 5; i++) await radio.SubscribeAsync($"msh/{i}/#");
        Assert.True(radio.Client.IsConnected);
    }

    [Fact]
    public async Task AServiceThatTakesItsOwnSessionOver_StillGetsTheAppHeaders()
    {
        // Its old link died without a word and it is back before the relay noticed: the old connection ends after the new one began.
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        async Task<Probe> Service()
        {
            var probe = new Probe { Client = new MqttClientFactory().CreateMqttClient() };
            probe.Client.ApplicationMessageReceivedAsync += e => { probe.Record(e); return Task.CompletedTask; };
            await probe.Client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500)
                .WithClientId("relay-push-1").WithCredentials(TestRelay.ServiceUser, TestRelay.ServicePassword).Build());
            await probe.SubscribeAsync();
            return probe;
        }
        var first = await Service();
        var second = await Service();
        for (var i = 0; i < 250 && first.Client.IsConnected; i++) await Task.Delay(20);

        await web.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(Topic).WithPayload(TestEnvelope.Build(web.Identity!.Node, 1))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithUserProperty(AppHeaders.Kind, (ReadOnlyMemory<byte>)"text"u8.ToArray()).Build());
        await second.WaitForMeshAsync(1);

        Assert.Equal("text", Assert.Single(second.Mesh()).Get(AppHeaders.Kind));
    }

    [Fact]
    public async Task ALiveWebClientId_IsNeverTakenOver_NotEvenByItsOwnKey()
    {
        // MQTTnet waits for the old connection under its one connect lock, so a client that stops reading and then takes its own
        // id over would hold up every other connect. The app makes a new id for each connection.
        await using var relay = await TestRelay.StartAsync();
        var anna = TestIdentity.Create();
        MqttClientOptions Options()
        {
            var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500);
            RelayAuthHandler.Apply(builder, anna.PrivateKey, anna.PublicKey, "web-anna");
            return builder.Build();
        }
        var first = new MqttClientFactory().CreateMqttClient();
        await first.ConnectAsync(Options());

        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await TestRelay.RefusedWith(async () => await new MqttClientFactory().CreateMqttClient().ConnectAsync(Options())));
        Assert.True(first.IsConnected);

        await first.DisconnectAsync();
        await relay.WaitUntilNoClientsAsync();
        Assert.Equal(MqttClientConnectResultCode.Success, (await new MqttClientFactory().CreateMqttClient().ConnectAsync(Options())).ResultCode);
    }
}
