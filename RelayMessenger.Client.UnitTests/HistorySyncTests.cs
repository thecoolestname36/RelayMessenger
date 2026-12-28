using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>History sync over REST and the hub: the connect sequence, the page loop per hole, statuses, retries (the hole rules are HoleBookTests).</summary>
public class HistorySyncTests
{
    private const string Broker = "wss://relay.test/msh";

    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly MeshIdentityService _identity;
    private readonly ConversationIds _ids;
    private readonly ApprovalsClient _approvals;
    private readonly ChannelService _channels;
    private readonly MessageRouterService _router;
    private readonly ConversationService _conversations;
    private readonly FakeRelayServices _services = new();
    private readonly FakeVisibility _visibility = new();
    private readonly List<HistorySync> _created = new();
    private readonly List<(string Topic, DateTime? At)> _handled = new();
    private long _epoch = 1_000;
    private long _asOf = 10_000;
    private Func<HistoryPageRequest, HistoryPageResponse> _pages;
    private Func<Task>? _beforeHandled;
    private readonly List<string> _order = new();   // what the save did, in order: flush, held, book, cursors

    private sealed class FakeVisibility : IPageVisibility
    {
        public bool IsVisible { get; private set; } = true;
        public event Action<bool>? Changed;
        public Task StartAsync() => Task.CompletedTask;
        public void Set(bool visible) { IsVisible = visible; Changed?.Invoke(visible); }
    }

