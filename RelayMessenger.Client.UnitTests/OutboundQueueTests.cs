using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class OutboundQueueTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly List<uint> _sent = new();
    private readonly MeshIdentity _me = MeshPacketCodecTests.NewIdentity();
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    public OutboundQueueTests()
    {
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                lock (_sent) _sent.Add(MeshPacketCodec.TryDecode(payload, [_chan], null, _ => null)!.Packet.Id);
            })
            .Returns(Task.CompletedTask);
    }

    private MeshPublish Text(string s) => MeshPacketCodec.BuildChannelPacket("US", _me, _chan, MeshPacketCodec.TextData(s));
    private MeshPublish Pos(double lat) => MeshPacketCodec.BuildChannelPacket("US", _me, _chan, MeshPacketCodec.PositionData(lat, -75, null, DateTimeOffset.UtcNow));

    private List<uint> Sent() { lock (_sent) return _sent.ToList(); }

    [Fact]
    public async Task TheQueue_PassesHeadersToThePublish()
    {
        var headers = new Dictionary<string, string> { [AppHeaders.Kind] = AppHeaders.KindText, [AppHeaders.To] = new string('a', 64) };
        IReadOnlyDictionary<string, string>? seen = null;
        var plain = new List<IReadOnlyDictionary<string, string>>();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, _, h, _) => { if (seen is null && h.Count > 0) seen = h; else plain.Add(h); })
            .Returns(Task.CompletedTask);
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        queue.Enqueue(Text("hello") with { Headers = headers }, OutboundKind.Text);
        queue.Enqueue(Pos(1), OutboundKind.Position);
        await Until(() => seen is not null && plain.Count > 0);

        Assert.Equal(headers, seen); // as built with the packet, not rebuilt or dropped on the way
        Assert.All(plain, h => Assert.Empty(h)); // and another packet's own (none) are its own
    }

    [Fact]
    public async Task AFailingSubscriber_DoesNotStopTheLane()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);
        queue.OnChanged += () => throw new InvalidOperationException("a broken subscriber");

        queue.Enqueue(Text("one"), OutboundKind.Text);
        queue.Enqueue(Text("two"), OutboundKind.Text);

        await Until(() => queue.Count == 0 && _mqtt.Invocations.Count(i => i.Method.Name == nameof(IMqttService.PublishAsync)) == 2);
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 3000)
    {
        var waited = 0;
        while (!condition())
        {
            if (waited > timeoutMs) throw new TimeoutException();
            await Task.Delay(10);
            waited += 10;
        }
    }

    [Fact]
    public void DefaultInterval_IsTheSharedClientLimit_OrTheRelaysIfLonger()
    {
        var queue = new OutboundQueue(_mqtt.Object);
        Assert.Equal(RelayProtocol.ClientSendInterval, queue.Interval);
        _mqtt.SetupGet(m => m.MinPublishInterval).Returns(TimeSpan.FromSeconds(1)); // the relay's own (looser) limit
        Assert.Equal(RelayProtocol.ClientSendInterval, queue.Interval);
        _mqtt.SetupGet(m => m.MinPublishInterval).Returns(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(10), queue.Interval);
    }

    [Fact]
    public async Task FirstSendGoesRightAway_TheRestArePacedInOrder()
    {
        var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(300));
        var a = Text("a"); var b = Text("b"); var c = Text("c");

        queue.Enqueue(a, OutboundKind.Text);
        queue.Enqueue(b, OutboundKind.Text);
        queue.Enqueue(c, OutboundKind.Text);

        Assert.Equal([a.Packet.Id], Sent());
        Assert.False(queue.IsQueued(a.Packet.Id));
        Assert.True(queue.IsQueued(b.Packet.Id));
        Assert.True(queue.IsQueued(c.Packet.Id));

        await Until(() => Sent().Count == 3);
        Assert.Equal([a.Packet.Id, b.Packet.Id, c.Packet.Id], Sent());
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task AWaitingPosition_IsReplacedByANewerOne_TextsAreNot()
    {
        var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));
        var first = Text("first");
        var p1 = Pos(40.1); var t = Text("keep"); var p2 = Pos(40.2);

        queue.Enqueue(first, OutboundKind.Text); // goes now; the rest wait
        queue.Enqueue(p1, OutboundKind.Position);
        queue.Enqueue(t, OutboundKind.Text);
        queue.Enqueue(p2, OutboundKind.Position);

        Assert.False(queue.IsQueued(p1.Packet.Id));
        await Until(() => Sent().Count == 3);
        Assert.Equal([first.Packet.Id, p2.Packet.Id, t.Packet.Id], Sent()); // p2 took p1's place in line
    }

    [Fact]
    public async Task ALocationSharesPosition_NeverReplacesAChannelPosition_NorTheOtherWayRound_ButASecondShareToThePeerDoes_AndGivingItUpIsSilent()
    {
        var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));
        var first = Text("first");
        var channel = Pos(40.1); var share1 = Pos(41.1); var share2 = Pos(41.2); var other = Pos(42.1);

        queue.Enqueue(first, OutboundKind.Text); // goes now; the rest wait
        queue.Enqueue(channel, OutboundKind.Position);
        queue.Enqueue(share1, OutboundKind.PositionShare, slot: 7);
        queue.Enqueue(other, OutboundKind.PositionShare, slot: 8);
        queue.Enqueue(share2, OutboundKind.PositionShare, slot: 7);

        Assert.True(queue.IsQueued(channel.Packet.Id));
        Assert.False(queue.IsQueued(share1.Packet.Id)); // replaced by the newer share to the same peer
        await Until(() => Sent().Count == 4);
        Assert.Equal([first.Packet.Id, channel.Packet.Id, share2.Packet.Id, other.Packet.Id], Sent());
    }

    [Fact]
    public async Task APositionShareGivenUp_RaisesNoFailure_ButItsTextDoes()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, _ => false);
        var share = Pos(40.1); var text = Text("share text");

        queue.Enqueue(share, OutboundKind.PositionShare, slot: 7);
        queue.Enqueue(text, OutboundKind.Text);
        await Until(() => queue.Count == 0);

        Assert.False(queue.IsFailed(share.Packet.Id));
        Assert.True(queue.IsFailed(text.Packet.Id));
    }

    [Fact]
    public async Task OnSent_NamesTheKindOfEachPacketOnceItWasHandedToTheRelay_NeverOneGivenUp()
    {
        var kinds = new List<OutboundKind>();
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);
        queue.OnSent += (k, _) => { lock (kinds) kinds.Add(k); throw new InvalidOperationException("a bad handler must not stop the queue"); };

        queue.Enqueue(Pos(40.1), OutboundKind.Position);
        queue.Enqueue(Text("t"), OutboundKind.Text);
        queue.Enqueue(Pos(40.2), OutboundKind.PositionReply);
        await Until(() => { lock (kinds) return kinds.Count == 3; });
        Assert.Equal([OutboundKind.Position, OutboundKind.Text, OutboundKind.PositionReply], kinds);

        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("rejected"));
        queue.Enqueue(Pos(40.3), OutboundKind.Position);
        await Until(() => queue.Count == 0);
        await Task.Delay(50);
        Assert.Equal(3, kinds.Count); // a rejected packet never pulses
    }

    private MeshPublish PositionRequest(uint to) => MeshPacketCodec.BuildChannelPacket("US", _me, _chan, MeshPacketCodec.PositionRequestData(DateTimeOffset.UtcNow), to);

    [Fact]
    public async Task APositionRequest_HasItsOwnSlotPerNode_SoBroadcastsAndRepliesNeverReplaceIt()
    {
        var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));
        var first = Text("first");
        var requestA1 = PositionRequest(10);
        var broadcast1 = Pos(40.1);
        var requestA2 = PositionRequest(10); // a second request to the same node
        var requestB = PositionRequest(11);
        var broadcast2 = Pos(40.2);          // replaces the broadcast, not a request

        queue.Enqueue(first, OutboundKind.Text); // goes now; the rest wait
        queue.Enqueue(requestA1, OutboundKind.PositionRequest, 10);
        queue.Enqueue(broadcast1, OutboundKind.Position);
        queue.Enqueue(requestA2, OutboundKind.PositionRequest, 10);
        queue.Enqueue(requestB, OutboundKind.PositionRequest, 11);
        queue.Enqueue(broadcast2, OutboundKind.Position);

        Assert.False(queue.IsQueued(requestA1.Packet.Id)); // replaced by the newer request to node 10
        Assert.False(queue.IsQueued(broadcast1.Packet.Id));
        await Until(() => Sent().Count == 4);
        Assert.Equal([first.Packet.Id, requestA2.Packet.Id, broadcast2.Packet.Id, requestB.Packet.Id], Sent());
    }

    [Fact]
    public async Task ANodeInfoReply_IsNotReplacedByOurBroadcastAnnounce_AndTheOtherWayRound()
    {
        var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));
        MeshPublish Info() => MeshPacketCodec.BuildChannelPacket("US", _me, _chan, MeshPacketCodec.NodeInfoData(_me));
        var first = Text("first");
        var reply = Info(); var announce = Info();

        queue.Enqueue(first, OutboundKind.Text);
        queue.Enqueue(reply, OutboundKind.NodeInfoReply);
        queue.Enqueue(announce, OutboundKind.NodeInfo);

        Assert.True(queue.IsQueued(reply.Packet.Id));
        Assert.True(queue.IsQueued(announce.Packet.Id));
        await Until(() => Sent().Count == 3);
        Assert.Equal([first.Packet.Id, reply.Packet.Id, announce.Packet.Id], Sent());
    }

    [Fact]
    public async Task WhileTheRelayIsUnreachable_PacketsWait_ThenGoOutInOrder()
    {
        var connected = false;
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                if (!connected) throw new InvalidOperationException("MQTT client is not connected.");
                lock (_sent) _sent.Add(MeshPacketCodec.TryDecode(payload, [_chan], null, _ => null)!.Packet.Id);
                return Task.CompletedTask;
            });
        var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);
        var a = Text("a"); var b = Text("b");

        queue.Enqueue(a, OutboundKind.Text);
        queue.Enqueue(b, OutboundKind.Text);
        Assert.Equal(2, queue.Count);
        Assert.True(queue.IsQueued(a.Packet.Id));

        connected = true;
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);

        await Until(() => Sent().Count == 2);
        Assert.Equal([a.Packet.Id, b.Packet.Id], Sent());
    }

    [Fact]
    public void Enqueue_PacketTheRelayCouldNeverTake_ThrowsToTheCaller()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);
        var bad = Text("hi") with { Topic = "other/topic" };

        Assert.Throws<ArgumentException>(() => queue.Enqueue(bad, OutboundKind.Text));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task RejectedByTheRelay_IsGivenUp_MarkedFailed_AndTheNextOneStillGoes()
    {
        var bad = Text("rejected");
        var good = Text("fine");
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                var id = MeshPacketCodec.TryDecode(payload, [_chan], null, _ => null)!.Packet.Id;
                if (id == bad.Packet.Id) throw new ArgumentException("invalid");
                lock (_sent) _sent.Add(id);
                return Task.CompletedTask;
            });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        queue.Enqueue(bad, OutboundKind.Text);
        queue.Enqueue(good, OutboundKind.Text);
        await Until(() => Sent().Contains(good.Packet.Id));

        Assert.True(queue.IsFailed(bad.Packet.Id));
        Assert.False(queue.IsQueued(bad.Packet.Id));
        Assert.False(queue.IsFailed(good.Packet.Id));
    }

    [Fact]
    public async Task FailingWhileConnected_IsRetriedWithAPause_ThenGivenUp()
    {
        var attempts = 0;
        var bad = Text("too big");
        var good = Text("next");
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                var id = MeshPacketCodec.TryDecode(payload, [_chan], null, _ => null)!.Packet.Id;
                if (id == bad.Packet.Id) { Interlocked.Increment(ref attempts); throw new InvalidOperationException("packet too large"); }
                lock (_sent) _sent.Add(id);
                return Task.CompletedTask;
            });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.FromMilliseconds(30) };
        var started = Environment.TickCount64;

        queue.Enqueue(bad, OutboundKind.Text);
        queue.Enqueue(good, OutboundKind.Text);
        await Until(() => Sent().Contains(good.Packet.Id));

        Assert.Equal(OutboundQueue.MaxConnectedFailures, attempts);  // a bounded number of tries, not a tight loop
        Assert.True(Environment.TickCount64 - started >= 4 * 30 - 5); // paused between them
        Assert.True(queue.IsFailed(bad.Packet.Id));
    }

    private OutboundQueue Unconfirmed(List<byte[]> tries, Func<int, bool> confirmed, Func<DateTime>? clock = null)
    {
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                if (!_mqtt.Object.IsConnected) throw new InvalidOperationException("MQTT client is not connected.");
                lock (tries) tries.Add(payload);
                return confirmed(tries.Count) ? Task.CompletedTask : Task.FromException(new PublishUnconfirmedException("link failed"));
            });
        return new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.FromMilliseconds(1), Clock = clock ?? (() => DateTime.UtcNow) };
    }

    [Fact]
    public async Task AnUnconfirmedPacket_GoesAgainWithTheSameBytes_AndStaysQueuedMeanwhile()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = new List<byte[]>();
        var kept = true;
        OutboundQueue queue = null!;
        var msg = Text("spotty");
        queue = Unconfirmed(tries, n => { if (queue is not null) kept &= queue.IsQueued(msg.Packet.Id); return n == OutboundQueue.MaxTries; });

        queue.Enqueue(msg, OutboundKind.Text);
        await Until(() => queue.Count == 0);

        Assert.True(kept);
        Assert.False(queue.IsFailed(msg.Packet.Id));
        Assert.Equal(OutboundQueue.MaxTries, tries.Count);
        Assert.All(tries, t => Assert.Equal(msg.Payload, t));
    }

    [Fact]
    public async Task AfterThreeUnconfirmedTries_ATextIsFailedAndKeptForResend_APositionGoesSilently_AndTheNextIsTried()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, n => n > 2 * OutboundQueue.MaxTries);
        var text = Text("lost"); var pos = Pos(40.1); var next = Text("next");

        queue.Enqueue(text, OutboundKind.Text);
        queue.Enqueue(pos, OutboundKind.Position);
        queue.Enqueue(next, OutboundKind.Text);
        await Until(() => queue.Count == 0);

        Assert.Equal(2 * OutboundQueue.MaxTries + 1, tries.Count);
        Assert.True(queue.IsFailed(text.Packet.Id));
        Assert.Same(text, queue.Unconfirmed(text.Packet.Id));
        Assert.False(queue.IsFailed(pos.Packet.Id));
        Assert.False(queue.IsFailed(next.Packet.Id));
        Assert.True(queue.ForgetFailed(text.Packet.Id));
        Assert.False(queue.IsFailed(text.Packet.Id));
    }

    [Theory]
    [InlineData(OutboundKind.NodeInfo)]
    [InlineData(OutboundKind.Waypoint)]
    public async Task OurStateIsNeverGivenUp_ItLetsTheOthersGoFirst_AndOutlastsALongOutage(OutboundKind kind)
    {
        var now = DateTime.UtcNow;
        var connected = true;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, n => { if (n == 1) { connected = false; now += TimeSpan.FromHours(1); } return n > OutboundQueue.MaxTries; }, () => now);
        var state = Text("state"); var text = Text("text");
        queue.Enqueue(state, kind, 7);
        queue.Enqueue(text, OutboundKind.Text);
        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Until(() => queue.Count == 0);

        // Still first after the outage; after three tries the text goes ahead, then the state.
        Assert.Equal([state.Payload, state.Payload, state.Payload, text.Payload, state.Payload], tries);
    }

    [Fact]
    public async Task AnUnconfirmedPosition_GivesWayToANewerOneThatCameInMeanwhile()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = new List<byte[]>();
        var inFlight = new TaskCompletionSource();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) => { tries.Add(payload); return tries.Count == 1 ? inFlight.Task : Task.CompletedTask; });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.FromMilliseconds(20) };
        var a = Pos(40.1); var b = Pos(40.2); var c = Pos(40.3);

        queue.Enqueue(a, OutboundKind.Position);
        queue.Enqueue(b, OutboundKind.Position);
        inFlight.SetException(new PublishUnconfirmedException("silence"));
        queue.Enqueue(c, OutboundKind.Position);
        await Until(() => queue.Count == 0);

        Assert.Equal([a.Payload, c.Payload], tries); // never an older one after a newer one
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APacketTheRelayShowsItHas_IsDone_WhetherInFlightOrWaiting(bool whileInFlight)
    {
        var connected = true;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        var inFlight = new TaskCompletionSource();
        var calls = 0;
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => connected ? ++calls == 1 ? inFlight.Task : Task.CompletedTask : throw new InvalidOperationException("MQTT client is not connected."));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.FromMilliseconds(1) };
        var msg = Text("arrived");
        queue.Enqueue(msg, OutboundKind.Text);

        if (whileInFlight) Assert.True(queue.MarkArrived(msg.Packet.Id));
        connected = false;
        inFlight.SetException(new PublishUnconfirmedException("silence"));
        if (!whileInFlight) { await Until(() => queue.IsQueued(msg.Packet.Id)); Assert.True(queue.MarkArrived(msg.Packet.Id)); }

        Assert.False(queue.IsQueued(msg.Packet.Id));
        Assert.False(queue.MarkArrived(msg.Packet.Id));
        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Until(() => queue.Count == 0);
        Assert.Equal(1, calls);
        Assert.False(queue.IsFailed(msg.Packet.Id));
    }

    [Fact]
    public async Task APacketTriedOnce_IsGivenUpAfterThirtySeconds_WithoutAConnection_OneNeverTriedWaits()
    {
        var now = DateTime.UtcNow;
        var connected = true;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, n => { if (n == 1) connected = false; return n > 1; }, () => now);
        var tried = Text("went into a dead link"); var waiting = Text("written while offline");

        queue.Enqueue(tried, OutboundKind.Text);
        queue.Enqueue(waiting, OutboundKind.Text);
        Assert.True(queue.IsQueued(tried.Packet.Id));
        now += TimeSpan.FromMinutes(40); // the phone slept
        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Until(() => queue.Count == 0);

        Assert.True(queue.IsFailed(tried.Packet.Id)); // never sent late by surprise
        Assert.False(queue.IsFailed(waiting.Packet.Id));
        Assert.Equal(waiting.Payload, tries[^1]);
        Assert.Equal(2, tries.Count);
    }

    [Fact]
    public async Task TheGiveUpTimeRuns_EvenWhileNothingReconnects()
    {
        var connected = true;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, _ => { connected = false; return false; });
        queue.GiveUpAfter = TimeSpan.FromMilliseconds(200);
        var msg = Text("gone");
        queue.Enqueue(msg, OutboundKind.Text);
        // Given up about 0.2 s in; the bound only needs to stay under the 5 s reconnect poll, which would also end it.
        await Until(() => queue.IsFailed(msg.Packet.Id), 4500);
        Assert.Single(tries);
    }

    [Fact]
    public async Task APacketWithAMaxAge_IsDroppedWhenTheRelayComesBackTooLate_AndTheRestStillGoes()
    {
        var now = DateTime.UtcNow;
        var connected = false;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                if (!connected) throw new InvalidOperationException("MQTT client is not connected.");
                lock (_sent) _sent.Add(MeshPacketCodec.TryDecode(payload, [_chan], null, _ => null)!.Packet.Id);
                return Task.CompletedTask;
            });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { Clock = () => now };
        var late = Text("late"); var fresh = Text("fresh"); var text = Text("text");

        queue.Enqueue(late, OutboundKind.Ack, 1, TimeSpan.FromMinutes(5));
        queue.Enqueue(fresh, OutboundKind.Ack, 2, TimeSpan.FromMinutes(10));
        queue.Enqueue(text, OutboundKind.Text);
        Assert.Equal(2, queue.CountOf(OutboundKind.Ack));
        now += TimeSpan.FromMinutes(6);
        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);

        await Until(() => queue.Count == 0);
        Assert.Equal([fresh.Packet.Id, text.Packet.Id], Sent());
        Assert.False(queue.IsFailed(late.Packet.Id));
    }

    [Fact]
    public async Task FailuresWhileDisconnected_NeverGiveUp()
    {
        var connected = false;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                if (!connected) throw new InvalidOperationException("MQTT client is not connected.");
                lock (_sent) _sent.Add(MeshPacketCodec.TryDecode(payload, [_chan], null, _ => null)!.Packet.Id);
                return Task.CompletedTask;
            });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.Zero };
        var msg = Text("later");

        queue.Enqueue(msg, OutboundKind.Text);
        await Task.Delay(100);
        Assert.True(queue.IsQueued(msg.Packet.Id));

        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Until(() => Sent().Contains(msg.Packet.Id));
        Assert.False(queue.IsFailed(msg.Packet.Id));
    }

    // ---- A refused Broadcast ----

    /// <summary>
    /// Given up at once, whatever kind it is, with the reason. The relay's no means that nobody has it, however often it was tried before; our
    /// own gate's no, after a try that was never confirmed, does not: then it counts as unconfirmed, and nothing may go in its place.
    /// </summary>
    [Theory]
    [InlineData(true, 0, BroadcastRefusal.Unchecked, false)]
    [InlineData(true, 2, BroadcastRefusal.Unchecked, false)]
    [InlineData(false, 0, BroadcastRefusal.NotApproved, false)]
    [InlineData(false, 2, BroadcastRefusal.None, true)]
    public async Task ARefusedBroadcast_IsGivenUpAtOnce_WithItsReason(bool byRelay, int unconfirmedBefore, BroadcastRefusal told, bool mayHaveIt)
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = 0;
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException(Interlocked.Increment(ref tries) <= unconfirmedBefore ? new PublishUnconfirmedException("silence")
                : new BroadcastRefusedException(byRelay ? BroadcastRefusal.Unchecked : BroadcastRefusal.NotApproved, byRelay)));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.FromMilliseconds(1) };
        var givenUp = new List<(OutboundKind, uint, BroadcastRefusal, bool)>();
        queue.OnGivenUp += (kind, id, refusal) => givenUp.Add((kind, id, refusal, queue.IsFailed(id)));
        var text = Text("hello");

        queue.Enqueue(text, OutboundKind.Text);
        await Until(() => queue.Count == 0);

        Assert.Equal(unconfirmedBefore + 1, tries);
        Assert.Equal([(OutboundKind.Text, text.Packet.Id, told, true)], givenUp); // failed already when it is told, so it never looks sent
        Assert.Equal(mayHaveIt, queue.Unconfirmed(text.Packet.Id) is not null);
    }

    [Theory]
    [InlineData(OutboundKind.NodeInfo)] // never given up for silence, but for a no
    [InlineData(OutboundKind.Waypoint)]
    [InlineData(OutboundKind.Position)]
    [InlineData(OutboundKind.Ack)]
    public async Task AnyOtherKind_IsToldToo_AndIsNoFailure(OutboundKind kind)
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException(new BroadcastRefusedException(BroadcastRefusal.NotApproved, byRelay: true)));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);
        var givenUp = new List<(OutboundKind, uint, BroadcastRefusal)>();
        queue.OnGivenUp += (k, id, refusal) => givenUp.Add((k, id, refusal));
        var packet = Pos(1);
        queue.Enqueue(packet, kind);
        await Until(() => queue.Count == 0);
        Assert.Equal([(kind, packet.Packet.Id, BroadcastRefusal.NotApproved)], givenUp);
        Assert.False(queue.IsFailed(packet.Packet.Id));
    }
}
