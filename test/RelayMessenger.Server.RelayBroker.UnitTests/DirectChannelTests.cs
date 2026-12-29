using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Server.RelayBroker.Broker;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>
/// The relay's rules for a Direct channel on <c>web/</c>, scope <c>ch</c> (docs/conversation-modes-plan.md §5.1, §5.4): who shows the
/// channel's member certificate for its own proven key may listen, and who holds the channel may publish in it under that key.
/// </summary>
public class DirectChannelTests
{
    private static readonly DirectChannelKey Hikers = WebDirect.Channel("Hikers");
    private static readonly DirectChannelKey Ridge = WebDirect.Channel("Ridge"); // the same PSK, another name: another channel

    private static async Task<Probe> MemberAsync(TestRelay relay, TestIdentity who, params DirectChannelKey[] channels)
    {
        var member = await relay.SessionAsync(who);
        await member.JoinAsync(channels);
        return member;
    }

    // ---- Who receives ----

    [Fact]
    public async Task OnePublish_ReachesTheOtherMembersApps_AndServices_OnceEach_AndNobodyElse()
    {
        await using var relay = await TestRelay.StartAsync();
        var (ann, ben, cleo, stranger) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        var sender = await MemberAsync(relay, ann, Hikers);
        Probe[] others = [await MemberAsync(relay, ann, Hikers), await MemberAsync(relay, ben, Hikers), await MemberAsync(relay, cleo, Hikers, Ridge)];
        var outsider = await MemberAsync(relay, stranger, Ridge);
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync();
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync(WebTopic.ServiceFilter(WebTopic.Channel, WebTopic.Text));
        await service.SubscribeAsync();
        var topic = WebDirect.Topic(WebTopic.Text, Hikers, ann);
        var payload = WebDirect.Payload();

        Assert.True((await sender.SendAsync(topic, payload)).IsSuccess);
        foreach (var app in others) await app.WaitForWebAsync(1);
        await service.WaitForWebAsync(1);
        await relay.SentinelAsync(await relay.WebAsync(), [sender, outsider, radio, service, .. others]);

        Assert.All([.. others, service], app =>
        {
            var got = Assert.Single(app.WebMessages());
            Assert.Equal(topic.Topic, got.Topic);
            Assert.Equal(payload, got.Payload);
            Assert.Equal(RelayProperties.SourceWebProven, got.Source);
            Assert.Equal(ann.PublicKeyBase64, got.Key);
            Assert.NotNull(got.RelayTime);
            Assert.Equal(MqttQualityOfServiceLevel.AtMostOnce, got.Qos); // nothing waits for a member's app
        });
        Assert.All(new[] { sender, outsider, radio }, app => Assert.Empty(app.WebMessages()));
    }

    public static TheoryData<string> ChannelKinds() => new(WebTopic.KindsOf(WebTopic.Channel));

    [Theory, MemberData(nameof(ChannelKinds))]
    public async Task EveryKindOfAChannel_Passes(string kind)
    {
        await using var relay = await TestRelay.StartAsync();
        var (ann, ben) = (TestIdentity.Create(), TestIdentity.Create());
        var sender = await MemberAsync(relay, ann, Hikers);
        var member = await MemberAsync(relay, ben, Hikers);
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync(WebTopic.ServiceFilter(WebTopic.Channel, kind));

        Assert.True((await sender.SendAsync(WebDirect.Topic(kind, Hikers, ann))).IsSuccess);

        await member.WaitForWebAsync(1);
        await service.WaitForWebAsync(1);
    }

    [Fact]
    public async Task APublishSentAgain_IsPassedOnAgain()
    {
        await using var relay = await TestRelay.StartAsync();
        var (ann, ben) = (TestIdentity.Create(), TestIdentity.Create());
        var sender = await MemberAsync(relay, ann, Hikers);
        var member = await MemberAsync(relay, ben, Hikers);
        var payload = WebDirect.Payload();

        for (var i = 0; i < 2; i++)
            Assert.Equal(MqttClientPublishReasonCode.Success, (await sender.SendAsync(WebDirect.Topic(WebTopic.Text, Hikers, ann), payload)).ReasonCode);

        await member.WaitForWebAsync(2);
        await relay.SentinelAsync(sender, member);
        Assert.Equal(2, member.WebMessages().Length); // its app keeps one, by the message's id
    }

    // ---- Who may subscribe ----

