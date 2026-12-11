using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.History;
using RelayMessenger.Server.Settings;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Server.UnitTests;

/// <summary>A clock tests move by hand; it fires due timers as it passes them.</summary>
internal sealed class FakeStreamClock(DateTimeOffset start) : TimeProvider
{
    private sealed class FakeTimer(FakeStreamClock owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due;
        public bool Disposed;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
            return true;
        }
        public void Fire() { Due = null; callback(state); }
        public void Dispose() { Disposed = true; Due = null; }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private DateTimeOffset _now = start;
    private readonly List<FakeTimer> _timers = new();

    public override DateTimeOffset GetUtcNow() => _now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _now.UtcTicks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var t = new FakeTimer(this, callback, state);
        t.Change(dueTime, period);
        _timers.Add(t);
        return t;
    }

    public void Advance(TimeSpan by)
    {
        var target = _now + by;
        while (true)
        {
            var next = _timers.Where(t => t.Due is { } d && d <= target).OrderBy(t => t.Due).FirstOrDefault();
            if (next is null) break;
            _now = next.Due!.Value;
            next.Fire();
        }
        _now = target;
    }
}

/// <summary>A session queue the tests inspect: every packet and marker in the order they were queued.</summary>
internal sealed class FakeSink : ISessionSink
{
    public sealed record Sent(ushort Id, string Topic, long RelayMs, string Tag);

    private readonly object _gate = new();
    private ushort _next;
    public readonly List<object> Events = new(); // Sent | StreamMarker
    public readonly List<(int Code, string Reason)> Disconnects = new();
    public Func<ushort, bool>? AutoAck; // return true to acknowledge from inside the enqueue
    public Action<ushort>? Acknowledge;
    public bool Gone;

    public ushort? EnqueuePacket(string topic, byte[] payload, long relayTimeMs, string holeTag)
    {
        ushort id;
        lock (_gate)
        {
            if (Gone) return null;
            id = ++_next;
            Events.Add(new Sent(id, topic, relayTimeMs, holeTag));
        }
        if (AutoAck?.Invoke(id) == true) Acknowledge!(id);
        return id;
    }

    public bool EnqueueMarker(RelayResponse marker)
    {
        lock (_gate)
        {
            if (Gone) return false;
            Assert.Equal(RelayOps.Stream, marker.Op);
            Events.Add(marker.Marker!);
            return true;
        }
    }

    public void Disconnect(int reasonCode, string reason) { lock (_gate) Disconnects.Add((reasonCode, reason)); }

    public List<object> Snapshot() { lock (_gate) return Events.ToList(); }
    public List<Sent> Packets() => Snapshot().OfType<Sent>().ToList();
    public List<StreamMarker> Markers() => Snapshot().OfType<StreamMarker>().ToList();
    public List<ushort> Ids() => Packets().Select(p => p.Id).ToList();
    public List<long> Times() => Packets().Select(p => p.RelayMs).ToList();
}

