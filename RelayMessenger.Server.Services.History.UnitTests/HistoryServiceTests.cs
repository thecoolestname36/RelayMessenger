using Moq;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

public sealed class HistoryServiceTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId Hiking = HistoryFixture.Hiking;
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();
    private static readonly Person SameNodeOne = Person.FromPrivate(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"));
    private static readonly Person SameNodeTwo = Person.FromPrivate(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"));

    private static KeyedConversationId OtherKey(KeyedConversationId c) => Chans.Sibling(c);

    private static HistoryPageRequest Page(Person who, IEnumerable<KeyedConversationId> cs, long after = 0, long? before = null, int limit = 500)
        => new(cs.Select(c => Chans.Page(who, c)).ToArray(), after, before, limit);

    // ---- sync ----

    [Fact]
    public async Task Sync_And_Page_AnswerNotReady_BeforeTheFirstConnack()
    {
        using var f = new HistoryFixture(connected: false);
        var sync = await f.Service.SyncAsync(Alice.Caller, Chans.Sync(Alice, Fast));
        Assert.Equal((503, ServicesErrors.NotReady), (sync.Failure!.Status, sync.Failure.Code));
        var page = await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast]));
        Assert.Equal(503, page.Failure!.Status);
        f.Connect();
        Assert.True((await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest([]))).IsOk);
    }

    [Fact]
    public async Task Sync_ReportsEpochAndStatuses_SkippingWhatItCannotServe()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, Chans.DirectSide(Fast));
        var foreign = Person.Dm(Bob, Carol);
        var r = await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest([
            Chans.Entry(Alice, Fast), Chans.Entry(Alice, Chans.DirectSide(Fast)), Chans.Entry(Alice, Hiking), new ConversationProof("garbage"), new ConversationProof("ch:1:LongFast"),
            new ConversationProof(foreign.ToString()), Chans.Entry(Alice, Fast), Chans.Entry(Alice, OtherKey(Fast)), null!]));
        Assert.Equal(HistoryFixture.Epoch, r.Value!.EpochMs);
        Assert.Equal(
            [(Fast.ToString(), true), (Chans.DirectSide(Fast).ToString(), true), (Hiking.ToString(), false), (OtherKey(Fast).ToString(), false)],
            r.Value.Statuses.Select(s => (s.Conversation, s.Stored)));
    }

    [Fact]
    public async Task AChannelEntry_WithoutItsOwnCertificate_IsSkipped_InSyncAndStatus()
    {
        using var f = new HistoryFixture();
        var direct = Chans.DirectSide(Fast);
        await f.ApproveAsync(Fast, direct);
        var entries = new[]
        {
            new ConversationProof(Fast.ToString()),                                  // no certificate
            new ConversationProof(Fast.ToString(), Chans.Proof(Bob, Fast)),          // somebody else's certificate
            new ConversationProof(Hiking.ToString(), Chans.Proof(Alice, Fast)),      // another channel's certificate
            new ConversationProof(direct.ToString()),
            new ConversationProof(direct.ToString(), Chans.Proof(Bob, direct)),
            new ConversationProof(direct.ToString(), Chans.Proof(Alice, Fast)),      // the channel's other side's
            new ConversationProof(Fast.ToString(), Chans.Proof(Alice, direct)),
            Chans.Entry(Alice, OtherKey(Fast)),                                      // a good one for another key
        };
        var sync = (await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest(entries))).Value!;
        Assert.Equal([OtherKey(Fast).ToString()], sync.Statuses.Select(s => s.Conversation));
        var status = (await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest(entries))).Value!;
        Assert.Equal([OtherKey(Fast).ToString()], status.Statuses.Select(s => s.Conversation));
        // with her own certificates she is served
        Assert.Equal([Fast.ToString(), direct.ToString()],
            (await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest([Chans.Entry(Alice, Fast), Chans.Entry(Alice, direct)]))).Value!.Statuses.Select(s => s.Conversation));
    }

    [Fact]
    public async Task Sync_TooManyConversations_IsABadRequest()
    {
        using var f = new HistoryFixture();
        var r = await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest(Enumerable.Repeat(Chans.Entry(Alice, Fast), 201).ToArray()));
        Assert.Equal(ServicesErrors.BadRequest, r.Failure!.Code);
    }

    [Fact]
    public async Task TheOtherPerson_IsToldOfAStoredConversation_WithoutNamingIt()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(dm); // Alice asked for it
        var s = Assert.Single((await f.SyncAsync(Bob)).Statuses);
        Assert.Equal((dm.ToString(), true), (s.Conversation, s.Stored));
        Assert.Empty((await f.SyncAsync(Carol)).Statuses); // not Carol's
        Assert.Single((await f.SyncAsync(Bob, dm)).Statuses); // and not listed twice when the client names it too
    }

    [Fact]
    public async Task Sync_AddsEveryStoredMessageConversationOfTheCallersKey_AndNoOtherKeysWithThatNode()
    {
        using var f = new HistoryFixture();
        Assert.Equal(SameNodeOne.Node, SameNodeTwo.Node);
        var mine = Person.Dm(SameNodeOne, Bob);
        var another = Person.Dm(SameNodeOne, Carol);
        var theirs = Person.Dm(SameNodeTwo, Alice);
        await f.ApproveAsync(mine);
        await f.ApproveAsync(another);
        await f.ApproveAsync(theirs);

        Assert.Equal(new[] { mine.ToString(), another.ToString() }.Order(StringComparer.Ordinal), (await f.SyncAsync(SameNodeOne)).Statuses.Select(s => s.Conversation));
        Assert.Equal([theirs.ToString()], (await f.SyncAsync(SameNodeTwo)).Statuses.Select(s => s.Conversation));
        Assert.Empty((await f.SyncAsync(Person.New())).Statuses);
    }

    // ---- page ----

    [Fact]
    public async Task Page_IsNewestFirstAcrossConversations_WithLimitMoreAndBefore()
    {
        using var f = new HistoryFixture();
        var hikingDirect = Chans.DirectSide(Hiking);
        await f.ApproveAsync(Fast);
        await f.ApproveAsync(hikingDirect);
        await f.SyncAsync(Alice, Fast, hikingDirect);
        for (uint i = 1; i <= 5; i++) { await f.FeedChannelAsync(Fast, 1, i, at: i * 100); await f.FeedDirectChannelAsync(hikingDirect, Bob, 100 + i, at: i * 100 + 50); }
        var all = await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, hikingDirect]));
        Assert.Equal([550, 500, 450, 400, 350, 300, 250, 200, 150, 100], all.Value!.Packets.Select(p => p.RelayTimeMs));
        Assert.False(all.Value.More);

        var first = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, hikingDirect], limit: 4))).Value!;
        Assert.Equal([550, 500, 450, 400], first.Packets.Select(p => p.RelayTimeMs));
        Assert.True(first.More);
        var second = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, hikingDirect], before: first.NextBeforeMs, limit: 4))).Value!;
        Assert.Equal([350, 300, 250, 200], second.Packets.Select(p => p.RelayTimeMs));
        var third = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, hikingDirect], before: second.NextBeforeMs, limit: 4))).Value!;
        Assert.Equal([150, 100], third.Packets.Select(p => p.RelayTimeMs));
        Assert.False(third.More);
    }

    [Fact]
    public async Task Page_RespectsAfterBeforeAndEachConversationsFromMs()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.ApproveAsync(Hiking);
        await f.SyncAsync(Alice, Fast, Hiking);
        for (uint i = 1; i <= 5; i++) { await f.FeedChannelAsync(Fast, 1, i, at: i * 100); await f.FeedChannelAsync(Hiking, 2, 100 + i, at: i * 100 + 50); }
        var r = await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([Chans.Page(Alice, Fast, 300), Chans.Page(Alice, Hiking)], 150, 450, 500));
        // Fast: only after 300 (400, 500 -> 400 within before); Hiking: after 150 and up to 450 (250, 350, 450)
        Assert.Equal([450, 400, 350, 250], r.Value!.Packets.Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task Page_CarriesTopicPayloadAndTheCurrentAsOf()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.SyncAsync(Alice, Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: HistoryFixture.Epoch + 77);
        var r = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast]))).Value!;
        var p = Assert.Single(r.Packets);
        Assert.Equal(TestEnvelope.ChannelTopic("LongFast"), p.Topic);
        Assert.Equal(TestEnvelope.Channel(1, 1, "LongFast", Fast.ChannelHash), p.Payload);
        Assert.Equal(HistoryFixture.Epoch + 77, r.AsOfMs);
    }

    [Fact]
    public async Task APage_ForAMessageConversationTheCallerIsNotIn_IsRefused()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(dm);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 100);
        Assert.Single(await f.AllAsync(Alice, dm));
        Assert.Single(await f.AllAsync(Bob, dm));

        var carol = await f.Service.PageAsync(Carol.Caller, Page(Carol, [dm]));
        Assert.Equal((403, ServicesErrors.Forbidden), (carol.Failure!.Status, carol.Failure.Code));
        // one foreign conversation refuses the whole request: no packets leak next to a legitimate entry
        var mixed = await f.Service.PageAsync(Carol.Caller, Page(Carol, [Fast, dm]));
        Assert.Equal(403, mixed.Failure!.Status);
    }

    [Fact]
    public async Task APage_ForAChannelWithoutThatSidesCertificate_IsRefused()
    {
        using var f = new HistoryFixture();
        var direct = Chans.DirectSide(Fast);
        await f.ApproveAsync(Fast, direct);
        await f.SyncAsync(Alice, Fast, direct);
        await f.FeedChannelAsync(Fast, 1, 1, at: 100);
        await f.FeedDirectChannelAsync(direct, Bob, 2, at: 200);
        Assert.Single(await f.AllAsync(Alice, Fast));
        Assert.Single(await f.AllAsync(Alice, direct));

        foreach (var (side, other) in new[] { (Fast, direct), (direct, Fast) })
            foreach (var proof in new string?[] { null, Chans.Proof(Bob, side), Chans.Proof(Alice, Hiking), Chans.Proof(Alice, other), "", new string('A', 88) })
            {
                var r = await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([new PageConversation(side.ToString(), null, proof)], 0, null, 500));
                Assert.Equal((403, ServicesErrors.Forbidden), (r.Failure!.Status, r.Failure.Code));
            }
        // one entry without a certificate refuses the whole request, a good entry next to it does not help
        var mixed = await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([Chans.Page(Alice, Fast), new PageConversation(Hiking.ToString())], 0, null, 500));
        Assert.Equal(403, mixed.Failure!.Status);
    }

    [Theory]
    [InlineData(0, 0, null)]       // limit 0
    [InlineData(501, 0, null)]     // over the cap
    [InlineData(10, -1, null)]     // negative after
    [InlineData(10, 50, 40L)]       // before < after
    public async Task Page_RejectsMalformedRequests(int limit, long after, long? before)
    {
        using var f = new HistoryFixture();
        var r = await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast], after, before, limit));
        Assert.Equal(ServicesErrors.BadRequest, r.Failure!.Code);
    }

    [Fact]
    public async Task Page_RejectsAnUnparseableConversation_AndTooMany()
    {
        using var f = new HistoryFixture();
        Assert.Equal(400, (await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([new PageConversation("nonsense")], 0, null, 10))).Failure!.Status);
        Assert.Equal(400, (await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest(Enumerable.Repeat(Chans.Page(Alice, Fast), 201).ToArray(), 0, null, 10))).Failure!.Status);
    }

    // ---- what is approved, by the whole id ----

    [Fact]
    public async Task AChannel_IsServedOnlyWhileItsExactIdIsApproved()
    {
        using var f = new HistoryFixture();
        var other = OtherKey(Fast);
        await f.ApproveAsync(Fast);
        await f.SyncAsync(Alice, Fast, other);
        await f.FeedChannelAsync(Fast, 1, 1, at: 100);
        Assert.Single(await f.AllAsync(Alice, Fast));
        // the same (name, hash) with another key: another group's channel, nothing to read
        Assert.Empty(await f.AllAsync(Alice, other));
        Assert.False(Assert.Single((await f.SyncAsync(Alice, other)).Statuses).Stored);
        // a channel nobody approved, and a side nobody asked for
        Assert.Empty(await f.AllAsync(Alice, Hiking));
        Assert.Empty(await f.AllAsync(Alice, Chans.DirectSide(Fast)));
        await f.TakeBackAsync(Fast);
        Assert.Empty(await f.AllAsync(Alice, Fast));
    }

    /// <summary>
    /// A key whose bytes cancel out leaves the name's own hash: on <c>msh/</c> the channel then looks like the unencrypted one of that
    /// name, which anybody may name without a proof.
    /// </summary>
    [Fact]
    public async Task NamingAChannelAsUnencrypted_NeverOpensThePacketsOfOneThatHasAKey()
    {
        using var f = new HistoryFixture();
        var open = Chans.Make("Open", []);
        var keyed = Chans.Make("Open", [7, 7, 9, 9, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6]);
        Assert.Equal((open.Bucket, true, false), (keyed.Bucket, open.IsKeyless, keyed.IsKeyless));
        await f.ApproveAsync(keyed);
        await f.SyncAsync(Alice, keyed);
        Assert.False(Assert.Single((await f.SyncAsync(Carol, open)).Statuses).Stored); // Carol has no key, and needs none to name it
        await f.FeedChannelAsync(keyed, 1, 1, at: 100);

        Assert.Single(await f.AllAsync(Alice, keyed));
        Assert.Empty(await f.AllAsync(Carol, open));
        Assert.False(Assert.Single((await f.Service.StatusAsync(Carol.Caller, new HistoryStatusRequest([Chans.Entry(Carol, open)]))).Value!.Statuses).Stored);
        // and the two can never be stored side by side
        Assert.Equal(ServicesErrors.NameTaken, await f.TryApproveAsync(open));
    }

    [Fact]
    public async Task AnUnencryptedChannel_IsStoredAsRadiosSendIt_AndAnyProvenKeyThatNamesItLoadsIt()
    {
        using var f = new HistoryFixture();
        var open = Chans.Make("Open", []);
        var direct = Chans.DirectSide(open);
        await f.ApproveAsync(open, direct);
        await f.SyncAsync(Alice, open, direct);
        await f.SyncAsync(Carol, open);
        await f.FeedChannelAsync(open, 1, 1, at: 10);                              // a radio's: the encrypted form, with nothing encrypted
        await f.FeedChannelAsync(open, 1, 2, at: 20, decoded: true);               // a gateway's open upload: nothing tells whose channel it is
        await f.FeedDirectChannelAsync(direct, Bob, 3, at: 30);

        Assert.Equal([30L, 10L], (await f.AllAsync(Alice, open, direct)).Select(p => p.RelayTimeMs));
        Assert.Equal([10L], (await f.AllAsync(Carol, open)).Select(p => p.RelayTimeMs)); // she names it, that is all it takes
        // its Direct side takes a certificate, as any
        Assert.Equal(403, (await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new PageConversation(direct.ToString())], 0, null, 10))).Failure!.Status);
        // and a hash that is not the name's own names no unencrypted channel
        var wrong = KeyedConversationId.Channel("Open", (byte)(open.ChannelHash ^ 1), ChannelKeyId.Keyless);
        Assert.Equal(403, (await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new PageConversation(wrong.ToString())], 0, null, 10))).Failure!.Status);
    }

    [Fact]
    public async Task AnApprovalForAnotherService_StoresNothing()
    {
        using var f = new HistoryFixture();
        foreach (var what in ApprovalKinds.All.Except([ApprovalKinds.History])) f.Approvals.Add(what, Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        Assert.False(Assert.Single((await f.SyncAsync(Alice, Fast)).Statuses).Stored);
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
    }

    [Fact]
    public async Task AMessageConversation_IsStoredOnlyWhileApproved_ForBothPeople()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 9);
        await f.ApproveAsync(dm); // only Alice asked
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 2, at: 10);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 3, at: 11);
        Assert.Equal([11L, 10L], (await f.AllAsync(Alice, dm)).Select(p => p.RelayTimeMs));
        Assert.Equal([11L, 10L], (await f.AllAsync(Bob, dm)).Select(p => p.RelayTimeMs));

        await f.TakeBackAsync(dm);
        Assert.Empty(await f.AllAsync(Alice, dm));
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 4, at: 12);
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
    }

    // ---- purge and overview ----

    [Fact]
    public async Task AdminPurge_DeletesPacketsButNotTheApproval_OneConversationOrEverything()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.ApproveAsync(Hiking);
        await f.SyncAsync(Alice, Fast, Hiking);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10); await f.FeedChannelAsync(Hiking, 1, 2, at: 11);
        // The bucket as the overview lists it, which is what the admin's page sends back.
        var listed = (await f.Service.OverviewAsync()).Value!.Usage.Single(u => u.Conversation.EndsWith("LongFast")).Conversation;
        Assert.Equal(1, (await f.Service.PurgeAsync(new AdminPurgeBody(listed))).Value!.Count);
        Assert.Equal([Fast], f.Nudges);
        Assert.Empty(await f.AllAsync(Alice, Fast));
        Assert.Single(await f.AllAsync(Alice, Hiking));
        await f.FeedChannelAsync(Fast, 1, 3, at: 12); // still approved: stored again
        Assert.Single(await f.AllAsync(Alice, Fast));
        f.Nudges.Clear();
        Assert.Equal(2, (await f.Service.PurgeAsync(new AdminPurgeBody(Everything: true))).Value!.Count);
        Assert.Equal(new HashSet<KeyedConversationId> { Hiking, Fast }, f.Nudges.ToHashSet());
        Assert.Empty((await f.Service.OverviewAsync()).Value!.Usage);
    }

    [Fact]
    public async Task AdminPurge_NeedsOneBucketOrTheWordEverything()
    {
        using var f = new HistoryFixture();
        Assert.Equal(400, (await f.Service.PurgeAsync(new AdminPurgeBody("nonsense"))).Failure!.Status);
        Assert.Equal(400, (await f.Service.PurgeAsync(new AdminPurgeBody())).Failure!.Status); // "everything" has to be said
        Assert.Equal(400, (await f.Service.PurgeAsync(new AdminPurgeBody(Fast.Bucket.ToString(), Everything: true))).Failure!.Status);
    }

    [Fact]
    public async Task AdminPurge_OfAMessageConversation_DeletesBothItsBuckets()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(dm);
        await f.FeedPkiAsync(Alice, Bob, 1, at: 10);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 2, at: 11);
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total);
        Assert.Equal(2, (await f.Service.PurgeAsync(new AdminPurgeBody(dm.Bucket.ToString()))).Value!.Count);
        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
        Assert.Equal([dm], f.Nudges);
    }

    [Fact]
    public async Task Nudges_GoOutWhenWhatIsStoredIsDeleted_NeverPerPacket()
    {
        using var f = new HistoryFixture();
        var direct = Chans.DirectSide(Fast);
        await f.ApproveAsync(Fast, direct);
        for (uint i = 1; i <= 20; i++) await f.FeedChannelAsync(Fast, 1, i, at: i);
        await f.SyncAsync(Alice, Fast, direct);
        Assert.Empty(f.Nudges);
        await f.Service.PurgeAsync(new AdminPurgeBody(Fast.Bucket.ToString()));
        Assert.Equal([Fast], f.Nudges);
        f.Nudges.Clear();
        await f.TakeBackAsync(Fast, direct);
        Assert.Equal([Fast, direct], f.Nudges);
    }

    [Fact]
    public async Task AFailingHub_DoesNotFailTheChange()
    {
        using var f = new HistoryFixture();
        f.Hub.Setup(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("hub down"));
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        Assert.Equal(1, (await f.Service.PurgeAsync(new AdminPurgeBody(Everything: true))).Value!.Count);
        await f.TakeBackAsync(Fast);
    }

    [Fact]
    public async Task Overview_ListsWhatTheStoreHolds_AndItsOwnLimit()
    {
        using var f = new HistoryFixture(maxPackets: 1234);
        await f.ApproveAsync(Fast);
        await f.ApproveAsync(Hiking);
        await f.SyncAsync(Alice, Hiking); // joined, but nothing stored: not listed
        await f.FeedChannelAsync(Fast, 1, 1, at: 100);
        await f.FeedChannelAsync(Fast, 2, 2, at: 300, source: RelayProperties.SourceWeb);
        var o = (await f.Service.OverviewAsync()).Value!;
        Assert.Equal((1234, 2), (o.MaxPackets, o.TotalPackets));
        var usage = Assert.Single(o.Usage);
        Assert.Equal(("ch:" + Fast.ChannelHash + ":LongFast", 2, 1, 100L, 300L), (usage.Conversation, usage.Packets, usage.Unproven, usage.OldestMs, usage.NewestMs));
    }
}
