using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>Ingest is an <c>IRelayPacketHandler</c>: these tests feed it <c>RelayPacket</c>s, no relay runs.</summary>
public sealed class HistoryIngestTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId FastDirect = Chans.DirectSide(HistoryFixture.Fast);
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();

    /// <summary>Every kind of both scopes, whatever kinds there are.</summary>
    public static TheoryData<string, string> Kinds
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var scope in WebTopic.Scopes)
                foreach (var kind in WebTopic.KindsOf(scope)) data.Add(scope, kind);
            return data;
        }
    }

    private static WebTopic Topic(string scope, string kind, Person from)
        => scope == WebTopic.Channel ? WebTopic.ForChannel(kind, FastDirect.ChannelId!, from.PublicKey) : WebTopic.ForMessage(kind, Bob.PublicKey, from.PublicKey);

    private static KeyedConversationId ConversationOf(string scope) => scope == WebTopic.Channel ? FastDirect : Person.Dm(Alice, Bob);

    [Fact]
    public void SubscribesToTheWholeMeshNamespace_AndToEachKindOfWebByItself()
    {
        using var f = new HistoryFixture();
        Assert.Equal("msh/#", f.Ingest.TopicFilters[0]);
        Assert.All(f.Ingest.TopicFilters.Skip(1), filter => Assert.True(WebTopic.IsServiceFilter(filter))); // the relay takes no other
        Assert.Contains("web/1/dm/text/#", f.Ingest.TopicFilters);
        Assert.Contains("web/1/ch/text/#", f.Ingest.TopicFilters);
        Assert.Equal(1 + Kinds.Count, f.Ingest.TopicFilters.Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task EveryKindOnWeb_IsStoredUnderItsConversation_WhenItsSenderIsProven(string scope, string kind)
    {
        using var f = new HistoryFixture();
        var conversation = ConversationOf(scope);
        await f.ApproveAsync(conversation);
        var topic = Topic(scope, kind, Alice);
        await f.FeedWebAsync(topic, 1, at: 10, source: RelayProperties.SourceWeb);                              // unproven
        await f.FeedWebAsync(topic, 2, at: 11, source: RelayProperties.SourceRadio);                            // a radio has no web/ topic
        await f.FeedWebAsync(topic, 3, at: 12, key: Carol.Key);                                                // stamped with another key
        await f.FeedAsync(topic.Topic, HistoryFixture.WebPayload(4), new Dictionary<string, string>
            { [RelayProperties.Source] = RelayProperties.SourceWebProven, [RelayProperties.Time] = "13" });     // with none
        await f.FeedWebAsync(topic, 5, at: 14, payload: [WebMessage.Version, 1, 2]);                           // too short to hold an id
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);

        await f.FeedWebAsync(topic, 6, at: 15);
        await f.FeedWebAsync(topic, 6, at: 16); // sent again
        var stored = Assert.Single(await f.StoredAsync(conversation.Bucket));
        Assert.Equal((topic.Topic, Alice.Node, 6u, 15L, true, Alice.Key), (stored.Topic, stored.From, stored.Id, stored.RelayTimeMs, stored.Proven, stored.SenderKey));
        Assert.Equal(1, (await f.Repository.GetUsageAsync()).Total);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task EveryKindOnWeb_OfWhatNobodyApproved_IsNotStored(string scope, string kind)
    {
        using var f = new HistoryFixture();
        // what is approved is the channel's other side, and a conversation with somebody else
        await f.ApproveAsync(Fast);
        await f.ApproveAsync(Person.Dm(Alice, Carol));
        await f.FeedWebAsync(Topic(scope, kind, Alice), 1, at: 10);
        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task AChannelsTwoSides_AreFiledApart_AndAnotherChannelsNowhere()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect, Fast);
        await f.FeedDirectChannelAsync(FastDirect, Alice, 1, at: 10);
        await f.FeedChannelAsync(Fast, Alice.Node, 1, at: 11, RelayProperties.SourceWebProven, Alice.Key); // the same id: a Resend on Broadcast
        await f.FeedDirectChannelAsync(Chans.DirectSide(HistoryFixture.Hiking), Alice, 2, at: 12);
        Assert.Equal([10L], (await f.StoredAsync(FastDirect.Bucket)).Select(p => p.RelayTimeMs));
        Assert.Equal([11L], (await f.StoredAsync(Fast.Bucket)).Select(p => p.RelayTimeMs));
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task HistoryStoresRelayTime_NotItsOwn()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        f.Time.Advance(TimeSpan.FromDays(3)); // this host's clock is far from the relay's
        await f.FeedChannelAsync(Fast, 1, 1, at: 5_000);
        await f.FeedChannelAsync(Fast, 1, 2, at: 5_007);
        var stored = await f.StoredAsync(Fast.Bucket);
        Assert.Equal(new long[] { 5_007, 5_000 }, stored.Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task APacketWithoutRelayTime_IsNotStored()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(1, 1, "LongFast", Fast.ChannelHash), FixtureProps(null));
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(1, 2, "LongFast", Fast.ChannelHash),
            new Dictionary<string, string> { [RelayProperties.Source] = RelayProperties.SourceRadio, [RelayProperties.Time] = "soon" });
        Assert.Empty(await f.StoredAsync(Fast.Bucket));

        static Dictionary<string, string> FixtureProps(long? t) => HistoryFixture.Props(RelayProperties.SourceRadio, t);
    }

    [Fact]
    public async Task History_NeverStoresPlaintext()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        // A gateway with MQTT encryption off uploads the decoded packet (its channel is a slot index, not the hash).
        await f.FeedChannelAsync(Fast, 7, 42, at: 100, decoded: true);
        Assert.Empty(await f.StoredAsync(Fast.Bucket));
        // The encrypted copy of the same message, from another gateway, is still stored: the plaintext took no slot.
        await f.FeedChannelAsync(Fast, 7, 42, at: 101);
        var p = Assert.Single(await f.StoredAsync(Fast.Bucket));
        Assert.Equal((7u, 42u), (p.From, p.Id));
    }

    [Fact]
    public async Task OnlyEncryptedEnvelopeTopics_AreStored()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        var payload = TestEnvelope.Channel(1, 1, "LongFast", Fast.ChannelHash);
        var props = HistoryFixture.Props(RelayProperties.SourceRadio, 10);
        await f.FeedAsync("msh/US/2/json/LongFast/!gate", payload, props);   // json mirror, not an envelope topic
        await f.FeedAsync("msh/US/2/map/", payload, props);
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), [1, 2, 3], props); // garbage
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), [], props);
        Assert.Empty(await f.StoredAsync(Fast.Bucket));
    }

    [Fact]
    public async Task AChannelNobodyApproved_IsNotStored_AnApprovedOneIs()
    {
        using var f = new HistoryFixture();
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        Assert.Empty(await f.StoredAsync(Fast.Bucket));
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 2, at: 11);
        await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 3, at: 12);
        Assert.Equal([2u], (await f.StoredAsync(Fast.Bucket)).Select(p => p.Id));
        Assert.Empty(await f.StoredAsync(HistoryFixture.Hiking.Bucket));
    }

    [Fact]
    public async Task DirectMessages_AreStoredOnlyWhileApproved_ForThePair()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 10);
        Assert.Empty(await f.StoredAsync(dm.Bucket.NodeBucket!));
        await f.ApproveAsync(dm);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 2, at: 11);       // either direction
        await f.FeedDirectAsync(Alice.Node, 0x777, 3, at: 12);          // another pair
        Assert.Equal([2u], (await f.StoredAsync(dm.Bucket.NodeBucket!)).Select(p => p.Id));
    }

    [Fact]
    public async Task ARadiosPkiPacket_IsFiledUnderTheNodePair()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(dm);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 10);                                                      // a radio
        await f.FeedPkiAsync(Alice, Bob, 2, at: 11, source: RelayProperties.SourceWeb, withAppTo: false);                // an unproven session: no key either
        Assert.Equal([2u, 1u], (await f.StoredAsync(dm.Bucket.NodeBucket!)).Select(p => p.Id));
        Assert.Empty(await f.StoredAsync(dm.Bucket));
    }

    [Fact]
    public async Task AWebPkiPacket_IsFiledUnderItsKeyPair()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(dm);
        await f.FeedPkiAsync(Alice, Bob, 1, at: 10);
        await f.FeedPkiAsync(Bob, Alice, 2, at: 11);
        var stored = await f.StoredAsync(dm.Bucket);
        Assert.Equal([(Bob.Node, 2u), (Alice.Node, 1u)], stored.Select(p => (p.From, p.Id)));
        Assert.Empty(await f.StoredAsync(dm.Bucket.NodeBucket!));
    }

    [Fact]
    public async Task AWebPkiPacket_WithoutAppTo_IsNotStored()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(dm);
        await f.FeedPkiAsync(Alice, Bob, 1, at: 10, withAppTo: false);
        await f.FeedPkiAsync(Alice, Bob, 2, at: 11, appTo: Carol.Hex);                        // a key whose node is not the packet's `to`
        await f.FeedPkiAsync(Alice, Bob, 3, at: 12, appTo: Bob.Hex.ToUpperInvariant());       // not the lower-case form
        await f.FeedPkiAsync(Alice, Bob, 4, at: 13, appTo: Bob.Hex[..62]);                    // not a key
        await f.FeedPkiAsync(Alice, Bob, 5, at: 14, appTo: new string('z', 64));
        Assert.Empty(await f.StoredAsync(dm.Bucket));
        Assert.Empty(await f.StoredAsync(dm.Bucket.NodeBucket!));
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
    }

    [Fact]
    public async Task AWebPkiPacket_ForAnotherKeyWithAPartysNodeNumber_IsNotStoredInTheApprovedConversation()
    {
        using var f = new HistoryFixture();
        var one = Person.FromPrivate(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"));
        var two = Person.FromPrivate(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"));
        Assert.Equal(one.Node, two.Node);
        await f.ApproveAsync(Person.Dm(Alice, one));
        await f.FeedPkiAsync(Alice, two, 1, at: 10); // the packet's `to` is the shared node, app-to is the other key
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
        Assert.Empty(await f.AllAsync(Alice, Person.Dm(Alice, one)));
    }

    [Fact]
    public async Task ASamePacketViaTwoGateways_IsStoredOnce()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 100, at: 10);
        await f.FeedAsync("msh/US/2/e/LongFast/!other", TestEnvelope.Channel(1, 100, "LongFast", Fast.ChannelHash), HistoryFixture.Props(RelayProperties.SourceRadio, 11));
        await f.FeedChannelAsync(Fast, 2, 100, at: 12); // another sender
        Assert.Equal(2, (await f.StoredAsync(Fast.Bucket)).Count);
    }

    [Fact]
    public async Task RelayTimes_StayUniqueAndIncreasing_AfterTheRelaysClockSteppedBack()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10_000);
        await f.FeedChannelAsync(Fast, 1, 2, at: 500);     // the relay restarted with an earlier clock
        await f.FeedChannelAsync(Fast, 1, 3, at: 500);
        await f.FeedChannelAsync(Fast, 1, 4, at: 10_500);
        Assert.Equal(new long[] { 10_500, 10_002, 10_001, 10_000 }, (await f.StoredAsync(Fast.Bucket)).Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task TheNewestStoredTime_SurvivesANewIngestHandler()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 9_000);
        var fresh = new Hosted.HistoryIngest(new ApprovedHistory(f.Approvals), f.Repository, new HistoryCleanup(f.Repository, f.Members, NullLogger<HistoryCleanup>.Instance), f.Members, f.Relay, NullLogger<Hosted.HistoryIngest>.Instance);
        await fresh.OnPacketAsync(new RelayPacket(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(1, 2, "LongFast", Fast.ChannelHash),
            HistoryFixture.Props(RelayProperties.SourceRadio, 100)), CancellationToken.None);
        Assert.Equal(new long[] { 9_001, 9_000 }, (await f.StoredAsync(Fast.Bucket)).Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task Proven_IsARadio_OrAWebSessionWhoseKeyTheRelayProved()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, 10, RelayProperties.SourceRadio);
        await f.FeedChannelAsync(Fast, Alice.Node, 2, 11, RelayProperties.SourceWebProven, Alice.Key);
        await f.FeedChannelAsync(Fast, 9, 3, 12, RelayProperties.SourceWeb);
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(9, 4, "LongFast", Fast.ChannelHash), new Dictionary<string, string> { [RelayProperties.Time] = "13" }); // no source
        await f.FeedChannelAsync(Fast, 9, 5, 14, RelayProperties.SourceWebProven); // proven, but no key: not
        Assert.Equal([(1u, true, null), (2u, true, Alice.Key), (3u, false, null), (4u, false, null), (5u, false, null)],
            (await f.StoredAsync(Fast.Bucket)).OrderBy(p => p.Id).Select(p => (p.Id, p.Proven, p.SenderKey)));
    }

    [Fact]
    public async Task WhenTheStoreIsFull_WhatUnprovenWebSessionsSentGoesFirst()
    {
        using var f = new HistoryFixture(maxPackets: 4);
        await f.ApproveAsync(Fast, FastDirect);
        await f.FeedChannelAsync(Fast, 1, 1, 10);
        await f.FeedDirectChannelAsync(FastDirect, Bob, 2, 11); // nobody approved Bob: his key is proven, that is enough
        await f.FeedChannelAsync(Fast, 9, 3, 12, RelayProperties.SourceWeb);
        await f.FeedChannelAsync(Fast, Alice.Node, 4, 13, RelayProperties.SourceWebProven, Alice.Key);
        await f.FeedChannelAsync(Fast, 1, 5, 14);
        Assert.Equal([5u, 4u, 1u], (await f.StoredAsync(Fast.Bucket)).Select(p => p.Id));
        Assert.Equal([2u], (await f.StoredAsync(FastDirect.Bucket)).Select(p => p.Id));
    }

    [Fact]
    public async Task AnyKeyOfAnApprovedBucket_IsIngested_TheKeyIsNotOnTheTopic()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        // Ingest sees the name and the hash only: the packet is filed in the one bucket whatever key it was encrypted with.
        await f.FeedChannelAsync(Chans.Sibling(Fast), 1, 1, at: 10);
        Assert.Single(await f.StoredAsync(Fast.Bucket));
    }

    [Fact]
    public async Task TheEpochIsTheFirstConnack_AsOfIsThePacketOrPingTime_AndNeverGoesBack()
    {
        using var f = new HistoryFixture(connected: false);
        Assert.Null(f.Relay.NowMs);
        await f.Ingest.OnConnectedAsync(new RelayConnected(2_000_000, Moment.Now(f.Time)), CancellationToken.None);
        await f.Ingest.OnConnectedAsync(new RelayConnected(2_500_000, Moment.Now(f.Time)), CancellationToken.None); // a reconnect
        Assert.Equal(2_000_000, await f.Repository.GetOrSetEpochAsync(long.MaxValue));
        Assert.Equal(2_500_000, f.Relay.AsOfMs);

        f.Time.Advance(TimeSpan.FromSeconds(10)); // a ping answered ten seconds after the CONNACK: relay time = serverTime + 10 s, less the margin
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        Assert.Equal(2_500_000 + 10_000 - HistoryRelayState.AliveMarginMs, f.Relay.AsOfMs);

        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 2_600_000);
        Assert.Equal(2_600_000, f.Relay.AsOfMs);
        await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 2, at: 2_000_100); // an older stamp does not move it back
        Assert.Equal(2_600_000, f.Relay.AsOfMs);
    }

    [Fact]
    public async Task AClockOfThisMachineThatIsAhead_MovesNeitherTheRelaysTimeNorAsOf()
    {
        // As-of ahead of the relay would make every client take what arrives until then for received.
        const long expected = HistoryFixture.Epoch + 10_000 - HistoryRelayState.AliveMarginMs;
        foreach (var ahead in new Action<ManualTime>[] { t => t.SetClock(t.GetUtcNow().AddHours(1)), t => t.RunAhead(TimeSpan.FromHours(1)) })
        {
            using var f = new HistoryFixture();
            ahead(f.Time);
            f.Time.Advance(TimeSpan.FromSeconds(10));
            await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
            Assert.Equal(expected, f.Relay.AsOfMs);
            Assert.Equal(expected, f.Relay.NowMs);
        }
    }

    [Fact]
    public async Task AClockThatWasSetBack_IsPutRightByTheNextPacket()
    {
        using var f = new HistoryFixture();
        f.Time.SetClock(f.Time.GetUtcNow().AddHours(-1));
        f.Time.Advance(TimeSpan.FromSeconds(10));
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        Assert.Equal(HistoryFixture.Epoch, f.Relay.AsOfMs); // it stands still, it never goes back

        await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 1, at: 60_000);
        f.Time.Advance(TimeSpan.FromSeconds(10));
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        Assert.Equal(70_000 - HistoryRelayState.AliveMarginMs, f.Relay.AsOfMs);
    }

    [Fact]
    public async Task APacketStampedAtOrBeforeAsOf_IsStoredAfterIt()
    {
        // The relay came back with its clock set back: clients were already told that this time is complete.
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        var told = f.Relay.AsOfMs;

        await f.FeedChannelAsync(Fast, 1, 1, at: told - 5_000);

        var filed = Assert.Single(await f.StoredAsync(Fast.Bucket)).RelayTimeMs;
        Assert.True(filed > told);
        Assert.Equal(filed, f.Relay.AsOfMs); // whoever pages it has everything up to where it is filed, so a cursor covers it
    }

    [Fact]
    public async Task APacketLargerThanTheRelayTakes_IsNotStored()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        byte[] big = [.. TestEnvelope.Channel(1, 1, Fast.ChannelName!, Fast.ChannelHash, false), 0x7A, .. VarInt(5_000), .. new byte[5_000]];
        await f.FeedAsync(TestEnvelope.ChannelTopic(Fast.ChannelName!), big, HistoryFixture.Props(RelayProperties.SourceRadio, 10));
        Assert.Empty(await f.StoredAsync(Fast.Bucket));

        static byte[] VarInt(int n) => [(byte)(n % 128 | 0x80), (byte)(n / 128)];
    }

    [Fact]
    public async Task APacketOnItsWayInWhenTheApprovalGoes_DoesNotStay()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        f.Link.Before = async path =>
        {
            if (path != "/history/packets") return;
            f.Link.Before = null;
            await f.TakeBackAsync(Fast); // it has seen that Fast is approved, and the deletion overtakes it
        };
        await f.FeedChannelAsync(Fast, 1, 1, 10);
        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task APacketThatIsNotStored_StillMovesAsOf()
    {
        using var f = new HistoryFixture();
        await f.FeedChannelAsync(Fast, 1, 1, at: Epoch(50)); // nothing approved
        Assert.Equal(Epoch(50), f.Relay.AsOfMs);

        static long Epoch(long n) => HistoryFixture.Epoch + n;
    }

    [Fact]
    public async Task TheLargestMessageTheRelayTakes_IsStoredWhole()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        var topic = WebTopic.ForChannel(WebTopic.Text, FastDirect.ChannelId!, Alice.PublicKey);
        await f.FeedWebAsync(topic, 1, at: 10, payload: HistoryFixture.WebPayload(1, WebMessage.MaxPayloadLength));
        await f.FeedWebAsync(topic, 2, at: 11, payload: HistoryFixture.WebPayload(2, WebMessage.MaxPayloadLength + 1));
        Assert.Equal(HistoryFixture.WebPayload(1, WebMessage.MaxPayloadLength), Assert.Single(await f.StoredAsync(FastDirect.Bucket)).Payload);
    }

    [Fact]
    public void NeverPublishes_TheModuleReferencesNoMqttClient()
    {
        // Radio safety, structurally: the ingest handler and the module reference no MQTT client at all.
        var referenced = typeof(HistoryModule).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.DoesNotContain("MQTTnet", referenced);
    }
}
