using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>
/// A channel link gives history from the moment it was made (docs/history-link-plan.md): the member's word in the channel is the stamp, and
/// whoever has the link signs their own key with it.
/// </summary>
public sealed class HistoryLinkTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId FastDirect = Chans.DirectSide(Fast);
    private static readonly KeyedConversationId HikingDirect = Chans.DirectSide(HistoryFixture.Hiking);
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();

    private static HistoryLinkRequest Request(Person who, HistoryLinkKey link, KeyedConversationId channel, Person? signedFor = null, KeyedConversationId? signedIn = null)
        => new(Chans.Entry(who, channel), link.Id, Convert.ToBase64String(link.Sign((signedIn ?? channel).ChannelId!, (signedFor ?? who).PublicKey)));

    private static async Task<int> UseAsync(HistoryFixture f, Person who, HistoryLinkRequest request)
        => (await f.Service.UseLinkAsync(who.Caller, request)) is { IsOk: false } no ? no.Failure!.Status : 204;

    private static async Task<IEnumerable<long>> TimesAsync(HistoryFixture f, Person who, params KeyedConversationId[] sides)
        => (await f.AllAsync(who, sides)).Select(p => p.RelayTimeMs);

    /// <summary>History is approved, Alice wrote at 100, made a link at 200, wrote again at 300 and closed the app.</summary>
    private static async Task<(HistoryFixture, HistoryLinkKey)> SharedAsync()
    {
        var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await f.FeedDirectChannelAsync(FastDirect, Alice, 1, at: 100);
        var link = HistoryLinkKey.New();
        await f.FeedShareAsync(FastDirect, Alice, 2, at: 200, link.Id);
        await f.FeedDirectChannelAsync(FastDirect, Alice, 3, at: 300);
        await f.FeedChannelAsync(Fast, 1, 4, at: 310); // a radio
        return (f, link);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoJoinsWithTheLink_GetsEverythingSinceItWasMade_AlsoWhatRadiosWrote_AndNothingOlder(bool seenBefore)
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        if (seenBefore) Assert.Empty(await TimesAsync(f, Carol, Fast, FastDirect)); // she was in the channel already, from now on
        Assert.Equal(204, await UseAsync(f, Carol, Request(Carol, link, FastDirect)));
        Assert.Equal([310L, 300L, 200L], await TimesAsync(f, Carol, Fast, FastDirect)); // from the line that says so
    }

    [Fact]
    public async Task WhoJoinsWithoutTheLink_GetsNothingFromBefore()
    {
        var (f, _) = await SharedAsync();
        using var __ = f;
        Assert.Empty(await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Fact]
    public async Task WhoMadeTheLink_LearnsThatItWorks_AndLosesNothing()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        Assert.Equal(204, await UseAsync(f, Alice, Request(Alice, link, FastDirect)));
        Assert.Equal([310L, 300L, 200L, 100L], await TimesAsync(f, Alice, Fast, FastDirect));
    }

    [Fact]
    public async Task ANewcomersOwnLink_GivesThemNothingFromBefore()
    {
        // Carol has the channel's key from a link without history. She is a member, so she can make a link, and it begins now.
        var (f, _) = await SharedAsync();
        using var __ = f;
        var own = HistoryLinkKey.New();
        await f.FeedShareAsync(FastDirect, Carol, 5, at: 400, own.Id);
        Assert.Equal(204, await UseAsync(f, Carol, Request(Carol, own, FastDirect)));
        Assert.Equal([400L], await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Fact]
    public async Task ALinkIsNotMoved_ByNamingItAgain()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        await f.FeedShareAsync(FastDirect, Bob, 6, at: 500, link.Id);
        Assert.Equal(204, await UseAsync(f, Carol, Request(Carol, link, FastDirect)));
        Assert.Equal([500L, 310L, 300L, 200L], await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Fact]
    public async Task WhatIsNotTheLinks_IsRefused()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        await f.ApproveAsync(HikingDirect);
        Assert.Equal(404, await UseAsync(f, Carol, Request(Carol, HistoryLinkKey.New(), FastDirect)));                    // nobody made it
        Assert.Equal(404, await UseAsync(f, Carol, Request(Carol, link, HikingDirect)));                                  // another channel's
        Assert.Equal(403, await UseAsync(f, Carol, Request(Carol, link, FastDirect, signedFor: Bob)));                    // Bob's signature, copied
        Assert.Equal(403, await UseAsync(f, Carol, Request(Carol, link, FastDirect, signedIn: HikingDirect)));            // for another channel
        Assert.Equal(403, await UseAsync(f, Carol, Request(Carol, HistoryLinkKey.New(), FastDirect) with { Link = link.Id })); // seen in the channel, without the link
        Assert.Equal(403, await UseAsync(f, Carol, Request(Carol, link, FastDirect) with { Channel = new(FastDirect.ToString(), Chans.Proof(Bob, FastDirect)) })); // no member
        Assert.Equal(400, await UseAsync(f, Carol, Request(Carol, link, FastDirect) with { Channel = Chans.Entry(Carol, Fast) })); // a channel is named by its Direct side
        Assert.Equal(400, await UseAsync(f, Carol, Request(Carol, link, FastDirect) with { Signature = "x" }));
        Assert.Empty(await TimesAsync(f, Carol, Fast, FastDirect));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("nonsense")]
    public async Task AWordWithoutAKey_IsALineInTheThread_AndNoLink(string? header)
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(FastDirect);
        await f.SyncAsync(Alice, FastDirect);
        await f.FeedShareAsync(FastDirect, Alice, 1, at: 100, header);
        Assert.Equal([100L], await TimesAsync(f, Alice, FastDirect));
        Assert.Null(f.Members.LinkTimeOf(FastDirect, header ?? ""));
    }

    [Fact]
    public async Task WhileNothingIsStored_NoLinkIsKept_AndTurningHistoryOffForgetsThemAll()
    {
        using var f = new HistoryFixture();
        var link = HistoryLinkKey.New();
        await f.FeedShareAsync(FastDirect, Alice, 1, at: 100, link.Id);
        await f.ApproveAsync(FastDirect);
        Assert.Equal(404, await UseAsync(f, Carol, Request(Carol, link, FastDirect)));

        await f.FeedShareAsync(FastDirect, Alice, 2, at: 200, link.Id);
        Assert.Equal(204, await UseAsync(f, Carol, Request(Carol, link, FastDirect)));
        await f.TakeBackAsync(FastDirect);
        Assert.DoesNotContain(FastDirect.ToString(), await File.ReadAllTextAsync(Path.Combine(f.State, ChannelMembers.FileName)));
        await f.ApproveAsync(FastDirect);
        Assert.Equal(404, await UseAsync(f, Carol, Request(Carol, link, FastDirect)));
    }

    [Fact]
    public async Task ALinkOutlivesARestart_OfRelayServices_AndOfTheStore()
    {
        var (f, link) = await SharedAsync();
        using var _ = f;
        using var after = new HistoryFixture(connected: false, state: f.State);
        after.Approvals.Add(ApprovalKinds.History, Fast, FastDirect);
        Assert.Equal(503, await UseAsync(after, Carol, Request(Carol, link, FastDirect))); // the relay's time is not known yet
        after.Connect(1_000);
        await after.FeedDirectChannelAsync(FastDirect, Alice, 9, at: 2_000);
        Assert.Equal(204, await UseAsync(after, Carol, Request(Carol, link, FastDirect)));
        Assert.Equal([2_000L], await TimesAsync(after, Carol, FastDirect));
    }

    [Fact]
    public async Task OverHttp_ALinkIsTakenWith204_AndAnUnknownOneNamedAsSuch()
    {
        await using var host = await TestHost.StartAsync();
        host.Approvals.Add(ApprovalKinds.History, FastDirect);
        var no = await host.Client.SendAsync(host.Request(HttpMethod.Post, ServicesRoutes.HistoryLinks, Carol, body: Request(Carol, HistoryLinkKey.New(), FastDirect)));
        Assert.Equal(HttpStatusCode.NotFound, no.StatusCode);
        Assert.Contains(ServicesErrors.UnknownLink, await no.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(host.Request(HttpMethod.Post, ServicesRoutes.HistoryLinks, null, body: Request(Carol, HistoryLinkKey.New(), FastDirect)))).StatusCode);
    }

    // ---- The file ----

    [Fact]
    public void PastTheMostMembers_ANewOneJoinsAnewEveryTime_AndTheOldestLinkGivesWay()
    {
        using var f = new HistoryFixture();
        var path = Path.Combine(f.State, "full.json");
        var members = string.Join(",", Enumerable.Range(0, ChannelMembers.MaxMembers).Select(i => $"\"m{i}\":100"));
        var links = string.Join(",", Enumerable.Range(0, ChannelMembers.MaxLinks).Select(i => $"\"l{i}\":{100 + i}"));
        File.WriteAllText(path, $"{{\"channels\":{{\"{FastDirect}\":{{\"members\":{{{members}}},\"links\":{{{links}}}}}}}}}");
        var book = new ChannelMembers(path, NullLogger<ChannelMembers>.Instance);
        Assert.Equal((200L, 300L, 100L), (book.Join(FastDirect, "late", 200), book.Join(FastDirect, "late", 300), book.Join(FastDirect, "m0", 300)));
        book.LinkMade(FastDirect, "new", 900);
        Assert.Equal((null, 101L, 900L), (book.LinkTimeOf(FastDirect, "l0"), book.LinkTimeOf(FastDirect, "l1"), book.LinkTimeOf(FastDirect, "new")));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    public void ACorruptFile_IsMovedAside_AndServesNobodyMore(string text)
    {
        using var f = new HistoryFixture();
        var path = Path.Combine(f.State, "bad.json");
        File.WriteAllText(path, text);
        var book = new ChannelMembers(path, NullLogger<ChannelMembers>.Instance);
        Assert.Null(book.AfterOf(FastDirect, Alice.Key));
        Assert.True(File.Exists(path + ".bad"));
        Assert.Equal(500, book.Join(FastDirect, Alice.Key, 500));
        Assert.Equal(500, new ChannelMembers(path, NullLogger<ChannelMembers>.Instance).AfterOf(FastDirect, Alice.Key));
    }
}
