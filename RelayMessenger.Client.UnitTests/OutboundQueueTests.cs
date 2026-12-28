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

    /// <summary>User, 2026-12-28: the app sends nothing again by itself. The relay may have the packet, and it would go on the air twice.</summary>
    [Fact]
    public async Task ATextTheRelayDoesNotConfirm_WentOutOnce_AndIsKeptForTheUserToSendAgain()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, n => n > 1);
        var givenUp = new List<GivenUp>();
        queue.OnGivenUp += givenUp.Add;
        var text = Text("spotty"); var next = Text("next");

        queue.Enqueue(text, OutboundKind.Text);
        queue.Enqueue(next, OutboundKind.Text);
        await Until(() => queue.Count == 0);

        Assert.Equal([text.Payload, next.Payload], tries);
        Assert.True(queue.IsFailed(text.Packet.Id));
        Assert.Same(text, queue.Unconfirmed(text.Packet.Id));
        Assert.Equal([new GivenUp(OutboundKind.Text, text.Packet.Id, BroadcastRefusal.None, Unconfirmed: true)], givenUp);
        Assert.False(queue.IsFailed(next.Packet.Id));
        Assert.True(queue.ForgetFailed(text.Packet.Id));
        Assert.False(queue.IsFailed(text.Packet.Id));
    }

    [Theory]
    [InlineData(OutboundKind.Position)]
    [InlineData(OutboundKind.NodeInfo)]
    [InlineData(OutboundKind.NodeInfoReply)]
    [InlineData(OutboundKind.PositionReply)]
    [InlineData(OutboundKind.Waypoint)]
    [InlineData(OutboundKind.Ack)]
    public async Task WhateverElseTheRelayDoesNotConfirm_WentOutOnceToo_AndGoesWithoutAWord(OutboundKind kind)
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, _ => false);
        var givenUp = new List<GivenUp>();
        queue.OnGivenUp += givenUp.Add;
        var packet = Pos(1);
        queue.Enqueue(packet, kind, 7);
        await Until(() => queue.Count == 0);
        Assert.Single(tries);
        Assert.False(queue.IsFailed(packet.Packet.Id));
        Assert.Equal([new GivenUp(kind, packet.Packet.Id, BroadcastRefusal.None, Unconfirmed: true)], givenUp); // a pin says so on the map; a name goes along with the next send
    }

    /// <summary>What was written behind it has never left the app: it waits for a link that works, and goes out for the first time.</summary>
    [Fact]
    public async Task WhatWaitsBehindIt_DoesNotFollowItIntoADeadLink_AndGoesOutOnceConnected()
    {
        var connected = true;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        var tries = new List<byte[]>();
        using var queue = Unconfirmed(tries, n => { if (n == 1) connected = false; return n > 1; });
        var first = Text("went into a dead link"); var second = Text("written after it");

        queue.Enqueue(first, OutboundKind.Text);
        queue.Enqueue(second, OutboundKind.Text);
        await Until(() => queue.IsFailed(first.Packet.Id));
        await Task.Delay(50);
        Assert.Single(tries);
        Assert.True(queue.IsQueued(second.Packet.Id));

        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Until(() => queue.Count == 0);
        Assert.Equal([first.Payload, second.Payload], tries);
        Assert.False(queue.IsFailed(second.Packet.Id));
        Assert.True(queue.IsFailed(first.Packet.Id)); // the connection being back sends nothing again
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
    public async Task APacketTheRelayShowsItHas_IsDone_WhetherInFlightOrUnconfirmed(bool whileInFlight)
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
        if (!whileInFlight) { await Until(() => queue.IsFailed(msg.Packet.Id)); Assert.True(queue.MarkArrived(msg.Packet.Id)); }

        Assert.False(queue.IsQueued(msg.Packet.Id));
        Assert.False(queue.MarkArrived(msg.Packet.Id));
        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Until(() => queue.Count == 0);
        Assert.Equal(1, calls);
        Assert.False(queue.IsFailed(msg.Packet.Id));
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

    /// <summary>Given up at once, whatever kind it is, with the reason: nobody has it, whether the relay said no or our own gate.</summary>
    [Theory]
    [InlineData(true, BroadcastRefusal.Unchecked)]
    [InlineData(false, BroadcastRefusal.NotApproved)]
    public async Task ARefusedBroadcast_IsGivenUpAtOnce_WithItsReason(bool byRelay, BroadcastRefusal reason)
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        var tries = 0;
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => { Interlocked.Increment(ref tries); return Task.FromException(new BroadcastRefusedException(reason, byRelay)); });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);
        var givenUp = new List<(GivenUp, bool)>();
        queue.OnGivenUp += given => givenUp.Add((given, queue.IsFailed(given.Id)));
        var text = Text("hello");

        queue.Enqueue(text, OutboundKind.Text);
        await Until(() => queue.Count == 0);

        Assert.Equal(1, tries);
        Assert.Equal([(new GivenUp(OutboundKind.Text, text.Packet.Id, reason, Unconfirmed: false), true)], givenUp); // failed already when it is told, so it never looks sent
        Assert.Null(queue.Unconfirmed(text.Packet.Id));
    }

    [Theory]
    [InlineData(OutboundKind.NodeInfo)]
    [InlineData(OutboundKind.Waypoint)]
    [InlineData(OutboundKind.Position)]
    [InlineData(OutboundKind.Ack)]
    public async Task AnyOtherKind_IsToldToo_AndIsNoFailure(OutboundKind kind)
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException(new BroadcastRefusedException(BroadcastRefusal.NotApproved, byRelay: true)));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);
        var givenUp = new List<GivenUp>();
        queue.OnGivenUp += givenUp.Add;
        var packet = Pos(1);
        queue.Enqueue(packet, kind);
        await Until(() => queue.Count == 0);
        Assert.Equal([new GivenUp(kind, packet.Packet.Id, BroadcastRefusal.NotApproved, Unconfirmed: false)], givenUp);
        Assert.False(queue.IsFailed(packet.Packet.Id));
    }
}