    [Theory]
    [InlineData("no certificate")]
    [InlineData("another person's")]
    [InlineData("another channel's")]
    [InlineData("another channel's, under this one's name")]
    [InlineData("forged")]
    [InlineData("not a certificate")]
    [InlineData("under another property")]
    [InlineData("a key with the same node number")]
    public async Task SubscribingWithoutTheChannelsCertificateForTheOwnKey_ClosesTheConnection(string shown)
    {
        await using var relay = await TestRelay.StartAsync();
        var twin = shown == "a key with the same node number";
        var (member, stranger) = twin ? (WebDirect.SameNodeOne, WebDirect.SameNodeTwo) : (TestIdentity.Create(), TestIdentity.Create());
        var session = await relay.WebAsync(stranger);
        var filter = WebTopic.ChannelFilter(Hikers.ChannelId);
        var ownForRidge = DirectChannelKeys.SignMember(Ridge, stranger.PublicKey);
        var forged = DirectChannelKeys.SignMember(Hikers, stranger.PublicKey);
        forged[10] ^= 1;

        Assert.True(await (shown switch
        {
            "no certificate" => session.SubscribeClosesAsync(filter),
            "another channel's" => session.SubscribeClosesAsync(filter, WebDirect.Proof(Ridge, stranger)),
            "another channel's, under this one's name" => session.SubscribeClosesAsync(filter, DirectChannel.MemberProof(Hikers.ChannelId, ownForRidge)),
            "forged" => session.SubscribeClosesAsync(filter, DirectChannel.MemberProof(Hikers.ChannelId, forged)),
            "not a certificate" => session.SubscribeClosesAsync(filter, Hikers.ChannelId + ":"),
            "under another property" => ClosesWithPropertyAsync(session, filter, "x-member-proof", WebDirect.Proof(Hikers, stranger)),
            _ => session.SubscribeClosesAsync(filter, WebDirect.Proof(Hikers, member)), // a copy of a member's own
        }));
        // The control: with the right one the same person gets in.
        await (await relay.WebAsync(stranger)).JoinAsync(Hikers);
        Assert.Equal(1, await HoldersAsync(relay, Hikers));
    }

    private static async Task<bool> ClosesWithPropertyAsync(Probe session, string filter, string name, string value)
    {
        try
        {
            await session.Client.SubscribeAsync(new MqttClientSubscribeOptions
            {
                TopicFilters = [new MqttTopicFilterBuilder().WithTopic(filter).Build()],
                UserProperties = [new(name, (ReadOnlyMemory<byte>)System.Text.Encoding.UTF8.GetBytes(value))],
            });
        }
        catch (Exception) { /* the connection closed first */ }
        for (var i = 0; i < 100 && session.Client.IsConnected; i++) await Task.Delay(20);
        return !session.Client.IsConnected;
    }

    /// <summary>How many live sessions hold the channel.</summary>
    private static async Task<int> HoldersAsync(TestRelay relay, DirectChannelKey channel)
        => (await relay.Server.GetSessionsAsync()).Count(s => WebSubscriptions.Of(s.Items).HoldsChannel(channel.ChannelId));

    [Fact]
    public async Task AnUnprovenSession_ServiceOrRadio_TakesNoChannel_WithAMembersCertificateEither()
    {
        await using var relay = await TestRelay.StartAsync();
        var member = TestIdentity.Create();
        var (filter, proof) = (WebTopic.ChannelFilter(Hikers.ChannelId), WebDirect.Proof(Hikers, member));

        Assert.True(await (await relay.WebAsync(TestIdentity.Create().Impersonating(member))).SubscribeClosesAsync(filter, proof));
        Assert.True(await (await relay.ServiceAsync()).SubscribeClosesAsync(filter, proof));
        Assert.True(await (await relay.RadioAsync(version: MqttProtocolVersion.V500)).SubscribeClosesAsync(filter, proof));
    }

    [Theory]
    [InlineData("web/1/ch/+/+/+")]
    [InlineData("web/1/ch/#")]
    [InlineData("web/1/ch/+/{channel}/#")]
    [InlineData("web/1/ch/text/{channel}/+")]
    [InlineData("web/1/ch/+/{channel}/{own}")]
    [InlineData("web/1/ch/+/+/{own}")]
    [InlineData("web/1/+/+/{channel}/+")]
    [InlineData("web/1/dm/+/{channel}/+")]
    [InlineData("web/1/ch/+/{own}/+")]
    public async Task AnyOtherFilter_ClosesTheConnection_WithTheRightCertificateToo(string template)
    {
        await using var relay = await TestRelay.StartAsync();
        var ann = TestIdentity.Create();
        var filter = template.Replace("{channel}", Hikers.ChannelId).Replace("{own}", WebDirect.Hex(ann));

        Assert.True(await (await relay.WebAsync(ann)).SubscribeClosesAsync(filter, WebDirect.Proof(Hikers, ann)));
    }

