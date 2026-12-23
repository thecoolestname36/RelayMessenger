using MQTTnet;
using MQTTnet.Protocol;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Microsoft.Extensions.Options;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>The relay's rules for messages on <c>web/</c>, scope <c>dm</c> (docs/conversation-modes-plan.md §5.4). Direct channels: <see cref="DirectChannelTests"/>.</summary>
public class WebDirectTests
{
    private static ReadOnlyMemory<byte> Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    // ---- Who receives ----

    [Fact]
    public async Task AMessage_ReachesOnlyTheRecipient_TheSendersOtherDevices_AndServiceAccounts()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob, carol) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        var sender = await relay.SessionAsync(alice);
        var otherDevice = await relay.SessionAsync(alice);
        var recipient = await relay.SessionAsync(bob);
        var third = await relay.SessionAsync(carol);
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce);
        var service = await relay.ServiceAsync();
        foreach (var filter in ServiceFilters()) await service.SubscribeAsync(filter);
        await third.SubscribeAsync("msh/#");

        var topic = WebDirect.Topic(WebTopic.Text, bob, alice);
        var payload = WebDirect.Payload();
        Assert.True((await sender.SendAsync(topic, payload)).IsSuccess);

        await recipient.WaitForWebAsync(1);
        await otherDevice.WaitForWebAsync(1);
        await service.WaitForWebAsync(1);
        Assert.All(new[] { recipient, otherDevice, service }, p =>
        {
            var got = Assert.Single(p.WebMessages());
            Assert.Equal(topic.Topic, got.Topic);
            Assert.Equal(payload, got.Payload);
        });
        await relay.SentinelAsync(sender, radio, third);
        Assert.Empty(third.WebMessages());
        Assert.Empty(radio.WebMessages());
        Assert.Single(service.WebMessages());
    }

    public static TheoryData<string> MessageKinds() => new(WebTopic.KindsOf(WebTopic.Message));

    /// <summary>Every filter a service account may have on <c>web/</c>: one for each kind of each scope.</summary>
    private static string[] ServiceFilters() => [.. WebTopic.Scopes.SelectMany(scope => WebTopic.KindsOf(scope).Select(kind => WebTopic.ServiceFilter(scope, kind)))];

    [Theory, MemberData(nameof(MessageKinds))]
    public async Task ServiceAccounts_TakeEveryKind_AndTheRecipientGetsEveryKind(string kind)
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var sender = await relay.SessionAsync(alice);
        var recipient = await relay.SessionAsync(bob);
        var watcher = await relay.ServiceAsync();
        foreach (var filter in ServiceFilters()) await watcher.SubscribeAsync(filter);
        await watcher.SubscribeAsync("msh/#");

        await sender.SendAsync(WebDirect.Topic(kind, bob, alice));
        await recipient.WaitForWebAsync(1);
        await relay.SentinelAsync(sender, watcher);
        Assert.Single(watcher.WebMessages());
    }

    [Fact]
    public async Task AMessage_IsStamped_AndWhatTheSenderPutInTheRelayNamesIsReplaced()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var sender = await relay.WebAsync(alice);

        await sender.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(WebDirect.Topic(WebTopic.Text, bob, alice).Topic).WithPayload(WebDirect.Payload())
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithUserProperty(RelayProperties.Source, Bytes(RelayProperties.SourceRadio)).WithUserProperty(RelayProperties.Key, Bytes("forged")).WithUserProperty("RELAY-TIME-MS", Bytes("1")).Build());

        await recipient.WaitForWebAsync(1);
        var got = Assert.Single(recipient.WebMessages());
        Assert.Equal(RelayProperties.SourceWebProven, got.Source);
        Assert.Equal(alice.PublicKeyBase64, got.Key);
        Assert.Equal(relay.Clock.Next() - 1, long.Parse(got.RelayTime!)); // the relay's clock, not the sender's value
        Assert.DoesNotContain(got.Props, p => p.Value == "forged");
    }

    [Fact]
    public async Task AMessage_ReachesARecipientSubscribedAtQoS1_AsQoS0_SoNothingWaitsForIt()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob, MqttQualityOfServiceLevel.AtLeastOnce);
        var sender = await relay.SessionAsync(alice);

        await sender.SendAsync(WebDirect.Topic(WebTopic.Text, bob, alice));

        await recipient.WaitForWebAsync(1);
        Assert.Equal(MqttQualityOfServiceLevel.AtMostOnce, recipient.WebMessages()[0].Qos);
    }

    [Fact]
    public async Task ARetainedMessage_IsNeverHandedToALaterSubscriber()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var sender = await relay.WebAsync(alice);
        await sender.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(WebDirect.Topic(WebTopic.Text, bob, alice).Topic)
            .WithPayload(WebDirect.Payload()).WithRetainFlag().WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());

        var late = await relay.SessionAsync(bob);
        await relay.SentinelAsync(sender, late);
        Assert.Empty(late.WebMessages());
    }

    // ---- A repeat, an offline recipient ----

    [Fact]
    public async Task APublishSentAgain_IsAcknowledged_ButNotPassedOnAgain()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var sender = await relay.WebAsync(alice);
        var topic = WebDirect.Topic(WebTopic.Text, bob, alice);
        var payload = WebDirect.Payload();

        Assert.Equal(MqttClientPublishReasonCode.Success, (await sender.SendAsync(topic, payload)).ReasonCode);
        Assert.Equal(MqttClientPublishReasonCode.Success, (await sender.SendAsync(topic, payload)).ReasonCode);
        Assert.Equal(MqttClientPublishReasonCode.Success, (await sender.SendAsync(topic, WebDirect.Payload())).ReasonCode); // new bytes: passed on

        await recipient.WaitForWebAsync(2);
        await relay.SentinelAsync(sender, recipient);
        Assert.Equal(2, recipient.WebMessages().Length);
    }

    [Theory, InlineData(MqttQualityOfServiceLevel.AtLeastOnce), InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    public async Task APublishToAnOfflineKey_IsAcknowledgedAsOneToAnOnlineKey(MqttQualityOfServiceLevel qos)
    {
        // MQTT answers a publish nobody received with "no matching subscribers", which would tell the sender that the
        // recipient's app is closed. QoS 2 has its own acknowledgment (PUBREC) that can say it too.
        await using var relay = await TestRelay.StartAsync();
        var (alice, online, offline) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(online);
        var sender = await relay.WebAsync(alice);

        var toOnline = await sender.SendAsync(WebDirect.Topic(WebTopic.Text, online, alice), qos: qos);
        var toOffline = await sender.SendAsync(WebDirect.Topic(WebTopic.Text, offline, alice), qos: qos);

        Assert.Equal(MqttClientPublishReasonCode.Success, toOnline.ReasonCode);
        Assert.Equal(toOnline.ReasonCode, toOffline.ReasonCode);
        Assert.Equal(toOnline.ReasonString, toOffline.ReasonString);
        Assert.Equal(toOnline.UserProperties?.Count ?? 0, toOffline.UserProperties?.Count ?? 0);
        await recipient.WaitForWebAsync(1);
    }

    [Fact]
    public async Task AWebSession_IsNeverToldNoMatchingSubscribers_ForAMeshPacketEither()
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        var result = await web.Client.PublishBinaryAsync(TestRelay.TopicOf(), TestEnvelope.Build(web.Identity!.Node, 1), MqttQualityOfServiceLevel.AtLeastOnce);
        Assert.Equal(MqttClientPublishReasonCode.Success, result.ReasonCode);
    }

    // ---- Who may publish ----

    [Fact]
    public async Task AnUnprovenSession_CanNeitherPublishNorSubscribe_ForAnyone()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(alice);
        var impostor = await relay.WebAsync(TestIdentity.Create().Impersonating(alice)); // claims Alice's key, cannot prove it
        var unprovenOwn = await relay.WebAsync(TestIdentity.Create().Impersonating(bob));

        Assert.Equal("0", TestRelay.Property(impostor.Ack, RelayProtocol.WebDmProperty));
        // Even its own claimed key is no key: nothing is proven.
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await unprovenOwn.SendAsync(WebDirect.Topic(WebTopic.Text, alice, bob))).ReasonCode);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await impostor.SendAsync(WebDirect.Topic(WebTopic.Text, bob, alice))).ReasonCode);
        Assert.True(await impostor.SubscribeClosesAsync(WebTopic.ToMeFilter(alice.PublicKey)));
        var unprovenOther = await relay.WebAsync(TestIdentity.Create().Impersonating(bob));
        Assert.True(await unprovenOther.SubscribeClosesAsync(WebTopic.FromMeFilter(bob.PublicKey)));
        Assert.True(await (await relay.WebAsync(TestIdentity.Create().Impersonating(bob))).SubscribeClosesAsync(WebTopic.ServiceFilter(WebTopic.Message, WebTopic.Ack)));
        await relay.SentinelAsync(await relay.WebAsync(), recipient);
        Assert.Empty(recipient.WebMessages());
    }

    [Fact]
    public async Task AnotherKey_CanNeitherSubscribeForSomeoneNorPublishAsThem()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob, mallory) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var attacker = await relay.WebAsync(mallory);

        // As Alice to Bob, and as Bob to Alice, and to themself.
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await attacker.SendAsync(WebDirect.Topic(WebTopic.Text, bob, alice))).ReasonCode);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await attacker.SendAsync(WebDirect.Topic(WebTopic.Ack, alice, bob))).ReasonCode);
        await relay.SentinelAsync(attacker, recipient);
        Assert.Empty(recipient.WebMessages());

        foreach (var filter in new[] { WebTopic.ToMeFilter(bob.PublicKey), WebTopic.FromMeFilter(bob.PublicKey) })
        {
            var spy = await relay.WebAsync(mallory);
            Assert.True(await spy.SubscribeClosesAsync(filter));
        }
    }

    [Fact]
    public async Task AKeyWithTheSameNodeNumber_CanNeitherSubscribeForSomeoneNorPublishAsThem()
    {
        var (one, two) = (WebDirect.SameNodeOne, WebDirect.SameNodeTwo);
        Assert.Equal(one.Node, two.Node); // the pair is what it is said to be
        Assert.NotEqual(one.PublicKey, two.PublicKey);
        await using var relay = await TestRelay.StartAsync();
        var peer = TestIdentity.Create();
        var victim = await relay.SessionAsync(one);
        var twin = await relay.WebAsync(two);

        Assert.Equal("1", TestRelay.Property(twin.Ack, RelayProtocol.WebDmProperty)); // it is proven, just not the same key
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await twin.SendAsync(WebDirect.Topic(WebTopic.Text, peer, one))).ReasonCode);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await twin.SendAsync(WebDirect.Topic(WebTopic.Text, one, peer))).ReasonCode); // not its own as from
        Assert.True((await twin.SendAsync(WebDirect.Topic(WebTopic.Text, peer, two))).IsSuccess);
        var peerSession = await relay.SessionAsync(peer);
        await (await relay.SessionAsync(two)).SendAsync(WebDirect.Topic(WebTopic.Text, peer, two));
        await peerSession.WaitForWebAsync(1);
        await relay.SentinelAsync(twin, victim);
        Assert.Empty(victim.WebMessages());

        var spy = await relay.WebAsync(two);
        Assert.True(await spy.SubscribeClosesAsync(WebTopic.ToMeFilter(one.PublicKey)));
        var spy2 = await relay.WebAsync(two);
        Assert.True(await spy2.SubscribeClosesAsync(WebTopic.FromMeFilter(one.PublicKey)));
    }

    public static IEnumerable<object[]> MalformedTopics()
    {
        var to = new string('a', 64);
        yield return new object[] { "web/2/dm/text/{to}/{own}" };              // version
        yield return new object[] { "web/1/text/{to}/{own}" };                 // five levels, without a scope
        yield return new object[] { "web/1/xx/text/{to}/{own}" };              // unknown scope
        yield return new object[] { "web/1/DM/text/{to}/{own}" };              // scope in another case
        yield return new object[] { "web/1/dm/video/{to}/{own}" };             // unknown kind
        yield return new object[] { "web/1/dm/pos/{to}/{own}" };               // a kind of the other scope
        yield return new object[] { "web/1/dm/Text/{to}/{own}" };              // kind in another case
        yield return new object[] { "WEB/1/dm/text/{to}/{own}" };              // prefix in another case
        yield return new object[] { $"web/1/dm/text/{to.ToUpperInvariant()}/{{own}}" };
        yield return new object[] { "web/1/dm/text/{to}/{own}/" };             // empty last level
        yield return new object[] { "web/1/dm/text/{to}/{own}/more" };
        yield return new object[] { "web/1/dm/text/{to}" };
        yield return new object[] { "web/1/dm/text/" + new string('a', 63) + "/{own}" }; // short key
        yield return new object[] { "web/1/dm/text/" + new string('a', 65) + "/{own}" };
        yield return new object[] { "web/1/dm/text/" + new string('g', 64) + "/{own}" }; // not hex
        yield return new object[] { "web/1/dm/text/{own}/{own}" };             // to = from
        yield return new object[] { "web/dm/text/{to}/{own}" };
        yield return new object[] { "web/1/dm/text//{own}" };
        yield return new object[] { "web/{to}/{own}" };
        yield return new object[] { "web/1/" };
        yield return new object[] { "web/" };
    }

    [Theory, MemberData(nameof(MalformedTopics))]
    public async Task AMalformedTopic_IsRefused_AndDeliveredToNobody(string template)
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var sender = await relay.WebAsync(alice);
        var topic = template.Replace("{to}", WebDirect.Hex(bob)).Replace("{own}", WebDirect.Hex(alice));
        Assert.False(WebTopic.TryParse(topic, out _), "the case must be malformed");

        var result = await sender.Client.PublishBinaryAsync(topic, WebDirect.Payload(), MqttQualityOfServiceLevel.AtLeastOnce);

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, result.ReasonCode);
        await relay.SentinelAsync(sender, recipient);
        Assert.Empty(recipient.WebMessages());
    }

    [Fact]
    public async Task AnOversizePayload_IsRefused_AtTheMeshsLimitItIsAccepted()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var sender = await relay.WebAsync(alice);
        var topic = WebDirect.Topic(WebTopic.Text, bob, alice);
        Assert.Equal(4_096, WebMessage.MaxPayloadLength);

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await sender.SendAsync(topic, WebDirect.Payload(WebMessage.MaxPayloadLength + 1))).ReasonCode);
        Assert.True((await sender.SendAsync(topic, WebDirect.Payload(WebMessage.MaxPayloadLength))).IsSuccess);

        await recipient.WaitForWebAsync(1);
        await relay.SentinelAsync(sender, recipient);
        Assert.Equal(WebMessage.MaxPayloadLength, Assert.Single(recipient.WebMessages()).Payload.Length);
    }

    [Fact]
    public async Task ARadioAndAServiceAccount_CannotPublishOnWeb()
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var radio = await relay.RadioAsync(version: MQTTnet.Formatter.MqttProtocolVersion.V500);
        var service = await relay.ServiceAsync();

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await radio.SendAsync(WebDirect.Topic(WebTopic.Text, bob, alice))).ReasonCode);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await service.SendAsync(WebDirect.Topic(WebTopic.Text, bob, alice))).ReasonCode);
        await relay.SentinelAsync(await relay.WebAsync(), recipient);
        Assert.Empty(recipient.WebMessages());
    }

    [Theory, InlineData("radio"), InlineData("service")]
    public async Task AWillOnAWebTopic_OfARadioOrAService_IsNotDelivered(string who)
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var topic = WebDirect.Topic(WebTopic.Text, bob, alice).Topic;

        if (who == "radio") Assert.Equal(0, await relay.ConnectWithWillAndDropAsync(TestRelay.DeviceUser, TestRelay.DevicePassword, topic, WebDirect.Payload()));
        else
        {
            var service = new MqttClientFactory().CreateMqttClient();
            await service.ConnectAsync(TestRelay.ServiceOptions(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithWillTopic(topic).WithWillPayload(WebDirect.Payload())));
            service.Dispose(); // the socket closes without a DISCONNECT, so the broker publishes the Will
        }

        await relay.WaitUntilNoClientsAsync();
        await relay.SentinelAsync(await relay.WebAsync(), recipient);
        Assert.Empty(recipient.WebMessages());
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task AWillOnAWebTopic_OfAWebSession_PassesTheSameChecks(bool ownKey)
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob, mallory) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var client = new MqttClientFactory().CreateMqttClient();
        // Alice's will names Alice as sender; Mallory's names Alice too, which Mallory is not.
        await client.ConnectAsync(WebDirect.WithWill(relay.Port, ownKey ? alice : mallory, WebDirect.Topic(WebTopic.Text, bob, alice).Topic, WebDirect.Payload()));
        client.Dispose(); // the socket closes without a DISCONNECT, so the broker publishes the Will

        if (ownKey) await recipient.WaitForWebAsync(1);
        await relay.WaitUntilNoClientsAsync();
        await relay.SentinelAsync(await relay.WebAsync(), recipient);
        Assert.Equal(ownKey ? 1 : 0, recipient.WebMessages().Length);
        if (ownKey) Assert.Equal(RelayProperties.SourceWebProven, recipient.WebMessages()[0].Source);
    }

    // ---- Who may subscribe ----

    public static IEnumerable<object[]> WebFilters()
    {
        yield return new object[] { "#" };
        yield return new object[] { "web/#" };
        yield return new object[] { "web/1/#" };
        yield return new object[] { "web/1/dm/#" };
        yield return new object[] { "web/1/+/+/+/+" };
        foreach (var filter in ServiceFilters()) yield return new object[] { filter }; // a service's, not a web session's
        yield return new object[] { "web/1/dm/+/{own}/#" };
        yield return new object[] { "web/1/dm/+/+/{own}/#" };
        yield return new object[] { "web/1/dm/text/{own}/+" };      // one kind only
        yield return new object[] { "web/1/dm/+/{own}" };           // too short
        yield return new object[] { "web/1/+/{own}/+" };            // without a scope
        yield return new object[] { "web/1/+/+/{own}/+" };          // a wildcard in the scope's place
        yield return new object[] { "web/1/dm/+/{own}/+/+" };
        yield return new object[] { "web/1/dm/+/+/{other}" };       // a wildcard in the key's place with another key
        yield return new object[] { "web/1/dm/+/{other}/+" };
        yield return new object[] { "web/1/dm/+/{ownUpper}/+" };
        yield return new object[] { "web/+/dm/+/{own}/+" };
        yield return new object[] { "web/1/dm/+/+/+/{own}" };
        yield return new object[] { "$SYS/#" };
    }

    [Theory, MemberData(nameof(WebFilters))]
    public async Task AWebSession_SubscribingToAnythingButItsOwnTwoFilters_IsClosed(string template)
    {
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var session = await relay.WebAsync(alice);
        var filter = template.Replace("{own}", WebDirect.Hex(alice)).Replace("{ownUpper}", WebDirect.Hex(alice).ToUpperInvariant()).Replace("{other}", WebDirect.Hex(bob));

        Assert.True(await session.SubscribeClosesAsync(filter));
    }

    [Theory, MemberData(nameof(WebFilters))]
    public async Task ARadio_SubscribingOnWeb_IsClosed(string template)
    {
        await using var relay = await TestRelay.StartAsync();
        var alice = TestIdentity.Create();
        var radio = await relay.RadioAsync();
        var filter = template.Replace("{own}", WebDirect.Hex(alice)).Replace("{ownUpper}", WebDirect.Hex(alice)).Replace("{other}", WebDirect.Hex(alice));

        Assert.True(await radio.SubscribeClosesAsync(filter));
    }

    [Fact]
    public async Task ASharedSubscription_ToAKeysFilter_IsRefusedByTheBroker_AndGivesNoMessages()
    {
        // MQTTnet answers $share/ itself, before the relay's check, with "not supported": no subscription exists.
        await using var relay = await TestRelay.StartAsync();
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var spy = await relay.WebAsync(alice);
        var sender = await relay.WebAsync(bob);
        await spy.SubscribeAsync("msh/#");

        var result = await spy.Client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic($"$share/group/{WebTopic.ToMeFilter(alice.PublicKey)}").Build());
        Assert.Equal(MqttClientSubscribeResultCode.SharedSubscriptionsNotSupported, result.Items.Single().ResultCode);
        await sender.SendAsync(WebDirect.Topic(WebTopic.Text, alice, bob));

        await relay.SentinelAsync(sender, spy);
        Assert.Empty(spy.WebMessages());
    }

    [Fact]
    public async Task ARadio_CannotTakeAWebSessionsFilters_NotEvenAWebFilterOfAKey()
    {
        await using var relay = await TestRelay.StartAsync();
        var alice = TestIdentity.Create();
        Assert.True(await (await relay.RadioAsync()).SubscribeClosesAsync(WebTopic.ToMeFilter(alice.PublicKey)));
        Assert.True(await (await relay.RadioAsync()).SubscribeClosesAsync(WebTopic.FromMeFilter(alice.PublicKey)));
        foreach (var filter in ServiceFilters()) Assert.True(await (await relay.RadioAsync()).SubscribeClosesAsync(filter));
    }

    [Theory]
    [InlineData("web/1/+/+/+/+")]
    [InlineData("web/#")]
    [InlineData("web/1/#")]
    [InlineData("web/1/dm/#")]
    [InlineData("web/1/ch/#")]
    [InlineData("web/1/text/#")]       // without a scope
    [InlineData("web/1/+/text/#")]     // a wildcard in the scope's place
    [InlineData("web/1/ch/ack/#")]     // a kind this scope does not have
    [InlineData("web/1/dm/pos/#")]
    [InlineData("web/1/dm/ack/+")]
    [InlineData("web/1/dm/ack/+/{key}")]
    [InlineData("web/1/dm/ack/{key}/#")]
    [InlineData("web/1/ch/text/{key}/#")]
    [InlineData("web/1/dm/+/#")]
    [InlineData("web/1/dm/+/{key}/+")]
    [InlineData("web/1/dm/+/+/{key}")]
    [InlineData("web/1/ch/+/{key}/+")]
    public async Task AServiceAccount_TakesExactlyTheServiceFilters(string template)
    {
        await using var relay = await TestRelay.StartAsync();
        var service = await relay.ServiceAsync();
        var filter = template.Replace("{key}", WebDirect.Hex(TestIdentity.Create()));

        Assert.True(await service.SubscribeClosesAsync(filter));
    }

    [Fact]
    public async Task AServiceAccount_MayHoldOneFilterForEachScopeAndKind_AndMsh()
    {
        await using var relay = await TestRelay.StartAsync();
        var service = await relay.ServiceAsync();
        foreach (var filter in ServiceFilters()) await service.SubscribeAsync(filter);
        await service.SubscribeAsync("msh/#");
        Assert.True(service.Client.IsConnected);
    }

    // ---- CONNACK ----

    [Fact]
    public async Task TheConnack_SaysWhetherTheKeyIsProven_AndTheWebBudget()
    {
        var limits = new RateLimitOptions { WebDirect = new RateLimitRule { PermitsPerSecond = 2, Burst = 5 } };
        await using var relay = await TestRelay.StartAsync(limits: limits);
        var proven = await relay.WebAsync();
        var unproven = await relay.WebAsync(TestIdentity.Create().Impersonating(TestIdentity.Create()));

        Assert.Equal("1", TestRelay.Property(proven.Ack, RelayProtocol.WebDmProperty));
        Assert.Equal("0", TestRelay.Property(unproven.Ack, RelayProtocol.WebDmProperty));
        foreach (var ack in new[] { proven.Ack, unproven.Ack })
        {
            Assert.Equal("500", TestRelay.Property(ack, RelayProtocol.WebRateIntervalProperty));
            Assert.Equal("5", TestRelay.Property(ack, RelayProtocol.WebRateBurstProperty));
            Assert.Equal("1000", TestRelay.Property(ack, RelayProtocol.RateIntervalProperty)); // the msh/ rule is its own
            Assert.Equal("3", TestRelay.Property(ack, RelayProtocol.RateBurstProperty));
        }
    }

    [Fact]
    public async Task TheConnack_SaysWebDm_EvenWithoutALimit_AndOnlyToWebSessions()
    {
        await using var relay = await TestRelay.StartAsync(); // limit off
        var web = await relay.WebAsync();
        Assert.Equal("1", TestRelay.Property(web.Ack, RelayProtocol.WebDmProperty));
        Assert.Null(TestRelay.Property(web.Ack, RelayProtocol.WebRateBurstProperty));
        Assert.Null(TestRelay.Property((await relay.ServiceAsync()).Ack, RelayProtocol.WebDmProperty));
        Assert.Null(TestRelay.Property((await relay.RadioAsync(version: MQTTnet.Formatter.MqttProtocolVersion.V500)).Ack, RelayProtocol.WebDmProperty));
    }

    // ---- Budgets ----

    private static RateLimitOptions Slow() => new()
    {
        Web = new RateLimitRule { PermitsPerSecond = 0.05, Burst = 2 },
        WebDirect = new RateLimitRule { PermitsPerSecond = 0.05, Burst = 2 },
    };

    [Theory, InlineData(true), InlineData(false)]
    public async Task EachBudget_CountsOnlyItsOwnTopics(bool webFirst)
    {
        await using var relay = await TestRelay.StartAsync(limits: Slow());
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var sender = await relay.WebAsync(alice);
        var topic = WebDirect.Topic(WebTopic.Text, bob, alice);
        Task<MqttClientPublishResult> Web() => sender.SendAsync(topic);
        Task<MqttClientPublishResult> Mesh(uint id) => sender.Client.PublishBinaryAsync(TestRelay.TopicOf(), TestEnvelope.Build(alice.Node, id), MqttQualityOfServiceLevel.AtLeastOnce);

        // Two of each fit: the first kind used up its own budget and the second kind still has all of its own.
        if (webFirst) { Assert.True((await Web()).IsSuccess); Assert.True((await Web()).IsSuccess); Assert.True((await Mesh(1)).IsSuccess); Assert.True((await Mesh(2)).IsSuccess); }
        else { Assert.True((await Mesh(1)).IsSuccess); Assert.True((await Mesh(2)).IsSuccess); Assert.True((await Web()).IsSuccess); Assert.True((await Web()).IsSuccess); }
        Assert.True(sender.Client.IsConnected);

        // Over its own budget: dropped, QuotaExceeded, disconnected, as on msh/.
        MqttClientPublishResult? over = null;
        try { over = webFirst ? await Mesh(3) : await Web(); } catch (Exception) { /* the disconnect came first */ }
        Assert.True(over is null or { ReasonCode: MqttClientPublishReasonCode.QuotaExceeded });
        await sender.AssertClosedAsync();
    }

    [Fact]
    public async Task AWebPublishOverItsBudget_IsDroppedNotDelivered_AndTheClientIsDisconnected()
    {
        await using var relay = await TestRelay.StartAsync(limits: Slow());
        var (alice, bob) = (TestIdentity.Create(), TestIdentity.Create());
        var recipient = await relay.SessionAsync(bob);
        var sender = await relay.WebAsync(alice);
        var topic = WebDirect.Topic(WebTopic.Text, bob, alice);
        Assert.True((await sender.SendAsync(topic)).IsSuccess);
        Assert.True((await sender.SendAsync(topic)).IsSuccess);

        try { Assert.Equal(MqttClientPublishReasonCode.QuotaExceeded, (await sender.SendAsync(topic)).ReasonCode); } catch (Exception) { /* the disconnect came first */ }

        await sender.AssertClosedAsync();
        await recipient.WaitForWebAsync(2);
        await relay.SentinelAsync(await relay.WebAsync(), recipient);
        Assert.Equal(2, recipient.WebMessages().Length);
    }

    [Fact]
    public void BothCounters_GoWhenTheClientGoes()
    {
        var limiter = new PublishRateLimiter(Options.Create(Slow()));
        for (var i = 0; i < 2; i++) { limiter.Check("c", ClientKind.Web); limiter.Check("c", ClientKind.Web, direct: true); }
        Assert.NotEqual(PublishRateLimiter.Decision.Allowed, limiter.Check("c", ClientKind.Web));
        Assert.NotEqual(PublishRateLimiter.Decision.Allowed, limiter.Check("c", ClientKind.Web, direct: true));

        limiter.Remove("c");

        Assert.Equal(PublishRateLimiter.Decision.Allowed, limiter.Check("c", ClientKind.Web));
        Assert.Equal(PublishRateLimiter.Decision.Allowed, limiter.Check("c", ClientKind.Web, direct: true));
    }

    [Fact]
    public void TheWebDirectBudget_DefaultsToTheSharedProtocolNumbers()
    {
        var rule = new RateLimitOptions().WebDirect;
        Assert.Equal(RelayProtocol.WebDirectPublishesPerSecond, rule.PermitsPerSecond);
        Assert.Equal(RelayProtocol.WebDirectBurst, rule.Burst);
    }
}
