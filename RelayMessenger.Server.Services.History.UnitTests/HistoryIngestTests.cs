using Moq;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>Ingest is an <c>IRelayPacketHandler</c>: these tests feed it <c>RelayPacket</c>s, no relay runs.</summary>
public sealed class HistoryIngestTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();

    private static async Task<IReadOnlyList<StoredPacket>> StoredAsync(HistoryFixture f, ConversationId bucket)
        => (await f.Repository.GetPageAsync([new PageSource(bucket, 0)], null, 500)).Packets;

    [Fact]
    public void SubscribesToTheWholeMeshNamespace_AndTheDirectTextsModesAndAcks()
        => Assert.Equal(["msh/#", "web/1/text/#", "web/1/mode/#", "web/1/ack/#", "web/1/react/#"], new HistoryFixture().Ingest.TopicFilters);

    [Fact]
    public async Task HistoryStoresRelayTime_NotItsOwn()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        f.Time.Advance(TimeSpan.FromDays(3)); // this host's clock is far from the relay's
        await f.FeedChannelAsync(Fast, 1, 1, at: 5_000);
        await f.FeedChannelAsync(Fast, 1, 2, at: 5_007);
        var stored = await StoredAsync(f, Fast.Bucket);
        Assert.Equal(new long[] { 5_007, 5_000 }, stored.Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task APacketWithoutRelayTime_IsNotStored()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(1, 1, "LongFast", Fast.ChannelHash), FixtureProps(null));
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(1, 2, "LongFast", Fast.ChannelHash),
            new Dictionary<string, string> { [RelayProperties.Source] = RelayProperties.SourceRadio, [RelayProperties.Time] = "soon" });
        Assert.Empty(await StoredAsync(f, Fast.Bucket));

        static Dictionary<string, string> FixtureProps(long? t) => HistoryFixture.Props(RelayProperties.SourceRadio, t);
    }

    [Fact]
    public async Task History_NeverStoresPlaintext()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        // A gateway with MQTT encryption off uploads the decoded packet (its channel is a slot index, not the hash).
        await f.FeedChannelAsync(Fast, 7, 42, at: 100, decoded: true);
        Assert.Empty(await StoredAsync(f, Fast.Bucket));
        // The encrypted copy of the same message, from another gateway, is still stored: the plaintext took no slot.
        await f.FeedChannelAsync(Fast, 7, 42, at: 101);
        var p = Assert.Single(await StoredAsync(f, Fast.Bucket));
        Assert.Equal((7u, 42u), (p.From, p.Id));
    }

    [Fact]
    public async Task OnlyEncryptedEnvelopeTopics_AreStored()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        var payload = TestEnvelope.Channel(1, 1, "LongFast", Fast.ChannelHash);
        var props = HistoryFixture.Props(RelayProperties.SourceRadio, 10);
        await f.FeedAsync("msh/US/2/json/LongFast/!gate", payload, props);   // json mirror, not an envelope topic
        await f.FeedAsync("msh/US/2/map/", payload, props);
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), [1, 2, 3], props); // garbage
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), [], props);
        Assert.Empty(await StoredAsync(f, Fast.Bucket));
    }

    [Fact]
    public async Task ANotKeptConversation_IsNotStored_AKeptOneIs()
    {
        var f = new HistoryFixture();
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        Assert.Empty(await StoredAsync(f, Fast.Bucket));
        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 2, at: 11);
        await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 3, at: 12);
        Assert.Equal([2u], (await StoredAsync(f, Fast.Bucket)).Select(p => p.Id));
        Assert.Empty(await StoredAsync(f, HistoryFixture.Hiking.Bucket));
    }

    [Fact]
    public async Task DirectMessages_AreStoredOnlyWhileLeased_ForThePair()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 10);
        Assert.Empty(await StoredAsync(f, dm.Bucket.NodeBucket!));
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, dm))).IsOk);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 2, at: 11);       // either direction
        await f.FeedDirectAsync(Alice.Node, 0x777, 3, at: 12);          // another pair
        Assert.Equal([2u], (await StoredAsync(f, dm.Bucket.NodeBucket!)).Select(p => p.Id));
    }

    [Fact]
    public async Task ARadiosPkiPacket_IsFiledUnderTheNodePair()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, dm))).IsOk);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 10);                                                      // a radio
        await f.FeedPkiAsync(Alice, Bob, 2, at: 11, source: RelayProperties.SourceWeb, withAppTo: false);                // an unproven session: no key either
        Assert.Equal([2u, 1u], (await StoredAsync(f, dm.Bucket.NodeBucket!)).Select(p => p.Id));
        Assert.Empty(await StoredAsync(f, dm.Bucket));
    }

    [Fact]
    public async Task AWebPkiPacket_IsFiledUnderItsKeyPair()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, dm))).IsOk);
        await f.FeedPkiAsync(Alice, Bob, 1, at: 10);
        await f.FeedPkiAsync(Bob, Alice, 2, at: 11);
        var stored = await StoredAsync(f, dm.Bucket);
        Assert.Equal([(Bob.Node, 2u), (Alice.Node, 1u)], stored.Select(p => (p.From, p.Id)));
        Assert.Empty(await StoredAsync(f, dm.Bucket.NodeBucket!));
    }

    [Fact]
    public async Task AWebPkiPacket_WithoutAppTo_IsNotStored()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, dm))).IsOk);
        await f.FeedPkiAsync(Alice, Bob, 1, at: 10, withAppTo: false);
        await f.FeedPkiAsync(Alice, Bob, 2, at: 11, appTo: Carol.Hex);                        // a key whose node is not the packet's `to`
        await f.FeedPkiAsync(Alice, Bob, 3, at: 12, appTo: Bob.Hex.ToUpperInvariant());       // not the lower-case form
        await f.FeedPkiAsync(Alice, Bob, 4, at: 13, appTo: Bob.Hex[..62]);                    // not a key
        await f.FeedPkiAsync(Alice, Bob, 5, at: 14, appTo: new string('z', 64));
        Assert.Empty(await StoredAsync(f, dm.Bucket));
        Assert.Empty(await StoredAsync(f, dm.Bucket.NodeBucket!));
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
    }

    [Fact]
    public async Task AWebPkiPacket_ForAnotherKeyWithAPartysNodeNumber_IsNotStoredInTheKeptDm()
    {
        var f = new HistoryFixture();
        var one = Person.FromPrivate(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"));
        var two = Person.FromPrivate(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"));
        Assert.Equal(one.Node, two.Node);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, Person.Dm(Alice, one)))).IsOk);
        await f.FeedPkiAsync(Alice, two, 1, at: 10); // the packet's `to` is the shared node, app-to is the other key
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
        Assert.Empty(await f.AllAsync(Alice, Person.Dm(Alice, one)));
    }

    [Fact]
    public async Task ASamePacketViaTwoGateways_IsStoredOnce()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 100, at: 10);
        await f.FeedAsync("msh/US/2/e/LongFast/!other", TestEnvelope.Channel(1, 100, "LongFast", Fast.ChannelHash), HistoryFixture.Props(RelayProperties.SourceRadio, 11));
        await f.FeedChannelAsync(Fast, 2, 100, at: 12); // another sender
        Assert.Equal(2, (await StoredAsync(f, Fast.Bucket)).Count);
    }

    [Fact]
    public async Task RelayTimes_StayUniqueAndIncreasing_AfterTheRelaysClockSteppedBack()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10_000);
        await f.FeedChannelAsync(Fast, 1, 2, at: 500);     // the relay restarted with an earlier clock
        await f.FeedChannelAsync(Fast, 1, 3, at: 500);
        await f.FeedChannelAsync(Fast, 1, 4, at: 10_500);
        Assert.Equal(new long[] { 10_500, 10_002, 10_001, 10_000 }, (await StoredAsync(f, Fast.Bucket)).Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task TheNewestStoredTime_SurvivesANewIngestHandler()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 9_000);
        var fresh = new Hosted.HistoryIngest(f.Keep, f.Repository, f.Trusted.Object, f.Relay, Microsoft.Extensions.Logging.Abstractions.NullLogger<Hosted.HistoryIngest>.Instance);
        await fresh.OnPacketAsync(new RelayPacket(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(1, 2, "LongFast", Fast.ChannelHash),
            HistoryFixture.Props(RelayProperties.SourceRadio, 100)), CancellationToken.None);
        Assert.Equal(new long[] { 9_001, 9_000 }, (await StoredAsync(f, Fast.Bucket)).Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task Trust_IsARadio_OrAProvenWebKeyTheTrustedUsersAccept()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        f.Trusted.Setup(t => t.GetTrustAsync(Alice.Key, It.IsAny<CancellationToken>())).ReturnsAsync(TrustLevel.Approved);
        f.Trusted.Setup(t => t.GetTrustAsync(Bob.Key, It.IsAny<CancellationToken>())).ReturnsAsync(TrustLevel.None);
        await f.FeedChannelAsync(Fast, 1, 1, 10, RelayProperties.SourceRadio);                       // trusted
        await f.FeedChannelAsync(Fast, Alice.Node, 2, 11, RelayProperties.SourceWebProven, Alice.Key); // trusted
        await f.FeedChannelAsync(Fast, Bob.Node, 3, 12, RelayProperties.SourceWebProven, Bob.Key);     // not approved
        await f.FeedChannelAsync(Fast, 9, 4, 13, RelayProperties.SourceWeb);                           // unproven web
        await f.FeedAsync(TestEnvelope.ChannelTopic("LongFast"), TestEnvelope.Channel(9, 5, "LongFast", Fast.ChannelHash), new Dictionary<string, string> { [RelayProperties.Time] = "15" }); // no source
        await f.FeedChannelAsync(Fast, 9, 6, 14, RelayProperties.SourceWebProven);                     // proven but no key: untrusted
        var trusted = (await StoredAsync(f, Fast.Bucket)).ToDictionary(p => p.Id, p => p.Trusted);
        Assert.Equal(new Dictionary<uint, bool> { [1] = true, [2] = true, [3] = false, [4] = false, [5] = false, [6] = false }, trusted);
        f.Trusted.Verify(t => t.GetTrustAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2)); // never for a radio
    }

    [Fact]
    public async Task ATrustLookupThatFails_StoresThePacketAsUntrusted()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        f.Trusted.Setup(t => t.GetTrustAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));
        await f.FeedChannelAsync(Fast, Alice.Node, 1, 10, RelayProperties.SourceWebProven, Alice.Key);
        Assert.False(Assert.Single(await StoredAsync(f, Fast.Bucket)).Trusted);
    }

    [Fact]
    public async Task AnyKeyIdOfAKeptBucket_IsIngested_TheKeyIsNotOnTheTopic()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        // Ingest sees the name and the hash only: the packet is filed in the one bucket whatever key it was encrypted with.
        await f.FeedChannelAsync(Chans.Sibling(Fast), 1, 1, at: 10);
        Assert.Single(await StoredAsync(f, Fast.Bucket));
    }

    [Fact]
    public async Task TheEpochIsTheFirstConnack_AsOfIsThePacketOrPingTime_AndNeverGoesBack()
    {
        var f = new HistoryFixture(connected: false);
        Assert.Null(f.Relay.NowMs);
        await f.Ingest.OnConnectedAsync(new RelayConnected(2_000_000, Moment.Now(f.Time)), CancellationToken.None);
        await f.Ingest.OnConnectedAsync(new RelayConnected(2_500_000, Moment.Now(f.Time)), CancellationToken.None); // a reconnect
        Assert.Equal(2_000_000, await f.Repository.GetOrSetEpochAsync(long.MaxValue));
        Assert.Equal(2_500_000, f.Relay.AsOfMs);

        f.Time.Advance(TimeSpan.FromSeconds(10)); // a ping answered ten seconds after the CONNACK: relay time = serverTime + 10 s, less the margin
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        Assert.Equal(2_500_000 + 10_000 - RelayMessenger.Server.Services.History.Services.HistoryRelayState.AliveMarginMs, f.Relay.AsOfMs);

        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 2_600_000);
        Assert.Equal(2_600_000, f.Relay.AsOfMs);
        await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 2, at: 2_000_100); // an older stamp does not move it back
        Assert.Equal(2_600_000, f.Relay.AsOfMs);
    }

    [Fact]
    public async Task AClockOfThisMachineThatIsAhead_MovesNeitherTheRelaysTimeNorAsOf()
    {
        // As-of ahead of the relay would make every client take what arrives until then for received.
        const long expected = HistoryFixture.Epoch + 10_000 - RelayMessenger.Server.Services.History.Services.HistoryRelayState.AliveMarginMs;
        foreach (var ahead in new Action<ManualTime>[] { t => t.SetClock(t.GetUtcNow().AddHours(1)), t => t.RunAhead(TimeSpan.FromHours(1)) })
        {
            var f = new HistoryFixture();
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
        var f = new HistoryFixture();
        f.Time.SetClock(f.Time.GetUtcNow().AddHours(-1));
        f.Time.Advance(TimeSpan.FromSeconds(10));
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        Assert.Equal(HistoryFixture.Epoch, f.Relay.AsOfMs); // it stands still, it never goes back

        await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 1, at: 60_000);
        f.Time.Advance(TimeSpan.FromSeconds(10));
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        Assert.Equal(70_000 - RelayMessenger.Server.Services.History.Services.HistoryRelayState.AliveMarginMs, f.Relay.AsOfMs);
    }

    [Fact]
    public async Task APacketStampedAtOrBeforeAsOf_IsStoredAfterIt()
    {
        // The relay came back with its clock set back: clients were already told that this time is complete.
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.Ingest.OnAliveAsync(Moment.Now(f.Time), CancellationToken.None);
        var told = f.Relay.AsOfMs;

        await f.FeedChannelAsync(Fast, 1, 1, at: told - 5_000);

        var filed = Assert.Single(await StoredAsync(f, Fast.Bucket)).RelayTimeMs;
        Assert.True(filed > told);
        Assert.Equal(filed, f.Relay.AsOfMs); // whoever pages it has everything up to where it is filed, so a cursor covers it
    }

    [Fact]
    public async Task APacketLargerThanTheRelayTakes_IsNotStored()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        byte[] big = [.. TestEnvelope.Channel(1, 1, Fast.ChannelName!, Fast.ChannelHash, false), 0x7A, .. VarInt(20_000), .. new byte[20_000]];
        await f.FeedAsync(TestEnvelope.ChannelTopic(Fast.ChannelName!), big, HistoryFixture.Props(RelayProperties.SourceRadio, 10));
        Assert.Empty(await StoredAsync(f, Fast.Bucket));

        static byte[] VarInt(int n) => [(byte)(n % 128 | 0x80), (byte)(n / 128 % 128 | 0x80), (byte)(n / 16384)];
    }

    [Fact]
    public async Task APacketOnItsWayInWhenTheLastKeeperGoes_DoesNotStay()
    {
        var adding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        f.Trusted.Setup(t => t.GetTrustAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(async () => { await adding.Task; return TrustLevel.None; });
        var packet = f.FeedChannelAsync(Fast, Alice.Node, 1, 10, RelayProperties.SourceWebProven, Alice.Key); // it has seen that Fast is kept
        await f.Service.UnkeepAsync(HistoryFixture.Admin.Caller, Fast.ToString());
        adding.SetResult();
        await packet;

        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task APacketThatIsNotStored_StillMovesAsOf()
    {
        var f = new HistoryFixture();
        await f.FeedChannelAsync(Fast, 1, 1, at: Epoch(50)); // nothing kept
        Assert.Equal(Epoch(50), f.Relay.AsOfMs);

        static long Epoch(long n) => HistoryFixture.Epoch + n;
    }

    [Fact]
    public void NeverPublishes_TheModuleReferencesNoMqttClient()
    {
        // Radio safety, structurally: the ingest handler and the module reference no MQTT client at all.
        var referenced = typeof(HistoryModule).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.DoesNotContain("MQTTnet", referenced);
    }
}