    public HistorySyncTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => { lock (_store) return _store.GetValueOrDefault(k); });
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) =>
        {
            lock (_store) _store[k] = v;
            if (k == HistorySync.StorageKey) lock (_order) _order.Add("book");
            return Task.CompletedTask;
        });
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _ids = new ConversationIds(_channels, _identity, _nodes, new ChannelKeyring(),
            name => _conversations!.GetMessages(ConversationKey.ForChannel(name)).Any(m => m.Mode == RelayMessenger.Client.Services.Direct.DeliveryMode.Broadcast));
        _approvals = new ApprovalsClient(_services, _identity, _channels, _ids, _storage.Object);
        _mqtt.SetupGet(m => m.Region).Returns("US");
        _mqtt.SetupGet(m => m.BrokerUrl).Returns(Broker);
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _router = new MessageRouterService(_mqtt.Object, _nodes, _identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _router.InboundSlice = TimeSpan.MaxValue;
        _conversations = new ConversationService(_router, _channels, _nodes);
        _router.StartAsync().GetAwaiter().GetResult();

        _pages = _ => new HistoryPageResponse([], false, _asOf);
        _services.Handle = (method, route, body) => route switch
        {
            ServicesRoutes.HistorySync => (200, new HistorySyncResponse(((HistorySyncRequest)body!).Conversations.Select(c => new HistoryStatus(c.Id, true)).ToArray(), _epoch, []), null),
            ServicesRoutes.HistoryPage => (200, _pages((HistoryPageRequest)body!), null),
            ServicesRoutes.HistoryStatus => (200, new HistoryStatusResponse(((HistoryStatusRequest)body!).Conversations.Select(c => new HistoryStatus(c.Id, false)).ToArray()), null),
            ServicesRoutes.ApprovalStatus => (200, new ApprovalStatusResponse(((ApprovalStatusRequest)body!).Conversations.Select(c => new ApprovalStatus(c.Id, ApprovalStates.None)).ToArray()), null),
            ServicesRoutes.HistoryCursors => (_cursorStatus, null, null),
            _ => (200, null, null),
        };
    }

    private int _cursorStatus = 204;

    private HistorySync NewSync(IRelayServicesClient? services = null)
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(false); // the test connects explicitly
        var sync = new HistorySync(_mqtt.Object, services ?? _services, async (topic, _, at, _) =>
            {
                if (_beforeHandled is { } gate) await gate();
                lock (_handled) _handled.Add((topic, at));
            }, _channels, _conversations, _identity, _ids, _storage.Object, _approvals,
            addPageHideFlush: null, visibility: _visibility, logger: NullLogger<HistorySync>.Instance,
            saveHeld: () => { lock (_order) _order.Add("held"); return Task.CompletedTask; },
            flushArchive: () => { lock (_order) _order.Add("flush"); return Task.CompletedTask; })
        {
            SaveDelay = TimeSpan.FromMilliseconds(20),
            ResyncDelay = TimeSpan.FromMilliseconds(20),
            RetryDelay = _ => TimeSpan.FromMilliseconds(30),
            ServicesBackDelay = TimeSpan.FromMilliseconds(30),
        };
        _created.Add(sync);
        return sync;
    }

    private void Connect()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private List<HistoryPageRequest> Pages() => _services.To(ServicesRoutes.HistoryPage).Select(c => (HistoryPageRequest)c.Body!).ToList();
    private List<HistorySyncRequest> Syncs() => _services.To(ServicesRoutes.HistorySync).Select(c => (HistorySyncRequest)c.Body!).ToList();

    private static readonly string ChanId = TestIds.DirectSide("LongFast", "AQ==");
    private static readonly string AirId = TestIds.Channel("LongFast", "AQ==");
    private static ConversationKey ChanKey => ConversationKey.ForChannel("LongFast");
    private static HistoryPacket Packet(long relayMs) => new("msh/US/2/e/LongFast/!00000001", [1, 2, 3], relayMs);

    [Fact]
    public async Task Connect_SendsTheKeyedSyncSet_ThenReadsTheConnectHole()
    {
        await _identity.GetAsync();
        _pages = _ => new HistoryPageResponse([Packet(9_000), Packet(8_000)], false, _asOf);
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && Pages().Count > 0);

        Assert.Contains(ChanId, Syncs()[0].Conversations.Select(c => c.Id));
        var page = Pages()[0];
        Assert.Equal([ChanId, AirId], page.Conversations.Select(c => c.Id)); // a public key: both sides, so what radios write comes too
        Assert.Null(page.Before); // an open top: History says where it starts (asOfMs)
        Assert.Equal(_epoch - 1, page.After);
        Assert.Equal(ServicesLimits.MaxConversations > 0, page.Limit > 0);
        lock (_handled) Assert.Equal([9_000L, 8_000L], _handled.Select(h => new DateTimeOffset(h.At!.Value).ToUnixTimeMilliseconds()).ToArray()); // newest first
        Assert.NotNull(sync.GetStatus(ChanKey));
        Assert.True(sync.GetStatus(ChanKey)!.Stored);
        Assert.Contains(AirId, Syncs()[0].Conversations.Select(c => c.Id));
    }

    private bool Certifies(string id, string? proof)
    {
        if (!KeyedConversationId.TryParse(id, out var k) || !k.TryGetChannelKey(out var key) || proof is null) return false;
        var certificate = Convert.FromBase64String(proof);
        return k.ChannelId is { } channelId
            ? DirectChannel.VerifyMember(channelId, _identity.Current!.PublicKey, certificate)
            : ChannelSignature.VerifyMember(key, _identity.Current!.PublicKey, k.ChannelName, certificate);
    }

    [Fact]
    public async Task Sync_Status_Page_AndWatch_CarryACertificateForEachSide()
    {
        _channels.OnBroadcast(); // it was on the air: the server is told both sides
        await _identity.GetAsync();
        var peer = TestIds.Learn(_nodes, 5);
        _conversations.EnsureThread(ConversationKey.ForDirect(peer));
        var dm = KeyedConversationId.Direct(_identity.Current!.PublicKey, TestIds.Identity(5).PublicKey).ToString();
        _pages = _ => new HistoryPageResponse([Packet(9_000)], false, _asOf);
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && Pages().Count > 0);

        // sync: each side of the channel with its own certificate, the DM with none
        var set = Syncs()[0].Conversations;
        Assert.True(Certifies(ChanId, set.Single(c => c.Id == ChanId).Proof));
        Assert.True(Certifies(AirId, set.Single(c => c.Id == AirId).Proof));
        Assert.NotEqual(set.Single(c => c.Id == ChanId).Proof, set.Single(c => c.Id == AirId).Proof);
        Assert.Null(set.Single(c => c.Id == dm).Proof);
        // page
        Assert.All(new[] { ChanId, AirId }, id => Assert.True(Certifies(id, Pages().SelectMany(p => p.Conversations).First(c => c.Id == id).Proof)));
        // watch
        Assert.All(new[] { ChanId, AirId }, id => Assert.True(Certifies(id, _services.Watched.Single(w => w.Id == id).Proof)));
        // status
        _services.RaiseStatusChanged(AirId);
        await Until(() => _services.To(ServicesRoutes.HistoryStatus).Count > 0);
        Assert.True(Certifies(AirId, ((HistoryStatusRequest)_services.To(ServicesRoutes.HistoryStatus)[0].Body!).Conversations.Single().Proof));
    }

    [Fact]
    public async Task ABroadcastMessageInAChannelWithItsOwnKey_AddsItsBroadcastSide()
    {
        await _channels.SaveAsync([new ChannelConfig("Hikers", ConvertKey(7))]);
        var AirId = TestIds.Channel("Hikers", ConvertKey(7));
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending);
        Assert.DoesNotContain(AirId, Syncs()[0].Conversations.Select(c => c.Id));

        var radio = TestIds.Identity(3);
        var heard = MeshPacketCodec.BuildChannelPacket("US", radio, _channels.Channels[0], MeshPacketCodec.TextData("from a radio"));
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(heard.Topic, heard.Payload, null, false));

        await Until(() => Syncs().Any(s => s.Conversations.Any(c => c.Id == AirId)));
    }

    [Fact]
    public async Task AnApprovalOfHistory_TellsNoNameOfAChannelWithItsOwnKeyThatWasNeverOnTheAir()
    {
        await _channels.SaveAsync([new ChannelConfig("Hikers", ConvertKey(7))]);
        var (ChanId, AirId) = (TestIds.DirectSide("Hikers", ConvertKey(7)), TestIds.Channel("Hikers", ConvertKey(7)));
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && sync.Statuses.Count > 0);

        _services.RaiseApprovalChanged(new ApprovalNews(ApprovalKinds.History, ChanId, ApprovalStates.Approved));

        await Until(() => _services.To(ServicesRoutes.HistoryStatus).Count > 0);
        Assert.All(_services.To(ServicesRoutes.HistoryStatus), c => Assert.Equal([ChanId], ((HistoryStatusRequest)c.Body!).Conversations.Select(e => e.Id).Distinct()));
        Assert.DoesNotContain(_services.Watched, w => w.Id == AirId);
    }

    [Fact]
    public async Task AnApprovalOfHistory_IsFollowedByAStatusOfEverySide_SoTheMemberJoins()
    {
        _channels.OnBroadcast();
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && sync.Statuses.Count > 0);

        _services.RaiseApprovalChanged(new ApprovalNews(ApprovalKinds.History, ChanId, ApprovalStates.Approved));

        await Until(() => _services.To(ServicesRoutes.HistoryStatus)
            .Any(c => ((HistoryStatusRequest)c.Body!).Conversations.Select(e => e.Id).ToHashSet().IsSupersetOf([ChanId, AirId])));
        var asked = ((HistoryStatusRequest)_services.To(ServicesRoutes.HistoryStatus)[0].Body!).Conversations;
        Assert.All(asked, c => Assert.True(Certifies(c.Id, c.Proof)));
    }

    [Fact]
    public async Task ADmWithoutTheOtherKey_IsNotInTheSyncSet_NorAskedAbout()
    {
        await _identity.GetAsync();
        var stranger = TestIds.Identity(6).NodeNum; // a thread exists, the node's key was never learned
        _conversations.EnsureThread(ConversationKey.ForDirect(stranger));
        var sync = NewSync();
        Connect();
        await Until(() => Syncs().Count > 0);

        Assert.Null(_ids.For(ConversationKey.ForDirect(stranger)));
        Assert.All(Syncs()[0].Conversations, c => Assert.False(c.Id.StartsWith("dm:", StringComparison.Ordinal)));
        Assert.False(sync.HasHole(ConversationKey.ForDirect(stranger)));
    }

    [Fact]
    public async Task AKeyInAnId_NeverBecomesANodesKey()
    {
        await _identity.GetAsync();
        var other = TestIds.Identity(7);
        var named = KeyedConversationId.Direct(_identity.Current!.PublicKey, other.PublicKey).ToString();
        // The server lists a stored DM that names our key: the thread is filed under the node the key makes, and nothing more.
        _services.Handle = (method, route, body) => route == ServicesRoutes.HistorySync
            ? (200, new HistorySyncResponse([new HistoryStatus(named, true)], _epoch, []), null)
            : (200, new HistoryPageResponse([], false, _asOf), null);
        var sync = NewSync();
        Connect();
        await Until(() => sync.Statuses.ContainsKey(named));

        Assert.Null(_nodes.GetPublicKey(other.NodeNum));
        Assert.Null(_ids.For(ConversationKey.ForDirect(other.NodeNum))); // so the thread still has no id of its own
    }

    [Fact]
    public async Task AChannelWithNoEncryption_IsInTheSetAsAnyOther_ItsBroadcastSideWithoutAProof()
    {
        await _channels.SaveAsync([new ChannelConfig("Open", "").OnAir(1)]);
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => Syncs().Count > 0);

        var set = Syncs()[0].Conversations;
        var direct = set.Single(c => c.Id == TestIds.DirectSide("Open", ""));
        Assert.True(Certifies(direct.Id, direct.Proof));
        Assert.Null(set.Single(c => c.Id == TestIds.Channel("Open", "")).Proof);
        Assert.Equal(2, set.Length);
    }

    [Fact]
    public async Task NextPage_IsAskedOnlyAfterTheLastWasHandled_AtNextBeforeMs()
    {
        await _identity.GetAsync();
        var gate = new TaskCompletionSource();
        _beforeHandled = () => gate.Task;
        _pages = req => req.Before is null
            ? new HistoryPageResponse([Packet(9_000), Packet(8_000)], true, _asOf, NextBeforeMs: 5_000) // History read on below what it gave
            : new HistoryPageResponse([Packet(7_000)], false, _asOf);
        NewSync();
        Connect();
        await Until(() => Pages().Count >= 1);
        await Task.Delay(100);
        Assert.Single(Pages()); // still handling the first packet

        _beforeHandled = null;
        gate.SetResult();
        await Until(() => Pages().Count == 2);
        Assert.Equal(5_000, Pages()[1].Before); // where History said, not the oldest returned - 1
    }

    [Fact]
    public async Task AnEmptyPageWithNextBeforeMs_IsFollowed_AndTheSyncEnds()
    {
        await _identity.GetAsync();
        // Services read 200 packets the token may not have: nothing to give, but more behind them.
        _pages = req => req.Before is null
            ? new HistoryPageResponse([], true, _asOf, NextBeforeMs: 6_000)
            : new HistoryPageResponse([Packet(5_000)], false, _asOf);
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && _handled.Count == 1);

        Assert.Equal(6_000, Pages()[1].Before);
        Assert.Equal(2, Pages().Count);
    }

    [Fact]
    public async Task AfterEachPage_TheHolesTopMovesToNextBeforeMs_SoAClosedPageResumesBelowIt()
    {
        await _identity.GetAsync();
        _pages = req =>
        {
            // The page is closed while the second page is asked. Whether that answer still counts depends on which comes first,
            // the answer or the stop (a stopped stream drops it); the first page's always does.
            if (req.Before is not null) _visibility.Set(false);
            return new HistoryPageResponse([], true, _asOf, NextBeforeMs: req.Before is null ? 6_000 : 3_000);
        };
        var sync = NewSync();
        Connect();
        await Until(() => Pages().Count >= 2);
        await Until(() => !sync.IsStreaming);
        await sync.SaveAsync();

        using var json = System.Text.Json.JsonDocument.Parse(_store[HistorySync.StorageKey]);
        var top = Assert.Single(json.RootElement.GetProperty("Holes").EnumerateArray()).GetProperty("ToMs").GetInt64();
        Assert.Contains(top, new long[] { 6_000, 3_000 }); // moved down after each handled page, never back at the top
        _pages = req => new HistoryPageResponse([], false, _asOf);
        _visibility.Set(true);
        await Until(() => Pages().Count >= 3);
        Assert.Equal(top, Pages()[2].Before); // resumes where the closed page stopped, not at the top again
    }

    [Fact]
    public async Task ANextBeforeMsThatDoesNotGoDown_EndsTheLoop()
    {
        await _identity.GetAsync();
        _pages = _ => new HistoryPageResponse([], true, _asOf, NextBeforeMs: 5_000);
        var sync = NewSync();
        Connect();
        await Until(() => Pages().Count >= 2);
        await Task.Delay(300);
        Assert.Equal(2, Pages().Count); // the third page would have been the same as the second
    }

    [Fact]
    public async Task APageThatSaysMoreWithoutNextBeforeMs_EndsTheLoop()
    {
        await _identity.GetAsync();
        _pages = _ => new HistoryPageResponse([Packet(9_000)], true, _asOf);
        NewSync();
        Connect();
        await Until(() => Pages().Count >= 1);
        await Task.Delay(300);
        Assert.Single(Pages());
    }

    [Fact]
    public async Task EveryPacketIsHandledAsReplayed_ThroughTheHandler_NeverMqtt()
    {
        await _identity.GetAsync();
        _pages = _ => new HistoryPageResponse([Packet(9_000)], false, _asOf);
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && _handled.Count == 1);
        _mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// What earlier releases left in localStorage, word for word: before 2026-12-10 without <c>Joined</c> and <c>OpenedMs</c>, then with
    /// them; both name channels without the key id that Relay Services needs (<c>ch:{hash}:{name}</c>). "h1" is history that had not
    /// arrived yet. The old ids match nothing any more, so everything the server still has must be asked for again.
    /// </summary>
    [Theory]
    [InlineData("""{"Relay":"wss://relay.test/msh","Node":"NODE","EpochMs":1000,"LastHeardMs":900000,"NextHoleId":3,"Holes":[{"Id":"h1","FromMs":999,"ToMs":400000,"Conversations":["ch:8:LongFast"]},{"Id":"h2","FromMs":840000,"ToMs":null,"Conversations":["ch:8:LongFast"]}]}""")]
    [InlineData("""{"Relay":"wss://relay.test/msh","Node":"NODE","EpochMs":1000,"LastHeardMs":900000,"NextHoleId":3,"Holes":[{"Id":"h1","FromMs":999,"ToMs":400000,"Conversations":["ch:8:LongFast"],"OpenedMs":null},{"Id":"h2","FromMs":840000,"ToMs":null,"Conversations":["ch:8:LongFast"],"OpenedMs":900000}],"Joined":["ch:8:LongFast"]}""")]
    public async Task HistorySavedByAnEarlierRelease_LosesNothing(string saved)
    {
        _store[HistorySync.StorageKey] = saved.Replace("NODE", (await _identity.GetAsync()).UserId);
        _asOf = 1_000_000;
        long[] stored = [1_000, 200_000, 400_000, 600_000, 839_999, 840_000, 840_001, 950_000]; // around every edge of the old holes
        _pages = req => new HistoryPageResponse(stored.Where(t => t > req.After && t <= (req.Before ?? _asOf)).OrderDescending().Select(Packet).ToArray(), false, _asOf);
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && Pages().Count > 0);

        long[] handled;
        lock (_handled) handled = _handled.Select(h => new DateTimeOffset(h.At!.Value).ToUnixTimeMilliseconds()).Distinct().Order().ToArray();
        Assert.Equal(stored, handled);
        Assert.All(Pages().SelectMany(p => p.Conversations), c => Assert.Contains(c.Id, new[] { ChanId, AirId })); // never an id the server does not know
        await Until(() => { lock (_store) return _store[HistorySync.StorageKey].Contains(ChanId); });
        lock (_store) Assert.DoesNotContain("ch:8:LongFast", _store[HistorySync.StorageKey]); // saved in today's form
    }

    [Fact]
    public async Task AHoleAboveWhatHistoryKnows_IsNeverClosed()
    {
        await _identity.GetAsync();
        // A saved hole whose top is above History's asOfMs (History was behind): it must stay.
        var node = (await _identity.GetAsync()).UserId;
        var snapshot = new HoleBookSnapshot(Broker, node, _epoch, 1_000_000, 2, [new HoleState("h1", _epoch - 1, 8_000, [ChanId])], [ChanId]);
        _store[HistorySync.StorageKey] = System.Text.Json.JsonSerializer.Serialize(snapshot);
        _asOf = 5_000;
        _pages = _ => new HistoryPageResponse([], false, _asOf);
        var sync = NewSync();
        Connect();
        await Until(() => Pages().Count >= 3); // read to its end again and again (retried), never closed
        Assert.True(sync.IsPending);
        Assert.True(sync.HasHole(ChanKey));
    }

    [Fact]
    public async Task NotReady_IsRetriedLikeBusy()
    {
        await _identity.GetAsync();
        var failures = 2;
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.HistorySync && failures-- > 0 ? (503, null, ServicesErrors.NotReady) : inner(m, r, b);
        var sync = NewSync();
        Connect();
        await Until(() => Syncs().Count >= 3 && sync.LastError is null);
        Assert.False(sync.IsStreaming && sync.IsPending && sync.LastError is not null);
    }

    [Fact]
    public async Task AnUnreachableServices_IsAnErrorThatClears()
    {
        await _identity.GetAsync();
        var down = true;
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => down ? (0, null, null) : inner(m, r, b);
        var sync = NewSync();
        Connect();
        await Until(() => sync.LastError == "not-connected");
        down = false;
        await Until(() => sync.LastError is null && sync.Statuses.Count > 0);
    }

    /// <summary>
    /// A page that is too much for the link: Services answer everything else, so they "come back" after each failure. The next
    /// tries wait longer and longer all the same, and ask for less.
    /// </summary>
    [Fact]
    public async Task APageThatDoesNotArrive_IsAskedSmaller_AndServicesComingBackDoesNotStartTheWaitsOver()
    {
        await _identity.GetAsync();
        var failures = 4;
        var waits = new List<int>();
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.HistoryPage && failures-- > 0 ? (0, null, null) : inner(m, r, b);
        _pages = p => p.Before is null or > 9_000 ? new HistoryPageResponse([Packet(9_000)], true, _asOf, 8_999) : new HistoryPageResponse([], false, _asOf);
        var sync = NewSync();
        sync.RetryDelay = n => { lock (waits) waits.Add(n); _ = Task.Run(async () => { await Task.Delay(5); _services.RaiseReconnected(); }); return TimeSpan.FromMilliseconds(40); };
        Connect();
        await Until(() => !sync.IsPending && Pages().Count >= 6);

        lock (waits) Assert.Equal([1, 2, 3, 4], waits);
        Assert.Equal([200, 100, 50, 25, 25, 50], Pages().Select(p => p.Limit).Take(6)); // never below the least, and up again once pages arrive
        Assert.Equal(5, Syncs().Count); // the first connect and one per retry
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    public async Task AServerError_IsRetried(int status)
    {
        await _identity.GetAsync();
        var failures = 2;
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.HistorySync && failures-- > 0 ? (status, null, null) : inner(m, r, b);
        var sync = NewSync();
        Connect();
        await Until(() => Syncs().Count >= 3 && sync.LastError is null && !sync.IsPending);
    }

    /// <summary>A server with History switched off has no such route: asking again would never help.</summary>
    [Fact]
    public async Task AServerWithoutHistory_IsNotAskedAgain()
    {
        await _identity.GetAsync();
        _services.Handle = (_, _, _) => (404, null, null);
        var sync = NewSync();
        Connect();
        await Until(() => sync.LastError is not null);
        await Task.Delay(150);
        Assert.Equal(HistoryErrors.NotOffered, sync.LastError);
        Assert.Single(Syncs());
    }

    /// <summary>Services come back as several events (an answer, the hub, often MQTT with them): one connect covers them.</summary>
    [Fact]
    public async Task ServicesComingBack_RunsOneConnect()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        sync.ServicesBackDelay = TimeSpan.FromMilliseconds(100);
        Connect();
        await Until(() => Syncs().Count == 1 && !sync.IsPending);

        _services.RaiseReconnected();
        _services.RaiseReconnected();
        Connect(); // MQTT meanwhile: that connect is the one
        _services.RaiseReconnected();
        await Until(() => Syncs().Count >= 2 && !sync.IsPending);
        await Task.Delay(250);

        Assert.InRange(Syncs().Count, 2, 3);
    }

    [Fact]
    public async Task HiddenCancelsTheStream_VisibleResumesIt()
    {
        await _identity.GetAsync();
        var gate = new TaskCompletionSource();
        _beforeHandled = () => gate.Task;
        _pages = _ => new HistoryPageResponse([Packet(9_000), Packet(8_000)], true, _asOf);
        var sync = NewSync();
        Connect();
        await Until(() => Pages().Count >= 1 && sync.IsStreaming);

        _visibility.Set(false);
        await Until(() => !sync.IsStreaming);
        gate.SetResult();
        _beforeHandled = null;
        await Task.Delay(100);
        var seen = Pages().Count;
        Assert.True(sync.IsPending); // the holes are kept

        _pages = _ => new HistoryPageResponse([], false, _asOf);
        _visibility.Set(true);
        await Until(() => Pages().Count > seen && !sync.IsPending);
    }

    /// <summary>
    /// A server that has the channel's history by its Direct side alone, and answers with <paramref name="named"/> when the app names both. Stored of
    /// the Broadcast side: what <paramref name="radiosToo"/> says.
    /// </summary>
    private void ApprovedByTheDirectSideAlone(Func<bool> radiosToo, Func<(int, object?, string?)> named)
    {
        var answer = _services.Handle;
        HistoryStatus Status(ConversationProof c) => new(c.Id, c.Id == ChanId || radiosToo());
        _services.Handle = (method, route, body) => route switch
        {
            ServicesRoutes.HistorySync => (200, new HistorySyncResponse(((HistorySyncRequest)body!).Conversations.Select(Status).ToArray(), _epoch, []), null),
            ServicesRoutes.HistoryStatus => (200, new HistoryStatusResponse(((HistoryStatusRequest)body!).Conversations.Select(Status).ToArray()), null),
            ServicesRoutes.ApprovalSides => named(),
            _ => answer!(method, route, body),
        };
    }

    private List<ApprovalSidesBody> Named() => _services.To(ServicesRoutes.ApprovalSides).Select(c => (ApprovalSidesBody)c.Body!).ToList();

    [Fact]
    public async Task HistoryApprovedForTheDirectSideAlone_CoversRadios_OnceTheAppNamesBothSides_WithNobodyAsked()
    {
        await _identity.GetAsync();
        var covered = false;
        ApprovedByTheDirectSideAlone(() => covered, () => { covered = true; return (200, new ApprovalStatus(AirId, ApprovalStates.Approved), null); });
        var sync = NewSync();
        Connect();
        await Until(() => sync.Statuses.GetValueOrDefault(AirId) is { Stored: true });

        var named = Assert.Single(Named());
        Assert.Equal((ApprovalKinds.History, ChanId, AirId), (named.What, named.Conversations[0].Id, named.Conversations[1].Id));
        Assert.All(named.Conversations, c => Assert.True(Certifies(c.Id, c.Proof)));
        Assert.Empty(_services.To(ServicesRoutes.ApprovalRequests)); // no request, so no admin has to answer
        Assert.Null(sync.RadiosLeftOut(ChanKey));
        for (var i = 0; i < 5; i++) _services.RaiseStatusChanged(ChanId);
        await Task.Delay(100);
        Assert.Single(Named());
    }

    [Fact]
    public async Task WhenTheServerRefusesTheOtherSide_TheRowSaysWhy_AndItIsNamedAgainOnTheNextConnectionOnly()
    {
        await _identity.GetAsync();
        ApprovedByTheDirectSideAlone(() => false, () => (409, null, ServicesErrors.NameTaken));
        var sync = NewSync();
        Assert.Null(sync.RadiosLeftOut(ChanKey)); // nobody has said
        Connect();
        await Until(() => sync.RadiosLeftOut(ChanKey) is not null);

        Assert.Equal(ServicesErrors.NameTaken, sync.RadiosLeftOut(ChanKey)!.Code);
        Assert.True(sync.GetStatus(ChanKey)!.Stored); // the history is on all the same
        for (var i = 0; i < 5; i++) _services.RaiseStatusChanged(ChanId);
        await Task.Delay(100);
        Assert.Single(Named());

        Connect();
        await Until(() => Named().Count == 2);
    }

    [Fact]
    public async Task AServerThatIsNotReadyForTheOtherSide_IsToldAgainAtTheNextStatus_AndNothingIsSaid()
    {
        await _identity.GetAsync();
        var ready = false;
        ApprovedByTheDirectSideAlone(() => ready, () => ready ? (200, new ApprovalStatus(AirId, ApprovalStates.Approved), null) : (503, null, ServicesErrors.NotReady));
        var sync = NewSync();
        Connect();
        await Until(() => Named().Count == 1);
        await Task.Delay(50);
        Assert.Null(sync.RadiosLeftOut(ChanKey));

        ready = true;
        _services.RaiseStatusChanged(ChanId);
        await Until(() => sync.Statuses.GetValueOrDefault(AirId) is { Stored: true });
        Assert.Equal(2, Named().Count);
    }

    /// <summary>
    /// The app was away while Ann wrote in a channel where only we had written; when it is back, a radio's side joins the set too. That is no new
    /// conversation, so what Ann wrote is not taken for read.
    /// </summary>
    [Fact]
    public async Task ASecondSideOfAChannelThatIsFollowed_LeavesItsReadMarkerAlone()
    {
        await _channels.SaveAsync([new ChannelConfig("Hikers", ConvertKey(7))]);
        var key = ConversationKey.ForChannel("Hikers");
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && Syncs().Count == 1);
        var before = _conversations.ReadMarkerOf(key);
        Assert.NotNull(before); // the control: the channel's own first side did get one
        await Task.Delay(20);

        await _channels.SetNumberAsync("Hikers", 2); // it may broadcast: from now on both sides are in the set
        await Until(() => Syncs().Any(s => s.Conversations.Length == 2) && !sync.IsPending);
        Assert.Equal(before, _conversations.ReadMarkerOf(key));

        // And the same for one that comes up while the app is away.
        await _channels.SetNumberAsync("Hikers", null);
        await Until(() => Syncs()[^1].Conversations.Length == 1 && !sync.IsPending);
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, false);
        await _channels.SetNumberAsync("Hikers", 2);
        Connect();
        await Until(() => Syncs()[^1].Conversations.Length == 2 && !sync.IsPending);
        Assert.Equal(before, _conversations.ReadMarkerOf(key));
    }

    [Fact]
    public async Task HubStatusChanged_FetchesThatStatus()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && sync.Statuses.Count > 0);
        Assert.True(sync.GetStatus(ChanKey)!.Stored);

        _services.RaiseStatusChanged(ChanId); // deleted
        _services.RaiseStatusChanged(AirId);

        await Until(() => !sync.GetStatus(ChanKey)!.Stored);
        Assert.Equal([ChanId, AirId], _services.To(ServicesRoutes.HistoryStatus).Select(r => ((HistoryStatusRequest)r.Body!).Conversations.Single().Id));
    }

    [Fact]
    public async Task ServicesReconnected_RunsTheConnectSequenceAgain_WhileMqttStaysUp()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => Syncs().Count == 1 && !sync.IsPending);

        _services.RaiseReconnected();

        await Until(() => Syncs().Count == 2);
    }

    [Fact]
    public async Task ANewEpoch_AfterAResync_RunsTheConnectSequenceAgain()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => Syncs().Count == 1 && !sync.IsPending);

        _epoch = 2_000; // Services started over
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ=="), new ChannelConfig("Other", ConvertKey(7))]);

        await Until(() => Syncs().Count >= 3);
    }

    private static string ConvertKey(byte b) => Convert.ToBase64String(Enumerable.Repeat(b, 32).ToArray());

    [Fact]
    public async Task WithoutServices_NothingIsSent_AndNothingIsPending()
    {
        await _identity.GetAsync();
        _services.IsAvailable = false;
        var sync = NewSync();
        Connect();
        await Task.Delay(100);
        // Not configured: the sync still never claims history is missing.
        Assert.False(sync.IsPending);
    }

    [Fact]
    public async Task Watch_IsSentWithTheSet()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending);
        await Until(() => _services.Watched.Any(w => w.Id == ChanId));
    }

    [Fact]
    public async Task TheSetIsWatchedBeforeItIsAsked_SoNoChangeFallsBetween()
    {
        await _identity.GetAsync();
        var watched = false;
        var inner = _services.Handle;
        _services.Handle = (method, route, body) => { if (route == ServicesRoutes.HistorySync) watched = _services.Watched.Any(w => w.Id == ChanId); return inner(method, route, body); };
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending);
        Assert.True(watched);
    }

    // ---- Cursors of DMs (docs/dm-history-cursors-plan.md §2.5) ----

    private List<HistoryCursor[]> Cursors() => _services.To(ServicesRoutes.HistoryCursors).Select(c => ((HistoryCursorsRequest)c.Body!).Cursors).ToList();

    /// <summary>Connected, one DM known, nothing streaming; the automatic save is far away so each test saves by hand.</summary>
    private async Task<(HistorySync Sync, string Dm)> ConnectedWithDmAsync()
    {
        await _identity.GetAsync();
        var peer = TestIds.Learn(_nodes, 5);
        _conversations.EnsureThread(ConversationKey.ForDirect(peer));
        var dm = KeyedConversationId.Direct(_identity.Current!.PublicKey, TestIds.Identity(5).PublicKey).ToString();
        var sync = NewSync();
        sync.SaveDelay = TimeSpan.FromMinutes(10);
        Connect();
        await Until(() => !sync.IsPending && sync.GetStatus(ConversationKey.ForDirect(peer)) is not null);
        return (sync, dm);
    }

    [Fact]
    public async Task Save_SendsTheCursorOfAStoredDm_AfterTheArchiveTheHeldAndTheBookAreSaved()
    {
        var (sync, dm) = await ConnectedWithDmAsync();
        lock (_order) _order.Clear();

        await sync.SaveAsync();

        lock (_order) Assert.Equal(["flush", "held", "book"], _order);
        var sent = Assert.Single(Cursors());
        Assert.Equal(new HistoryCursor(dm, _asOf), Assert.Single(sent, c => c.Conversation == dm));
    }

    [Fact]
    public async Task Save_PostsTheCursorsLast()
    {
        var (sync, _) = await ConnectedWithDmAsync();
        lock (_order) _order.Clear();
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => { if (r == ServicesRoutes.HistoryCursors) lock (_order) _order.Add("cursors"); return inner(m, r, b); };

        await sync.SaveAsync();

        lock (_order) Assert.Equal(["flush", "held", "book", "cursors"], _order);
    }

    [Fact]
    public async Task Save_NeverSendsAChannel()
    {
        var (sync, _) = await ConnectedWithDmAsync();
        await sync.SaveAsync();
        Assert.Contains(Syncs()[0].Conversations, c => c.Id == ChanId); // the channel is stored too, and has a status
        Assert.All(Cursors().SelectMany(c => c), c => Assert.StartsWith("dm:", c.Conversation));
    }

    [Fact]
    public async Task Save_SendsACursorOnlyWhenItIsAboveWhatTheServerTook()
    {
        var (sync, dm) = await ConnectedWithDmAsync();
        await sync.SaveAsync();
        await sync.SaveAsync();
        Assert.Single(Cursors());

        sync.OnLiveHandled(Live(DmPacket(), _asOf + 5_000)); // nothing is missing for the DM: it has all up to here
        await sync.SaveAsync();

        Assert.Equal([new HistoryCursor(dm, _asOf + 5_000)], Cursors()[1]);
    }

    /// <summary>A text in the DM of <see cref="ConnectedWithDmAsync"/>, from the other person.</summary>
    private MeshPublish DmPacket() => MeshPacketCodec.BuildPkiPacket("US", TestIds.Identity(5), _identity.Current!.NodeNum, _identity.Current.PublicKey, MeshPacketCodec.TextData("hi"));

    private static MeshDelivery Live(MeshPublish packet, long relayMs) => new(packet.Topic, packet.Payload, DateTimeOffset.FromUnixTimeMilliseconds(relayMs).UtcDateTime, false);

    /// <summary>Every packet of the mesh moves the time this device has everything up to. That alone gives the server nothing to delete.</summary>
    [Fact]
    public async Task WhatArrivesElsewhere_SendsNoCursor()
    {
        var (sync, dm) = await ConnectedWithDmAsync();
        await sync.SaveAsync();
        var broadcast = MeshPacketCodec.BuildChannelPacket("US", TestIds.Identity(5), _channels.Channels[0], MeshPacketCodec.TextData("hello all"));
        var toSomeoneElse = MeshPacketCodec.BuildPkiPacket("US", TestIds.Identity(5), TestIds.Identity(6).NodeNum, TestIds.Identity(6).PublicKey, MeshPacketCodec.TextData("not ours"));

        sync.OnLiveHandled(Live(broadcast, _asOf + 5_000));
        sync.OnLiveHandled(Live(toSomeoneElse, _asOf + 6_000));
        await sync.SaveAsync();
        Assert.Single(Cursors());

        sync.OnLiveHandled(Live(DmPacket(), _asOf + 7_000));
        await sync.SaveAsync();
        Assert.Equal([new HistoryCursor(dm, _asOf + 7_000)], Cursors()[1]);
    }

    [Fact]
    public async Task ADirectMessageOnWeb_SendsACursorToo()
    {
        var (sync, dm) = await ConnectedWithDmAsync();
        await sync.SaveAsync();
        var topic = WebTopic.ForMessage(WebTopic.Text, _identity.Current!.PublicKey, TestIds.Identity(5).PublicKey).Topic;

        sync.OnLiveHandled(new MeshDelivery(topic, [1], DateTimeOffset.FromUnixTimeMilliseconds(_asOf + 7_000).UtcDateTime, false));
        await sync.SaveAsync();

        Assert.Equal([new HistoryCursor(dm, _asOf + 7_000)], Cursors()[1]);
    }

    [Fact]
    public async Task ATextInADirectChannel_IsNoDm_AndSendsNoCursor()
    {
        var (sync, _) = await ConnectedWithDmAsync();
        await sync.SaveAsync();
        var topic = WebTopic.ForChannel(WebTopic.Text, DirectChannelKeys.Derive("LongFast", MeshCrypto.ExpandPsk("AQ==")).ChannelId, TestIds.Identity(5).PublicKey).Topic;

        sync.OnLiveHandled(new MeshDelivery(topic, [1], DateTimeOffset.FromUnixTimeMilliseconds(_asOf + 7_000).UtcDateTime, false));
        await sync.SaveAsync();

        Assert.Single(Cursors());
    }

    [Fact]
    public async Task ALivePacket_CountsOnlyOnceTheRouterReportsItHandled()
    {
        var (sync, dm) = await ConnectedWithDmAsync();
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery("msh/US/2/e/LongFast/!00000001", [1], DateTimeOffset.FromUnixTimeMilliseconds(_asOf + 50_000).UtcDateTime, false));
        await sync.SaveAsync();
        Assert.Equal(_asOf, Cursors().Single().Single(c => c.Conversation == dm).UpToMs); // arriving is not enough

        sync.OnLiveHandled(Live(DmPacket(), _asOf + 50_000));
        await sync.SaveAsync();
        Assert.Equal(_asOf + 50_000, Cursors()[1].Single(c => c.Conversation == dm).UpToMs);
    }

    [Fact]
    public async Task Save_SendsNothing_OnceTheArchiveLostMessages()
    {
        var (sync, _) = await ConnectedWithDmAsync();
        sync.OnSavedMessagesLost();

        await sync.SaveAsync();

        Assert.Empty(_services.To(ServicesRoutes.HistoryCursors));
    }

    [Fact]
    public async Task Save_AfterAFailedPost_SendsTheCursorAgain()
    {
        var (sync, dm) = await ConnectedWithDmAsync();
        _cursorStatus = 503;
        await sync.SaveAsync();
        Assert.Single(Cursors());
        await Task.Delay(100);
        Assert.Single(Cursors()); // not retried by itself

        _cursorStatus = 204;
        await sync.SaveAsync();

        Assert.Equal(2, Cursors().Count);
        Assert.Equal(new HistoryCursor(dm, _asOf), Cursors()[1].Single(c => c.Conversation == dm));
    }

    [Fact]
    public async Task ASuccessfulSync_MakesTheNextSaveSendEveryStoredDmAgain()
    {
        var (sync, dm) = await ConnectedWithDmAsync();
        await sync.SaveAsync();
        await sync.SaveAsync();
        Assert.Single(Cursors());

        Connect(); // a connect syncs again: the store may have started over
        await Until(() => Syncs().Count >= 2 && !sync.IsPending);
        await sync.SaveAsync();

        Assert.Equal(2, Cursors().Count);
        Assert.Contains(Cursors()[1], c => c.Conversation == dm);
    }

    [Fact]
    public async Task Save_SplitsMoreDmsThanACallTakes()
    {
        var many = Enumerable.Range(2, ServicesLimits.MaxConversations + 5).Select(k => new HistoryStatus(TestIds.Dm(1, (byte)k), true)).ToArray();
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.HistorySync && inner(m, r, b).Value is HistorySyncResponse v
            ? (200, v with { Statuses = v.Statuses.Concat(many).ToArray() }, null) : inner(m, r, b);
        var (sync, _) = await ConnectedWithDmAsync();

        await sync.SaveAsync();

        var calls = Cursors();
        Assert.Equal(2, calls.Count);
        Assert.All(calls, c => Assert.True(c.Length <= ServicesLimits.MaxConversations));
        Assert.Equal(many.Length + 1, calls.Sum(c => c.Length));
    }
}
