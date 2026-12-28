using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Channel links that give history from when they were made (docs/history-link-plan.md): what is in the link, the line in the thread, making
/// one and joining with one.
/// </summary>
public sealed class HistoryLinkTests : IDisposable
{
    private const string Ops = "Ops";
    private static readonly string OpsKey = Convert.ToBase64String(Enumerable.Range(7, 32).Select(i => (byte)i).ToArray());
    private static readonly ChannelConfig Channel = new(Ops, OpsKey);
    private readonly List<IDisposable> _made = [];

    public void Dispose() => _made.ForEach(m => m.Dispose());

    /// <summary>A stamp as the server makes them: a link's, or a member's own. Whether it is good is the fake server's to say.</summary>
    private static HistoryStamp Stamp(long after, bool link = true, byte mark = 7) => HistoryStamp.Of(link, after, Enumerable.Repeat(mark, HistoryStamp.MacLength).ToArray());

    // ---- The link ----

    [Fact]
    public void TheLink_HasTheStampInItsFragment_AndTheAddressIsCleanAfterwards()
    {
        var stamp = Stamp(5_000);
        var url = ChannelLink.ShareUrl("https://host/", Channel with { Notify = true, Number = 3 }, stamp);
        Assert.EndsWith($"&number=3&notify=1&history={stamp.Text}", url);
        Assert.StartsWith("https://host/#channel=", url); // a fragment: it reaches no web server
        Assert.True(ChannelLink.TryParse(url, out var channels, out _));
        Assert.Equal((stamp.Text, true, 3), (Assert.Single(channels).LinkStamps, channels[0].Notify, channels[0].Number));
        Assert.True(ChannelLink.TryTakeFromUri(url, out _, out var clean));
        Assert.Equal("https://host/", clean);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("AQAAAAAAE4gHBwcHBwcHBwcHBwcHBwcH")]           // a member's own: good for that member and in no link
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // the key of a link before 2026-12-28
    public void WhatIsNoLinksStamp_IsLeftOut_AndTheChannelIsJoinedAllTheSame(string value)
    {
        Assert.True(ChannelLink.TryParse($"{ChannelLink.ShareUrl("https://host/", Channel)}&history={value}", out var channels, out _));
        Assert.Null(Assert.Single(channels).LinkStamps);
    }

    [Fact]
    public void TheStampsThisDeviceJoinedWith_AreNeverHandedOn()
    {
        var joined = Channel with { LinkStamps = Stamp(5_000).Text };
        foreach (var link in new[] { ChannelLink.ShareUrl("https://host/", joined), ChannelLink.ShareUrl("https://host/", joined, Stamp(9_000)), ChannelLink.RadioUrl(joined) })
            Assert.DoesNotContain(joined.LinkStamps, link);
    }

    // ---- What is kept of the links a channel was opened with ----

    [Fact]
    public void TheStampsOfSeveralLinks_AreKept_UntilTheServerHasAnswered()
    {
        var (monday, friday, forged) = (Stamp(1_000), Stamp(5_000), Stamp(10, mark: 1));
        var both = LinkStamps.With(LinkStamps.With(null, friday.Text), monday.Text);
        Assert.Equal([monday, friday], LinkStamps.Read(both));
        Assert.Equal(both, LinkStamps.With(both, friday.Text)); // the same link again
        Assert.True(LinkStamps.Wait(both, null));
        Assert.True(LinkStamps.Wait(both, Stamp(3_000, link: false)));
        Assert.False(LinkStamps.Wait(both, Stamp(1_000, link: false)));
        Assert.False(LinkStamps.Wait(null, null));

        // The server gave us one from Monday on: the forged one, which begins before that, it did not take. Monday's stays for another private key.
        Assert.Equal(monday.Text, LinkStamps.After(LinkStamps.With(both, forged.Text), Stamp(1_000, link: false)));
        Assert.Null(LinkStamps.After(forged.Text, Stamp(8_000, link: false)));

        // Over the most that wait, the one that gives least goes.
        var many = Enumerable.Range(1, LinkStamps.Max + 2).Aggregate((string?)null, (kept, i) => LinkStamps.With(kept, Stamp(i * 100).Text));
        Assert.Equal(Enumerable.Range(1, LinkStamps.Max).Select(i => i * 100L), LinkStamps.Read(many).Select(l => l.AfterMs));
        Assert.Empty(LinkStamps.Read("nonsense " + Stamp(5, link: false).Text));
    }

    // ---- The line in the thread ----

    private static async Task<(DirectPeer Brad, DirectPeer Alex)> TwoAsync()
    {
        var relay = new FakeRelay();
        var (brad, alex) = (await DirectPeer.StartAsync(relay, "Brad"), await DirectPeer.StartAsync(relay, "Alex"));
        foreach (var peer in new[] { brad, alex }) await peer.Channels.JoinAsync([Channel]);
        return (brad, alex);
    }

    [Theory]
    [InlineData(DeliveryMode.Direct)]
    [InlineData(DeliveryMode.Broadcast)]
    public async Task RadioSafety_ThatALinkWasShared_IsSaidOnWebOnly_WhicheverWayTheMemberSends(DeliveryMode mode)
    {
        var (brad, _) = await TwoAsync();
        await brad.Channels.SetNumberAsync(Ops, 2);
        await brad.Channels.SetModeAsync(Ops, mode);
        await brad.Router.TellOfLinkAsync(Ops, 77);
        await DirectPeer.QuietAsync();
        Assert.Contains("/share/", Assert.Single(brad.WebPublished).Topic);
        Assert.Empty(brad.MeshPublished);
        Assert.Empty(brad.HeldBack);
    }

    [Fact]
    public async Task EverybodySeesTheLine_AndItIsNoMessage()
    {
        var (brad, alex) = await TwoAsync();
        await brad.Router.SendTextAsync("before", Ops);
        await DirectPeer.UntilAsync(() => alex.Channel(Ops).Count == 1);
        await brad.Router.TellOfLinkAsync(Ops, 77);
        await brad.Router.SendTextAsync("after", Ops);
        await DirectPeer.UntilAsync(() => alex.Channel(Ops).Count == 3);

        foreach (var (peer, ours) in new[] { (brad, true), (alex, false) })
        {
            var thread = peer.Channel(Ops);
            Assert.Equal([false, true, false], thread.Select(m => m.IsLinkNote));
            Assert.Equal((77u, ours, "Brad", ""), (thread[1].PacketId, thread[1].IsOutgoing, thread[1].FromName, thread[1].Text)); // the id the server is told
            Assert.False(ThreadGroups.Continues(thread[1], thread[2])); // the text under it says again who writes
            Assert.Null(MessageReactions.Of(thread, peer.Me.NodeNum).Target(thread[1].PacketId));
        }
        Assert.Equal(2, ConversationService.Count(alex.Channel(Ops), DateTime.MinValue).Unread);
        Assert.False(ConversationService.Count(alex.Channel(Ops).Take(2).ToList(), DateTime.MinValue).Last!.IsLinkNote);
        await alex.ReloadAsync();
        Assert.True(alex.Channel(Ops)[1].IsLinkNote);
        Assert.Equal(("Brad shared a link", "You shared a link"), (ThreadText.LinkShared("Brad"), ThreadText.LinkShared(null)));
    }

    // ---- Making a link, and joining with one ----

    /// <summary>
    /// History as the server has it: it signs for a link once the channel was told of it, and serves everybody from the earliest stamp they show that
    /// it takes, or from <see cref="Now"/>.
    /// </summary>
    private sealed class Server
    {
        public readonly FakeRelayServices Services = new();
        public readonly Queue<int> Answers = new();
        public readonly Queue<int> SyncAnswers = new();
        public readonly List<HistoryLinkRequest> Links = [];
        public readonly List<string> Refused = [];
        public int Status = 200;
        public long Now = 8_000;
        public bool Stored = true;

        public static readonly HistoryStamp Link = Stamp(4_000, mark: 9);

        public Server()
        {
            Services.Handle = (_, route, body) => route switch
            {
                ServicesRoutes.HistoryLinks => Take((HistoryLinkRequest)body!),
                ServicesRoutes.HistorySync => Sync((HistorySyncRequest)body!),
                ServicesRoutes.HistoryPage => (200, new HistoryPageResponse([], false, 10_000), null),
                ServicesRoutes.HistoryStatus => (200, new HistoryStatusResponse(((HistoryStatusRequest)body!).Conversations.Select(c => new HistoryStatus(c.Id, Stored)).ToArray()), null),
                ServicesRoutes.ApprovalStatus => (200, new ApprovalStatusResponse([]), null),
                _ => (200, null, null),
            };
        }

        private (int, object?, string?) Take(HistoryLinkRequest request)
        {
            lock (Links) Links.Add(request);
            var status = Answers.TryDequeue(out var next) ? next : Status;
            return (status, status == 200 ? new HistoryLinkResponse(Link.Text) : null, status == 404 ? ServicesErrors.UnknownLink : status == 503 ? ServicesErrors.NotReady : null);
        }

        private (int, object?, string?) Sync(HistorySyncRequest request)
        {
            if (SyncAnswers.TryDequeue(out var status) && status != 200) return (status, null, status == 503 ? ServicesErrors.NotReady : null);
            var own = request.Conversations.Where(c => c.Id.StartsWith("dc:")).Select(c => new ShownStamp(c.Id, Stamp(
                (request.Stamps ?? []).Where(s => s.Channel == c.Id && !Refused.Contains(s.Stamp) && HistoryStamp.TryParse(s.Stamp, out _))
                    .Select(s => HistoryStamp.TryParse(s.Stamp, out var shown) ? shown.AfterMs : 0).DefaultIfEmpty(Now).Min(), link: false).Text));
            return (200, new HistorySyncResponse([.. request.Conversations.Select(c => new HistoryStatus(c.Id, Stored))], 1_000, [.. own]), null);
        }

        public HistoryPageRequest[] PagesOf(string side) => [.. Services.To(ServicesRoutes.HistoryPage).Select(c => (HistoryPageRequest)c.Body!).Where(p => p.Conversations.Any(c => c.Id == side))];

        /// <summary>From when the pages of this channel were asked for, one after the other: the time in our own stamp, which every page shows.</summary>
        public long[] StartsOf(string side) => [.. PagesOf(side).Select(p => HistoryStamp.TryParse(p.Stamps!.Single(s => s.Channel == side).Stamp, out var stamp) && !stamp.ForAnyone ? stamp.AfterMs : -1)];

        /// <summary>What the syncs showed for this channel, one after the other.</summary>
        public string[][] ShownFor(string side) => [.. Services.To(ServicesRoutes.HistorySync).Select(c => ((HistorySyncRequest)c.Body!).Stamps!.Where(s => s.Channel == side).Select(s => s.Stamp).ToArray())];
    }

    /// <summary>What a browser keeps, also when the app starts again.</summary>
    private sealed class Kept : IStorageInterop
    {
        private readonly Dictionary<string, string> _items = [];
        public Task<string?> GetItemAsync(string key) { lock (_items) return Task.FromResult(_items.GetValueOrDefault(key)); }
        public Task SetItemAsync(string key, string value) { lock (_items) _items[key] = value; return Task.CompletedTask; }
        public Task RemoveItemAsync(string key) { lock (_items) _items.Remove(key); return Task.CompletedTask; }
    }

    private (HistorySync Sync, HistoryLinks Links, LocationSharingService Location) App(DirectPeer peer, Server server, bool connect = true, IStorageInterop? storage = null)
    {
        storage ??= new Kept();
        var ids = new ConversationIds(peer.Channels, peer.Identity, peer.Nodes, new ChannelKeyring());
        var approvals = new ApprovalsClient(server.Services, peer.Identity, peer.Channels, ids, storage);
        peer.Mqtt.SetupGet(m => m.IsConnected).Returns(false);
        var sync = new HistorySync(peer.Mqtt.Object, server.Services, (_, _, _, _) => Task.CompletedTask, peer.Channels, peer.Conversations, peer.Identity, ids, storage, approvals)
            { ResyncDelay = TimeSpan.FromMilliseconds(20), SaveDelay = TimeSpan.FromMilliseconds(20), RetryDelay = _ => TimeSpan.FromMilliseconds(20) };
        _made.Add(sync);
        var location = new LocationSharingService(new GeolocationInterop(new Mock<IJSRuntime>().Object), peer.Router, storage, NullLogger<LocationSharingService>.Instance);
        if (connect) Connect(peer);
        return (sync, new HistoryLinks(server.Services, peer.Router, sync, ids, location, NullLogger<HistoryLinks>.Instance)
            { Waits = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero], KnownWithin = TimeSpan.FromMilliseconds(150) }, location);
    }

    private static void Connect(DirectPeer peer)
    {
        peer.Mqtt.SetupGet(m => m.IsConnected).Returns(true);
        peer.Mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
    }

    private static readonly string Side = KeyedConversationId.DirectChannel(DirectChannelKeys.Derive(Ops, Convert.FromBase64String(OpsKey)).ChannelId).ToString();

    [Fact]
    public async Task MakingALink_TellsTheChannel_AndGivesItOutWithTheStampOfThatWord()
    {
        var (brad, _) = await TwoAsync();
        var server = new Server();
        var (sync, links, _) = App(brad, server);
        await DirectPeer.UntilAsync(() => !sync.IsPending);
        Assert.True(links.IsFor(Channel));
        foreach (var status in new[] { 404, 404, 503, 200 }) server.Answers.Enqueue(status); // nothing said yet; not filed yet; busy; there

        var made = await links.MakeAsync(Channel);
        Assert.Equal(Server.Link, made!.Stamp);
        var said = Assert.Single(brad.Channel(Ops), m => m is { IsLinkNote: true, IsOutgoing: true });
        Assert.Equal(4, server.Links.Count);
        Assert.All(server.Links, l => Assert.Equal((Side, said.PacketId), (l.Channel.Id, l.Share)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task WhileTheServerTakesNoLink_TheChannelIsNotToldOfOne(int status)
    {
        var (brad, _) = await TwoAsync();
        var server = new Server { Status = status };
        var (sync, links, _) = App(brad, server);
        await DirectPeer.UntilAsync(() => !sync.IsPending);
        Assert.Null(await links.MakeAsync(Channel));
        Assert.Empty(brad.WebPublished);
        Assert.Empty(brad.Channel(Ops));
    }

    [Fact]
    public async Task ALinkTheServerNeverSigns_IsNotGivenOut()
    {
        var (brad, _) = await TwoAsync();
        var (sync, links, _) = App(brad, new Server { Status = 404 });
        await DirectPeer.UntilAsync(() => !sync.IsPending);
        Assert.Null(await links.MakeAsync(Channel));
        Assert.Single(brad.WebPublished);
    }

    /// <summary>Finding of 2026-12-28: "the server has not said yet" was taken for "not stored", and a link shared right after the start gave no history.</summary>
    [Fact]
    public async Task WhetherALinkGivesHistory_IsNotKnownBeforeAnybodySaid_AndWaitedForThen()
    {
        var (brad, _) = await TwoAsync();
        var none = new Server();
        none.Services.IsAvailable = false;
        Assert.False(App(brad, none).Links.IsFor(Channel));

        var server = new Server();
        var (sync, links, _) = App(brad, server, connect: false);
        Assert.Null(links.IsFor(Channel));
        Assert.Null(await links.IsForAsync(Channel)); // the server never says: the caller is told that, too
        links.KnownWithin = TimeSpan.FromSeconds(5);
        var waiting = links.IsForAsync(Channel);
        Connect(brad);
        Assert.True(await waiting);

        var off = new Server { Stored = false };
        var (later, others, _) = App(brad, off);
        await DirectPeer.UntilAsync(() => later.GetStatus(ConversationKey.ForChannel(Ops)) is not null);
        Assert.False(await others.IsForAsync(Channel));
    }

    [Fact]
    public async Task WhatWasApprovedBefore_SaysThatALinkGivesHistory_BeforeTheServerIsReached()
    {
        var (brad, _) = await TwoAsync();
        var (server, storage) = (new Server(), new Kept());
        var was = server.Services.Handle;
        server.Services.Handle = (method, route, body) => route != ServicesRoutes.ApprovalStatus ? was(method, route, body)
            : (200, new ApprovalStatusResponse([.. ((ApprovalStatusRequest)body!).Conversations.Select(c => new ApprovalStatus(c.Id, ApprovalStates.Approved))]), null);
        var before = new ApprovalsClient(server.Services, brad.Identity, brad.Channels, new ConversationIds(brad.Channels, brad.Identity, brad.Nodes, new ChannelKeyring()), storage);
        await before.RefreshAsync();
        await before.IdleAsync();
        before.Dispose();

        var links = App(brad, server, connect: false, storage).Links; // the app starts again
        Assert.True(await links.IsForAsync(Channel));
    }

    [Fact]
    public async Task JoiningWithALink_IsServedFromWhereItBegins_WithAStampOfOurOwnFromThenOn()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        var (server, link) = (new Server(), Stamp(2_000));
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => !sync.IsPending);

        await alex.Channels.JoinAsync([Channel with { LinkStamps = link.Text }]);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > 0 && !sync.IsPending);
        Assert.All(server.StartsOf(Side), start => Assert.Equal(2_000, start));
        Assert.Contains(server.ShownFor(Side), shown => shown.SequenceEqual([link.Text]));
        var syncs = server.ShownFor(Side).Length;
        await DirectPeer.QuietAsync();
        Assert.Equal(syncs, server.ShownFor(Side).Length); // a link that is taken asks for nothing more
    }

    /// <summary>Finding of 2026-12-28: that the channel had to be read again was in a variable, and lost with a call that failed or an app that was closed.</summary>
    [Theory]
    [InlineData("nothing happens")]
    [InlineData("the sync fails once")]
    [InlineData("the app is closed")]
    public async Task ALinkToAChannelThatIsHereAlready_LoadsItAgain_FromWhereTheLinkBegins(string between)
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        await alex.Channels.JoinAsync([Channel with { Number = 4 }]);
        var (server, storage) = (new Server(), new Kept());
        var (sync, _, _) = App(alex, server, storage: storage);
        await DirectPeer.UntilAsync(() => !sync.IsPending && server.PagesOf(Side).Length > 0);
        Assert.All(server.StartsOf(Side), start => Assert.Equal(8_000, start));
        var before = server.PagesOf(Side).Length;

        var link = Stamp(2_000);
        if (between == "the sync fails once") server.SyncAnswers.Enqueue(503);
        if (between == "the app is closed") sync.Dispose();
        await alex.Channels.JoinAsync([Channel with { LinkStamps = link.Text }]);
        if (between == "the app is closed") (sync, _, _) = App(alex, server, storage: storage);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > before && !sync.IsPending);
        var last = server.PagesOf(Side).Last();
        Assert.Equal((999, 2_000), (last.After, server.StartsOf(Side).Last())); // from the beginning: the server decides where it begins
        Assert.Equal(Channel with { Number = 4, LinkStamps = link.Text }, alex.Channels.Find(Ops)); // nothing else of it changed
    }

    /// <summary>Finding of 2026-12-28: a second link took the first one's place while the server had not seen either.</summary>
    [Fact]
    public async Task TwoLinksOpenedWhileTheServerIsAway_GiveWhatTheEarlierOneGives()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        var (server, monday, friday) = (new Server(), Stamp(2_000), Stamp(6_000));
        var (sync, _, _) = App(alex, server, connect: false);
        await alex.Channels.JoinAsync([Channel with { LinkStamps = monday.Text }]);
        await alex.Channels.JoinAsync([Channel with { LinkStamps = friday.Text }]);
        Connect(alex);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > 0 && !sync.IsPending);
        Assert.Equal([monday.Text, friday.Text], server.ShownFor(Side)[0]);
        Assert.Equal(2_000, server.StartsOf(Side)[0]);
    }

    /// <summary>Finding of 2026-12-28: a server without its history answers 404 as well, and the link was dropped for good.</summary>
    [Theory]
    [InlineData(404)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task ALinkThatCouldNotBeShown_IsKept_AndShownOnceItCan(int status)
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        var (server, link) = (new Server(), Stamp(2_000));
        await alex.Channels.JoinAsync([Channel with { LinkStamps = link.Text }]);
        for (var i = 0; i < 3; i++) server.SyncAnswers.Enqueue(status);
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => sync.LastError is not null || server.ShownFor(Side).Length > 1);
        Assert.Equal(link.Text, alex.Channels.Find(Ops)!.LinkStamps);
        server.SyncAnswers.Clear();
        Connect(alex);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > 0 && !sync.IsPending);
        Assert.Equal(2_000, server.StartsOf(Side).Last());
    }

    [Fact]
    public async Task ALinkTheServerDoesNotTake_IsLetGo_AndTheChannelIsServedFromNowOn()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        var (server, link) = (new Server(), Stamp(2_000));
        server.Refused.Add(link.Text);
        await alex.Channels.JoinAsync([Channel with { LinkStamps = link.Text }]);
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > 0 && !sync.IsPending && alex.Channels.Find(Ops)!.LinkStamps is null);
        Assert.Equal(8_000, server.StartsOf(Side).Last());
    }

    /// <summary>Found while the stamps were reviewed, 2026-12-28: our own stamp stayed the same then, so the link stayed as well, and every message had the app ask again.</summary>
    [Fact]
    public async Task ALinkTheServerDoesNotTake_ToAChannelThatIsHereAlready_IsLetGo_AndNotAskedAboutAgain()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        await alex.Channels.JoinAsync([Channel]);
        var (server, link) = (new Server(), Stamp(2_000));
        server.Refused.Add(link.Text);
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > 0 && !sync.IsPending);

        await alex.Channels.JoinAsync([Channel with { LinkStamps = link.Text }]);
        await DirectPeer.UntilAsync(() => server.ShownFor(Side).Any(shown => shown.Contains(link.Text)));
        await DirectPeer.QuietAsync();
        Assert.Null(alex.Channels.Find(Ops)!.LinkStamps);
        var syncs = server.ShownFor(Side).Length;
        await alex.Channels.SetNotifyAsync(Ops, true); // as any message does, it has the app look at its set again
        await DirectPeer.QuietAsync();
        Assert.Equal(syncs, server.ShownFor(Side).Length);
    }

    [Fact]
    public async Task ThePrivateKeyPastedAfterTheLinkWasOpened_IsServedFromTheLinkToo()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        var (server, link) = (new Server(), Stamp(2_000));
        await alex.Channels.JoinAsync([Channel with { LinkStamps = link.Text }]);
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > 0 && !sync.IsPending);
        await alex.Identity.ImportPrivateKeyAsync(Convert.ToBase64String(TestIds.Identity(9).PrivateKey));
        Connect(alex); // the connection restarts with another key
        await DirectPeer.UntilAsync(() => server.ShownFor(Side).Length > 1);
        Assert.Equal([link.Text], server.ShownFor(Side).Last()); // the other key's own stamp is no good for this one
    }

    [Fact]
    public async Task APageThatNeedsAStamp_HasTheAppSyncAgain()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        await alex.Channels.JoinAsync([Channel]);
        var server = new Server();
        var (was, refused) = (server.Services.Handle, 0);
        server.Services.Handle = (method, route, body) => route == ServicesRoutes.HistoryPage && Interlocked.Increment(ref refused) == 1
            ? (409, null, ServicesErrors.StampNeeded) : was(method, route, body);
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side).Length > 1 && !sync.IsPending);
        Assert.True(server.ShownFor(Side).Length >= 2);
        Assert.Null(sync.LastError);
    }
}