    [Fact]
    public async Task ARefusedSubscription_IsNeverAnsweredAsGranted_AndNoAnswerCarriesACertificate()
    {
        // The app may write to a channel once its SUBACK is in, and MQTTnet answers "granted" with the packet's own properties unless
        // told otherwise. Whether a SUBACK still gets out before the connection closes is a matter of luck, so this reads what goes into it.
        await using var relay = await TestRelay.StartAsync();
        var answers = new List<(string Filter, MqttSubscribeReasonCode Code, int Properties)>();
        relay.Server.InterceptingSubscriptionAsync += args =>
        {
            lock (answers) answers.Add((args.TopicFilter.Topic, args.Response.ReasonCode, args.UserProperties?.Count ?? 0));
            return Task.CompletedTask;
        };
        var ann = TestIdentity.Create();
        var (own, other) = (WebTopic.ChannelFilter(Hikers.ChannelId), WebTopic.ChannelFilter(Ridge.ChannelId));

        await (await relay.WebAsync(ann)).JoinAsync(Hikers);
        Assert.True(await (await relay.WebAsync(ann)).SubscribeClosesAsync(other, WebDirect.Proof(Hikers, ann)));

        Assert.Equal([(own, MqttSubscribeReasonCode.GrantedQoS1, 0), (other, MqttSubscribeReasonCode.NotAuthorized, 0)], answers);
    }

    [Fact]
    public async Task OneRefusedFilter_ClosesTheConnection_WhateverElseThePacketAsksFor()
    {
        await using var relay = await TestRelay.StartAsync();
        var ann = TestIdentity.Create();
        var session = await relay.WebAsync(ann);

        try { await session.SubscribeAsync([WebTopic.ChannelFilter(Hikers.ChannelId), WebTopic.ChannelFilter(Ridge.ChannelId)], [WebDirect.Proof(Hikers, ann)]); }
        catch (Exception) { /* the connection closed first */ }

        await session.AssertClosedAsync();
    }

    // ---- Who may publish ----

