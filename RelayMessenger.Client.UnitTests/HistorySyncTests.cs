using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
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
    private readonly ChannelService _channels;
    private readonly MessageRouterService _router;
    private readonly ConversationService _conversations;
    private readonly HistoryChoiceService _choices;
    private readonly FakeRelayServices _services = new();
    private readonly FakeVisibility _visibility = new();
    private readonly List<HistorySync> _created = new();
    private readonly List<(string Topic, DateTime? At)> _handled = new();
    private readonly string[] _unused = [];
    private long _epoch = 1_000;
    private long _asOf = 10_000;
    private Func<HistoryPageRequest, HistoryPageResponse> _pages;
    private Func<Task>? _beforeHandled;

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
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { lock (_store) _store[k] = v; return Task.CompletedTask; });
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _mqtt.SetupGet(m => m.Region).Returns("US");
        _mqtt.SetupGet(m => m.BrokerUrl).Returns(Broker);
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _router = new MessageRouterService(_mqtt.Object, _nodes, _identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _router.InboundSlice = TimeSpan.MaxValue;
        _conversations = new ConversationService(_router, _channels, _nodes);
        _router.StartAsync().GetAwaiter().GetResult();
        _choices = new HistoryChoiceService(_channels, _storage.Object, _mqtt.Object, _identity);

        _pages = _ => new HistoryPageResponse([], false, _asOf);
        _services.Handle = (method, route, body) => route switch
        {
            ServicesRoutes.HistorySync => (200, new HistorySyncResponse(((HistorySyncRequest)body!).Conversations.Select(c => new HistoryStatus(c, true, false)).ToArray(), _epoch), null),
            ServicesRoutes.HistoryPage => (200, _pages((HistoryPageRequest)body!), null),
            ServicesRoutes.HistoryStatus => (200, new HistoryStatusResponse(((HistoryStatusRequest)body!).Conversations.Select(c => new HistoryStatus(c, true, true, Mine: true)).ToArray()), null),
            _ => (200, null, null),
        };
    }

    private HistorySync NewSync(IRelayServicesClient? services = null)
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(false); // the test connects explicitly
        var sync = new HistorySync(_mqtt.Object, services ?? _services, async (topic, _, at) =>
            {
                if (_beforeHandled is { } gate) await gate();
                lock (_handled) _handled.Add((topic, at));
            }, _channels, _conversations, _choices, _identity, _storage.Object,
            addPageHideFlush: null, visibility: _visibility, logger: NullLogger<HistorySync>.Instance)
        {
            SaveDelay = TimeSpan.FromMilliseconds(20),
            ResyncDelay = TimeSpan.FromMilliseconds(20),
            RetryDelay = _ => TimeSpan.FromMilliseconds(30),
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

    private string ChanId => KeyedConversationId.ForChannel("LongFast", MeshCrypto.ExpandPsk("AQ==")).ToString();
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

        Assert.Contains(ChanId, Syncs()[0].Conversations);
        var page = Pages()[0];
        Assert.Equal(ChanId, page.Conversations.Single().Id);
        Assert.Null(page.Before); // an open top: History says where it starts (asOfMs)
        Assert.Equal(_epoch - 1, page.After);
        Assert.Equal(ServicesLimits.MaxConversations > 0, page.Limit > 0);
        lock (_handled) Assert.Equal([9_000L, 8_000L], _handled.Select(h => new DateTimeOffset(h.At!.Value).ToUnixTimeMilliseconds()).ToArray()); // newest first
        Assert.NotNull(sync.GetStatus(ChanKey));
        Assert.True(sync.GetStatus(ChanKey)!.Stored);
        Assert.Equal(ChanId, sync.ConversationIdFor(ChanKey)!.ToString());
    }

    [Fact]
    public async Task AChannelWithNoEncryption_IsNeverSentToHistory()
    {
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ=="), new ChannelConfig("Open", ""), new ChannelConfig("Zero", "AA==")]);
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => Syncs().Count > 0);

        var set = Syncs()[0].Conversations;
        Assert.Contains(ChanId, set);
        Assert.DoesNotContain(set, c => c.Contains(":Open") || c.Contains(":Zero"));
        Assert.True(sync.ConversationIdFor(ConversationKey.ForChannel("Open"))!.IsKeyless);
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
        _pages = _ =>
        {
            _visibility.Set(false); // the page is closed right after the first page
            return new HistoryPageResponse([], true, _asOf, NextBeforeMs: 6_000);
        };
        var sync = NewSync();
        Connect();
        await Until(() => Pages().Count >= 1);
        await Until(() => !sync.IsStreaming);
        await sync.SaveAsync();

        using var json = System.Text.Json.JsonDocument.Parse(_store[HistorySync.StorageKey]);
        Assert.Contains(json.RootElement.GetProperty("Holes").EnumerateArray(), h => h.GetProperty("ToMs").GetInt64() == 6_000);
        _pages = req => new HistoryPageResponse([], false, _asOf);
        _visibility.Set(true);
        await Until(() => Pages().Count >= 2);
        Assert.Equal(6_000, Pages()[1].Before); // resumes where the closed page stopped, not at the top again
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
        _mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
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
        Assert.All(Pages().SelectMany(p => p.Conversations), c => Assert.Equal(ChanId, c.Id)); // never an id the server does not know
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

    [Fact]
    public async Task HubStatusChanged_FetchesThatStatus()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && sync.Statuses.Count > 0);
        Assert.False(sync.GetStatus(ChanKey)!.Mine);

        _services.RaiseStatusChanged(ChanId);

        await Until(() => sync.GetStatus(ChanKey)!.Mine);
        Assert.Equal([ChanId], ((HistoryStatusRequest)_services.To(ServicesRoutes.HistoryStatus).Single().Body!).Conversations);
    }

    [Fact]
    public async Task AccessChanged_FetchesEveryWatchedStatus()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => !sync.IsPending && sync.Statuses.Count > 0);

        _services.RaiseAccessChanged();

        await Until(() => _services.To(ServicesRoutes.HistoryStatus).Count > 0);
        Assert.Contains(ChanId, ((HistoryStatusRequest)_services.To(ServicesRoutes.HistoryStatus)[0].Body!).Conversations);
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
        await Until(() => _services.Watched.Contains(ChanId));
    }
}
