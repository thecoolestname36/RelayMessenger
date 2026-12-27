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

    // ---- The link ----

    [Fact]
    public void TheLink_HasTheKeyInItsFragment_AndTheAddressIsCleanAfterwards()
    {
        var key = HistoryLinkKey.New();
        var url = ChannelLink.ShareUrl("https://host/", Channel with { Notify = true, Number = 3 }, key);
        Assert.EndsWith($"&number=3&notify=1&history={key.Text}", url);
        Assert.StartsWith("https://host/#channel=", url); // a fragment: it reaches no web server
        Assert.True(ChannelLink.TryParse(url, out var channels, out _));
        Assert.Equal((key.Text, true, 3), (Assert.Single(channels).LinkKey, channels[0].Notify, channels[0].Number));
        Assert.True(HistoryLinkKey.TryParse(channels[0].LinkKey, out var read));
        Assert.Equal(key.Id, read.Id);
        Assert.True(ChannelLink.TryTakeFromUri(url, out _, out var clean));
        Assert.Equal("https://host/", clean);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA*")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void AKeyThatIsNone_IsLeftOut_AndTheChannelIsJoinedAllTheSame(string value)
    {
        Assert.True(ChannelLink.TryParse($"{ChannelLink.ShareUrl("https://host/", Channel)}&history={value}", out var channels, out _));
        Assert.Null(Assert.Single(channels).LinkKey);
    }

    [Fact]
    public void TheKeyThisDeviceJoinedWith_IsNeverHandedOn()
    {
        var key = HistoryLinkKey.New();
        var joined = Channel with { LinkKey = key.Text };
        Assert.DoesNotContain(key.Text, ChannelLink.ShareUrl("https://host/", joined));
        Assert.DoesNotContain(key.Text, ChannelLink.ShareUrl("https://host/", joined, HistoryLinkKey.New()));
        Assert.DoesNotContain(key.Text, ChannelLink.RadioUrl(joined));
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
        await brad.Router.TellOfLinkAsync(Ops, HistoryLinkKey.New().Id);
        await DirectPeer.QuietAsync();
        Assert.Contains("/share/", Assert.Single(brad.WebPublished).Topic);
        Assert.Empty(brad.MeshPublished);
        Assert.Empty(brad.HeldBack);
    }

    [Fact]
    public async Task EverybodySeesTheLine_AndItIsNoMessage()
    {
        var (brad, alex) = await TwoAsync();
        var key = HistoryLinkKey.New();
        await brad.Router.SendTextAsync("before", Ops);
        await DirectPeer.UntilAsync(() => alex.Channel(Ops).Count == 1);
        await brad.Router.TellOfLinkAsync(Ops, key.Id);
        await brad.Router.SendTextAsync("after", Ops);
        await DirectPeer.UntilAsync(() => alex.Channel(Ops).Count == 3);

        Assert.Equal(key.Id, Assert.Single(brad.WebHeaders)[AppHeaders.Link]);
        foreach (var (peer, ours) in new[] { (brad, true), (alex, false) })
        {
            var thread = peer.Channel(Ops);
            Assert.Equal([false, true, false], thread.Select(m => m.IsLinkNote));
            Assert.Equal((ours, "Brad", ""), (thread[1].IsOutgoing, thread[1].FromName, thread[1].Text));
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

    /// <summary>History as the server has it: it knows a link once the channel was told of it, and takes it from whoever signs for it.</summary>
    private sealed class Server
    {
        public readonly FakeRelayServices Services = new();
        public readonly Queue<int> Answers = new();
        public readonly List<HistoryLinkRequest> Links = [];
        public int Status = 204;

        public Server()
        {
            Services.Handle = (_, route, body) => route switch
            {
                ServicesRoutes.HistoryLinks => Take((HistoryLinkRequest)body!),
                ServicesRoutes.HistorySync => (200, new HistorySyncResponse(((HistorySyncRequest)body!).Conversations.Select(c => new HistoryStatus(c.Id, true)).ToArray(), 1_000), null),
                ServicesRoutes.HistoryPage => (200, new HistoryPageResponse([], false, 10_000), null),
                ServicesRoutes.HistoryStatus => (200, new HistoryStatusResponse(((HistoryStatusRequest)body!).Conversations.Select(c => new HistoryStatus(c.Id, true)).ToArray()), null),
                ServicesRoutes.ApprovalStatus => (200, new ApprovalStatusResponse([]), null),
                _ => (200, null, null),
            };
        }

        private (int, object?, string?) Take(HistoryLinkRequest request)
        {
            lock (Links) Links.Add(request);
            var status = Answers.TryDequeue(out var next) ? next : Status;
            return (status, null, status == 404 ? ServicesErrors.UnknownLink : status == 503 ? ServicesErrors.NotReady : null);
        }

        public string[] Routes() { lock (Services.Calls) return [.. Services.Calls.Select(c => c.Route)]; }
        public int PagesOf(string side) => Services.To(ServicesRoutes.HistoryPage).Count(c => ((HistoryPageRequest)c.Body!).Conversations.Any(x => x.Id == side));
    }

    private (HistorySync Sync, HistoryLinks Links, LocationSharingService Location) App(DirectPeer peer, Server server, bool connect = true)
    {
        var storage = new Mock<IStorageInterop>().Object;
        var ids = new ConversationIds(peer.Channels, peer.Identity, peer.Nodes, new ChannelKeyring());
        var approvals = new ApprovalsClient(server.Services, peer.Identity, peer.Channels, ids, storage);
        peer.Mqtt.SetupGet(m => m.IsConnected).Returns(false);
        var sync = new HistorySync(peer.Mqtt.Object, server.Services, (_, _, _, _) => Task.CompletedTask, peer.Channels, peer.Conversations, peer.Identity, ids, storage, approvals)
            { ResyncDelay = TimeSpan.FromMilliseconds(20), SaveDelay = TimeSpan.FromMilliseconds(20) };
        _made.Add(sync);
        var location = new LocationSharingService(new GeolocationInterop(new Mock<IJSRuntime>().Object), peer.Router, storage, NullLogger<LocationSharingService>.Instance);
        if (connect) Connect(peer);
        return (sync, new HistoryLinks(server.Services, peer.Router, sync, location, NullLogger<HistoryLinks>.Instance) { Waits = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero] }, location);
    }

    private static void Connect(DirectPeer peer)
    {
        peer.Mqtt.SetupGet(m => m.IsConnected).Returns(true);
        peer.Mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
    }

    private static string Side(DirectPeer peer) => KeyedConversationId.DirectChannel(DirectChannelKeys.Derive(Ops, peer.Channels.Channels.Single(c => c.Name == Ops).Key).ChannelId).ToString();

    [Fact]
    public async Task MakingALink_TellsTheChannel_AndGivesItOutOnceTheServerKnowsIt()
    {
        var (brad, _) = await TwoAsync();
        var server = new Server();
        var (sync, links, _) = App(brad, server);
        await DirectPeer.UntilAsync(() => !sync.IsPending);
        Assert.True(links.IsFor(Channel));
        foreach (var status in new[] { 404, 404, 503, 204 }) server.Answers.Enqueue(status); // nobody made it yet; not filed yet; busy; there

        var made = await links.MakeAsync(Channel);
        Assert.NotNull(made);
        Assert.Equal(made.Key.Id, Assert.Single(brad.WebHeaders)[AppHeaders.Link]);
        Assert.Single(brad.Channel(Ops), m => m is { IsLinkNote: true, IsOutgoing: true });
        Assert.Equal(4, server.Links.Count);
        Assert.All(server.Links, l =>
        {
            Assert.Equal((Side(brad), made.Key.Id), (l.Channel.Id, l.Link));
            Assert.True(HistoryLink.Verify(l.Link, l.Channel.Id[3..], brad.Me.PublicKey, Convert.FromBase64String(l.Signature)));
        });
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
    public async Task ALinkTheServerNeverHearsOf_IsNotGivenOut()
    {
        var (brad, _) = await TwoAsync();
        var (sync, links, _) = App(brad, new Server { Status = 404 });
        await DirectPeer.UntilAsync(() => !sync.IsPending);
        Assert.Null(await links.MakeAsync(Channel));
        Assert.Single(brad.WebPublished);
    }

    [Fact]
    public async Task WhereNothingIsStored_ALinkGivesNoHistory()
    {
        var (brad, _) = await TwoAsync();
        Assert.False(App(brad, new Server(), connect: false).Links.IsFor(Channel)); // the server has not said so
        var none = new Server();
        none.Services.IsAvailable = false;
        Assert.False(App(brad, none).Links.IsFor(Channel));
    }

    [Fact]
    public async Task JoiningWithALink_ShowsItBeforeAnythingIsAskedFor_AndForgetsTheKey()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        var (server, key) = (new Server(), HistoryLinkKey.New());
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => !sync.IsPending);
        lock (server.Services.Calls) server.Services.Calls.Clear();

        await alex.Channels.JoinAsync([Channel with { LinkKey = key.Text }]);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side(alex)) > 0 && alex.Channels.Find(Ops)!.LinkKey is null);
        var routes = server.Routes();
        Assert.True(Array.IndexOf(routes, ServicesRoutes.HistoryLinks) < Array.IndexOf(routes, ServicesRoutes.HistorySync), string.Join(" ", routes));
        Assert.Equal(key.Id, Assert.Single(server.Links).Link);
    }

    [Fact]
    public async Task ALinkToAChannelThatIsHereAlready_LoadsItAgain_FromWhereTheLinkBegins()
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        await alex.Channels.JoinAsync([Channel with { Number = 4 }]);
        var server = new Server();
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => !sync.IsPending && server.PagesOf(Side(alex)) > 0);
        var before = server.PagesOf(Side(alex));

        await alex.Channels.JoinAsync([Channel with { LinkKey = HistoryLinkKey.New().Text }]);
        await DirectPeer.UntilAsync(() => server.PagesOf(Side(alex)) > before && !sync.IsPending);
        Assert.Single(server.Links);
        Assert.Equal(Channel with { Number = 4 }, alex.Channels.Find(Ops)); // nothing else of it changed
        var last = (HistoryPageRequest)server.Services.To(ServicesRoutes.HistoryPage).Last().Body!;
        Assert.Equal(999, last.After); // from the beginning: the server decides where it begins
    }

    [Theory]
    [InlineData(404, false)]
    [InlineData(403, false)]
    [InlineData(503, true)]
    [InlineData(0, true)]
    public async Task ARefusedKeyIsDropped_AndOneThatCouldNotBeShownIsKept(int status, bool kept)
    {
        var alex = await DirectPeer.StartAsync(new FakeRelay(), "Alex");
        var key = HistoryLinkKey.New().Text;
        await alex.Channels.JoinAsync([Channel with { LinkKey = key }]);
        var server = new Server { Status = status };
        var (sync, _, _) = App(alex, server);
        await DirectPeer.UntilAsync(() => !sync.IsPending && server.PagesOf(Side(alex)) > 0); // it is loaded from now on in either case
        Assert.Equal(kept ? key : null, alex.Channels.Find(Ops)!.LinkKey);
        if (!kept) return;
        server.Status = 204;
        var before = server.PagesOf(Side(alex));
        Connect(alex);
        await DirectPeer.UntilAsync(() => alex.Channels.Find(Ops)!.LinkKey is null && server.PagesOf(Side(alex)) > before);
    }
}
