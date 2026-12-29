using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>
/// A member of a channel is served its history from the time in the stamp their app has, and nothing from before (docs/history-link-plan.md):
/// for somebody who came without a link, from their app's first sync with the channel. Both sides of a channel are one channel.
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
            Assert.Empty((await f.PageAsync(Carol, request)).Value!.Packets);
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

    /// <summary>What the app says it has already is its own business. What it may have at all is in its stamp.</summary>
    [Fact]
    public async Task TheAppsOwnCursor_IsBelieved_AndNeverReachesBelowItsStamp()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100);
        await f.SyncAsync(Alice, FastDirect);
        for (uint i = 2; i <= 4; i++) await FeedAsync(f, i == 3 ? Fast : FastDirect, i, at: i * 100);
        async Task<long[]> AfterAsync(long cursor)
            => [.. (await f.PageAsync(Alice, new HistoryPageRequest([Chans.Entry(Alice, FastDirect), Chans.Entry(Alice, Fast)], cursor, null, 500))).Value!.Packets.Select(p => p.RelayTimeMs)];
        Assert.Equal(new[] { 400L, 300L }, await AfterAsync(200));
        Assert.Equal(new[] { 400L, 300L, 200L }, await AfterAsync(0));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense")]
    [InlineData("AgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // a link's, from the beginning, that nobody signed
    public async Task APage_WithoutAStampOfTheCallers_IsRefused_AndSaysSo(string? shown)
    {
        using var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        await f.ApproveAsync(Fast, FastDirect);
        await f.ApproveAsync(dm);
        foreach (var side in new[] { Fast, FastDirect })
        {
            var refused = await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([Chans.Entry(Alice, side)], 0, null, 10,
                shown is null ? null : [new ShownStamp(FastDirect.ToString(), shown), null!]));
            Assert.Equal((409, ServicesErrors.StampNeeded), (refused.Failure!.Status, refused.Failure.Code));
        }
        // A message conversation, and a channel nothing is stored of, need none.
        Assert.True((await f.Service.PageAsync(Alice.Caller, new HistoryPageRequest([Chans.Entry(Alice, dm), Chans.Entry(Alice, HistoryFixture.Hiking)], 0, null, 10))).IsOk);
    }

    /// <summary>Finding of 2026-12-28: History stood still while people wrote, and a newcomer's stamp said a time before all of it.</summary>
    [Theory]
    [InlineData(0, 60)]
    [InlineData(5, 60)]
    [InlineData(5, 300)]
    public async Task WhoComesWhileThePacketsOfAStandstillArrive_IsServedNoneOfThem(int arrivedBefore, int seconds)
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        f.Time.Advance(TimeSpan.FromSeconds(seconds)); // a text every second, of which nothing arrives yet
        for (var i = 1; i <= arrivedBefore; i++) await FeedAsync(f, FastDirect, (uint)i, at: i * 1_000);
        await f.SyncAsync(Carol, FastDirect);
        for (var i = arrivedBefore + 1; i <= seconds; i++) await FeedAsync(f, FastDirect, (uint)i, at: i * 1_000);
        await FeedAsync(f, FastDirect, 9_999, at: seconds * 1_000 + 500);
        var got = (await TimesAsync(f, Carol, FastDirect)).ToArray();
        Assert.Contains(seconds * 1_000 + 500L, got);
        Assert.All(got, t => Assert.InRange(t, seconds * 1_000 - HistoryRelayState.AliveMarginMs, long.MaxValue)); // our clock's margin, no more
        Assert.Equal(seconds + 1, (await TimesAsync(f, Alice, FastDirect)).Count());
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
    public async Task WhoWasInTheChannelWhenItsHistoryStarted_HasAllOfIt_AlsoWhenTheirAppWasOff()
    {
        using var f = new HistoryFixture();
        await f.SyncAsync(Alice, FastDirect); // she is a member, and nothing is stored yet
        await f.ApproveAsync(FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100); // her app is off
        Assert.Equal([100L], await TimesAsync(f, Alice, FastDirect));
        Assert.Empty(await TimesAsync(f, Carol, FastDirect));
    }

    [Fact]
    public async Task WhoIsNoMember_GetsNoStampAndNoPage()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        foreach (var side in new[] { Fast, FastDirect })
        {
            var stolen = new ConversationProof(side.ToString(), Chans.Proof(Alice, side));
            Assert.Empty((await f.Service.SyncAsync(Carol.Caller, new HistorySyncRequest([stolen]))).Value!.Stamps);
            Assert.Empty((await f.Service.StatusAsync(Carol.Caller, new HistoryStatusRequest([stolen]))).Value!.Statuses);
            Assert.Equal(403, (await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([stolen], 0, null, 10))).Failure!.Status);
        }
    }

    [Fact]
    public async Task AStamp_IsGoodForItsMemberItsChannelAndItsTime_AndNoOther()
    {
        using var f = new HistoryFixture();
        var hiking = Chans.DirectSide(HistoryFixture.Hiking);
        await f.ApproveAsync(Fast, FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await f.SyncAsync(Carol, hiking); // Carol has been in another channel from the start
        await FeedAsync(f, FastDirect, 1, at: 100);
        await f.SyncAsync(Carol, FastDirect);
        string alices = f.Apps[(Alice.Key, FastDirect)], hers = f.Apps[(Carol.Key, FastDirect)];
        Assert.True(HistoryStamp.TryParse(hers, out var own));
        var earlier = HistoryStamp.Of(false, 0, own.Mac()).Text;
        var asALinks = HistoryStamp.Of(true, own.AfterMs, own.Mac()).Text;
        using var another = new HistoryFixture();
        var elsewhere = another.Stamps.ForMember(FastDirect, Carol.PublicKey, 0).Text;
        foreach (var made in new[] { alices, f.Apps[(Carol.Key, hiking)], earlier, asALinks, elsewhere })
        {
            var page = await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([Chans.Entry(Carol, FastDirect)], 0, null, 10, [new ShownStamp(FastDirect.ToString(), made)]));
            Assert.Equal(ServicesErrors.StampNeeded, page.Failure!.Code);
            // Shown at a sync it is passed over, with or without one of her own: neither gets her more.
            await f.OpenAsync(Carol, FastDirect, made);
            Assert.Equal(hers, f.Apps[(Carol.Key, FastDirect)]);
            Assert.Empty(await f.AllAsync(Carol, FastDirect));
        }
        Assert.Equal([100L], await TimesAsync(f, Alice, FastDirect)); // hers is good, for her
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
    public async Task TurnedOffAndOnAgain_WhatWasDeletedIsGone_AndTheMembersGoOn()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await FeedAsync(f, FastDirect, 1, at: 100);
        await f.TakeBackAsync(FastDirect);
        await f.ApproveAsync(FastDirect);
        await FeedAsync(f, FastDirect, 2, at: 200);
        Assert.Equal([200L], await TimesAsync(f, Alice, FastDirect));
        Assert.Empty(await f.AllAsync(Carol, FastDirect));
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

    /// <summary>The same, and she comes 20 s after the last text, not 4: the relay's stamps have hardly moved since, whatever time passed.</summary>
    [Theory]
    [InlineData(60, 4)]
    [InlineData(60, 20)]
    [InlineData(300, 120)]
    public async Task WhoComesAfterTheRelaysClockWasSetBack_IsServedWhatIsWrittenFromThenOn(int by, int quiet)
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        var (clock, stamp) = (400_000L, 0L); // the relay's clock, and its last stamp (RelayClock.Next)
        f.Time.Advance(TimeSpan.FromMilliseconds(clock));
        uint id = 0;
        async Task WrittenAsync(int seconds)
        {
            f.Time.Advance(TimeSpan.FromSeconds(seconds));
            clock += seconds * 1_000;
            await FeedAsync(f, FastDirect, ++id, at: stamp = Math.Max(clock, stamp + 1));
        }
        for (var i = 0; i < 3; i++) await WrittenAsync(1);
        clock -= by * 1_000;
        await WrittenAsync(1);
        f.Time.Advance(TimeSpan.FromSeconds(quiet)); clock += quiet * 1_000;
        await f.SyncAsync(Carol, FastDirect);
        for (var i = 0; i < 30; i++) await WrittenAsync(1);
        Assert.Equal(30, (await f.AllAsync(Carol, FastDirect)).Count);
    }

    [Fact]
    public async Task AStatus_NeedsNeitherTheRelaysTimeNorTheStore()
    {
        using var f = new HistoryFixture(connected: false);
        await f.ApproveAsync(FastDirect);
        f.Link.Down = true;
        var status = await f.Service.StatusAsync(Alice.Caller, new HistoryStatusRequest([Chans.Entry(Alice, FastDirect), Chans.Entry(Alice, HistoryFixture.Hiking)]));
        Assert.Equal([true, false], status.Value!.Statuses.Select(s => s.Stored));
    }

    [Fact]
    public async Task ARestart_OfRelayServicesOrOfTheStore_MakesNoMemberANewcomer()
    {
        using var before = new HistoryFixture();
        await before.ApproveAsync(FastDirect);
        await before.SyncAsync(Alice, FastDirect);
        using var after = new HistoryFixture(connected: false, before: before); // a new process with the same key, and an empty store
        after.Approvals.Add(ApprovalKinds.History, FastDirect); // Access has it saved
        after.Connect(1_000);
        await FeedAsync(after, FastDirect, 1, at: 2_000); // Alice's app is off
        Assert.Equal([2_000L], await TimesAsync(after, Alice, FastDirect));
        Assert.Empty(await TimesAsync(after, Carol, FastDirect));
    }

    [Fact]
    public async Task WithAnotherServerKey_EverybodyIsANewcomerOnce()
    {
        using var before = new HistoryFixture();
        await before.SyncAsync(Alice, FastDirect);
        using var after = new HistoryFixture();
        await after.ApproveAsync(FastDirect);
        await FeedAsync(after, FastDirect, 1, at: 100);
        after.Apps[(Alice.Key, FastDirect)] = before.Apps[(Alice.Key, FastDirect)];
        await after.SyncAsync(Alice, FastDirect);
        await FeedAsync(after, FastDirect, 2, at: 200);
        Assert.Equal([200L], await TimesAsync(after, Alice, FastDirect));
    }
}
