using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The <c>web/</c> lane of the outbound queue (docs/direct-delivery-plan.md, Sending).</summary>
public class OutboundQueueWebTests
{
    private static readonly byte[] Me = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] You = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();

    private readonly Mock<IMqttService> _mqtt = new();
    private readonly List<uint> _sentWeb = new();
    private readonly List<uint> _sentMesh = new();

    public OutboundQueueWebTests()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.SetupGet(m => m.WebDm).Returns(WebDmStatus.Ready);
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], CancellationToken>((_, payload, _) => { lock (_sentWeb) _sentWeb.Add(payload[0]); })
            .Returns(Task.CompletedTask);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) => { lock (_sentMesh) _sentMesh.Add(payload[0]); })
            .Returns(Task.CompletedTask);
    }

    /// <summary>A message whose first payload byte is its id, so the fakes can tell what went out.</summary>
    private static WebPublish Web(uint id, string kind = WebTopic.Text, byte marker = 0)
        => new(WebTopic.ForMessage(kind, You, Me).Topic, [(byte)id, marker], id);

    private static MeshPublish Mesh(byte id)
        => new("msh/US/2/e/LongFast/!1", [id], new Meshtastic.Protobufs.MeshPacket { Id = id });

    private List<uint> SentWeb() { lock (_sentWeb) return _sentWeb.ToList(); }
    private List<uint> SentMesh() { lock (_sentMesh) return _sentMesh.Select(b => (uint)b).ToList(); }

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
    public async Task AWaitingText_GoesOutBeforeAWaitingMode_AndTextsKeepTheirOrder()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));

        queue.EnqueueWeb(Web(1, WebTopic.NodeInfo), OutboundKind.WebNodeInfo); // goes at once
        queue.EnqueueWeb(Web(2, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);
        queue.EnqueueWeb(Web(3), OutboundKind.WebText);
        queue.EnqueueWeb(Web(4), OutboundKind.WebText);

        await Until(() => SentWeb().Count == 4);
        Assert.Equal<uint>([1, 3, 4, 2], SentWeb());
    }

    [Fact]
    public async Task AWaitingText_ThenMode_ThenAck_GoOutInThatOrder_WhateverOrderTheyWereQueued()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));

        queue.EnqueueWeb(Web(1, WebTopic.NodeInfo), OutboundKind.WebNodeInfo); // goes at once
        queue.EnqueueWeb(Web(2, WebTopic.Ack), OutboundKind.WebAck);
        queue.EnqueueWeb(Web(3, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);
        queue.EnqueueWeb(Web(4, WebTopic.Ack), OutboundKind.WebAck);
        queue.EnqueueWeb(Web(5), OutboundKind.WebText);

        await Until(() => SentWeb().Count == 5);
        Assert.Equal<uint>([1, 5, 3, 2, 4], SentWeb());
    }

    [Fact]
    public async Task AnAckNeverConfirmed_GoesSilently()
    {
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PublishUnconfirmedException("no puback"));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.Zero };

        queue.EnqueueWeb(Web(10, WebTopic.Ack), OutboundKind.WebAck);

        await Until(() => queue.Count == 0);
        Assert.False(queue.IsFailed(10));
    }

    [Fact]
    public async Task AnAckThatWaits_CanBeReplacedByOneWithMoreIds_InItsPlace()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));
        queue.EnqueueWeb(Web(1), OutboundKind.WebText); // goes at once
        queue.EnqueueWeb(Web(2, WebTopic.Ack), OutboundKind.WebAck);
        queue.EnqueueWeb(Web(3, WebTopic.Ack), OutboundKind.WebAck);

        Assert.True(queue.ReplaceWaiting(2, Web(4, WebTopic.Ack)));

        await Until(() => SentWeb().Count == 3);
        Assert.Equal<uint>([1, 4, 3], SentWeb());
    }

    [Fact]
    public async Task TheLanes_DoNotWaitForEachOthersPacing()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromSeconds(30));

        queue.Enqueue(Mesh(1), OutboundKind.Text);
        queue.Enqueue(Mesh(2), OutboundKind.Text); // waits 30 s behind the first
        queue.EnqueueWeb(Web(7), OutboundKind.WebText);

        await Until(() => SentWeb().Count == 1);
        Assert.Equal<uint>([1], SentMesh());
        Assert.True(queue.IsQueued(2));
    }

    [Fact]
    public async Task AWebMessageThatNeverGetsConfirmed_DoesNotHoldUpTheMeshLane()
    {
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, _, ct) => Task.Delay(Timeout.Infinite, ct));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        queue.EnqueueWeb(Web(7), OutboundKind.WebText);
        queue.Enqueue(Mesh(1), OutboundKind.Text);
        queue.Enqueue(Mesh(2), OutboundKind.Text);

        await Until(() => SentMesh().Count == 2);
        Assert.True(queue.IsQueued(7));
    }

    [Fact]
    public async Task TheWebLane_UsesItsOwnBudgetFromTheRelay()
    {
        _mqtt.SetupGet(m => m.MinPublishInterval).Returns(TimeSpan.FromSeconds(1));
        _mqtt.SetupGet(m => m.MinWebPublishInterval).Returns(TimeSpan.FromSeconds(4));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromSeconds(1), queue.Interval);
        Assert.Equal(TimeSpan.FromSeconds(4), queue.WebInterval);

        queue.EnqueueWeb(Web(1), OutboundKind.WebText);
        queue.EnqueueWeb(Web(2), OutboundKind.WebText);
        queue.Enqueue(Mesh(1), OutboundKind.Text);
        queue.Enqueue(Mesh(2), OutboundKind.Text);
        await Until(() => SentMesh().Count == 2, 3000); // the mesh lane's 1 s...
        Assert.Single(SentWeb()); // ...while the web lane still keeps its own 4 s
    }

    [Fact]
    public async Task WithoutAProvenKey_AWebTextIsFailedAtOnce_AndNothingIsPublished()
    {
        _mqtt.SetupGet(m => m.WebDm).Returns(WebDmStatus.Unproven);
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        queue.EnqueueWeb(Web(5), OutboundKind.WebText);

        await Until(() => queue.IsFailed(5));
        Assert.False(queue.IsQueued(5));
        Assert.Null(queue.UnconfirmedWeb(5)); // never tried: the relay has nothing
        _mqtt.Verify(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WithoutAProvenKey_ANodeInfoIsDroppedSilently()
    {
        _mqtt.SetupGet(m => m.WebDm).Returns(WebDmStatus.Unproven);
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        queue.EnqueueWeb(Web(6, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);

        await Until(() => queue.Count == 0);
        Assert.False(queue.IsFailed(6));
        _mqtt.Verify(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhileNotConnected_AWebMessageWaits_AndGoesOnceConnected()
    {
        var connected = false;
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        _mqtt.SetupGet(m => m.WebDm).Returns(() => connected ? WebDmStatus.Ready : WebDmStatus.NotConnected);
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, payload, _) =>
            {
                if (!connected) throw new InvalidOperationException("not ready");
                lock (_sentWeb) _sentWeb.Add(payload[0]);
                return Task.CompletedTask;
            });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        queue.EnqueueWeb(Web(8), OutboundKind.WebText);
        await Task.Delay(100);
        Assert.True(queue.IsQueued(8));
        Assert.False(queue.IsFailed(8));

        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);

        await Until(() => SentWeb().Count == 1);
        Assert.False(queue.IsQueued(8));
    }

    [Fact]
    public async Task AWebTextNeverConfirmed_IsFailedWithItsBytes_ForTheSameBytesToGoAgain()
    {
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PublishUnconfirmedException("no puback"));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.Zero };
        var message = Web(9);

        queue.EnqueueWeb(message, OutboundKind.WebText);

        await Until(() => queue.IsFailed(9));
        Assert.Same(message, queue.UnconfirmedWeb(9));
        Assert.True(queue.ForgetFailed(9));
        Assert.False(queue.IsFailed(9));
    }

    [Fact]
    public async Task ANodeInfoNeverConfirmed_GoesSilently()
    {
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PublishUnconfirmedException("no puback"));
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.Zero };

        queue.EnqueueWeb(Web(10, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);

        await Until(() => queue.Count == 0);
        Assert.False(queue.IsFailed(10));
    }

    [Fact]
    public async Task ReplaceWaiting_SwapsAMessageThatWaitsAndWasNeverTried_InItsPlace()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromMilliseconds(200));
        queue.EnqueueWeb(Web(1), OutboundKind.WebText); // goes at once
        queue.EnqueueWeb(Web(2, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);
        queue.EnqueueWeb(Web(3, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);

        Assert.True(queue.ReplaceWaiting(2, Web(4, WebTopic.NodeInfo)));

        Assert.False(queue.IsQueued(2));
        Assert.True(queue.IsQueued(4));
        await Until(() => SentWeb().Count == 3);
        Assert.Equal<uint>([1, 4, 3], SentWeb());
    }

    [Fact]
    public async Task ReplaceWaiting_IsFalseForAMessageThatIsGone_InFlightOrTried()
    {
        var gate = new TaskCompletionSource();
        var calls = 0;
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, payload, _) =>
            {
                lock (_sentWeb) _sentWeb.Add(payload[0]);
                // The first try fails unconfirmed, then the message stays in flight until released.
                return Interlocked.Increment(ref calls) == 1 ? Task.FromException(new PublishUnconfirmedException("no puback")) : gate.Task;
            });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.Zero };

        queue.EnqueueWeb(Web(1), OutboundKind.WebText);
        await Until(() => Volatile.Read(ref calls) >= 2); // tried once, now in flight again

        Assert.False(queue.ReplaceWaiting(1, Web(2))); // in flight (and tried)
        Assert.False(queue.ReplaceWaiting(99, Web(3))); // gone
        gate.SetResult();
        await Until(() => queue.Count == 0);
        Assert.False(queue.ReplaceWaiting(1, Web(4))); // sent
    }

    [Fact]
    public async Task ReplaceWaiting_IsFalseForATriedMessageThatWaitsAgain()
    {
        var calls = 0;
        var again = new TaskCompletionSource();
        _mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((_, payload, _) =>
            {
                if (payload[0] == 1 && Interlocked.Increment(ref calls) == 1) return Task.FromException(new PublishUnconfirmedException("no puback"));
                return payload[0] == 1 ? again.Task : Task.CompletedTask;
            });
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero) { ConnectedRetryDelay = TimeSpan.Zero };
        queue.EnqueueWeb(Web(1), OutboundKind.WebText);
        await Until(() => Volatile.Read(ref calls) >= 1);
        queue.EnqueueWeb(Web(2, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);

        Assert.True(queue.ReplaceWaiting(2, Web(3, WebTopic.NodeInfo))); // never tried: replaced
        Assert.False(queue.ReplaceWaiting(1, Web(4))); // tried: its bytes must go again
        again.SetResult();
    }

    [Fact]
    public void TheTwoEnqueueMethods_RefuseEachOthersTopics()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero);

        Assert.Throws<ArgumentException>(() => queue.EnqueueWeb(new WebPublish("msh/US/2/e/LongFast/!1", [1], 1), OutboundKind.WebText));
        Assert.Throws<ArgumentException>(() => queue.EnqueueWeb(Web(1), OutboundKind.Text));
        Assert.Throws<ArgumentException>(() => queue.Enqueue(Mesh(1), OutboundKind.WebText));
        Assert.Throws<ArgumentException>(() => queue.Enqueue(new MeshPublish(Web(1).Topic, [1], new Meshtastic.Protobufs.MeshPacket(), MeshPublish.NoHeaders), OutboundKind.Text));
    }

    [Fact]
    public async Task CountAndCountOf_CoverBothLanes()
    {
        using var queue = new OutboundQueue(_mqtt.Object, interval: TimeSpan.FromSeconds(30));
        queue.Enqueue(Mesh(1), OutboundKind.Text);
        queue.Enqueue(Mesh(2), OutboundKind.Text);
        queue.EnqueueWeb(Web(3), OutboundKind.WebText);
        queue.EnqueueWeb(Web(4, WebTopic.NodeInfo), OutboundKind.WebNodeInfo);
        await Until(() => SentWeb().Count == 1 && SentMesh().Count == 1);

        Assert.Equal(2, queue.Count);
        Assert.Equal(1, queue.CountOf(OutboundKind.Text));
        Assert.Equal(1, queue.CountOf(OutboundKind.WebNodeInfo));
        Assert.Equal(0, queue.CountOf(OutboundKind.WebText));
        Assert.True(queue.IsQueued(2));
        Assert.True(queue.IsQueued(4));
    }
}
