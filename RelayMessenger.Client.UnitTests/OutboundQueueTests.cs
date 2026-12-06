using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], CancellationToken>((_, payload, _) =>
            {
                lock (_sent) _sent.Add(MeshPacketCodec.TryDecode(payload, [_chan], null, _ => null)!.Packet.Id);
            })
            .Returns(Task.CompletedTask);
    }

    private MeshPublish Text(string s) => MeshPacketCodec.BuildChannelPacket("US", _me, _chan, MeshPacketCodec.TextData(s));
    private MeshPublish Pos(double lat) => MeshPacketCodec.BuildChannelPacket("US", _me, _chan, MeshPacketCodec.PositionData(lat, -75, null, DateTimeOffset.UtcNow));

    private List<uint> Sent() { lock (_sent) return _sent.ToList(); }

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
    public async Task WhileTheRelayIsUnreachable_PacketsWait_ThenGoOutInOrder()
    {
        var connected = false;
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, payload, _) =>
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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, payload, _) =>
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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, payload, _) =>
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

    [Fact]
    public async Task FailuresWhileDisconnected_NeverGiveUp()
    {
        var connected = false;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, payload, _) =>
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
}