public sealed class HistoryStreamerTests : IDisposable
{
    private const long T0 = 1_800_000_000_000; // the store's clock at the start (Unix ms)
    private static readonly ConversationId Fast = ConversationId.Channel("LongFast", 8);
    private static readonly ConversationId Hiking = ConversationId.Channel("Hiking", 61);
    private static readonly ConversationId Chat = ConversationId.Channel("Chat", 99);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "streamer-" + Guid.NewGuid().ToString("N"));
    private readonly FakeStreamClock _clock = new(DateTimeOffset.FromUnixTimeMilliseconds(T0));
    private readonly RelayStateStore _state;
    private readonly ConversationStore _store;
    private readonly FakeSink _sink = new();
    private readonly CapturingLogger _log = new();
    private readonly HistoryStreamer _streamer;
    private uint _nextId = 1;

    public HistoryStreamerTests()
    {
        Directory.CreateDirectory(_dir);
        _state = new RelayStateStore(Path.Combine(_dir, "leases.json"), NullLogger<RelayStateStore>.Instance, _clock);
        foreach (var c in new[] { Fast, Hiking, Chat }) _state.AddKept(c, "!admin");
        _store = new ConversationStore(Options.Create(new HistoryOptions { MaxPackets = 50_000 }), _state, _clock);
        _streamer = new HistoryStreamer(_sink, _store, "client-1", _log, time: _clock);
        _sink.Acknowledge = _streamer.Acknowledge;
    }

    public void Dispose()
    {
        _streamer.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class CapturingLogger : ILogger
    {
        public readonly List<(LogLevel Level, string Message)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { lock (Entries) Entries.Add((logLevel, formatter(state, exception))); }
    }

    // ---- helpers ----

    private static (string Name, byte Hash) Parts(ConversationId c) => (c.ChannelName!, c.ChannelHash);

    /// <summary>Stores one packet of <paramref name="c"/> at relay time <paramref name="ms"/>.</summary>
    private void Put(ConversationId c, long ms)
    {
        var (name, hash) = Parts(c);
        Assert.True(_store.Add($"msh/US/2/e/{name}/!gate", HistoryEnvelope.Build(0x11, _nextId++, name, hash), true,
            DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime));
    }

    private void PutMany(ConversationId c, int count, long firstMs, long stepMs = 1)
    {
        for (var i = 0; i < count; i++) Put(c, firstMs + i * stepMs);
    }

    private static Dictionary<ConversationId, long> Set(params ConversationId[] ids) => ids.ToDictionary(i => i, _ => 0L);
    private static HoleSpec Hole(string id, long after, long? before, params ConversationId[] cs) =>
        new(id, after, before, cs.Select(c => c.ToString()).ToArray());

    private void Stream(string stream, IReadOnlyList<HoleSpec> holes, IReadOnlyDictionary<ConversationId, long>? set = null) =>
        _streamer.Start(stream, holes, set ?? Set(Fast, Hiking, Chat));

    /// <summary>Acknowledges everything in flight until the stream stops sending.</summary>
    private void AckAll()
    {
        for (var guard = 0; guard < 100_000; guard++)
        {
            var open = _sink.Ids().Where(id => !_acked.Contains(id)).ToList();
            if (open.Count == 0) return;
            foreach (var id in open) { _acked.Add(id); _streamer.Acknowledge(id); }
        }
        throw new InvalidOperationException("did not settle");
    }
    private readonly HashSet<ushort> _acked = new();

    private static void AssertNewestFirst(IEnumerable<long> times)
    {
        var l = times.ToList();
        for (var i = 1; i < l.Count; i++) Assert.True(l[i] < l[i - 1], $"not strictly newest first at {i}: {l[i - 1]} then {l[i]}");
    }

    // ---- order ----

    [Fact]
    public void TwoConversations_AreMergedNewestFirst()
    {
        Put(Fast, T0 + 10); Put(Hiking, T0 + 20); Put(Fast, T0 + 30); Put(Hiking, T0 + 40); Put(Fast, T0 + 50);
        Stream("s1", [Hole("h1", 0, T0 + 1000, Fast, Hiking)]);
        Assert.Equal(new[] { T0 + 50, T0 + 40, T0 + 30, T0 + 20, T0 + 10 }, _sink.Times());
        Assert.All(_sink.Packets(), p => Assert.Equal("s1:h1", p.Tag));
    }

    [Fact]
    public void ThreeConversations_AreMergedNewestFirst()
    {
        var rnd = new Random(7);
        var all = new List<long>();
        var used = new HashSet<long>();
        foreach (var c in new[] { Fast, Hiking, Chat })
            for (var i = 0; i < 60; i++)
            {
                long ms;
                do ms = T0 + 1 + rnd.Next(5000); while (!used.Add(ms));
                Put(c, ms);
                all.Add(ms);
            }
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast, Hiking, Chat)]);
        AckAll();
        Assert.Equal(all.OrderByDescending(x => x), _sink.Times());
    }

    [Fact]
    public void Packets_AreSentOnTheirOriginalTopicsWithTheirRelayTime()
    {
        Put(Hiking, T0 + 5);
        Stream("s", [Hole("h", 0, T0 + 100, Hiking)]);
        var p = Assert.Single(_sink.Packets());
        Assert.Equal("msh/US/2/e/Hiking/!gate", p.Topic);
        Assert.Equal(T0 + 5, p.RelayMs);
    }

    [Fact]
    public void EachConversation_IsBoundedByItsOwnFromMs()
    {
        PutMany(Fast, 10, T0 + 100, 10);   // 100..190
        PutMany(Hiking, 10, T0 + 105, 10); // 105..195
        var set = new Dictionary<ConversationId, long> { [Fast] = T0 + 150, [Hiking] = T0 + 120, [Chat] = 0 };
        Stream("s", [Hole("h", 0, T0 + 1000, Fast, Hiking)], set);
        // Fast: strictly after 150 -> 160,170,180,190. Hiking: strictly after 120 -> 125..195.
        var expected = new[] { 195, 190, 185, 180, 175, 170, 165, 160, 155, 145, 135, 125 }.Select(x => T0 + x);
        // 155 is Hiking's; Fast has 150 (excluded) and Hiking has 145, 135, 125 (kept) and 115, 105 (excluded).
        Assert.Equal(expected, _sink.Times());
    }

    [Fact]
    public void After_IsExclusive_AndBefore_IsInclusive()
    {
        for (var i = 1; i <= 10; i++) Put(Fast, T0 + i * 10);
        Stream("s", [Hole("h", T0 + 30, T0 + 80, Fast)]);
        Assert.Equal(new[] { 80, 70, 60, 50, 40 }.Select(x => T0 + x), _sink.Times());
    }

    [Fact]
    public void FromMs_IsExclusiveToo()
    {
        for (var i = 1; i <= 5; i++) Put(Fast, T0 + i * 10);
        Stream("s", [Hole("h", 0, T0 + 100, Fast)], new Dictionary<ConversationId, long> { [Fast] = T0 + 30 });
        Assert.Equal(new[] { 50, 40 }.Select(x => T0 + x), _sink.Times());
    }

    [Fact]
    public void EmptyBefore_MeansNow_AndTheStartMarkerSaysWhen()
    {
        Put(Fast, T0 - 5);
        _clock.Advance(TimeSpan.FromMilliseconds(250));
        Stream("s", [Hole("h", 0, null, Fast)]);
        var start = Assert.IsType<StreamMarker>(_sink.Snapshot()[0]);
        Assert.Equal(new StreamMarker("s", "h", AsOfMs: T0 + 250), start);
        Assert.Single(_sink.Packets());
    }

    [Fact]
    public void HolesAreStreamed_InTheOrderGiven_WithMarkersInOrder()
    {
        Put(Fast, T0 + 10); Put(Fast, T0 + 20); Put(Fast, T0 + 30); Put(Hiking, T0 + 25);
        Stream("s", [Hole("old", 0, T0 + 15, Fast), Hole("new", T0 + 15, T0 + 40, Fast, Hiking)]);
        AckAll();

        var e = _sink.Snapshot();
        string Name(object o) => o switch
        {
            StreamMarker { Done: true } m => $"done {m.Hole}",
            StreamMarker { AsOfMs: not null } m => $"start {m.Hole}@{m.AsOfMs - T0}",
            StreamMarker m => $"end {m.Ended}",
            FakeSink.Sent p => $"pkt {p.Tag} {p.RelayMs - T0}",
            _ => "?",
        };
        Assert.Equal(new[]
        {
            "start old@15", "pkt s:old 10", "done old",
            "start new@40", "pkt s:new 30", "pkt s:new 25", "pkt s:new 20", "done new",
        }, e.Select(Name));
    }

    [Fact]
    public void AnEmptyHole_StartsAndFinishes()
    {
        Stream("s", [Hole("h", 0, T0 + 10, Fast)]);
        Assert.Equal(new[] { new StreamMarker("s", "h", AsOfMs: T0 + 10), new StreamMarker("s", "h", Done: true) }, _sink.Markers());
        Assert.False(_streamer.Active);
    }

    // ---- window ----

    [Fact]
    public void Window_NeverExceedsAHundred_AndResumesOnAcks()
    {
        PutMany(Fast, 450, T0 + 1);
        var maxInFlight = 0;
        _sink.AutoAck = null;
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        Assert.Equal(100, _sink.Packets().Count);
        Assert.Equal(100, _streamer.InFlight);

        // Nothing moves without an acknowledgment.
        Assert.Equal(100, _sink.Packets().Count);

        _acked.Add(_sink.Ids()[0]);
        _streamer.Acknowledge(_sink.Ids()[0]);
        Assert.Equal(101, _sink.Packets().Count);

        while (_sink.Packets().Count < 450)
        {
            var open = _sink.Ids().Where(id => !_acked.Contains(id)).Take(37).ToList();
            foreach (var id in open) { _acked.Add(id); _streamer.Acknowledge(id); maxInFlight = Math.Max(maxInFlight, _streamer.InFlight); }
        }
        Assert.True(maxInFlight <= RelayProtocol.HistoryWindow);
        Assert.Equal(450, _sink.Packets().Count);
        AssertNewestFirst(_sink.Times());
    }

    [Fact]
    public void Window_IsCheckedOnEverySend_EvenWhenAcksComeInsideTheEnqueue()
    {
        PutMany(Fast, 300, T0 + 1);
        var peak = 0;
        _sink.AutoAck = _ => { peak = Math.Max(peak, _streamer.InFlight); return true; };
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        Assert.Equal(300, _sink.Packets().Count);
        Assert.True(peak <= RelayProtocol.HistoryWindow);
        Assert.Equal(new StreamMarker("s", "h", Done: true), _sink.Markers().Last());
        Assert.False(_streamer.Active);
    }

    [Fact]
    public void TheDoneMarker_WaitsForTheLastAcknowledgment()
    {
        PutMany(Fast, 3, T0 + 1);
        Stream("s", [Hole("a", 0, T0 + 10, Fast), Hole("b", 0, T0 + 10, Hiking)]);
        Assert.Single(_sink.Markers()); // only a's start
        var ids = _sink.Ids();
        _streamer.Acknowledge(ids[0]); _streamer.Acknowledge(ids[1]);
        Assert.Single(_sink.Markers());
        _streamer.Acknowledge(ids[2]);
        Assert.Equal(new[] { "a:start", "a:done", "b:start", "b:done" },
            _sink.Markers().Select(m => $"{m.Hole}:{(m.Done ? "done" : "start")}"));
    }

    // ---- replacement, stop, bad requests ----

    [Fact]
    public void Replacing_MidHole_EndsTheOldStream_AndStartsTheNew()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("old", [Hole("h", 0, T0 + 10_000, Fast)]);
        var oldPackets = _sink.Packets().Count;
        Assert.Equal(100, oldPackets);

        Stream("new", [Hole("n", T0 + 200, T0 + 10_000, Fast)]);
        // The 100 old packets are still unacknowledged, so the new stream waits: window full.
        Assert.Equal(new[]
        {
            new StreamMarker("old", "h", AsOfMs: T0 + 10_000),
            new StreamMarker("old", Ended: StreamEnds.Replaced),
            new StreamMarker("new", "n", AsOfMs: T0 + 10_000),
        }, _sink.Markers());
        Assert.IsType<StreamMarker>(_sink.Snapshot()[^1]);
        Assert.Equal(100, _sink.Packets().Count);

        // Acknowledge the old ones: only the new stream's packets follow.
        var switchAt = _sink.Snapshot().Count;
        foreach (var id in _sink.Ids().ToList()) { _acked.Add(id); _streamer.Acknowledge(id); }
        var after = _sink.Snapshot().Skip(switchAt).OfType<FakeSink.Sent>().ToList();
        Assert.NotEmpty(after);
        Assert.All(after, p => Assert.Equal("new:n", p.Tag));
        Assert.All(after, p => Assert.True(p.RelayMs > T0 + 200));
    }

    [Fact]
    public void OldStream_SendsNothingAfterTheSwitch()
    {
        PutMany(Fast, 500, T0 + 1);
        Stream("old", [Hole("h", 0, T0 + 10_000, Fast)]);
        Stream("new", [Hole("n", 0, T0 + 5, Fast)]);
        AckAll();
        var tags = _sink.Packets().Select(p => p.Tag).ToList();
        var firstNew = tags.IndexOf("new:n");
        Assert.True(firstNew >= 0);
        Assert.DoesNotContain("old:h", tags.Skip(firstNew));
        Assert.DoesNotContain(_sink.Markers(), m => m.Stream == "old" && m.Done);
    }

    [Fact]
    public void ReplacingAFinishedStream_SendsNoEndMarker()
    {
        Put(Fast, T0 + 5);
        Stream("a", [Hole("h", 0, T0 + 10, Fast)]);
        AckAll();
        Stream("b", [Hole("h", 0, T0 + 10, Fast)]);
        Assert.DoesNotContain(_sink.Markers(), m => m.Ended is not null);
    }

    [Fact]
    public void NoHoles_StopsTheStream()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("a", [Hole("h", 0, T0 + 10_000, Fast)]);
        var before = _sink.Packets().Count;
        Stream("b", []);
        Assert.Equal(new StreamMarker("a", Ended: StreamEnds.Stopped), _sink.Markers().Last());
        AckAll();
        Assert.Equal(before, _sink.Packets().Count);
        Assert.False(_streamer.Active);
    }

    [Fact]
    public void NoHoles_WithNothingRunning_SendsNothing()
    {
        Stream("b", []);
        Assert.Empty(_sink.Snapshot());
    }

    [Theory]
    [InlineData("a:b", "h", "ch:8:LongFast", 0L, 10L)]      // a colon in the stream id
    [InlineData("", "h", "ch:8:LongFast", 0L, 10L)]         // empty stream id
    [InlineData("s", "h:1", "ch:8:LongFast", 0L, 10L)]      // a colon in the hole id
    [InlineData("s", "", "ch:8:LongFast", 0L, 10L)]         // empty hole id
    [InlineData("s", "h", "ch:8:LongFast", 10L, 5L)]        // before < after
    public void BadRequests_EndWithBadRequest_AndStreamNothing(string stream, string hole, string conversation, long after, long before)
    {
        Put(Fast, T0 + 1);
        _streamer.Start(stream, [new HoleSpec(hole, T0 + after, T0 + before, [conversation])], Set(Fast, Hiking));
        Assert.Empty(_sink.Packets());
        var m = Assert.Single(_sink.Markers());
        Assert.Equal(StreamEnds.BadRequest, m.Ended);
        Assert.Equal(stream, m.Stream);
        Assert.False(_streamer.Active);
    }

    [Fact]
    public void ConversationsNotLoaded_AreIgnored_AndAHoleLeftWithNoneIsAnEmptyHole()
    {
        Put(Chat, T0 + 1); // stored by the relay, but not in the session's set
        Put(Fast, T0 + 2);
        _streamer.Start("s",
        [
            new HoleSpec("h", 0, T0 + 10, [Chat.ToString()]),
            new HoleSpec("g", 0, T0 + 10, ["nonsense", "ch:9:Unknown"]),
            new HoleSpec("k", 0, T0 + 10, [Chat.ToString(), Fast.ToString()]),
        ], Set(Fast));
        AckAll();
        Assert.Single(_sink.Packets()); // only Fast's packet, in the third hole
        Assert.Equal(
            new[]
            {
                new StreamMarker("s", "h", AsOfMs: T0 + 10), new StreamMarker("s", "h", Done: true),
                new StreamMarker("s", "g", AsOfMs: T0 + 10), new StreamMarker("s", "g", Done: true),
                new StreamMarker("s", "k", AsOfMs: T0 + 10), new StreamMarker("s", "k", Done: true),
            },
            _sink.Markers());
    }

    [Fact]
    public void BadRequest_Duplicates_AndEmptyHoles_AndNull_AreRefused()
    {
        Stream("s", [Hole("h", 0, 10, Fast), Hole("h", 0, 10, Hiking)]);                       // duplicate hole id
        Stream("s", [Hole("h", 0, 10, Fast, Fast)]);                                           // a conversation twice
        Stream("s", [new HoleSpec("h", 0, 10, [])]);                                           // no conversations
        _streamer.Start("s", null, Set(Fast));                                                 // no hole list
        Assert.Equal(4, _sink.Markers().Count(m => m.Ended == StreamEnds.BadRequest));
        Assert.Empty(_sink.Packets());
    }

    [Fact]
    public void BadRequest_StillReplacesTheRunningStream()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("a", [Hole("h", 0, T0 + 10_000, Fast)]);
        Stream("b:x", [Hole("h", 0, T0 + 10_000, Fast)]);
        var ends = _sink.Markers().Where(m => m.Ended is not null).ToList();
        Assert.Equal(new[] { new StreamMarker("a", Ended: StreamEnds.Replaced), new StreamMarker("b:x", Ended: StreamEnds.BadRequest) }, ends);
        AckAll();
        Assert.Equal(100, _sink.Packets().Count);
    }

    // ---- stall ----

    [Fact]
    public void NoAcknowledgments_ForTwoMinutes_StallsTheStream()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        _clock.Advance(RelayProtocol.StreamStallTimeout - TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(_sink.Markers(), m => m.Ended is not null);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new StreamMarker("s", Ended: StreamEnds.Stalled), _sink.Markers().Last());
        Assert.False(_streamer.Active);

        var sent = _sink.Packets().Count;
        foreach (var id in _sink.Ids().ToList()) _streamer.Acknowledge(id); // too late: the stream is gone
        Assert.Equal(sent, _sink.Packets().Count);
    }

    [Fact]
    public void AnAcknowledgment_RestartsTheStallClock()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        _clock.Advance(TimeSpan.FromSeconds(100));
        _streamer.Acknowledge(_sink.Ids()[0]);
        _clock.Advance(TimeSpan.FromSeconds(100)); // 200 s since the start, 100 s since the acknowledgment
        Assert.DoesNotContain(_sink.Markers(), m => m.Ended is not null);
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(StreamEnds.Stalled, _sink.Markers().Last().Ended);
    }

    [Fact]
    public void NothingInFlight_NeverStalls()
    {
        PutMany(Fast, 3, T0 + 1);
        Stream("s", [Hole("h", 0, T0 + 10, Fast)]);
        AckAll();
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.DoesNotContain(_sink.Markers(), m => m.Ended is not null);
    }

    [Fact]
    public void AStreamBehindAFullWindowOfAStalledOne_StallsToo()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("s1", [Hole("h", 0, T0 + 10_000, Fast)]);
        _clock.Advance(RelayProtocol.StreamStallTimeout);
        Assert.Equal(new StreamMarker("s1", Ended: StreamEnds.Stalled), _sink.Markers().Last());

        Stream("s2", [Hole("h", 0, T0 + 10_000, Fast)]); // the window is still full: nothing can be sent
        Assert.Equal(100, _sink.Packets().Count);
        Assert.True(_streamer.Active);
        _clock.Advance(RelayProtocol.StreamStallTimeout);
        Assert.Equal(new StreamMarker("s2", Ended: StreamEnds.Stalled), _sink.Markers().Last());
        Assert.False(_streamer.Active);
    }

    // ---- guard ----

    [Fact]
    public void Guard_StillCountsConversationsThatLeftTheSet_OrWerePurged()
    {
        PutMany(Fast, 2_000, T0 + 1);
        PutMany(Hiking, 2_000, T0 + 1);
        PutMany(Chat, 50, T0 + 1);
        Stream("s1", [Hole("a", 0, T0 + 10_000, Fast)], Set(Fast));
        AckAll();
        Stream("s2", [Hole("b", 0, T0 + 10_000, Hiking)], Set(Hiking));
        AckAll();
        Stream("s3", [Hole("c", 0, T0 + 10_000, Chat)], Set(Chat)); // 3 x 50 + 300 alone would be far below the 4,000 sent
        AckAll();
        Assert.Empty(_sink.Disconnects);
        Assert.Equal(4_050, _sink.Packets().Count);
    }

    [Fact]
    public void Guard_TripsOnRepeatedFullRestreams()
    {
        PutMany(Fast, 500, T0 + 1); // limit = 3 x 500 + 100 per request
        _sink.AutoAck = _ => true;
        var starts = 0;
        while (_sink.Disconnects.Count == 0 && starts < 20)
        {
            starts++;
            _streamer.Start($"s{starts}", [Hole("h", 0, T0 + 10_000, Fast)], Set(Fast));
        }
        Assert.Equal(new[] { (HistoryStreamer.QuotaExceeded, "history quota exceeded") }, _sink.Disconnects);
        Assert.InRange(starts, 4, 6);
        Assert.True(_streamer.Sent <= 3 * 500 + 100 * starts);
        Assert.True(_streamer.Stopped);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("client-1"));

        // Nothing more is streamed, whatever is asked.
        var sent = _sink.Packets().Count;
        _streamer.Start("again", [Hole("h", 0, T0 + 10_000, Fast)], Set(Fast));
        Assert.Equal(sent, _sink.Packets().Count);
    }

    [Fact]
    public void Guard_DoesNotTrip_OnManySwitchesOverASmallStore()
    {
        PutMany(Fast, 5, T0 + 1);
        _sink.AutoAck = _ => true;
        for (var i = 0; i < 200; i++) _streamer.Start($"s{i}", [Hole("h", 0, T0 + 10_000, Fast)], Set(Fast));
        Assert.Empty(_sink.Disconnects);
        Assert.Equal(1000, _sink.Packets().Count);
        Assert.False(_streamer.Stopped);
    }

    [Fact]
    public void Guard_DoesNotTrip_OnSwitchesThatKeepReplacingAFullWindow()
    {
        PutMany(Fast, 1000, T0 + 1);
        // An honest client that scrolls: every switch resends up to a window.
        for (var i = 0; i < 30; i++)
        {
            _streamer.Start($"s{i}", [Hole("h", 0, T0 + 10_000, Fast)], Set(Fast));
            foreach (var id in _sink.Ids().Where(id => !_acked.Contains(id)).Take(100).ToList()) { _acked.Add(id); _streamer.Acknowledge(id); }
        }
        Assert.Empty(_sink.Disconnects);
    }

    [Fact]
    public void Guard_AllowsThreeTimesTheStoredCountPlusAHundredPerRequest()
    {
        using var s = new HistoryStreamer(_sink, _store, "c", _log, _ => 10, _clock);
        PutMany(Hiking, 200, T0 + 1);
        s.Start("s", [Hole("h", 0, T0 + 1000, Hiking)], Set(Hiking));
        Assert.Equal(100, _sink.Packets().Count); // the window, not the guard, stops it
        Assert.Empty(_sink.Disconnects);
        foreach (var id in _sink.Ids().ToList()) s.Acknowledge(id);
        Assert.Equal(3 * 10 + 100, _sink.Packets().Count); // the 131st is over
        Assert.Single(_sink.Disconnects);
    }

    [Fact]
    public void Guard_CountsTheStoreAsItIsNow()
    {
        var stored = 10;
        using var s = new HistoryStreamer(_sink, _store, "c", _log, _ => stored, _clock);
        PutMany(Hiking, 200, T0 + 1);
        s.Start("s", [Hole("h", 0, T0 + 1000, Hiking)], Set(Hiking));
        stored = 200; // the store grew while the stream ran
        foreach (var id in _sink.Ids().ToList()) s.Acknowledge(id);
        foreach (var id in _sink.Ids().Skip(100).ToList()) s.Acknowledge(id);
        Assert.Equal(200, _sink.Packets().Count);
        Assert.Empty(_sink.Disconnects);
    }

    // ---- snapshots ----

    [Fact]
    public void Packets_AddedDuringAHole_AreNotSentInIt()
    {
        PutMany(Fast, 250, T0 + 1, 2); // odd times
        Stream("s", [Hole("h", 0, null, Fast)]);
        Assert.Equal(100, _sink.Packets().Count);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Put(Fast, T0 + 1500); // newer than the top: never part of it
        Put(Fast, T0 + 124);  // (a late, older stamp: still not in the snapshot)
        AckAll();
        Assert.Equal(250, _sink.Packets().Count);
        Assert.DoesNotContain(_sink.Times(), t => t == T0 + 1500 || t == T0 + 124);
        AssertNewestFirst(_sink.Times());
    }

    [Fact]
    public void NextHole_SeesWhatWasAddedBeforeItStarted()
    {
        Put(Fast, T0 + 10);
        Stream("s", [Hole("a", 0, T0 + 1000, Fast), Hole("b", 0, T0 + 1000, Hiking)]);
        Put(Hiking, T0 + 20); // before hole b starts (hole a is waiting for its acknowledgment)
        AckAll();
        Assert.Contains(_sink.Packets(), p => p.Tag == "s:b" && p.RelayMs == T0 + 20);
    }

    [Fact]
    public void Evictions_DuringAHole_DoNotChangeIt()
    {
        PutMany(Fast, 150, T0 + 1);
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        _store.Purge(Fast);
        AckAll();
        Assert.Equal(150, _sink.Packets().Count);
    }

    // ---- lifetime ----

    [Fact]
    public void Dispose_StopsEverything_AndLaterCallsAreHarmless()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        _streamer.Dispose();
        var n = _sink.Snapshot().Count;
        foreach (var id in _sink.Ids().ToList()) _streamer.Acknowledge(id);
        Stream("t", [Hole("h", 0, T0 + 10_000, Fast)]);
        _clock.Advance(TimeSpan.FromMinutes(10));
        _streamer.Dispose();
        Assert.Equal(n, _sink.Snapshot().Count);
        Assert.Equal(0, _streamer.InFlight);
        Assert.False(_streamer.Active);
    }

    [Fact]
    public void ASessionThatIsGone_StopsTheStream()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        _sink.Gone = true;
        AckAll();
        Assert.Equal(100, _sink.Packets().Count);
        Assert.True(_streamer.Stopped);
        Assert.Empty(_sink.Disconnects);
    }

    [Fact]
    public void UnknownAcknowledgments_AreIgnored()
    {
        PutMany(Fast, 250, T0 + 1);
        Stream("s", [Hole("h", 0, T0 + 10_000, Fast)]);
        _streamer.Acknowledge(60000);
        Assert.Equal(100, _sink.Packets().Count);
    }

    [Fact]
    public async Task StartAndAcknowledgments_FromManyThreads_StayConsistent()
    {
        PutMany(Fast, 400, T0 + 1);
        PutMany(Hiking, 400, T0 + 1000);
        var peak = 0;
        var stop = false;
        var errors = new List<Exception>();

        var acker = Task.Run(() =>
        {
            try
            {
                var done = new HashSet<ushort>();
                while (!Volatile.Read(ref stop))
                {
                    foreach (var id in _sink.Ids().Where(i => !done.Contains(i)).ToList()) { done.Add(id); _streamer.Acknowledge(id); }
                    peak = Math.Max(peak, _streamer.InFlight);
                    Thread.Sleep(1);
                }
            }
            catch (Exception e) { lock (errors) errors.Add(e); }
        });
        var starters = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 10; i++)
                    _streamer.Start($"t{t}-{i}", [Hole("h", 0, T0 + 10_000, Fast, Hiking)], Set(Fast, Hiking));
            }
            catch (Exception e) { lock (errors) errors.Add(e); }
        })).ToArray();

        await Task.WhenAll(starters);
        await Task.Delay(100);
        Volatile.Write(ref stop, true);
        await acker;
        _streamer.Dispose();

        Assert.Empty(errors);
        Assert.True(peak <= RelayProtocol.HistoryWindow);
        // Every stream's packets are strictly newest first within its own hole, in the order sent.
        foreach (var group in _sink.Packets().GroupBy(p => p.Tag))
        {
            var times = group.Select(p => p.RelayMs).ToList();
            for (var i = 1; i < times.Count; i++) Assert.True(times[i] < times[i - 1]);
        }
    }
}
