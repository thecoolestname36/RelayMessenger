using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>
/// A channel link gives history from the moment it was made (docs/history-link-plan.md): the member's word in the channel is that moment, the server
/// signs it for the member who said it, and whoever has the link shows it.
/// </summary>
public sealed class HistoryLinkTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId FastDirect = Chans.DirectSide(Fast);
    private static readonly KeyedConversationId HikingDirect = Chans.DirectSide(HistoryFixture.Hiking);
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();

    private static Task<HistoryResult<HistoryLinkResponse>> AskAsync(HistoryFixture f, Person who, uint share, KeyedConversationId? channel = null)
        => f.Service.LinkAsync(who.Caller, new HistoryLinkRequest(Chans.Entry(who, channel ?? FastDirect), share));

    private static async Task<IEnumerable<long>> TimesAsync(HistoryFixture f, Person who, params KeyedConversationId[] sides)
        => (await f.AllAsync(who, sides)).Select(p => p.RelayTimeMs);

    /// <summary>History is approved, Alice wrote at 100, made a link at 200, wrote again at 300 and closed the app.</summary>
    private static async Task<(HistoryFixture, string Link)> SharedAsync()
    {
        var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await f.FeedDirectChannelAsync(FastDirect, Alice, 1, at: 100);
        await f.FeedShareAsync(FastDirect, Alice, 2, at: 200);
        var link = (await AskAsync(f, Alice, 2)).Value!.Stamp;
        await f.FeedDirectChannelAsync(FastDirect, Alice, 3, at: 300);
        await f.FeedChannelAsync(Fast, 1, 4, at: 310); // a radio
        return (f, link);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoOpensTheLink_GetsEverythingSinceItWasMade_AlsoWhatRadiosWrote_AndNothingOlder(bool seenBefore)
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        if (seenBefore) Assert.Empty(await TimesAsync(f, Carol, Fast, FastDirect)); // she was in the channel already, from now on
        await f.OpenAsync(Carol, FastDirect, link);
        Assert.Equal([310L, 300L, 200L], await TimesAsync(f, Carol, Fast, FastDirect)); // from the line that says so
        Assert.NotEqual(link, f.Apps[(Carol.Key, FastDirect)]); // a stamp of her own from then on
    }

    [Fact]
    public async Task WhoJoinsWithoutTheLink_GetsNothingFromBefore()
    {
        var (f, _) = await SharedAsync();
        using var __ = f;
        Assert.Empty(await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Fact]
    public async Task ALink_IsGoodForAnyNumberOfPeople_AndTakesNothingFromWhoHasMore()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        foreach (var who in new[] { Bob, Carol })
        {
            await f.OpenAsync(who, FastDirect, link);
            Assert.Equal([310L, 300L, 200L], await TimesAsync(f, who, Fast, FastDirect));
        }
        await f.OpenAsync(Alice, FastDirect, link);
        Assert.Equal([310L, 300L, 200L, 100L], await TimesAsync(f, Alice, Fast, FastDirect));
    }

    [Fact]
    public async Task OfSeveralLinks_TheEarliestThatIsGoodCounts_WhateverElseIsAmongThem()
    {
        var (f, first) = await SharedAsync();
        using var _ = f;
        await f.FeedShareAsync(FastDirect, Bob, 5, at: 400);
        var second = (await AskAsync(f, Bob, 5)).Value!.Stamp;
        await f.OpenAsync(Carol, FastDirect, "damaged", second, HistoryStamp.Of(true, 0, new byte[HistoryStamp.MacLength]).Text, first);
        Assert.Equal([400L, 310L, 300L, 200L], await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Fact]
    public async Task AReinstalledApp_HasTheHistoryBackWithTheLink_AndNotWithTheKeyAlone()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        await f.OpenAsync(Carol, FastDirect, link);
        f.Apps.Remove((Carol.Key, FastDirect)); // her private key is all she kept
        Assert.Empty(await TimesAsync(f, Carol, Fast, FastDirect));
        await f.OpenAsync(Carol, FastDirect, link);
        Assert.Equal([310L, 300L, 200L], await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Fact]
    public async Task ANewcomersOwnLink_GivesThemNothingFromBefore()
    {
        // Carol has the channel's key from a link without history. She is a member, so she can make a link, and it begins now.
        var (f, _) = await SharedAsync();
        using var __ = f;
        await f.FeedShareAsync(FastDirect, Carol, 5, at: 400);
        await f.OpenAsync(Carol, FastDirect, (await AskAsync(f, Carol, 5)).Value!.Stamp);
        Assert.Equal([400L], await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Fact]
    public async Task OnlyWhoSaidIt_GetsTheStamp_AndOnlyForALinkSaidInThisChannel()
    {
        var (f, _) = await SharedAsync();
        using var __ = f;
        await f.ApproveAsync(HikingDirect);
        async Task<(int, string)> Refused(Person who, uint share, KeyedConversationId? channel = null)
            => (await AskAsync(f, who, share, channel)).Failure is { } no ? (no.Status, no.Code) : (200, "");
        var unknown = (404, ServicesErrors.UnknownLink);
        Assert.Equal(unknown, await Refused(Alice, 99));                    // nothing was said
        Assert.Equal(unknown, await Refused(Alice, 3));                     // a text of hers
        Assert.Equal(unknown, await Refused(Bob, 2));                       // Alice's word, which every member sees in the thread
        Assert.Equal(unknown, await Refused(Alice, 2, HikingDirect));       // in another channel
        Assert.Equal((400, ServicesErrors.BadRequest), await Refused(Alice, 0));
        Assert.Equal((400, ServicesErrors.BadRequest), await Refused(Alice, 2, Fast)); // a channel is named by its Direct side
        var stolen = await f.Service.LinkAsync(Carol.Caller, new HistoryLinkRequest(new ConversationProof(FastDirect.ToString(), Chans.Proof(Alice, FastDirect)), 2));
        Assert.Equal(403, stolen.Failure!.Status);                          // no member
        Assert.Equal((200, ""), await Refused(Alice, 2));                   // asked again: the same
    }

    [Fact]
    public async Task ALink_IsGoodInItsOwnChannelOnly()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        await f.ApproveAsync(HikingDirect);
        await f.FeedDirectChannelAsync(HikingDirect, Bob, 7, at: 500);
        await f.OpenAsync(Carol, HikingDirect, link);
        Assert.Empty(await TimesAsync(f, Carol, HikingDirect));
    }

    [Fact]
    public async Task WhereNothingIsStored_ThereIsNoLink_AndTurnedOffAndOnAgain_AnOldOneGivesWhatIsStoredSince()
    {
        using var f = new HistoryFixture();
        await f.FeedShareAsync(FastDirect, Alice, 1, at: 100);
        Assert.Equal(404, (await AskAsync(f, Alice, 1)).Failure!.Status);
        await f.ApproveAsync(FastDirect);
        await f.FeedShareAsync(FastDirect, Alice, 2, at: 200);
        var link = (await AskAsync(f, Alice, 2)).Value!.Stamp;
        await f.TakeBackAsync(FastDirect);
        await f.ApproveAsync(FastDirect);
        await f.FeedDirectChannelAsync(FastDirect, Alice, 3, at: 300);
        await f.OpenAsync(Carol, FastDirect, link);
        Assert.Equal([300L], await TimesAsync(f, Carol, FastDirect));
    }

    [Fact]
    public async Task ALinkOutlivesARestart_OfRelayServices_AndOfTheStore()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        using var after = new HistoryFixture(connected: false, before: f);
        after.Approvals.Add(ApprovalKinds.History, Fast, FastDirect);
        after.Connect(1_000);
        await after.FeedDirectChannelAsync(FastDirect, Alice, 9, at: 2_000);
        await after.OpenAsync(Carol, FastDirect, link);
        Assert.Equal([2_000L], await TimesAsync(after, Carol, FastDirect));
    }

    [Fact]
    public async Task WhileTheStoreDoesNotAnswer_ALinkCannotBeMade_AndSaysThatItMayBeLater()
    {
        var (f, _) = await SharedAsync();
        using var __ = f;
        f.Link.Down = true;
        Assert.Equal((503, ServicesErrors.NotReady), ((await AskAsync(f, Alice, 2)).Failure!.Status, (await AskAsync(f, Alice, 2)).Failure!.Code));
        f.StoreIsBack();
        Assert.True((await AskAsync(f, Alice, 2)).IsOk);
    }

    [Fact]
    public async Task OverHttp_AMemberGetsTheStampOfTheirLink_AndAnUnknownOneIsNamedAsSuch()
    {
        await using var host = await TestHost.StartAsync();
        host.Approvals.Add(ApprovalKinds.History, FastDirect);
        Task<HttpResponseMessage> AskAsync(Person? who) => host.Client.SendAsync(host.Request(HttpMethod.Post, ServicesRoutes.HistoryLinks, who, body: new HistoryLinkRequest(Chans.Entry(Carol, FastDirect), 5)));
        var no = await AskAsync(Carol);
        Assert.Equal(HttpStatusCode.NotFound, no.StatusCode);
        Assert.Contains(ServicesErrors.UnknownLink, await no.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync(null)).StatusCode);

        await host.Services.GetRequiredService<Hosted.HistoryIngest>().OnPacketAsync(new Common.Relay.RelayPacket(
            WebTopic.ForChannel(WebTopic.Share, FastDirect.ChannelId!, Carol.PublicKey).Topic, HistoryFixture.WebPayload(5), HistoryFixture.Props(RelayProperties.SourceWebProven, 100, Carol.Key)), CancellationToken.None);
        var yes = await (await AskAsync(Carol)).Content.ReadFromJsonAsync<HistoryLinkResponse>(ServicesJson.Options);
        Assert.True(HistoryStamp.TryParse(yes!.Stamp, out var stamp));
        Assert.Equal((true, 99L), (stamp.ForAnyone, stamp.AfterMs)); // with the line in the thread
    }
}
