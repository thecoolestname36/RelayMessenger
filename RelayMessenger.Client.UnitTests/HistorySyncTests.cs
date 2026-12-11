using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The history sync service with a mocked MQTT service: the connect sequence, markers, joins and leaves, errors, persistence.</summary>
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
    private readonly FakeVisibility _visibility = new();
    private readonly List<RelayRequest> _requests = new();
    private readonly List<bool> _streaming = new();
    private readonly List<HistorySync> _created = new();
    private Func<Task>? _flush;
    private long? _epoch = 1_000;
    private Func<RelayRequest, RelayResponse?> _responder;
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    private sealed class FakeVisibility : IPageVisibility
    {
        public bool IsVisible { get; private set; } = true;
        public event Action<bool>? Changed;
        public Task StartAsync() => Task.CompletedTask;
        public void Set(bool visible) { IsVisible = visible; Changed?.Invoke(visible); }
        public void SetQuietly(bool visible) => IsVisible = visible;
    }

    public HistorySyncTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { lock (_store) _store[k] = v; return Task.CompletedTask; });
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _mqtt.SetupGet(m => m.Region).Returns("US");
        _mqtt.SetupGet(m => m.BrokerUrl).Returns(Broker);
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _mqtt.SetupGet(m => m.RelayEpochMs).Returns(() => _epoch);
        _router = new MessageRouterService(_mqtt.Object, _nodes, _identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _router.InboundSlice = TimeSpan.MaxValue; // handle each raised packet synchronously
        _conversations = new ConversationService(_router, _channels, _nodes);
        _router.StartAsync().GetAwaiter().GetResult();
        _choices = new HistoryChoiceService(_channels, _storage.Object, _mqtt.Object, _identity);

        _responder = DefaultResponder;
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>()))
            .Returns((RelayRequest r, CancellationToken _) =>
            {
                lock (_requests) _requests.Add(r);
                if (_responder(r) is { } resp) _mqtt.Raise(m => m.RelayResponseReceived += null, resp with { Id = r.Id });
                return Task.CompletedTask;
            });
    }

    private RelayResponse? DefaultResponder(RelayRequest r) => r.Op == RelayOps.SyncSet
        ? new RelayResponse { Op = r.Op, Statuses = r.Sync!.Select(s => new ConversationStatus(s.Id, true, false)).ToArray() }
        : null;

    private HistorySync NewSync()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(false); // the test connects explicitly
        var sync = new HistorySync(_mqtt.Object, _channels, _conversations, _choices, _identity, _storage.Object,
            b => { lock (_streaming) _streaming.Add(b); }, f => _flush = f, _visibility, NullLogger<HistorySync>.Instance)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(400),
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

    private void Disconnect()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, false);
    }

    /// <summary>A service that has connected and sent its first stream.</summary>
    private async Task<HistorySync> ConnectedAsync()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Connect();
        await Until(() => Streams().Count >= 1);
        return sync;
    }

    private List<RelayRequest> Of(string op) { lock (_requests) return _requests.Where(r => r.Op == op).ToList(); }
    private List<RelayRequest> Streams() => Of(RelayOps.Stream);
    private List<RelayRequest> Sets() => Of(RelayOps.SyncSet);

    private static async Task Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private string Node => _identity.Current!.UserId;
    private string ChanId => ConversationId.Channel("LongFast", _chan.Hash).ToString();
    private static ConversationKey ChanKey => ConversationKey.ForChannel("LongFast");

    private void Marker(RelayRequest stream, string hole, long? asOf = null, bool done = false)
        => _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = RelayOps.Stream, Marker = new StreamMarker(stream.Stream!, hole, asOf, done) });

    private void End(RelayRequest stream, string how)
        => _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = RelayOps.Stream, Marker = new StreamMarker(stream.Stream!, Ended: how) });

    private static MeshDelivery Replayed(RelayRequest stream, string hole, long relayMs)
        => new("msh/US/2/e/LongFast/!00000001", [], DateTimeOffset.FromUnixTimeMilliseconds(relayMs).UtcDateTime, true, HoleTag.Format(stream.Stream!, hole));

    private static MeshDelivery Live(long relayMs)
        => new("msh/US/2/e/LongFast/!00000001", [], DateTimeOffset.FromUnixTimeMilliseconds(relayMs).UtcDateTime, false);

    private async Task AddChannelAsync(string name)
        => await _channels.SaveAsync(_channels.Configs.Append(new ChannelConfig(name, "AQ==")).ToList());

    private string IdOf(string channel) => ConversationId.Channel(channel, _channels.Channels.First(c => c.Name == channel).Hash).ToString();

    // ---- The connect sequence ----

    [Fact]
    public async Task Connect_SendsTheSet_ThenStreamsOnlyAfterTheSetIsAnswered()
    {
        await _identity.GetAsync();
        var hold = true;
        _responder = r => hold && r.Op == RelayOps.SyncSet ? null : DefaultResponder(r);
        var sync = NewSync();
        Connect();

        await Until(() => Sets().Count == 1);
        await Task.Delay(100);
        Assert.Empty(Streams()); // waiting for the answer
        var set = Sets()[0];
        var entry = Assert.Single(set.Sync!);
        Assert.Equal(new SyncConversation(ChanId, true, null), entry);

        hold = false;
        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse
        {
            Op = RelayOps.SyncSet, Id = set.Id, Statuses = [new ConversationStatus(ChanId, true, true)],
        });
        await Until(() => Streams().Count == 1);

        var stream = Streams()[0];
        Assert.Equal(new[] { RelayOps.SyncSet, RelayOps.Stream }, _requests.Select(r => r.Op).ToArray());
        var hole = Assert.Single(stream.Holes!);
        Assert.Equal(999, hole.After); // first run: from the relay's epoch
        Assert.Null(hole.Before);
        Assert.Equal(new[] { ChanId }, hole.Conversations);
        Assert.False(string.IsNullOrEmpty(stream.Stream));
        Assert.True(sync.IsStreaming);
        Assert.Null(sync.LastError);
        Assert.Equal(new[] { true }, _streaming);
        Assert.True(sync.HasHole(ChanKey));
        Assert.True(sync.Statuses[ChanId].Kept);
    }

    [Fact]
    public async Task Set_NamesChannelsFirst_ThenDmsByMostRecent_WithTheirSwitchesAndStartingPoints()
    {
        await _identity.GetAsync();
        _conversations.EnsureThread(ConversationKey.ForDirect(0x1111));
        await _choices.SetLoadAsync(ConversationKey.ForDirect(0x1111), false);
        await _choices.SetLoadAsync(ConversationKey.ForDirect(0x1111), true); // off then on: a starting point
        _conversations.EnsureThread(ConversationKey.ForDirect(0x2222));
        await _choices.SetLoadAsync(ConversationKey.ForDirect(0x2222), false);
        var me = _identity.Current!.NodeNum;
        NewSync();
        Connect();
        await Until(() => Sets().Count == 1);

        var sync = Sets()[0].Sync!;
        Assert.Equal(3, sync.Length);
        Assert.Equal(ChanId, sync[0].Id);
        var one = sync.Single(s => s.Id == ConversationId.Direct(me, 0x1111).ToString());
        Assert.True(one.Load);
        Assert.NotNull(one.FromMs);
        var two = sync.Single(s => s.Id == ConversationId.Direct(me, 0x2222).ToString());
        Assert.False(two.Load);
        // Only what loads is in a hole.
        await Until(() => Streams().Count == 1);
        Assert.DoesNotContain(ConversationId.Direct(me, 0x2222).ToString(), Streams()[0].Holes!.SelectMany(h => h.Conversations));
    }

    [Fact]
    public async Task DmsTheRelayAdds_JoinTheConnectHole()
    {
        await _identity.GetAsync();
        var me = _identity.Current!.NodeNum;
        var stranger = ConversationId.Direct(me, 0x4242).ToString();
        _responder = r => r.Op == RelayOps.SyncSet
            ? new RelayResponse { Op = r.Op, Statuses = r.Sync!.Select(s => new ConversationStatus(s.Id, true, false)).Append(new ConversationStatus(stranger, true, false)).ToArray() }
            : null;
        NewSync();
        Connect();
        await Until(() => Streams().Count == 1);
        Assert.Contains(stranger, Streams()[0].Holes![0].Conversations);
    }

    [Fact]
    public async Task ADmTheRelayAdds_WithItsSwitchOffHere_IsNotStreamed()
    {
        await _identity.GetAsync();
        var me = _identity.Current!.NodeNum;
        await _choices.SetLoadAsync(ConversationKey.ForDirect(0x4242), false);
        var stranger = ConversationId.Direct(me, 0x4242).ToString();
        _responder = r => r.Op == RelayOps.SyncSet
            ? new RelayResponse { Op = r.Op, Statuses = r.Sync!.Select(s => new ConversationStatus(s.Id, true, false)).Append(new ConversationStatus(stranger, true, false)).ToArray() }
            : null;
        NewSync();
        Connect();
        await Until(() => Streams().Count == 1);
        Assert.DoesNotContain(stranger, Streams()[0].Holes![0].Conversations);
    }

    [Fact]
    public async Task FirstRun_SetsTheReadMarker_SoOlderHistoryArrivesRead()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await ConnectedAsync();
        var key = ChanKey;
        void Deliver(long relayMs, string text)
        {
            var pub = MeshPacketCodec.BuildChannelPacket("US", MeshPacketCodecTests.NewIdentity(), _chan, MeshPacketCodec.TextData(text));
            _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, DateTimeOffset.FromUnixTimeMilliseconds(relayMs).UtcDateTime, true));
        }

        Deliver(before - 3_600_000, "an hour ago");
        Assert.Equal(0, _conversations.GetConversations().Single(c => c.Key == key).UnreadCount);
        Deliver(before + 60_000, "after the join");
        Assert.Equal(1, _conversations.GetConversations().Single(c => c.Key == key).UnreadCount);
    }

    [Fact]
    public async Task Reconnect_ResumesWhereTheSavedStateLeftOff()
    {
        var first = await ConnectedAsync();
        var s1 = Streams()[0];
        var hole = s1.Holes![0].Id;
        Marker(s1, hole, asOf: 5_000_000);              // the relay fixed the hole's top; we are current up to there
        first.OnReplayHandled(Replayed(s1, hole, 4_000_000)); // the router handled a packet at 4,000,000
        await first.SaveAsync();
        first.Dispose();
        Assert.Contains("\"LastHeardMs\":5000000", _store[HistorySync.StorageKey]);

        lock (_requests) _requests.Clear();
        NewSync();
        Connect();
        await Until(() => Streams().Count == 1);

        var holes = Streams()[0].Holes!;
        Assert.Equal(2, holes.Length);
        Assert.Equal(new HoleSpecShape(4_940_000, null), new HoleSpecShape(holes[0].After, holes[0].Before)); // the new connect hole: 60 s overlap, newest first
        Assert.Equal(new HoleSpecShape(999, 3_999_999), new HoleSpecShape(holes[1].After, holes[1].Before));   // the interrupted hole resumes just below the handled packet
        Assert.DoesNotContain(Of(RelayOps.SyncSet), r => r.Sync!.Length != 1);
    }

    private readonly record struct HoleSpecShape(long After, long? Before);

    [Fact]
    public async Task ANewRelayEpoch_ClipsSavedHolesToIt()
    {
        var first = await ConnectedAsync();
        var s1 = Streams()[0];
        var hole = s1.Holes![0].Id;
        Marker(s1, hole, asOf: 5_000_000);
        first.OnReplayHandled(Replayed(s1, hole, 4_000_000));
        await first.SaveAsync();
        first.Dispose();

        _epoch = 4_500_000; // the relay restarted: nothing older is stored (and its clock is behind what we heard)
        lock (_requests) _requests.Clear();
        NewSync();
        Connect();
        await Until(() => Streams().Count == 1);

        var spec = Assert.Single(Streams()[0].Holes!); // the saved hole lies below the epoch: gone
        Assert.Equal(4_499_999, spec.After);
        Assert.Null(spec.Before);
    }

    [Fact]
    public async Task ANewIdentity_StartsAFreshBook()
    {
        var first = await ConnectedAsync();
        var s1 = Streams()[0];
        Marker(s1, s1.Holes![0].Id, asOf: 5_000_000);
        await first.SaveAsync();
        first.Dispose();
        var saved = _store[HistorySync.StorageKey];
        _store[HistorySync.StorageKey] = saved.Replace(Node, "!deadbeef"); // as if saved by another identity

        lock (_requests) _requests.Clear();
        NewSync();
        Connect();
        await Until(() => Streams().Count == 1);
        Assert.Equal(999, Streams()[0].Holes![0].After); // a first run again: from the epoch, not from lastHeard
    }

    // ---- Markers ----

    [Fact]
    public async Task Markers_CloseHoles_AndMarkersOfAnOldStreamAreIgnored()
    {
        var sync = await ConnectedAsync();
        var s1 = Streams()[0];
        var connectHole = s1.Holes![0].Id;

        await AddChannelAsync("Second"); // a join while streaming: a new stream
        await Until(() => Streams().Count == 2);
        var s2 = Streams()[1];
        Assert.NotEqual(s1.Stream, s2.Stream);
        var secondId = IdOf("Second");
        Assert.Equal(2, s2.Holes!.Length);
        Assert.Equal(new[] { secondId }, s2.Holes![0].Conversations);   // topped now: first
        Assert.Equal(new[] { ChanId }, s2.Holes![1].Conversations);
        Assert.True(sync.HasHole(secondId));

        Marker(s1, connectHole, done: true); // the old stream's marker: bookkeeping ignores it
        Assert.True(sync.HasHole(ChanId));

        Marker(s2, s2.Holes![1].Id, done: true);
        Assert.False(sync.HasHole(ChanId));
        Assert.True(sync.IsStreaming);
        Assert.Equal(new[] { true }, _streaming);

        Marker(s2, s2.Holes![0].Id, done: true);
        Assert.False(sync.HasHole(secondId));
        Assert.False(sync.IsStreaming);
        Assert.Equal(new[] { true, false }, _streaming); // the router may drop held DMs over its cap again
    }

    [Fact]
    public async Task HandledPackets_MoveTheTop_AndTheLastOneClosesTheHole()
    {
        var sync = await ConnectedAsync();
        var s1 = Streams()[0];
        var hole = s1.Holes![0].Id;
        Marker(s1, hole, asOf: 10_000);
        sync.OnReplayHandled(Replayed(s1, hole, 9_000));
        Assert.True(sync.HasHole(ChanKey));
        sync.OnReplayHandled(Replayed(s1, "other", 5_000));          // another hole's tag: nothing
        sync.OnReplayHandled(Replayed(s1, hole, 1_000));             // top 999 = the hole's bottom: done
        Assert.False(sync.HasHole(ChanKey));
        Assert.False(sync.IsStreaming);
    }

    [Fact]
    public async Task TheStreamEnding_ByStalling_ShowsAnError_AndRetryStreamsAgain()
    {
        var sync = await ConnectedAsync();
        sync.RetryDelay = _ => TimeSpan.FromMinutes(5); // only the tap here
        var s1 = Streams()[0];
        End(s1, StreamEnds.Stalled);
        Assert.Equal("stalled", sync.LastError);
        Assert.False(sync.IsStreaming);
        Assert.True(sync.HasHole(ChanKey));

        await sync.RetryAsync();
        Assert.Null(sync.LastError);
        Assert.True(sync.IsStreaming);
        Assert.Equal(2, Streams().Count);
        Assert.Single(Sets()); // the set was already in place
    }

    // ---- Joins and leaves ----

    [Fact]
    public async Task Join_SendsTheNewSet_ThenANewStream_AndTheJoinedConversationReadsAsRead()
    {
        await ConnectedAsync();
        await AddChannelAsync("Second");
        await Until(() => Streams().Count == 2 && Sets().Count == 2);
        Assert.Equal(2, Sets()[1].Sync!.Length);
        Assert.True(Sets()[1].Sync!.All(s => s.Load));
        Assert.True(_requests.IndexOf(Sets()[1]) < _requests.IndexOf(Streams()[1])); // set first
        Assert.Equal(0, _conversations.GetConversations().Single(c => c.Key == ConversationKey.ForChannel("Second")).UnreadCount);
    }

    [Fact]
    public async Task Leave_ByRemovingAChannel_OrTurningItsSwitchOff_TakesItOutOfTheHolesAndTheStream()
    {
        await _identity.GetAsync();
        await AddChannelAsync("Second");
        await AddChannelAsync("Third");
        var sync = NewSync();
        Connect();
        await Until(() => Streams().Count == 1);
        var secondId = IdOf("Second");
        var thirdId = IdOf("Third");
        Assert.Equal(3, Streams()[0].Holes![0].Conversations.Length);

        await _choices.SetLoadAsync(ConversationKey.ForChannel("Second"), false);
        await Until(() => Streams().Count == 2);
        Assert.False(Sets()[1].Sync!.Single(s => s.Id == secondId).Load);
        Assert.DoesNotContain(secondId, Streams()[1].Holes!.SelectMany(h => h.Conversations));
        Assert.False(sync.HasHole(secondId));

        await _channels.SaveAsync(_channels.Configs.Where(c => c.Name != "Third").ToList());
        await Until(() => Streams().Count == 3);
        Assert.DoesNotContain(thirdId, Sets()[2].Sync!.Select(s => s.Id));
        Assert.Equal(new[] { ChanId }, Streams()[2].Holes!.SelectMany(h => h.Conversations).ToArray());
        Assert.False(sync.HasHole(thirdId));
    }

    [Fact]
    public async Task TurningASwitchBackOn_WhileConnected_NeedsNoHole()
    {
        await _identity.GetAsync();
        await AddChannelAsync("Second");
        var sync = NewSync();
        await _choices.SetLoadAsync(ConversationKey.ForChannel("Second"), false);
        Connect();
        await Until(() => Streams().Count == 1);
        var secondId = IdOf("Second");
        Assert.False(sync.HasHole(secondId));

        await _choices.SetLoadAsync(ConversationKey.ForChannel("Second"), true); // fromMs = now: everything after arrives live
        await Until(() => Sets().Count == 2);
        Assert.True(Sets()[1].Sync!.Single(s => s.Id == secondId).Load);
        Assert.False(sync.HasHole(secondId));
        await Task.Delay(100);
        Assert.Single(Streams()); // nothing new to stream
    }

    [Fact]
    public async Task AChannelAddedWhileNotConnected_GetsItsOlderHistoryOnTheNextConnect_AndReadsAsRead()
    {
        var first = await ConnectedAsync();
        var s1 = Streams()[0];
        Marker(s1, s1.Holes![0].Id, asOf: 5_000_000);
        Marker(s1, s1.Holes![0].Id, done: true);
        Disconnect();
        await AddChannelAsync("Second");
        lock (_requests) _requests.Clear();
        Connect();
        await Until(() => Streams().Count == 1);

        var holes = Streams()[0].Holes!;
        var older = Assert.Single(holes, h => h.Conversations.SequenceEqual(new[] { IdOf("Second") }));
        Assert.Equal(new HoleSpecShape(999, 4_940_000), new HoleSpecShape(older.After, older.Before)); // up to where the connect hole begins
        Assert.Equal(2, holes.Length);
        Assert.Equal(0, _conversations.GetConversations().Single(c => c.Key == ConversationKey.ForChannel("Second")).UnreadCount);

        // Once only: the next connect has nothing left to join.
        foreach (var h in holes) Marker(Streams()[0], h.Id, done: true);
        Disconnect();
        Connect();
        await Until(() => Streams().Count == 2);
        Assert.Single(Streams()[1].Holes!);
        first.Dispose();
    }

    [Fact]
    public async Task AJoinWhoseSetGotNoAnswer_IsStillStreamed_ByTheRetry()
    {
        var sync = await ConnectedAsync();
        var s1 = Streams()[0];
        Marker(s1, s1.Holes![0].Id, asOf: 5_000_000);
        Marker(s1, s1.Holes![0].Id, done: true);
        var silent = true;
        _responder = r => silent && r.Op == RelayOps.SyncSet ? null : DefaultResponder(r);
        await AddChannelAsync("Second");
        await Until(() => sync.LastError == "timeout");
        silent = false;
        await Until(() => Streams().Count == 2);
        Assert.Contains(Streams()[1].Holes!, h => h.After == 999 && h.Conversations.Contains(IdOf("Second")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leaving_WithTheLastOpenHole_TellsTheRelayToStop(bool scroll)
    {
        await _identity.GetAsync();
        await AddChannelAsync("Second");
        var sync = await ConnectedAsync();
        var key = ConversationKey.ForChannel("Second");
        var last = Streams()[0];
        if (scroll)
        {
            Assert.True(await sync.StreamBelowAsync(key, 8_000_000));
            last = Streams()[1];
            Marker(last, last.Holes![1].Id, done: true); // only the scroll is left
        }
        else
        {
            await _choices.SetLoadAsync(ChanKey, false);
            await Until(() => Streams().Count == 2);
        }
        var sent = Streams().Count;
        Assert.True(sync.IsStreaming);

        await _choices.SetLoadAsync(key, false);
        await Until(() => Streams().Count == sent + 1);
        Assert.Empty(Streams()[^1].Holes!);
        Assert.False(sync.IsStreaming);
    }

    [Fact]
    public async Task HolesThatDoNotFitInOneRequest_AreAskedForNext()
    {
        await _identity.GetAsync();
        var me = _identity.Current!.NodeNum;
        for (uint i = 1; i <= 199; i++) _conversations.EnsureThread(ConversationKey.ForDirect(0x10000000 + i));
        // Saved by a page that reconnected again and again while hidden: holes that name every conversation.
        var all = _conversations.GetConversations().Where(c => c.Key.DirectNode is not null).Select(c => ConversationId.Direct(me, c.Key.DirectNode!.Value).ToString()).Append(ChanId).ToArray();
        var holes = Enumerable.Range(0, 12).Select(i => new HoleState("h" + (i + 1), 10_000 + i * 100_000, 60_000 + i * 100_000, all)).ToArray();
        _store[HistorySync.StorageKey] = System.Text.Json.JsonSerializer.Serialize(new HoleBookSnapshot(Broker, Node, 1_000, 5_000_000, 20, holes, all));

        var sync = NewSync();
        Connect();
        await Until(() => Streams().Count == 1);
        var asked = new HashSet<string>();
        for (var i = 0; i < Streams().Count; i++)
        {
            var s = Streams()[i];
            Assert.True(RelayJson.Serialize(s).Length <= RelayProtocol.MaxRequestBytes);
            Assert.True(sync.IsStreaming);
            foreach (var h in s.Holes!) { asked.Add(h.Id); Marker(s, h.Id, done: true); }
            if (asked.Count < 13) await Until(() => Streams().Count == i + 2);
        }
        Assert.Equal(13, asked.Count); // the twelve saved ones and the connect hole
        Assert.False(sync.IsStreaming);
        Assert.False(sync.IsPending);
        Assert.Null(sync.LastError);
    }

    // ---- The page ----

    [Fact]
    public async Task HidingThePage_StopsTheStream_AndShowingItAgainResumesTheHoles()
    {
        var sync = await ConnectedAsync();
        _visibility.Set(false);
        await Until(() => Streams().Count == 2);
        Assert.Empty(Streams()[1].Holes!);       // history.stream with no holes
        Assert.False(sync.IsStreaming);
        Assert.True(sync.HasHole(ChanKey));      // the hole is kept

        _visibility.Set(true);
        await Until(() => Streams().Count == 3);
        var resumed = Assert.Single(Streams()[2].Holes!);
        Assert.Equal(Streams()[0].Holes![0].Id, resumed.Id);
        Assert.True(sync.IsStreaming);
    }

    [Fact]
    public async Task ConnectingWhileHidden_SendsTheSet_ButStreamsOnlyWhenShown()
    {
        await _identity.GetAsync();
        _visibility.SetQuietly(false);
        var sync = NewSync();
        Connect();
        await Until(() => Sets().Count == 1);
        await Task.Delay(100);
        Assert.Empty(Streams());
        Assert.False(sync.IsStreaming);

        _visibility.Set(true);
        await Until(() => Streams().Count == 1);
        Assert.Single(Streams()[0].Holes!);
    }

    [Fact]
    public async Task StreamBelow_PutsTheArchiveScrollHoleFirst()
    {
        var sync = await ConnectedAsync();
        await sync.StreamBelowAsync(ChanKey, 8_000_000);
        Assert.Equal(2, Streams().Count);
        var holes = Streams()[1].Holes!;
        Assert.Equal(2, holes.Length);
        Assert.Equal(0, holes[0].After);
        Assert.Equal(7_999_999, holes[0].Before);
        Assert.Equal(new[] { ChanId }, holes[0].Conversations);
        Assert.Equal(Streams()[0].Holes![0].Id, holes[1].Id);

        Marker(Streams()[1], holes[0].Id, done: true);
        Assert.True(sync.IsStreaming); // the connect hole is still streaming
    }

    [Fact]
    public async Task StreamBelow_Interrupted_ResumesBelowWhatWasHandled_UntilItsOwnDone()
    {
        var sync = await ConnectedAsync();
        Assert.True(await sync.StreamBelowAsync(ChanKey, 8_000_000));
        var scroll = Streams()[1];
        sync.OnReplayHandled(new MeshDelivery("msh/x", [], DateTimeOffset.FromUnixTimeMilliseconds(7_500_000).UtcDateTime, true,
            HoleTag.Format(scroll.Stream!, scroll.Holes![0].Id)));

        _visibility.Set(false);
        await Until(() => Streams().Count == 3);
        Assert.Empty(Streams()[2].Holes!);
        _visibility.Set(true);
        await Until(() => Streams().Count == 4);
        var resumed = Streams()[3].Holes![0];
        Assert.Equal(7_499_999, resumed.Before);
        Assert.Equal(new[] { ChanId }, resumed.Conversations);

        Marker(Streams()[3], resumed.Id, done: true);
        _visibility.Set(false);
        await Until(() => Streams().Count == 5);
        _visibility.Set(true);
        await Until(() => Streams().Count == 6);
        Assert.DoesNotContain(Streams()[5].Holes!, h => h.Before == 7_499_999); // done: never asked again
    }

    [Fact]
    public async Task StreamBelow_BeforeTheSyncIsReady_SaysItWasNotAsked()
    {
        await _identity.GetAsync();
        var sync = NewSync();
        Assert.False(await sync.StreamBelowAsync(ChanKey, 8_000_000));
    }

    [Fact]
    public async Task StreamBelow_ForAConversationThatDoesNotLoad_DoesNothing()
    {
        await _identity.GetAsync();
        await _choices.SetLoadAsync(ChanKey, false);
        var sync = NewSync();
        Connect();
        await Until(() => Sets().Count == 1);
        await sync.StreamBelowAsync(ChanKey, 8_000_000);
        Assert.Empty(Streams());
    }

    // ---- Live packets ----

    [Fact]
    public async Task LivePackets_MoveLastHeard_ReplayedOnesDoNot()
    {
        var sync = await ConnectedAsync();
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery("msh/US/2/e/LongFast/!00000001", [], DateTimeOffset.FromUnixTimeMilliseconds(9_000_000).UtcDateTime, true, "x:y"));
        _mqtt.Raise(m => m.RawMessageReceived += null, Live(7_000_000));
        await Until(() => _store.TryGetValue(HistorySync.StorageKey, out var j) && j.Contains("\"LastHeardMs\":7000000"));
        await sync.SaveAsync();
        Assert.DoesNotContain("9000000", _store[HistorySync.StorageKey].Split("\"LastHeardMs\":")[1].Split(',')[0]);
    }

    // ---- Errors ----

    [Fact]
    public async Task AStalledStream_IsRetriedByItself_AndKeepsTheRoutersHeldDms()
    {
        var sync = await ConnectedAsync();
        End(Streams()[0], StreamEnds.Stalled);
        await Until(() => Streams().Count == 2);
        Assert.Null(sync.LastError);
        Assert.True(sync.IsStreaming);
        Assert.Equal(new[] { true }, _streaming); // never told "over" meanwhile: that would drop held DMs
    }

    [Fact]
    public async Task AnOldError_IsGone_OnceAStreamRunsAgain()
    {
        var sync = await ConnectedAsync();
        sync.RetryDelay = _ => TimeSpan.FromMinutes(5);
        End(Streams()[0], StreamEnds.Stalled);
        Assert.Equal("stalled", sync.LastError);
        _visibility.Set(false);
        _visibility.Set(true);
        await Until(() => Streams().Count == 2);
        Assert.Null(sync.LastError);
        Marker(Streams()[1], Streams()[1].Holes![0].Id, done: true);
        Assert.False(sync.IsPending);
        Assert.Equal(HistorySyncState.UpToDate, HistorySyncText.Row(true, sync.IsStreaming, sync.LastError, sync.IsPending)!.State);
    }

    [Fact]
    public async Task UntilTheSetIsAnswered_HistoryIsPending_NotUpToDate()
    {
        await _identity.GetAsync();
        _responder = _ => null;
        var sync = NewSync();
        Connect();
        await Until(() => Sets().Count == 1);
        Assert.True(sync.IsPending);
        Assert.Equal(HistorySyncState.Loading, HistorySyncText.Row(true, sync.IsStreaming, sync.LastError, sync.IsPending)!.State);
    }

    [Theory]
    [InlineData(RelayErrors.Unknown)]
    [InlineData(RelayErrors.Forbidden)]
    public async Task AnErrorAnswerToTheSet_IsLastError_NoStreamIsSent_AndNothingThrows(string error)
    {
        await _identity.GetAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = error };
        var sync = NewSync();
        var raised = 0;
        sync.OnChanged += () => raised++;
        Connect();
        await Until(() => sync.LastError is not null);
        Assert.Equal(error, sync.LastError);
        Assert.Empty(Streams());
        Assert.False(sync.IsStreaming);
        Assert.True(raised > 0);
        await Task.Delay(100);
        Assert.Single(Sets()); // no retry storm

        // Retry once the relay knows the ops.
        _responder = DefaultResponder;
        await sync.RetryAsync();
        await Until(() => Streams().Count == 1);
        Assert.Null(sync.LastError);
        Assert.Equal(2, Sets().Count);
    }

    [Fact]
    public async Task NoAnswerToTheSet_IsATimeout_RetriedAutomatically_UntilTheRelayAnswers()
    {
        await _identity.GetAsync();
        var answer = false;
        _responder = r => answer ? DefaultResponder(r) : null;
        var sync = NewSync();
        Connect();
        await Until(() => sync.LastError is not null);
        Assert.Equal("timeout", sync.LastError);
        Assert.Empty(Streams());

        answer = true; // the network is back: the next automatic retry gets through, with no tap
        await Until(() => Streams().Count == 1);
        Assert.Null(sync.LastError);
        Assert.True(Sets().Count >= 2);
    }

    [Theory]
    [InlineData("timeout", true)]
    [InlineData("not-connected", true)]
    [InlineData(RelayErrors.Busy, true)]
    [InlineData(StreamEnds.Stalled, true)]
    [InlineData(RelayErrors.BadRequest, false)]
    [InlineData(RelayErrors.Forbidden, false)]
    [InlineData(RelayErrors.Unknown, false)]
    [InlineData("no-relay-epoch", false)]
    public void OnlyTransientFailures_AreRetriedAutomatically(string error, bool transient)
        => Assert.Equal(transient, HistorySync.IsTransient(error));

    [Fact]
    public async Task ARelayThatSendsNoEpoch_CannotStream()
    {
        await _identity.GetAsync();
        _epoch = null;
        var sync = NewSync();
        Connect();
        await Until(() => sync.LastError is not null);
        Assert.Equal("no-relay-epoch", sync.LastError);
        Assert.Empty(Streams());
    }

    [Fact]
    public async Task AnErrorAnswerToTheStream_IsLastError_AndEndsStreaming()
    {
        await _identity.GetAsync();
        _responder = r => r.Op == RelayOps.Stream ? new RelayResponse { Op = r.Op, Error = RelayErrors.Unknown } : DefaultResponder(r);
        var sync = NewSync();
        Connect();
        await Until(() => sync.LastError is not null);
        Assert.Equal("unknown-op", sync.LastError);
        Assert.False(sync.IsStreaming);
        Assert.Equal(new[] { true, false }, _streaming);
    }

    [Fact]
    public async Task Disconnecting_EndsStreaming_ButKeepsTheHoles()
    {
        var sync = await ConnectedAsync();
        Disconnect();
        Assert.False(sync.IsStreaming);
        Assert.True(sync.HasHole(ChanKey));
        // Packets that arrive after the disconnect (a straggler) do not count as heard.
        _mqtt.Raise(m => m.RawMessageReceived += null, Live(8_000_000));
        await sync.SaveAsync();
        Assert.DoesNotContain("8000000", _store[HistorySync.StorageKey]);
    }

    // ---- Statuses ----

    [Fact]
    public async Task Statuses_ComeFromTheSetAnswer_AndFromPushes()
    {
        var sync = await ConnectedAsync();
        Assert.True(sync.Statuses[ChanId].Stored);
        var raised = 0;
        sync.StatusesChanged += () => raised++;
        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse
        {
            Op = RelayOps.Status, Status = new ConversationStatus(ChanId, true, true),
        });
        Assert.Equal(1, raised);
        Assert.True(sync.Statuses[ChanId].Kept);
    }

    [Theory]
    [InlineData(RelayOps.LeaseAdd)]
    [InlineData(RelayOps.LeaseRemove)]
    [InlineData(RelayOps.AccessRequest)]
    [InlineData(RelayOps.AdminKeep)]
    public async Task Statuses_AlsoComeFromTheAnswersToLeaseKeepAndAccessRequests(string op)
    {
        var sync = await ConnectedAsync();
        Assert.False(sync.Statuses[ChanId].Mine);
        var raised = 0;
        sync.StatusesChanged += () => raised++;

        // The answer carries an id that is not the sync service's own: another service's request.
        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse
        {
            Op = op, Id = "h1", Status = new ConversationStatus(ChanId, true, false, Mine: true, Request: RelayRequestStates.Pending),
        });

        Assert.Equal(1, raised);
        Assert.True(sync.GetStatus(ChanKey)!.Mine);
        Assert.Equal(RelayRequestStates.Pending, sync.GetStatus(ChanKey)!.Request);

        // A refused request carries no status of its own: nothing changes.
        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = op, Id = "h2", Error = RelayErrors.Forbidden });
        Assert.Equal(1, raised);
    }

    // ---- Persistence ----

    [Fact]
    public async Task TheBook_IsSavedAfterChanges_AndOnPageHide_AndRestoredByTheNextService()
    {
        var sync = await ConnectedAsync();
        Assert.NotNull(_flush);
        var s1 = Streams()[0];
        Marker(s1, s1.Holes![0].Id, asOf: 6_000_000);
        // Debounced: it lands without anyone asking.
        await Until(() => _store.TryGetValue(HistorySync.StorageKey, out var j) && j.Contains("6000000"));

        sync.OnReplayHandled(Replayed(s1, s1.Holes![0].Id, 5_500_000));
        await _flush!(); // the archive's page-hide hook
        var book = HoleBook.RestoreJson(_store[HistorySync.StorageKey], Broker, Node);
        Assert.Equal(6_000_000, book.LastHeardMs);
        Assert.Equal(1_000, book.EpochMs);
        var hole = Assert.Single(book.Holes);
        Assert.Equal(5_499_999, hole.ToMs);
        Assert.Equal(new[] { ChanId }, hole.Conversations);

        // Another relay does not use it.
        Assert.False(HoleBook.RestoreJson(_store[HistorySync.StorageKey], "wss://other/msh", Node).IsPending);
    }

    [Fact]
    public async Task HeldDms_AreSavedBeforeTheBook_WhichIsNotSavedWithoutThem()
    {
        await _identity.GetAsync();
        var fail = false;
        var order = new List<string>();
        _storage.Setup(s => s.SetItemAsync(HistorySync.StorageKey, It.IsAny<string>())).Returns(() => { order.Add("book"); return Task.CompletedTask; });
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        using var sync = new HistorySync(_mqtt.Object, _channels, _conversations, _choices, _identity, _storage.Object, visibility: _visibility,
            saveHeld: () => { order.Add("held"); return fail ? Task.FromException(new InvalidOperationException("quota")) : Task.CompletedTask; }) { SaveDelay = TimeSpan.FromMinutes(5) };
        Connect();
        await Until(() => Streams().Count == 1);
        await sync.SaveAsync();
        Assert.Equal(new[] { "held", "book" }, order);
        fail = true;
        await sync.SaveAsync();
        Assert.Equal(new[] { "held", "book", "held" }, order);
    }

    [Fact]
    public async Task LostSavedMessages_AreStreamedAgain_ByTheNextPageLoad()
    {
        var first = await ConnectedAsync();
        var s1 = Streams()[0];
        Marker(s1, s1.Holes![0].Id, asOf: 5_000_000);
        Marker(s1, s1.Holes![0].Id, done: true);
        first.OnSavedMessagesLost();
        Assert.False(first.IsStreaming); // still in memory: nothing to do now
        await first.SaveAsync();
        first.Dispose();

        lock (_requests) _requests.Clear();
        var second = NewSync();
        Connect();
        await Until(() => Streams().Count == 1);
        Assert.Contains(Streams()[0].Holes!, h => h.After == 999 && h.Before == 5_000_000 && h.Conversations.SequenceEqual(new[] { ChanId }));
        await second.SaveAsync();
        foreach (var h in Streams()[0].Holes!) Marker(Streams()[0], h.Id, done: true);
        await second.SaveAsync();
        Assert.Empty(HoleBook.RestoreJson(_store[HistorySync.StorageKey], Broker, Node).Holes); // only once
    }

    [Fact]
    public async Task SavingIsDebounced_ManyPacketsMakeFewWrites()
    {
        var sync = await ConnectedAsync();
        sync.SaveDelay = TimeSpan.FromMilliseconds(200);
        await Task.Delay(300);
        _storage.Invocations.Clear();
        for (var i = 0; i < 500; i++) _mqtt.Raise(m => m.RawMessageReceived += null, Live(2_000_000 + i));
        await Task.Delay(600);
        _storage.Verify(s => s.SetItemAsync(HistorySync.StorageKey, It.IsAny<string>()), Times.AtMost(3));
        _storage.Verify(s => s.SetItemAsync(HistorySync.StorageKey, It.IsAny<string>()), Times.AtLeastOnce());
    }

    [Fact]
    public void Dispose_Unsubscribes()
    {
        var sync = NewSync();
        sync.Dispose();
        Connect();
        Assert.Empty(Sets());
    }
}
