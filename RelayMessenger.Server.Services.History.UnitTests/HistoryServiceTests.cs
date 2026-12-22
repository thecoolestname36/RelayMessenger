using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.History.Storage;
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
    private static readonly Person Admin = HistoryFixture.Admin;
    private static readonly Person SameNodeOne = Person.FromPrivate(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"));
    private static readonly Person SameNodeTwo = Person.FromPrivate(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"));

    private static KeyedConversationId OtherKey(KeyedConversationId c) => Chans.Sibling(c);

    private static async Task<HistoryStatus> LeaseAsync(HistoryFixture f, Person who, KeyedConversationId c)
    {
        var r = await f.Service.AddLeaseAsync(who.Caller, Chans.Lease(who, c));
        Assert.True(r.IsOk, r.Failure?.Detail);
        return r.Value;
    }

    private static HistoryPageRequest Page(Person who, IEnumerable<KeyedConversationId> cs, long after = 0, long? before = null, int limit = 500)
        => new(cs.Select(c => Chans.Page(who, c)).ToArray(), after, before, limit);

    // ---- sync ----

    [Fact]
    public async Task Sync_And_Page_AnswerNotReady_BeforeTheFirstConnack()
    {
        var f = new HistoryFixture(connected: false);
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
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await LeaseAsync(f, Alice, Hiking);
        var foreignDm = Person.Dm(Bob, Carol);
        var r = await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest([
            Chans.Entry(Alice, Fast), Chans.Entry(Alice, Hiking), new ConversationProof("garbage"), new ConversationProof("ch:1:LongFast"),
            new ConversationProof(foreignDm.ToString()), Chans.Entry(Alice, Fast), Chans.Entry(Alice, OtherKey(Fast))]));
        Assert.Equal(HistoryFixture.Epoch, r.Value!.EpochMs);
        Assert.Equal(
            [(Fast.ToString(), true, true, false), (Hiking.ToString(), true, false, true), (OtherKey(Fast).ToString(), false, false, false)],
            r.Value.Statuses.Select(s => (s.Conversation, s.Stored, s.Kept, s.Mine)));
    }

    [Fact]
    public async Task AChannelEntry_WithoutACertificate_IsSkipped_InSyncAndStatus()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        var entries = new[]
        {
            new ConversationProof(Fast.ToString()),                                  // no certificate
            new ConversationProof(Fast.ToString(), Chans.Proof(Bob, Fast)),          // somebody else's certificate
            new ConversationProof(Hiking.ToString(), Chans.Proof(Alice, Fast)),      // another channel's certificate
            Chans.Entry(Alice, OtherKey(Fast)),                                      // a good one for another key
        };
        var sync = (await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest(entries))).Value!;
        Assert.Equal([OtherKey(Fast).ToString()], sync.Statuses.Select(s => s.Conversation));
        var status = (await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest(entries))).Value!;
        Assert.Equal([OtherKey(Fast).ToString()], status.Statuses.Select(s => s.Conversation));
        // with her own certificate she is served
        Assert.Equal([Fast.ToString()], (await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest([Chans.Entry(Alice, Fast)]))).Value!.Statuses.Select(s => s.Conversation));
    }

    [Fact]
    public async Task Sync_TooManyConversations_IsABadRequest()
    {
        var f = new HistoryFixture();
        var r = await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest(Enumerable.Repeat(Chans.Entry(Alice, Fast), 201).ToArray()));
        Assert.Equal(ServicesErrors.BadRequest, r.Failure!.Code);
    }

    [Fact]
    public async Task UntrustedRecipient_IsToldOfADmKeptForThem()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await LeaseAsync(f, Alice, dm); // Alice is approved and turned history on; Bob is nobody (no trust, no lease)
        var bob = await f.Service.SyncAsync(Bob.Caller, new HistorySyncRequest([]));
        var s = Assert.Single(bob.Value!.Statuses);
        Assert.Equal((dm.ToString(), true, false, false), (s.Conversation, s.Stored, s.Kept, s.Mine));
        Assert.Empty((await f.Service.SyncAsync(Carol.Caller, new HistorySyncRequest([]))).Value!.Statuses); // not Carol's
        // and not listed twice when the client names it too
        Assert.Single((await f.Service.SyncAsync(Bob.Caller, new HistorySyncRequest([new ConversationProof(dm.ToString())]))).Value!.Statuses);
    }

    [Fact]
    public async Task Sync_AddsEveryStoredDmOfTheCallersKey_AndNoOtherKeysWithThatNode()
    {
        var f = new HistoryFixture();
        Assert.Equal(SameNodeOne.Node, SameNodeTwo.Node);
        var mine = Person.Dm(SameNodeOne, Bob);
        var another = Person.Dm(SameNodeOne, Carol);
        var theirs = Person.Dm(SameNodeTwo, Alice);
        await LeaseAsync(f, SameNodeOne, mine);
        await LeaseAsync(f, SameNodeOne, another);
        await LeaseAsync(f, SameNodeTwo, theirs);

        Assert.Equal(new[] { mine.ToString(), another.ToString() }.Order(StringComparer.Ordinal),
            (await f.Service.SyncAsync(SameNodeOne.Caller, new HistorySyncRequest([]))).Value!.Statuses.Select(s => s.Conversation));
        Assert.Equal([theirs.ToString()], (await f.Service.SyncAsync(SameNodeTwo.Caller, new HistorySyncRequest([]))).Value!.Statuses.Select(s => s.Conversation));
        // a key with that node number but no DM gets none
        Assert.Empty((await f.Service.SyncAsync(Person.New().Caller, new HistorySyncRequest([]))).Value!.Statuses);
    }

    [Fact]
    public async Task Status_CarriesTheAskingKeysAccessRequest_ForThatConversationOnly()
    {
        var f = new HistoryFixture();
        f.Requests.Setup(r => r.GetAsync(Bob.Key, It.IsAny<CancellationToken>())).ReturnsAsync(new AccessRequestState(AccessRequestStates.Pending, ServicesModules.History, Fast.ToString()));
        var sync = await f.Service.SyncAsync(Bob.Caller, Chans.Sync(Bob, Fast, Hiking));
        Assert.Equal([AccessRequestStates.Pending, null], sync.Value!.Statuses.Select(s => s.Request));
        var status = await f.Service.StatusAsync(Bob.Caller, new HistoryStatusRequest([Chans.Entry(Bob, Fast)]));
        Assert.Equal(AccessRequestStates.Pending, Assert.Single(status.Value!.Statuses).Request);
        var other = await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest([Chans.Entry(Alice, Fast)]));
        Assert.Null(Assert.Single(other.Value!.Statuses).Request);
    }

    // ---- page ----

    [Fact]
    public async Task Page_IsNewestFirstAcrossConversations_WithLimitMoreAndBefore()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast); await f.KeepAsync(Hiking);
        for (uint i = 1; i <= 5; i++) { await f.FeedChannelAsync(Fast, 1, i, at: i * 100); await f.FeedChannelAsync(Hiking, 2, 100 + i, at: i * 100 + 50); }
        var all = await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, Hiking]));
        Assert.Equal([550, 500, 450, 400, 350, 300, 250, 200, 150, 100], all.Value!.Packets.Select(p => p.RelayTimeMs));
        Assert.False(all.Value.More);

        var first = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, Hiking], limit: 4))).Value!;
        Assert.Equal([550, 500, 450, 400], first.Packets.Select(p => p.RelayTimeMs));
        Assert.True(first.More);
        var second = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, Hiking], before: first.Packets[^1].RelayTimeMs - 1, limit: 4))).Value!;
        Assert.Equal([350, 300, 250, 200], second.Packets.Select(p => p.RelayTimeMs));
        var third = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast, Hiking], before: second.Packets[^1].RelayTimeMs - 1, limit: 4))).Value!;
        Assert.Equal([150, 100], third.Packets.Select(p => p.RelayTimeMs));
        Assert.False(third.More);
    }

    [Fact]
    public async Task Page_RespectsAfterBeforeAndEachConversationsFromMs()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast); await f.KeepAsync(Hiking);
        for (uint i = 1; i <= 5; i++) { await f.FeedChannelAsync(Fast, 1, i, at: i * 100); await f.FeedChannelAsync(Hiking, 2, 100 + i, at: i * 100 + 50); }
        var r = await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([Chans.Page(Alice, Fast, 300), Chans.Page(Alice, Hiking)], 150, 450, 500));
        // Fast: only after 300 (400, 500 -> 400 within before); Hiking: after 150 and up to 450 (250, 350, 450)
        Assert.Equal([450, 400, 350, 250], r.Value!.Packets.Select(p => p.RelayTimeMs));
    }

    [Fact]
    public async Task Page_CarriesTopicPayloadAndTheCurrentAsOf()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: HistoryFixture.Epoch + 77);
        var r = (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast]))).Value!;
        var p = Assert.Single(r.Packets);
        Assert.Equal(TestEnvelope.ChannelTopic("LongFast"), p.Topic);
        Assert.Equal(TestEnvelope.Channel(1, 1, "LongFast", Fast.ChannelHash), p.Payload);
        Assert.Equal(HistoryFixture.Epoch + 77, r.AsOfMs);
    }

    [Fact]
    public async Task APage_ForADmTheCallerIsNotIn_IsRefused()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await LeaseAsync(f, Alice, dm);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 100);
        Assert.Single((await f.Service.PageAsync(Alice.Caller, Page(Alice, [dm]))).Value!.Packets);
        Assert.Single((await f.Service.PageAsync(Bob.Caller, Page(Bob, [dm]))).Value!.Packets);

        var carol = await f.Service.PageAsync(Carol.Caller, Page(Carol, [dm]));
        Assert.Equal((403, ServicesErrors.Forbidden), (carol.Failure!.Status, carol.Failure.Code));
        // one foreign DM refuses the whole request: no packets leak next to a legitimate entry
        var mixed = await f.Service.PageAsync(Carol.Caller, Page(Carol, [Fast, dm]));
        Assert.Equal(403, mixed.Failure!.Status);
    }

    [Fact]
    public async Task APage_ForAChannelWithoutACertificate_IsRefused()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 100);
        Assert.Single((await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast]))).Value!.Packets);

        foreach (var proof in new string?[] { null, Chans.Proof(Bob, Fast), Chans.Proof(Alice, Hiking), "", new string('A', 88) })
        {
            var r = await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([new PageConversation(Fast.ToString(), null, proof)], 0, null, 500));
            Assert.Equal((403, ServicesErrors.Forbidden), (r.Failure!.Status, r.Failure.Code));
        }
        // one entry without a certificate refuses the whole request, a good entry next to it does not help
        var mixed = await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([Chans.Page(Alice, Fast), new PageConversation(Hiking.ToString())], 0, null, 500));
        Assert.Equal(403, mixed.Failure!.Status);
    }

    [Fact]
    public async Task Page_ServesAChannelOnlyWhileItsExactKeyIdIsKept()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 100);
        Assert.Single((await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast]))).Value!.Packets);
        // the same (name, hash) with another key id: another group's channel, nothing to read
        Assert.Empty((await f.Service.PageAsync(Alice.Caller, Page(Alice, [OtherKey(Fast)]))).Value!.Packets);
        // a channel nobody keeps
        Assert.Empty((await f.Service.PageAsync(Alice.Caller, Page(Alice, [Hiking]))).Value!.Packets);
        // once unkept, its packets are gone and it is not served
        await f.Service.UnkeepAsync(Admin.Caller, Fast.ToString());
        Assert.Empty((await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast]))).Value!.Packets);
    }

    [Theory]
    [InlineData(0, 0, null)]       // limit 0
    [InlineData(501, 0, null)]     // over the cap
    [InlineData(10, -1, null)]     // negative after
    [InlineData(10, 50, 40L)]       // before < after
    public async Task Page_RejectsMalformedRequests(int limit, long after, long? before)
    {
        var f = new HistoryFixture();
        var r = await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast], after, before, limit));
        Assert.Equal(ServicesErrors.BadRequest, r.Failure!.Code);
    }

    [Fact]
    public async Task Page_RejectsAnUnparseableConversation_AndTooMany()
    {
        var f = new HistoryFixture();
        Assert.Equal(400, (await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([new PageConversation("nonsense")], 0, null, 10))).Failure!.Status);
        Assert.Equal(400, (await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest(Enumerable.Repeat(Chans.Page(Alice, Fast), 201).ToArray(), 0, null, 10))).Failure!.Status);
    }

    // ---- leases ----

    [Fact]
    public async Task Lease_AddListRemove_AndRemoveAll()
    {
        var f = new HistoryFixture();
        Assert.Equal((true, true, true), Tuple(await LeaseAsync(f, Alice, Fast)));
        await LeaseAsync(f, Alice, Hiking);
        await LeaseAsync(f, Bob, Fast);
        Assert.Equal([Fast.ToString(), Hiking.ToString()], (await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);
        Assert.Equal([Fast.ToString()], (await f.Service.ListLeasesAsync(Bob.Caller)).Value!.Conversations);
        // adding again changes nothing
        await LeaseAsync(f, Alice, Fast);
        Assert.Equal(2, (await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations.Length);

        var removed = (await f.Service.RemoveLeaseAsync(Alice.Caller, Fast.ToString())).Value!;
        Assert.Equal((true, false), (removed.Stored, removed.Mine)); // Bob still keeps it
        Assert.Equal(1, (await f.Service.RemoveAllLeasesAsync(Alice.Caller)).Value!.Count);
        Assert.Empty((await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);
        Assert.Single((await f.Service.ListLeasesAsync(Bob.Caller)).Value!.Conversations);

        static (bool, bool, bool) Tuple(HistoryStatus s) => (s.Stored, s.Mine, !s.Kept);
    }

    [Fact]
    public async Task Lease_LimitPerIdentity_IsBusy()
    {
        var f = new HistoryFixture();
        var peers = Enumerable.Range(0, ServicesLimits.MaxLeasesPerIdentity).Select(_ => Person.New()).ToArray();
        foreach (var peer in peers) await LeaseAsync(f, Alice, Person.Dm(Alice, peer));
        var over = await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, Person.Dm(Alice, Person.New())));
        Assert.Equal((429, ServicesErrors.Busy), (over.Failure!.Status, over.Failure.Code));
        // one she already holds is not "new": still fine
        await LeaseAsync(f, Alice, Person.Dm(Alice, peers[0]));
        await LeaseAsync(f, Bob, Fast); // another identity has its own budget
    }

    [Fact]
    public async Task ALease_NeedsAMember()
    {
        var f = new HistoryFixture();
        var foreign = await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, Person.Dm(Bob, Carol)));
        Assert.Equal((403, ServicesErrors.Forbidden), (foreign.Failure!.Status, foreign.Failure.Code));
        Assert.Equal(400, (await f.Service.AddLeaseAsync(Alice.Caller, new LeaseBody("nonsense"))).Failure!.Status);

        // a channel: no certificate, another member's certificate, another channel's certificate
        foreach (var proof in new string?[] { null, Chans.Proof(Bob, Fast), Chans.Proof(Alice, Hiking) })
        {
            var r = await f.Service.AddLeaseAsync(Alice.Caller, new LeaseBody(Fast.ToString(), proof));
            Assert.Equal((403, ServicesErrors.Forbidden), (r.Failure!.Status, r.Failure.Code));
        }
        Assert.Empty((await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);
        Assert.Empty((await f.Service.OverviewAsync()).Value!.Leases);

        await LeaseAsync(f, Alice, Fast);
        await LeaseAsync(f, Alice, Person.Dm(Alice, Bob));
        Assert.Equal(2, (await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations.Length);
    }

    [Fact]
    public async Task ADm_IsStoredOnlyWhileLeased_AndPurgedAtOnce()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await LeaseAsync(f, Alice, dm);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 10);
        Assert.Single(await f.AllAsync(Alice, dm));
        await f.Service.RemoveLeaseAsync(Alice.Caller, dm.ToString());
        Assert.Empty(await f.AllAsync(Alice, dm)); // purged at once
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 2, at: 11);
        Assert.Empty(await f.AllAsync(Alice, dm));
        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task DmLease_CoversBothMembers()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await LeaseAsync(f, Alice, dm);                                  // only Alice turned it on
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 10);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 2, at: 11);
        Assert.Equal(2, (await f.AllAsync(Bob, dm)).Count);              // Bob reads it too, on his own device
        Assert.Equal(2, (await f.AllAsync(Alice, dm)).Count);
        var bobSync = (await f.Service.SyncAsync(Bob.Caller, new HistorySyncRequest([new ConversationProof(dm.ToString())]))).Value!;
        Assert.Equal((true, false), (bobSync.Statuses[0].Stored, bobSync.Statuses[0].Mine)); // stored for him, but not his lease
        Assert.Empty((await f.Service.ListLeasesAsync(Bob.Caller)).Value!.Conversations);

        await LeaseAsync(f, Bob, dm);
        await f.Service.RemoveLeaseAsync(Alice.Caller, dm.ToString());   // Bob's lease keeps it for both
        Assert.Equal(2, (await f.AllAsync(Alice, dm)).Count);
        await f.Service.RemoveLeaseAsync(Bob.Caller, dm.ToString());
        Assert.Empty(await f.AllAsync(Alice, dm));
    }

    [Fact]
    public async Task KeylessChannel_CannotBeKeptOrLeased()
    {
        var f = new HistoryFixture();
        var open = Chans.Make("Open", []);
        Assert.True(open.IsKeyless);
        var lease = await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, open));
        Assert.Equal((409, ServicesErrors.Keyless), (lease.Failure!.Status, lease.Failure.Code));
        var keep = await f.Service.KeepAsync(Admin.Caller, new AdminKeepBody(open.ToString(), Admin.Key, new string('A', 88)));
        Assert.Equal((409, ServicesErrors.Keyless), (keep.Failure!.Status, keep.Failure.Code));
        // so nothing is ever stored for it, even from a radio
        await f.FeedChannelAsync(open, 1, 1, at: 10);
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
        Assert.Equal(403, (await f.Service.PageAsync(Alice.Caller, Page(Alice, [open]))).Failure!.Status); // no one is a member of it
        Assert.Empty((await f.Service.OverviewAsync()).Value!.Kept);
        Assert.Empty((await f.Service.OverviewAsync()).Value!.Leases);
    }

    [Fact]
    public async Task OneKeyPerChannelBucket_StillHolds()
    {
        var f = new HistoryFixture();
        var other = OtherKey(Fast);
        await f.KeepAsync(Fast);
        // a keep, or a lease, on the same (name, hash) with another key id: 409 name-taken
        var keep = await f.Service.KeepAsync(Admin.Caller, Chans.Keep(Admin, other));
        Assert.Equal((409, ServicesErrors.NameTaken), (keep.Failure!.Status, keep.Failure.Code));
        var lease = await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, other));
        Assert.Equal((409, ServicesErrors.NameTaken), (lease.Failure!.Status, lease.Failure.Code));
        Assert.Empty((await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);

        // a lease alone also holds the name
        await f.Service.UnkeepAsync(Admin.Caller, Fast.ToString());
        await LeaseAsync(f, Alice, Hiking);
        var hikingOther = OtherKey(Hiking);
        Assert.Equal(ServicesErrors.NameTaken, (await f.Service.KeepAsync(Admin.Caller, Chans.Keep(Admin, hikingOther))).Failure!.Code);
        // a different name or hash is unaffected, and so is the first key once the other keeper is gone
        await f.Service.RemoveLeaseAsync(Alice.Caller, Hiking.ToString());
        Assert.True((await f.Service.KeepAsync(Admin.Caller, Chans.Keep(Admin, hikingOther))).IsOk);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, KeyedConversationId.Channel("LongFast", (byte)(Fast.ChannelHash ^ 1), other.KeyId!)))).IsOk);
        // the first key's packets were never exposed to the second
        Assert.Empty(await f.AllAsync(Alice, other));
    }

    [Fact]
    public async Task Keep_SameKeyAgain_IsAccepted()
    {
        var f = new HistoryFixture();
        Assert.True((await f.Service.KeepAsync(Admin.Caller, Chans.Keep(Admin, Fast))).IsOk);
        var again = await f.Service.KeepAsync(Admin.Caller, Chans.Keep(Admin, Fast));
        Assert.True(again.IsOk);
        Assert.True(again.Value!.Kept);
        Assert.Single((await f.Service.OverviewAsync()).Value!.Kept);
        // a user with the same key leases it too, twice
        await LeaseAsync(f, Alice, Fast);
        await LeaseAsync(f, Bob, Fast);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, Fast))).IsOk);
    }

    [Fact]
    public async Task AnAdminKeep_NeedsAMembersCertificate()
    {
        var f = new HistoryFixture();
        string?[] proofs = [null, "", Chans.Proof(Alice, Fast), Chans.Proof(Admin, Hiking), new string('A', 88)];
        foreach (var proof in proofs)
        {
            // a certificate that does not verify for the key it names: none, another member's, another channel's, garbage
            var r = await f.Service.KeepAsync(Admin.Caller, new AdminKeepBody(Fast.ToString(), Admin.Key, proof ?? ""));
            Assert.Equal((400, ServicesErrors.WrongKey), (r.Failure!.Status, r.Failure.Code));
        }
        Assert.Equal(ServicesErrors.WrongKey, (await f.Service.KeepAsync(Admin.Caller, new AdminKeepBody(Fast.ToString(), Bob.Key, Chans.Proof(Alice, Fast)!))).Failure!.Code);
        Assert.Equal(ServicesErrors.BadRequest, (await f.Service.KeepAsync(Admin.Caller, new AdminKeepBody(Fast.ToString(), "not-a-key", Chans.Proof(Alice, Fast)!))).Failure!.Code);
        Assert.Empty((await f.Service.OverviewAsync()).Value!.Kept);

        // the member's own key and certificate, as the request of a member the admin is answering carries them
        Assert.True((await f.Service.KeepAsync(Admin.Caller, new AdminKeepBody(Fast.ToString(), Alice.Key, Chans.Proof(Alice, Fast)!))).IsOk);
        Assert.Equal([Fast.ToString()], (await f.Service.OverviewAsync()).Value!.Kept.Select(k => k.Conversation));
    }

    [Fact]
    public async Task Keep_OnlyChannels_AndBadIds()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob).ToString();
        Assert.Equal(400, (await f.Service.KeepAsync(Admin.Caller, new AdminKeepBody(dm, Alice.Key, "x"))).Failure!.Status);
        Assert.Equal(400, (await f.Service.KeepAsync(Admin.Caller, new AdminKeepBody("nonsense", Admin.Key, "x"))).Failure!.Status);
        Assert.Equal(400, (await f.Service.UnkeepAsync(Admin.Caller, dm)).Failure!.Status);
        Assert.Equal(400, (await f.Service.PurgeAsync("nonsense")).Failure!.Status);
        Assert.Equal(400, (await f.Service.ClearLeaseAsync("nonsense", null)).Failure!.Status);
        Assert.Equal(400, (await f.Service.ClearLeaseAsync(Fast.ToString(), "not-a-key")).Failure!.Status);
    }

    // ---- removal, purge, revoke ----

    [Fact]
    public async Task Unkeep_PurgesAtOnce_UnlessALeaseStillKeepsIt()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await LeaseAsync(f, Alice, Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        var s = (await f.Service.UnkeepAsync(Admin.Caller, Fast.ToString())).Value!;
        Assert.Equal((true, false, true), (s.Stored, s.Kept, true));
        Assert.Single(await f.AllAsync(Bob, Fast)); // Alice's lease keeps the packets

        await f.Service.RemoveLeaseAsync(Alice.Caller, Fast.ToString());
        Assert.Empty(await f.AllAsync(Bob, Fast));
        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task RemovingTheLastLease_OfAnAdminKeptChannel_KeepsThePackets()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        await LeaseAsync(f, Alice, Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        await f.Service.RemoveLeaseAsync(Alice.Caller, Fast.ToString());
        Assert.Single(await f.AllAsync(Bob, Fast));
    }

    [Fact]
    public async Task AdminPurge_DeletesPacketsButNotTheKeep_OneConversationOrEverything()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast); await f.KeepAsync(Hiking);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10); await f.FeedChannelAsync(Hiking, 1, 2, at: 11);
        Assert.Equal(1, (await f.Service.PurgeAsync(Fast.ToString())).Value!.Count);
        Assert.Empty(await f.AllAsync(Alice, Fast));
        Assert.Single(await f.AllAsync(Alice, Hiking));
        await f.FeedChannelAsync(Fast, 1, 3, at: 12); // still kept: stored again
        Assert.Single(await f.AllAsync(Alice, Fast));
        Assert.Equal(2, (await f.Service.PurgeAsync(null)).Value!.Count);
        Assert.Equal(2, (await f.Service.OverviewAsync()).Value!.Kept.Length);
    }

    [Fact]
    public async Task AdminPurge_OfADm_DeletesBothItsBuckets()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await LeaseAsync(f, Alice, dm);
        await f.FeedPkiAsync(Alice, Bob, 1, at: 10);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 2, at: 11);
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total);
        f.Nudges.Clear();
        Assert.Equal(2, (await f.Service.PurgeAsync(dm.ToString())).Value!.Count);
        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
        Assert.Equal([dm], f.Nudges);
    }

    [Fact]
    public async Task Revoke_RemovesLeasesAndPurges()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.KeepAsync(Hiking);                // an admin keeps this one: it must survive
        await LeaseAsync(f, Alice, Fast);         // only Alice keeps these two
        await LeaseAsync(f, Alice, dm);
        await LeaseAsync(f, Alice, Hiking);
        await LeaseAsync(f, Bob, Hiking);         // and Bob keeps Hiking too
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        await f.FeedChannelAsync(Hiking, 1, 2, at: 11);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 3, at: 12);

        await f.Service.OnRevokedAsync(Alice.Key);

        Assert.Empty((await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);
        Assert.Empty(await f.AllAsync(Bob, Fast));
        Assert.Empty(await f.AllAsync(Bob, dm));
        Assert.Single(await f.AllAsync(Bob, Hiking)); // still kept by the admin and Bob
        Assert.Equal([Hiking.ToString()], (await f.Service.ListLeasesAsync(Bob.Caller)).Value!.Conversations);
    }

    [Fact]
    public async Task ARemoval_WhoseCallerGoesAway_StillPurgesWhatNobodyKeepsAnyMore()
    {
        var f = new HistoryFixture();
        await LeaseAsync(f, Alice, Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        using var gone = new CancellationTokenSource();
        f.Hub.Setup(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>()))
            .Returns((KeyedConversationId _, CancellationToken ct) => { gone.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });

        try { await f.Service.RemoveLeaseAsync(Alice.Caller, Fast.ToString(), gone.Token); }
        catch (OperationCanceledException) { } // nobody reads the answer

        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
        Assert.False(await f.Kept.IsKeptAsync(Fast));
    }

    [Fact]
    public async Task TheLastKeeperGoing_PurgesTheKeyBucket_AndTheNodeBucketOnlyWhenUnshared()
    {
        var f = new HistoryFixture();
        Assert.Equal(SameNodeOne.Node, SameNodeTwo.Node);
        var one = Person.Dm(SameNodeOne, Bob);
        var two = Person.Dm(SameNodeTwo, Bob);          // another DM whose keys map to the same node pair
        var nodeBucket = one.Bucket.NodeBucket!;
        Assert.Equal(nodeBucket, two.Bucket.NodeBucket);
        await LeaseAsync(f, SameNodeOne, one);
        await LeaseAsync(f, SameNodeTwo, two);
        await f.FeedPkiAsync(SameNodeOne, Bob, 1, at: 10);
        await f.FeedPkiAsync(SameNodeTwo, Bob, 2, at: 11);
        await f.FeedDirectAsync(Bob.Node, SameNodeOne.Node, 3, at: 12); // a radio's: filed by the node pair
        var buckets = async () => (await f.Repository.GetUsageAsync()).Buckets.Select(b => b.Bucket.ToString()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { one.Bucket, two.Bucket, nodeBucket }.Select(b => b.ToString()).Order(StringComparer.Ordinal), await buckets());

        await f.Service.RemoveLeaseAsync(SameNodeOne.Caller, one.ToString());
        Assert.Equal(new[] { two.Bucket, nodeBucket }.Select(b => b.ToString()).Order(StringComparer.Ordinal), await buckets()); // the key bucket goes, the node bucket is still two's

        await f.Service.RemoveLeaseAsync(SameNodeTwo.Caller, two.ToString());
        Assert.Empty(await buckets());
    }

    [Fact]
    public async Task AccessSubscriber_RevokeCallsTheService_ApproveDoesNothing()
    {
        var f = new HistoryFixture();
        await LeaseAsync(f, Alice, Fast);
        var sub = new HistoryAccessSubscriber(f.Service);
        await sub.OnApprovedAsync(Alice.Key, Alice.Node);
        Assert.Single((await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);
        await sub.OnRevokedAsync(Alice.Key, Alice.Node);
        Assert.Empty((await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);
    }

    [Fact]
    public async Task ClearLease_OneOwnerOrEveryOwner_AndPurgesTheOrphan()
    {
        var f = new HistoryFixture();
        await LeaseAsync(f, Alice, Fast); await LeaseAsync(f, Bob, Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        Assert.Equal(1, (await f.Service.ClearLeaseAsync(Fast.ToString(), Alice.Key)).Value!.Count);
        Assert.Single(await f.AllAsync(Alice, Fast));
        Assert.Equal(1, (await f.Service.ClearLeaseAsync(Fast.ToString(), null)).Value!.Count);
        Assert.Empty(await f.AllAsync(Alice, Fast));
    }

    // ---- hub nudges ----

    [Fact]
    public async Task Nudges_GoOutOnKeepUnkeepLeasePurge_NeverPerPacket()
    {
        var f = new HistoryFixture();
        await f.KeepAsync(Fast);
        Assert.Equal([Fast], f.Nudges);
        f.Nudges.Clear();
        for (uint i = 1; i <= 20; i++) await f.FeedChannelAsync(Fast, 1, i, at: i);
        Assert.Empty(f.Nudges);

        await LeaseAsync(f, Alice, Fast);
        Assert.Equal([Fast], f.Nudges);
        f.Nudges.Clear();
        await f.Service.PurgeAsync(Fast.ToString());
        Assert.Equal([Fast], f.Nudges);
        f.Nudges.Clear();
        await f.Service.RemoveLeaseAsync(Alice.Caller, Fast.ToString());
        await f.Service.UnkeepAsync(Admin.Caller, Fast.ToString());
        Assert.Equal([Fast, Fast], f.Nudges);
        f.Nudges.Clear();
        await f.Service.UnkeepAsync(Admin.Caller, Fast.ToString()); // nothing changed: no nudge
        Assert.Empty(f.Nudges);
    }

    [Fact]
    public async Task AFailingHub_DoesNotFailTheChange()
    {
        var f = new HistoryFixture();
        f.Hub.Setup(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("hub down"));
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, Fast))).IsOk);
        Assert.Single((await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations);
    }

    // ---- admin overview ----

    [Fact]
    public async Task Overview_ListsKeptLeasesAndUsage()
    {
        var f = new HistoryFixture(maxPackets: 1234);
        await f.KeepAsync(Fast);
        await LeaseAsync(f, Alice, Hiking);
        await f.FeedChannelAsync(Fast, 1, 1, at: 100);
        await f.FeedChannelAsync(Fast, 2, 2, at: 300, source: RelayMetadata.Web);
        var o = (await f.Service.OverviewAsync()).Value!;
        Assert.Equal((1234, 2), (o.MaxPackets, o.TotalPackets));
        var kept = Assert.Single(o.Kept);
        Assert.Equal((Fast.ToString(), "!" + Admin.Node.ToString("x8")), (kept.Conversation, kept.By));
        var usage = Assert.Single(o.Usage);
        Assert.Equal(("ch:" + Fast.ChannelHash + ":LongFast", 2, 1, 100L, 300L), (usage.Conversation, usage.Packets, usage.Untrusted, usage.OldestMs, usage.NewestMs));
        var lease = Assert.Single(o.Leases);
        Assert.Equal((Hiking.ToString(), "!" + Alice.Node.ToString("x8"), Alice.Key), (lease.Conversation, lease.Owner, lease.OwnerKey));
    }

    // ---- disabled ----

    [Fact]
    public async Task Disabled_EverythingAnswersNotReady_AndNothingIsKept()
    {
        var f = new HistoryFixture(enabled: false);
        Assert.False(f.Kept.IsEnabled);
        Assert.Equal(503, (await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest([]))).Failure!.Status);
        Assert.Equal(503, (await f.Service.PageAsync(Alice.Caller, Page(Alice, [Fast]))).Failure!.Status);
        Assert.Equal(503, (await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest([]))).Failure!.Status);
        Assert.Equal(503, (await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, Fast))).Failure!.Status);
        Assert.Equal(503, (await f.Service.KeepAsync(Admin.Caller, Chans.Keep(Admin, Fast))).Failure!.Status);
        Assert.Equal(503, (await f.Service.OverviewAsync()).Failure!.Status);
        Assert.False(await f.Kept.IsKeptAsync(Fast));
        Assert.Empty(await f.Kept.GetKeptDirectsAsync(Alice.PublicKey));
    }

    [Fact]
    public async Task Disabled_ARevokeStillRemovesTheLeases_SoTheyAreNotThereWhenItIsEnabledAgain()
    {
        var f = new HistoryFixture(enabled: false, persist: true);
        await f.Keep.AddLeaseAsync(Fast, Alice.Key, 1); // from when it was enabled
        await f.Keep.AddLeaseAsync(Hiking, Bob.Key, 2);

        await f.Service.OnRevokedAsync(Alice.Key);

        var again = await new JsonKeepStore(f.StatePath!, NullLogger<JsonKeepStore>.Instance).GetAsync();
        Assert.Equal([Bob.Key], again.Leases.Select(l => l.OwnerKey));
    }

    [Fact]
    public async Task RemoveLease_RemovesOnlyTheCallersOwnLease_NeedsNoProof_AndTellsANonHolderNothing()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await LeaseAsync(f, Alice, dm);
        await LeaseAsync(f, Alice, Fast);

        foreach (var stranger in new[] { Carol, Bob })
        {
            var r = await f.Service.RemoveLeaseAsync(stranger.Caller, dm.ToString());
            Assert.True(r.IsOk);
            Assert.Equal((false, false, false), (r.Value!.Stored, r.Value.Kept, r.Value.Mine)); // not whether anyone keeps it
        }
        Assert.True((await f.Service.RemoveLeaseAsync(Carol.Caller, Fast.ToString())).IsOk);  // no certificate needed, and nothing of Alice's goes
        Assert.Equal(2, (await f.Service.ListLeasesAsync(Alice.Caller)).Value!.Conversations.Length);

        await LeaseAsync(f, Bob, dm);
        var mine = (await f.Service.RemoveLeaseAsync(Alice.Caller, dm.ToString())).Value!;
        Assert.Equal((true, false), (mine.Stored, mine.Mine)); // Bob still keeps it
    }

    // ---- IKeptConversations ----

    [Fact]
    public async Task KeptConversations_AnswersForPush_KeptOrLeased_PerExactKeyId()
    {
        var f = new HistoryFixture();
        Assert.True(f.Kept.IsEnabled);
        var dm = Person.Dm(Alice, Bob);
        await f.KeepAsync(Fast);
        await LeaseAsync(f, Alice, dm);
        Assert.True(await f.Kept.IsKeptAsync(Fast));
        Assert.False(await f.Kept.IsKeptAsync(OtherKey(Fast)));
        Assert.False(await f.Kept.IsKeptAsync(Hiking));
        Assert.True(await f.Kept.IsKeptAsync(dm));
        Assert.Equal([dm], await f.Kept.GetKeptDirectsAsync(Bob.PublicKey));
        Assert.Empty(await f.Kept.GetKeptDirectsAsync(Carol.PublicKey));
    }

    // ---- restart ----

    [Fact]
    public async Task KeptAndLeased_SurviveARestart_ThroughHistoryJson()
    {
        using var f = new HistoryFixture(persist: true);
        await f.KeepAsync(Fast);
        await LeaseAsync(f, Alice, Hiking);
        var reopened = f.ReloadKeep();
        var s = await reopened.GetAsync();
        Assert.True(s.IsKept(Fast));
        Assert.True(s.HasLease(Hiking, Alice.Key));
        Assert.True(s.IsBucketStored(Hiking.Bucket));
    }
}

internal static class RelayMetadata
{
    public const string Web = RelayProperties.SourceWeb;
}