    [Fact]
    public async Task PublishingWithoutHoldingTheChannel_OrUnderAnotherKey_IsRefused()
    {
        await using var relay = await TestRelay.StartAsync();
        var (ann, ben) = (TestIdentity.Create(), TestIdentity.Create());
        var member = await MemberAsync(relay, ben, Hikers);
        var session = await relay.WebAsync(ann);
        async Task<MqttClientPublishReasonCode> Send(TestIdentity from, string kind = WebTopic.Text) => (await session.SendAsync(WebDirect.Topic(kind, Hikers, from))).ReasonCode;

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, await Send(ann)); // has not joined
        await session.JoinAsync(Ridge);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, await Send(ann)); // holds another channel
        await session.JoinAsync(Hikers);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, await Send(ben)); // as another member
        Assert.Equal(MqttClientPublishReasonCode.Success, await Send(ann));
        await session.Client.UnsubscribeAsync(WebTopic.ChannelFilter(Hikers.ChannelId));
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, await Send(ann)); // has left

        await member.WaitForWebAsync(1);
        await relay.SentinelAsync(session, member);
        Assert.Single(member.WebMessages());
    }

    [Theory]
    [InlineData("web/1/ch/ack/{channel}/{own}")] // a channel has no single recipient
    [InlineData("web/1/ch/video/{channel}/{own}")]
    [InlineData("web/1/ch/text/{channel}/{own}/more")]
    [InlineData("web/1/ch/text/{channel}")]
    [InlineData("web/1/text/{channel}/{own}")]
    public async Task ATopicOfAnotherForm_IsRefused_InAChannelTheSessionHoldsToo(string template)
    {
        await using var relay = await TestRelay.StartAsync();
        var (ann, ben) = (TestIdentity.Create(), TestIdentity.Create());
        var session = await MemberAsync(relay, ann, Hikers);
        var member = await MemberAsync(relay, ben, Hikers);
        var topic = template.Replace("{channel}", Hikers.ChannelId).Replace("{own}", WebDirect.Hex(ann));

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await session.Client.PublishBinaryAsync(topic, WebDirect.Payload(), MqttQualityOfServiceLevel.AtLeastOnce)).ReasonCode);

        await relay.SentinelAsync(session, member);
        Assert.Empty(member.WebMessages());
    }

    [Fact]
    public async Task AnOversizePayload_IsRefused()
    {
        await using var relay = await TestRelay.StartAsync();
        var ann = TestIdentity.Create();
        var session = await MemberAsync(relay, ann, Hikers);
        var topic = WebDirect.Topic(WebTopic.Text, Hikers, ann);

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await session.SendAsync(topic, WebDirect.Payload(WebMessage.MaxPayloadLength + 1))).ReasonCode);
        Assert.True((await session.SendAsync(topic, WebDirect.Payload(WebMessage.MaxPayloadLength))).IsSuccess);
    }

    [Fact]
    public async Task AWillInAChannel_OfASessionThatDoesNotHoldIt_IsNotDelivered()
    {
        await using var relay = await TestRelay.StartAsync();
        var (ann, ben) = (TestIdentity.Create(), TestIdentity.Create());
        var member = await MemberAsync(relay, ben, Hikers);
        var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(WebDirect.WithWill(relay.Port, ann, WebDirect.Topic(WebTopic.Text, Hikers, ann).Topic, WebDirect.Payload()));

        client.Dispose(); // the socket closes without a DISCONNECT, so the broker publishes the Will
        for (var i = 0; i < 250 && !relay.Log.Snapshot().Any(l => l.Text.Contains("unauthorized publish")); i++) await Task.Delay(20);

        Assert.Contains(relay.Log.Snapshot(), l => l.Text.Contains("unauthorized publish"));
        await relay.SentinelAsync(await relay.WebAsync(), member);
        Assert.Empty(member.WebMessages());
    }

    // ---- Limits ----

    [Fact]
    public async Task FiftyChannels_FitOneSubscribe_AndTheirCertificatesAreNotSentBack_OneMoreIsRefused()
    {
        await using var relay = await TestRelay.StartAsync();
        var ann = TestIdentity.Create();
        var session = await relay.SessionAsync(ann); // three filters beside the channels
        Assert.Equal("50", TestRelay.Property(session.Ack, RelayProtocol.WebChannelsProperty));
        var channels = Enumerable.Range(0, RelayProtocol.MaxWebChannels + 1).Select(i => WebDirect.Channel("Channel " + i)).ToArray();

        var result = await session.JoinAsync(channels[..^1]);
        Assert.Equal(50, result.Items.Count);
        Assert.All(result.Items, item => Assert.Equal(MqttClientSubscribeResultCode.GrantedQoS1, item.ResultCode));
        Assert.Empty(result.UserProperties);
        Assert.True((await session.SendAsync(WebDirect.Topic(WebTopic.Text, channels[49], ann))).IsSuccess);
        // One that is left makes room for another.
        await session.Client.UnsubscribeAsync(WebTopic.ChannelFilter(channels[0].ChannelId));
        await session.JoinAsync(channels[50]);
        Assert.True((await session.SendAsync(WebDirect.Topic(WebTopic.Text, channels[50], ann))).IsSuccess);

        Assert.True(await session.SubscribeClosesAsync(WebTopic.ChannelFilter(channels[0].ChannelId), WebDirect.Proof(channels[0], ann)));
    }

    [Fact]
    public async Task AConnectionHasItsCertificatesChecked256Times_TheNextOneClosesIt()
    {
        await using var relay = await TestRelay.StartAsync();
        var ann = TestIdentity.Create();
        var session = await relay.WebAsync(ann);
        for (var i = 0; i < RelayGuards.MaxCertificateChecks; i++) await session.JoinAsync(Hikers); // each is checked, held already or not
        Assert.Equal(256, RelayGuards.MaxCertificateChecks);
        Assert.True(session.Client.IsConnected);

        Assert.True(await session.SubscribeClosesAsync(WebTopic.ChannelFilter(Hikers.ChannelId), WebDirect.Proof(Hikers, ann)));

        await (await relay.WebAsync(ann)).JoinAsync(Hikers); // the count is the connection's, not the person's
    }

    [Fact]
    public async Task TheConnack_SaysHowManyChannels_OnlyToWebSessions()
    {
        await using var relay = await TestRelay.StartAsync();
        Assert.Equal("50", TestRelay.Property((await relay.WebAsync()).Ack, RelayProtocol.WebChannelsProperty));
        Assert.Null(TestRelay.Property((await relay.ServiceAsync()).Ack, RelayProtocol.WebChannelsProperty));
        Assert.Null(TestRelay.Property((await relay.RadioAsync(version: MqttProtocolVersion.V500)).Ack, RelayProtocol.WebChannelsProperty));
    }
}
