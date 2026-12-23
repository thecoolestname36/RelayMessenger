using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>
/// The <c>RadioSafety_*</c> tests guard the fundamental rule: old packets must never reach a radio. In the relay that means
/// no retained messages, no repeat of a packet a web client sent again, nothing on connect, QoS 0 toward radios and a
/// login that cannot be turned into something else. (Stored history is not the relay's: it leaves only as an HTTPS response.)
/// </summary>
public class RadioSafetyTests
{
    [Fact]
    public async Task RadioSafety_UsernameWithAuthMethodIsADevice()
    {
        // A CONNECT with a username can never become a web session: the auth method is ignored, so it gets a device's
        // treatment (no publish limit, no rate properties, stamped as a radio) even when it could prove a key.
        await using var relay = await TestRelay.StartAsync(limits: new RateLimitOptions());
        var identity = TestIdentity.Create();
        var sub = await relay.WebAsync();
        await sub.SubscribeAsync();

        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500);
        RelayAuthHandler.Apply(builder, identity.PrivateKey, identity.PublicKey, "radio-with-method");
        var client = new MqttClientFactory().CreateMqttClient();

        // Without the right login: refused, even though the method alone would have given a web session.
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(async () => await client.ConnectAsync(builder.WithCredentials("relay", "wrong").Build())));

        var ok = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500);
        RelayAuthHandler.Apply(ok, identity.PrivateKey, identity.PublicKey, "radio-with-method-2");
        var ack = await client.ConnectAsync(ok.WithCredentials("relay", "messenger").Build());
        Assert.Null(TestRelay.Property(ack, RelayProtocol.RateIntervalProperty)); // a device, not a web session
        for (uint i = 1; i <= 10; i++) await client.PublishBinaryAsync(TestRelay.TopicOf(), TestEnvelope.Build(identity.Node, i)); // a browser would be cut off after 3
        await sub.WaitForMeshAsync(10);
        Assert.All(sub.Mesh(), m => { Assert.Equal(RelayProperties.SourceRadio, m.Source); Assert.Null(m.Key); }); // never web-proven
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task RadioSafety_APacketSentAgainAfterALostAcknowledgment_IsAcknowledgedButNotPassedOnAgain()
    {
        // The web client confirms nothing it did not hear: when our acknowledgment is lost with the link, it sends the same
        // packet again on its next connection, however late. A radio must not get that second, old copy.
        await using var relay = await TestRelay.StartAsync();
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce); // as the firmware does
        var me = TestIdentity.Create();
        var packet = TestEnvelope.Build(7, 1, "LongFast", 8);
        var first = await relay.WebAsync(me);
        await first.Client.PublishBinaryAsync(TestRelay.TopicOf(), packet, MqttQualityOfServiceLevel.AtLeastOnce);
        await first.Client.DisconnectAsync();
        relay.Time.Advance(TimeSpan.FromHours(2));

        var again = await relay.WebAsync(me);
        var ack = await again.Client.PublishBinaryAsync(TestRelay.TopicOf(), packet, MqttQualityOfServiceLevel.AtLeastOnce);
        await relay.SentinelAsync(again, radio);

        Assert.True(ack.IsSuccess); // so the client stops sending it
        Assert.Single(radio.Mesh(), m => m.Topic == TestRelay.TopicOf());
    }

    [Fact]
    public async Task RadioSafety_AConfirmedWebPacket_ReachesTheRadioAsQoS0_SoNothingWaitsForTheRadio()
    {
        await using var relay = await TestRelay.StartAsync();
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce);
        var web = await relay.WebAsync();

        await relay.PublishAsync(web, 7, 1); // QoS 1
        await radio.WaitForMeshAsync(1);

        Assert.Equal(MqttQualityOfServiceLevel.AtMostOnce, Assert.Single(radio.Mesh()).Qos);
    }

    [Fact]
    public async Task RadioSafety_ARadiosPacket_ReachesAnotherRadioAsQoS0_SoItIsNeverHandedOverAgain()
    {
        // The phone app publishes for its radio as QoS 1 and radios subscribe with QoS 1. A radio that never acknowledged
        // would be handed the packet again when it comes back.
        await using var relay = await TestRelay.StartAsync();
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce);

        await relay.PublishAsync(await relay.RadioAsync(), 7, 1); // QoS 1
        await radio.WaitForMeshAsync(1);

        Assert.Equal(MqttQualityOfServiceLevel.AtMostOnce, Assert.Single(radio.Mesh()).Qos);
    }

    [Fact]
    public async Task RadioSafety_AResumedSession_HandsOverNothingThatWaitedForTheOldConnection()
    {
        // With clean start off, MQTT gives a new connection the old one's session. MQTTnet then drops the queue and hands over
        // only what was sent as QoS 1 and not acknowledged, of which QoS 0 leaves nothing.
        await using var relay = await TestRelay.StartAsync();
        var sender = await relay.RadioAsync();
        using var stalled = await RawMqttClient.ConnectAsync(relay.Port, "!a1b2c3d4", TestRelay.DeviceUser, TestRelay.DevicePassword, readsSlowly: true);
        await stalled.SubscribeAsync("msh/#", qos: 1);
        for (uint i = 0; i < 5_000; i++) // 20 MB: more than the sockets take, so the rest waits in the relay
            await sender.Client.PublishBinaryAsync(TestRelay.TopicOf(), [.. TestEnvelope.Build(7, i), .. new byte[4_000]], MqttQualityOfServiceLevel.AtLeastOnce);
        Assert.True((await relay.Server.GetSessionsAsync()).Single(s => s.Id == "!a1b2c3d4").PendingApplicationMessagesCount > 0);

        using var resumed = await RawMqttClient.ConnectAsync(relay.Port, "!a1b2c3d4", TestRelay.DeviceUser, TestRelay.DevicePassword, cleanStart: false);

        Assert.Equal([1, 0], resumed.Connack[..2]); // the old session, accepted
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resumed.ReadAsync(700));
    }

    [Fact]
    public async Task ARadiosRepeatedPacket_IsStillPassedOn()
    {
        await using var relay = await TestRelay.StartAsync();
        var radio = await relay.RadioAsync();
        var web = await relay.WebAsync();
        await web.SubscribeAsync();

        await relay.PublishAsync(radio, 7, 1);
        await relay.PublishAsync(radio, 7, 1);

        await web.WaitForMeshAsync(2);
    }

    [Fact]
    public async Task RadioSafety_NothingIsSentOnConnect()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        for (uint i = 1; i <= 3; i++) await relay.PublishAsync(publisher, 7, i);

        var late = await relay.WebAsync();
        await late.SubscribeAsync();
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync();
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();
        await relay.SentinelAsync(publisher, late, radio, service);

        // The relay keeps nothing: what was published before a client connected never reaches it.
        Assert.All(late.Mesh(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
        Assert.All(radio.Mesh(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
        Assert.All(service.Mesh(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RadioSafety_ARetainedPublish_IsNeverHandedToALaterSubscriber(bool byWebClient)
    {
        // MQTT "retain" would make the broker hand a packet to every later subscriber, e.g. a radio when it next
        // connects, which would put an old packet on the air. The relay clears the flag, so nothing is kept.
        await using var relay = await TestRelay.StartAsync(asDevicePort: !byWebClient);
        var pub = byWebClient ? await relay.WebAsync() : await relay.RadioAsync();
        await pub.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(TestRelay.TopicOf()).WithPayload(TestEnvelope.Build(9, 9)).WithRetainFlag(true).Build());

        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync();
        var other = byWebClient ? await relay.WebAsync() : await relay.RadioAsync();
        await other.SubscribeAsync();
        await relay.SentinelAsync(pub, radio, other);
        Assert.All(radio.Mesh(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
        Assert.All(other.Mesh(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
        Assert.Empty(await relay.Server.GetRetainedMessagesAsync());
    }

    [Theory]
    [InlineData("relay/#", "web")]
    [InlineData("relay/resp", "web")]
    [InlineData("relay/req", "web")]
    [InlineData("#", "web")]
    [InlineData("$SYS/#", "web")]
    [InlineData("relay/#", "service")]
    [InlineData("#", "service")]
    [InlineData("relay/#", "radio")]
    [InlineData("#", "radio")]
    public async Task RadioSafety_SubscribingOutsideMsh_IsRefused(string filter, string who)
    {
        await using var relay = await TestRelay.StartAsync();
        var client = who switch { "web" => await relay.WebAsync(), "service" => await relay.ServiceAsync(), _ => await relay.RadioAsync() };
        try { await client.Client.SubscribeAsync(filter); } catch (Exception) { /* the relay closes the connection */ }
        for (var i = 0; i < 100 && client.Client.IsConnected; i++) await Task.Delay(20);
        Assert.False(client.Client.IsConnected);
    }

    // ---- Client ids: MQTT lets a CONNECT take over, and with clean start off resume, the session of the id it names ----

    private static MqttClientOptions Login(int port, string clientId, string user = TestRelay.DeviceUser, string password = TestRelay.DevicePassword, bool cleanStart = true)
        => new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500).WithClientId(clientId)
            .WithCleanSession(cleanStart).WithCredentials(user, password).Build();

    private static MqttClientOptions Web(int port, string clientId, TestIdentity who, bool cleanStart = true)
    {
        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500).WithCleanSession(cleanStart);
        RelayAuthHandler.Apply(builder, who.PrivateKey, who.PublicKey, clientId);
        return builder.Build();
    }

    private static Task<MqttClientConnectResultCode> Refused(MqttClientOptions options)
        => TestRelay.RefusedWith(async () => await new MqttClientFactory().CreateMqttClient().ConnectAsync(options));

    [Theory, InlineData(false), InlineData(true)]
    public async Task RadioSafety_AWebClientCannotNameARadiosClientId_SoItIsNeverRelayedAsThatRadio(bool cleanStart)
    {
        // A firmware radio's client id is its node id, which is in every topic. Resuming its session would give a web client
        // the radio's stamp and no publish limit; taking it over would cut the radio off.
        await using var relay = await TestRelay.StartAsync(limits: new RateLimitOptions());
        var sub = await relay.WebAsync();
        await sub.SubscribeAsync();
        var radio = new MqttClientFactory().CreateMqttClient();
        await radio.ConnectAsync(Login(relay.Port, "!a1b2c3d4"));

        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await Refused(Web(relay.Port, "!a1b2c3d4", TestIdentity.Create(), cleanStart)));

        Assert.True(radio.IsConnected);
        await radio.PublishBinaryAsync(TestRelay.TopicOf(), TestEnvelope.Build(0xa1b2c3d4, 1));
        await sub.WaitForMeshAsync(1);
        Assert.Equal(RelayProperties.SourceRadio, Assert.Single(sub.Mesh()).Source); // the radio's own packet, and nothing else
    }

    [Fact]
    public async Task RadioSafety_AWebClientIdIsNeverALogins_AndANameWithoutThePrefixNeverAWebSessions()
    {
        await using var relay = await TestRelay.StartAsync();
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await Refused(Login(relay.Port, RelayProtocol.WebClientIdPrefix + "anything")));
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid,
            await Refused(Login(relay.Port, RelayProtocol.WebClientIdPrefix + "anything", TestRelay.ServiceUser, TestRelay.ServicePassword)));
        // Before a radio by that id ever connects, too: a web client cannot hold the id against it.
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await Refused(Web(relay.Port, "!a1b2c3d4", TestIdentity.Create())));
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await Refused(Web(relay.Port, "anything", TestIdentity.Create())));
    }

    [Fact]
    public async Task RadioSafety_AClientIdHeldByAnotherLoginOrKey_IsRefused_ALoginMayTakeItsOwnOver()
    {
        await using var relay = await TestRelay.StartAsync();

        // A service account never gets a radio's session (it could publish with it), nor a radio a service's.
        var radio = new MqttClientFactory().CreateMqttClient();
        await radio.ConnectAsync(Login(relay.Port, "node-1"));
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid,
            await Refused(Login(relay.Port, "node-1", TestRelay.ServiceUser, TestRelay.ServicePassword, cleanStart: false)));
        Assert.True(radio.IsConnected);
        var service = new MqttClientFactory().CreateMqttClient();
        await service.ConnectAsync(Login(relay.Port, "relay-history-1", TestRelay.ServiceUser, TestRelay.ServicePassword));
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await Refused(Login(relay.Port, "relay-history-1", cleanStart: false)));
        Assert.True(service.IsConnected);
        // The radio's own login takes its id over: a radio whose link died reconnects under its node id.
        var again = new MqttClientFactory().CreateMqttClient();
        Assert.Equal(MqttClientConnectResultCode.Success, (await again.ConnectAsync(Login(relay.Port, "node-1"))).ResultCode);

        // A web session's id is taken over by nobody while it lives (RelayLimitsTests covers its own key).
        var web = new MqttClientFactory().CreateMqttClient();
        await web.ConnectAsync(Web(relay.Port, "web-shared", TestIdentity.Create()));
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await Refused(Web(relay.Port, "web-shared", TestIdentity.Create(), cleanStart: false)));
        Assert.True(web.IsConnected);
    }

    [Fact]
    public async Task AClientIdHeldByAnotherLoginOfTheSameKind_IsRefused()
    {
        var auth = TestRelay.DefaultAuth();
        auth.Services = [.. auth.Services, new ServiceAccountOptions { Username = "push", Password = "push-secret" }];
        await using var relay = await TestRelay.StartAsync(auth: auth);
        var first = new MqttClientFactory().CreateMqttClient();
        await first.ConnectAsync(Login(relay.Port, "relay-1", TestRelay.ServiceUser, TestRelay.ServicePassword));

        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, await Refused(Login(relay.Port, "relay-1", "push", "push-secret", cleanStart: false)));
        Assert.True(first.IsConnected);
    }

    [Theory, InlineData("web"), InlineData("service")]
    public async Task RadioSafety_AConnectionHoldingARadiosSession_PublishesNothing_AndIsDisconnected(string who)
    {
        // The last line behind the client id rules: if two CONNECTs for one id cross, a connection can end up with the session
        // the other one made. The kind is the session's, so its packets would go out as the radio's. The crossing cannot be
        // timed from here, so the test gives the live session what a radio's login stores in it.
        await using var relay = await TestRelay.StartAsync();
        var watcher = await relay.RadioAsync();
        await watcher.SubscribeAsync();
        var client = who == "web" ? await relay.WebAsync() : await relay.ServiceAsync();
        var session = (await relay.Server.GetSessionAsync(client.Client.Options.ClientId)).Items;
        session[ClientKinds.SessionKey] = ClientKind.Device;
        session[ClientKinds.LoginKey] = TestRelay.DeviceUser;

        for (uint i = 1; i <= 5; i++)
        {
            try { await client.Client.PublishBinaryAsync(TestRelay.TopicOf(), TestEnvelope.Build(0xa1b2c3d4, i)); }
            catch (Exception) { break; /* cut off */ }
        }

        for (var i = 0; i < 250 && client.Client.IsConnected; i++) await Task.Delay(20);
        Assert.False(client.Client.IsConnected);
        await relay.SentinelAsync(await relay.RadioAsync(), watcher);
        Assert.All(watcher.Mesh(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
    }

    [Fact]
    public async Task RadioSafety_AWebTopic_NeverReachesARadio()
    {
        // Direct messages live on web/, which only proven web sessions and service accounts may use. A radio subscribed to
        // everything it may have gets none of them; its own web/ subscription is refused and closes the connection, and so is
        // its publish. The web client's repeat check and QoS rule apply there too.
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        await radio.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce);
        var recipient = await relay.SessionAsync(bob, MqttQualityOfServiceLevel.AtLeastOnce);
        var sender = await relay.WebAsync(alice);
        var topic = WebDirect.Topic(WebTopic.Text, bob, alice);

        await sender.SendAsync(topic);
        await sender.SendAsync(WebDirect.Topic(WebTopic.Ack, bob, alice));
        await recipient.WaitForWebAsync(2);
        await relay.SentinelAsync(sender, radio);
        Assert.Empty(radio.WebMessages());

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await radio.SendAsync(WebDirect.Topic(WebTopic.Text, alice, bob))).ReasonCode);
        foreach (var filter in new[] { WebTopic.ToMeFilter(bob.PublicKey), WebTopic.FromMeFilter(bob.PublicKey), "web/#", "web/1/+/+/+/+", WebTopic.ServiceFilter(WebTopic.Message, WebTopic.Text) })
            Assert.True(await (await relay.RadioAsync()).SubscribeClosesAsync(filter));
        await relay.SentinelAsync(sender, recipient);
        Assert.Equal(2, recipient.WebMessages().Length); // the refused radio publish reached nobody
    }

    [Fact]
    public async Task RadioSafety_ADirectChannel_NeverReachesARadio()
    {
        // A channel's Direct side is on web/, for its members' web apps. A radio subscribed to everything it may have gets none of it,
        // and the radio login takes no channel: not with a member's own certificate either, nor may it publish there.
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var channel = WebDirect.Channel("Hikers");
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        await radio.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce);
        var member = await relay.SessionAsync(bob);
        await member.JoinAsync(channel);
        var sender = await relay.WebAsync(alice);
        await sender.JoinAsync(channel);

        foreach (var kind in WebTopic.KindsOf(WebTopic.Channel)) await sender.SendAsync(WebDirect.Topic(kind, channel, alice));
        await member.WaitForWebAsync(WebTopic.KindsOf(WebTopic.Channel).Count);
        await relay.SentinelAsync(sender, radio);
        Assert.Empty(radio.WebMessages());

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await radio.SendAsync(WebDirect.Topic(WebTopic.Text, channel, alice))).ReasonCode);
        foreach (var filter in new[] { WebTopic.ChannelFilter(channel.ChannelId), "web/1/ch/#", WebTopic.ServiceFilter(WebTopic.Channel, WebTopic.Text) })
            Assert.True(await (await relay.RadioAsync(version: MqttProtocolVersion.V500)).SubscribeClosesAsync(filter, WebDirect.Proof(channel, alice)));
        await relay.SentinelAsync(sender, member);
        Assert.Equal(WebTopic.KindsOf(WebTopic.Channel).Count, member.WebMessages().Length); // the refused radio publish reached nobody
    }
}
