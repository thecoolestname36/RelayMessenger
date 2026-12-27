using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>
/// A member of a channel is served history from the moment they joined, and nothing from before (docs/conversation-modes-plan.md §7).
/// Both sides of a channel are one channel: it is joined at the first sync, status or page that names either while its history is approved.
/// </summary>
public sealed class JoinedTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId FastDirect = Chans.DirectSide(HistoryFixture.Fast);
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();

    private static Task FeedAsync(HistoryFixture f, KeyedConversationId side, uint id, long at)
        => side.ChannelId is null ? f.FeedChannelAsync(side, 1, id, at) : f.FeedDirectChannelAsync(side, Bob, id, at);

    private static async Task<IEnumerable<long>> TimesAsync(HistoryFixture f, Person who, params KeyedConversationId[] sides)
        => (await f.AllAsync(who, sides)).Select(p => p.RelayTimeMs);

    public static TheoryData<string> Sides => new() { Fast.ToString(), FastDirect.ToString(), Chans.Make("Open", []).ToString() };

    private static KeyedConversationId Parse(string id) => KeyedConversationId.TryParse(id, out var parsed) ? parsed : throw new ArgumentException(id);

    [Theory]
    [MemberData(nameof(Sides))]
    public async Task ANewMember_GetsNothingFromBeforeTheyJoined_WhateverTheyAskFor(string id)
    {
        using var f = new HistoryFixture();
        var side = Parse(id);
        await f.ApproveAsync(side);
        await f.SyncAsync(Alice, side);
        await FeedAsync(f, side, 1, at: 100);
        await FeedAsync(f, side, 2, at: 200);

        Assert.Empty(await f.AllAsync(Carol, side)); // everything there is, from time 0 on
        await FeedAsync(f, side, 3, at: 300);
        Assert.Equal([300L], await TimesAsync(f, Carol, side));
        Assert.Equal([300L, 200L, 100L], await TimesAsync(f, Alice, side));
        foreach (var request in new[]
                 {
                     new HistoryPageRequest([Chans.Entry(Carol, side)], 0, 250, 500),
                     new HistoryPageRequest([Chans.Entry(Carol, side)], 50, 299, 1),
                 })
            Assert.Empty((await f.Service.PageAsync(Carol.Caller, request)).Value!.Packets);
    }

    [Fact]
    public async Task AMemberWhoWasAway_GetsEverythingSinceTheyWereThere()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        await f.SyncAsync(Alice, Fast, FastDirect);
        for (uint i = 1; i <= 5; i++) await FeedAsync(f, i % 2 == 0 ? Fast : FastDirect, i, at: i * 1_000);
        f.Time.Advance(TimeSpan.FromDays(3));
        f.Connect(serverTimeMs: 3 * 86_400_000L);
        await f.SyncAsync(Alice, Fast, FastDirect);
        Assert.Equal([5_000L, 4_000L, 3_000L, 2_000L, 1_000L], await TimesAsync(f, Alice, Fast, FastDirect));
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("status")]
    [InlineData("page")]
    public async Task ASyncAStatusOrAPage_IsWhereAMemberJoins(string call)
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100);
        switch (call)
        {
            case "sync": await f.SyncAsync(Alice, FastDirect); break;
            case "status": Assert.True((await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest([Chans.Entry(Alice, FastDirect)]))).IsOk); break;
            default: Assert.Empty(await f.AllAsync(Alice, FastDirect)); break;
        }
        await FeedAsync(f, FastDirect, 2, at: 200);
        Assert.Equal([200L], await TimesAsync(f, Alice, FastDirect));
    }

    [Fact]
    public async Task BothSidesOfAChannel_AreJoinedAtOnce()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100);
        await FeedAsync(f, Fast, 2, at: 200);
        await f.SyncAsync(Alice, FastDirect, Fast);
        await FeedAsync(f, Fast, 3, at: 300);
        Assert.Equal([300L, 200L, 100L], await TimesAsync(f, Alice, Fast, FastDirect)); // she was there when the radio wrote, though her app had not named that side
    }

    [Fact]
    public async Task NobodyJoins_BeforeHistoryIsApproved()
    {
        using var f = new HistoryFixture();
        await f.SyncAsync(Alice, FastDirect); // she is a member, but nothing is stored yet
        Assert.Null(f.Members.AfterOf(FastDirect, Alice.Key));
        await f.ApproveAsync(FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100); // her app was off
        await f.SyncAsync(Alice, FastDirect);
        await FeedAsync(f, FastDirect, 2, at: 200);
        Assert.Equal([200L], await TimesAsync(f, Alice, FastDirect));
    }

    [Fact]
    public async Task WhoIsNoMember_JoinsNothing()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        foreach (var side in new[] { Fast, FastDirect })
        {
            var stolen = new ConversationProof(side.ToString(), Chans.Proof(Alice, side));
            await f.Service.SyncAsync(Carol.Caller, new HistorySyncRequest([stolen]));
            await f.Service.StatusAsync(Carol.Caller, new HistoryStatusRequest([stolen]));
            await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new ConversationProof(stolen.Id, stolen.Proof)], 0, null, 10));
        }
        Assert.Null(f.Members.AfterOf(FastDirect, Carol.Key));
    }

    [Fact]
    public async Task WhoNamesTheSameBucketUnderAnotherId_HasNotJoinedTheChannelThatIsStoredThere()
    {
        // Carol names the unencrypted channel, which anybody can, and gets the key of the one that is stored only later.
        using var f = new HistoryFixture();
        var open = Chans.Make("Open", []);
        var keyed = Chans.Make("Open", [8, 8, 9, 9, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6]);
        Assert.Equal(open.Bucket, keyed.Bucket);
        await f.ApproveAsync(keyed);
        await f.SyncAsync(Carol, open);
        await FeedAsync(f, keyed, 1, at: 100);
        await f.SyncAsync(Carol, keyed);
        await FeedAsync(f, keyed, 2, at: 200);
        Assert.Equal([200L], await TimesAsync(f, Carol, keyed));
    }

    [Fact]
    public async Task TakenBackAndApprovedAgain_EverybodyJoinsAnew()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100);
        await f.TakeBackAsync(FastDirect);
        await f.ApproveAsync(FastDirect);
        await FeedAsync(f, FastDirect, 2, at: 200);
        Assert.Empty(await f.AllAsync(Alice, FastDirect));
        await FeedAsync(f, FastDirect, 3, at: 300);
        Assert.Equal([300L], await TimesAsync(f, Alice, FastDirect));
    }

    [Fact]
    public async Task AnAdminsPurge_LeavesTheMembersMembers()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100);
        await f.Service.PurgeAsync(new AdminPurgeBody(Everything: true));
        await FeedAsync(f, FastDirect, 2, at: 200); // Alice was away for all of it
        Assert.Equal([200L], await TimesAsync(f, Alice, FastDirect));
    }

    [Fact]
    public async Task AMessageConversation_IsBothPeoplesFromTheStart()
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(dm);
        await f.FeedPkiAsync(Alice, Bob, 1, at: 100);
        Assert.Equal([100L], await TimesAsync(f, Bob, dm)); // his app shows up only now
    }

    [Fact]
    public async Task AMemberWhoJoinsOnAQuietRelay_JoinsAtTheRelaysTime()
    {
        // The link stood still for a minute: packets of that minute that arrive only now are from before Carol joined.
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.SyncAsync(Carol, FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 60_000 - HistoryRelayState.AliveMarginMs);
        await FeedAsync(f, FastDirect, 2, at: 60_001);
        Assert.Equal([60_001L], await TimesAsync(f, Carol, FastDirect));
        Assert.Equal(2, (await TimesAsync(f, Alice, FastDirect)).Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterABurst_WhoseStampsRanAheadOfTheRelaysClock_WeAreNotAheadOfIt(bool moreCame)
    {
        // The relay stamps no two packets with one millisecond, so 8,000 within 0.8 s have stamps up to 7.2 s ahead of its clock.
        using var f = new HistoryFixture();
        f.Time.Advance(TimeSpan.FromSeconds(1));
        for (uint i = 0; i < 8_000; i++)
        {
            await f.FeedChannelAsync(HistoryFixture.Hiking, 1, i + 1, at: 1_000 + i);
            f.Time.Advance(TimeSpan.FromMicroseconds(100));
        }
        f.Time.Advance(TimeSpan.FromSeconds(20)); // the relay's clock says 21.8 s
        if (moreCame) await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 9_000, at: 21_800);
        Assert.InRange(f.Relay.NowMs!.Value, 21_800 - HistoryRelayState.AliveMarginMs - 1, 21_800);
        Assert.InRange(f.Relay.JoinMs!.Value, 21_800 - HistoryRelayState.AliveMarginMs - 1, 21_800);
    }

    [Fact]
    public async Task AfterTheRelaysClockWasSetBack_WeAreNotAheadOfItsStamps()
    {
        using var f = new HistoryFixture();
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await FeedAsync(f, FastDirect, 1, at: 60_000);
        f.Time.Advance(TimeSpan.FromSeconds(10)); // set back by a minute meanwhile: the relay counts on until its clock is there again
        await FeedAsync(f, FastDirect, 2, at: 60_001);
        f.Time.Advance(TimeSpan.FromSeconds(4));
        Assert.InRange(f.Relay.JoinMs!.Value, 0, 60_001 + 14_000 - HistoryRelayState.AliveMarginMs);
    }

    [Fact]
    public async Task AStatus_IsNotReady_WhileAMemberCannotJoin_AndOnlyThen()
    {
        var dm = Person.Dm(Alice, Bob);
        using var f = new HistoryFixture(connected: false);
        await f.ApproveAsync(FastDirect);
        await f.ApproveAsync(dm);
        Task<HistoryResult<HistoryStatusResponse>> StatusAsync(params KeyedConversationId[] ids)
            => f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest(ids.Select(i => Chans.Entry(Alice, i)).ToArray()));

        Assert.Equal((503, ServicesErrors.NotReady), ((await StatusAsync(FastDirect)).Failure!.Status, (await StatusAsync(FastDirect)).Failure!.Code)); // the relay's time is not known
        Assert.True((await StatusAsync(dm, HistoryFixture.Hiking)).IsOk);
        f.Connect();
        f.Link.Down = true;
        Assert.Equal(503, (await StatusAsync(FastDirect)).Failure!.Status);
        Assert.Equal([true, false], (await StatusAsync(dm, HistoryFixture.Hiking)).Value!.Statuses.Select(s => s.Stored));
        f.StoreIsBack();
        Assert.True(Assert.Single((await StatusAsync(FastDirect)).Value!.Statuses).Stored);
    }

    [Fact]
    public async Task ARestart_OfRelayServicesOrOfTheStore_MakesNoMemberANewcomer()
    {
        using var before = new HistoryFixture();
        await before.ApproveAsync(FastDirect);
        await before.SyncAsync(Alice, FastDirect);
        using var after = new HistoryFixture(connected: false, state: before.State); // a new process, and an empty store
        after.Approvals.Add(ApprovalKinds.History, FastDirect); // Access has it saved
        after.Connect(1_000);
        await FeedAsync(after, FastDirect, 1, at: 2_000); // Alice's app is off
        Assert.Equal([2_000L], await TimesAsync(after, Alice, FastDirect));
        Assert.Empty(await TimesAsync(after, Carol, FastDirect));
    }
}
