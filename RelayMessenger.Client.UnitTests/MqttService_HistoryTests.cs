using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using MQTTnet.Packets;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// What the history sync needs from the MQTT service (docs/history-sync-plan.md §4 connect step 2, §6): "connected"
/// means subscribed, history is acknowledged after handling, and the relay's tags are passed on.
/// </summary>
public class MqttService_HistoryTests : IAsyncDisposable
{
    private const string Topic = "msh/US/2/e/#";

    private readonly Mock<IMqttClient> _client = new();
    private readonly MqttService _service;
    private volatile bool _linkUp;
    private volatile TaskCompletionSource<bool>? _suback; // when set, SubscribeAsync waits for it (the SUBACK)
    private int _subscribeCalls;
    private MqttClientConnectResult _connack = new();

    public MqttService_HistoryTests()
    {
        _client.SetupGet(c => c.IsConnected).Returns(() => _linkUp);
        _client.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => { _linkUp = true; return Task.FromResult(_connack); });
        _client.Setup(c => c.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>()))
            .Returns<MqttClientSubscribeOptions, CancellationToken>(async (_, _) =>
            {
                Interlocked.Increment(ref _subscribeCalls);
                if (_suback is { } gate) await gate.Task;
                return null!;
            });
        _service = new MqttService(() => _client.Object, "ws://x/msh", "US", NullLogger<MqttService>.Instance, MqttServiceTestKit.Identity())
        {
            MinReconnectDelay = TimeSpan.FromHours(1),
            MaxReconnectDelay = TimeSpan.FromHours(1),
        };
    }

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private static async Task Eventually(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "Timed out waiting.");
            await Task.Delay(10);
        }
    }

    private static ReadOnlyMemory<byte> Utf8(string v) => Encoding.UTF8.GetBytes(v);

    private static MqttApplicationMessageReceivedEventArgs Incoming(Func<Task> acknowledge, bool replayed, string? hole = null)
    {
        var b = new MqttApplicationMessageBuilder().WithTopic("msh/US/2/e/LongFast/!1").WithPayload(new byte[] { 1 });
        if (replayed) b = b.WithUserProperty(RelayProtocol.ReplayFlagProperty, Utf8("1"));
        if (hole is not null) b = b.WithUserProperty(RelayProtocol.HoleProperty, Utf8(hole));
        return new MqttApplicationMessageReceivedEventArgs("c", b.Build(), new MqttPublishPacket(), (_, _) => acknowledge());
    }

    // ---- "Connected" means subscribed ----

    [Fact]
    public async Task FirstConnect_IsNotConnected_UntilTheSubscribeIsAcknowledged()
    {
        _suback = null;
        var topicsAsked = _service.SubscribeAsync(Topic); // asked for before connecting; the connect applies it
        await topicsAsked;
        var statuses = new List<bool>();
        _service.OnConnectionStatusChanged += statuses.Add;
        var before = _subscribeCalls;
        var gate = _suback = new TaskCompletionSource<bool>();

        var connect = _service.ConnectAsync();
        await Eventually(() => _subscribeCalls > before); // the connect's own subscribe, now waiting for its SUBACK
        await Task.Delay(50);

        Assert.True(_client.Object.IsConnected, "the socket is up");
        Assert.False(_service.IsConnected);
        Assert.DoesNotContain(true, statuses);
        Assert.False(connect.IsCompleted);

        gate.SetResult(true); // the SUBACK
        await connect;

        Assert.True(_service.IsConnected);
        Assert.Single(statuses, s => s);
        Assert.False(_service.IsConnecting);
    }

    [Fact]
    public async Task FirstConnect_AnnouncesConnectedOnce()
    {
        var statuses = new List<bool>();
        _service.OnConnectionStatusChanged += statuses.Add;

        await _service.ConnectAsync();

        Assert.True(_service.IsConnected);
        Assert.Single(statuses, s => s);
    }

    [Fact]
    public async Task Reconnect_IsNotConnected_UntilItHasResubscribed()
    {
        await _service.SubscribeAsync(Topic);
        await _service.ConnectAsync();
        Assert.True(_service.IsConnected);

        _linkUp = false;
        await _service.HandleDisconnectedAsync(new MqttClientDisconnectedEventArgs(true, null, MqttClientDisconnectReason.NormalDisconnection, null, null, null));
        Assert.False(_service.IsConnected);

        // The next CONNACK arrives without ConnectAsync (a link the service did not start itself).
        var statuses = new List<bool>();
        _service.OnConnectionStatusChanged += statuses.Add;
        var before = _subscribeCalls;
        var gate = _suback = new TaskCompletionSource<bool>();
        _linkUp = true;
        var connected = _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult()));
        await Eventually(() => _subscribeCalls > before);
        await Task.Delay(50);

        Assert.False(_service.IsConnected);
        Assert.DoesNotContain(true, statuses);

        gate.SetResult(true);
        await connected;

        Assert.True(_service.IsConnected);
        Assert.Single(statuses, s => s);
    }

    [Fact]
    public async Task Subscribing_IsNeverBlockedByTheFlag()
    {
        // Before "connected", the connect's own subscribe goes through; so does a topic asked for later.
        var gate = _suback = new TaskCompletionSource<bool>();
        var connect = _service.ConnectAsync();
        await Eventually(() => _linkUp);
        var extra = _service.SubscribeAsync("msh/US/2/e/Extra"); // goes to the client, which waits for its SUBACK like the rest
        await Eventually(() => _subscribeCalls >= 1);
        gate.SetResult(true);
        await extra;
        await connect;
        Assert.True(_service.IsConnected);
    }

    // ---- Acknowledge after handling ----

    [Fact]
    public async Task ReplayedMessage_IsAcknowledgedOnlyAfterHandled_AndOnlyOnce()
    {
        var acks = 0;
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;
        var args = Incoming(() => { acks++; return Task.CompletedTask; }, replayed: true);

        await _service.HandleIncomingAsync(args);

        Assert.False(args.AutoAcknowledge);
        Assert.NotNull(got);
        Assert.True(got!.Replayed);
        Assert.NotNull(got.Handled);
        Assert.Equal(0, acks);

        await got.MarkHandledAsync();
        await got.MarkHandledAsync();
        await got.Handled!();

        Assert.Equal(1, acks);
    }

    [Fact]
    public async Task ReplayedMessage_RaisesReplayHandledOnce_BeforeItsAcknowledgment()
    {
        var order = new List<string>();
        MeshDelivery? got = null, reported = null;
        _service.RawMessageReceived += d => got = d;
        _service.ReplayHandled += d => { reported = d; order.Add("handled"); };
        var args = Incoming(() => { order.Add("ack"); return Task.CompletedTask; }, replayed: true);

        await _service.HandleIncomingAsync(args);
        Assert.Empty(order); // nothing until the router says so

        await got!.MarkHandledAsync();
        await got.MarkHandledAsync();

        Assert.Equal(["handled", "ack"], order);
        Assert.Same(got, reported);
    }

    [Fact]
    public async Task LiveMessage_NeverRaisesReplayHandled()
    {
        var raised = 0;
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;
        _service.ReplayHandled += _ => raised++;
        await _service.HandleIncomingAsync(Incoming(() => Task.CompletedTask, replayed: false));
        await got!.MarkHandledAsync();
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ReplayedMessage_ConcurrentHandledCalls_AcknowledgeOnce()
    {
        var acks = 0;
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;
        await _service.HandleIncomingAsync(Incoming(() => { Interlocked.Increment(ref acks); return Task.CompletedTask; }, replayed: true));

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => got!.MarkHandledAsync().AsTask())));

        Assert.Equal(1, acks);
    }

    [Fact]
    public async Task LiveMessage_IsUnchanged_AutoAcknowledged_NothingToCall()
    {
        var acks = 0;
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;
        var args = Incoming(() => { acks++; return Task.CompletedTask; }, replayed: false);

        await _service.HandleIncomingAsync(args);

        Assert.True(args.AutoAcknowledge);
        Assert.False(got!.Replayed);
        Assert.Null(got.Handled);
        await got.MarkHandledAsync(); // a no-op
        Assert.Equal(0, acks); // MQTTnet's own auto-acknowledge is not ours to count
    }

    [Fact]
    public async Task Acknowledging_AfterTheClientIsGone_IsSwallowed()
    {
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;
        await _service.HandleIncomingAsync(Incoming(() => throw new InvalidOperationException("not connected"), replayed: true));

        await got!.MarkHandledAsync(); // must not throw
    }

    [Fact]
    public async Task ReplayedMessage_IsAcknowledged_WhenNobodyListens_OrTheListenerThrows()
    {
        var acks = 0;
        await _service.HandleIncomingAsync(Incoming(() => { acks++; return Task.CompletedTask; }, replayed: true)); // no subscriber
        Assert.Equal(1, acks); // the relay's window must not stall

        _service.RawMessageReceived += _ => throw new InvalidOperationException("broken subscriber");
        await _service.HandleIncomingAsync(Incoming(() => { acks++; return Task.CompletedTask; }, replayed: true));
        Assert.Equal(2, acks);
    }

    // ---- The relay's tags ----

    [Theory]
    [InlineData("s1:h2", "s1:h2")]
    [InlineData(null, null)]
    public async Task HoleTag_IsPassedThrough(string? sent, string? expected)
    {
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;

        await _service.HandleIncomingAsync(Incoming(() => Task.CompletedTask, replayed: true, hole: sent));

        Assert.Equal(expected, got!.Hole);
    }

    [Fact]
    public async Task RelayEpoch_IsReadFromTheConnack_NullWhenAbsent()
    {
        Assert.Null(_service.RelayEpochMs);

        await _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult
        {
            UserProperties = [new(RelayProtocol.RelayEpochProperty, Utf8("1700000000123"))],
        }));
        Assert.Equal(1_700_000_000_123, _service.RelayEpochMs);

        await _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult()));
        Assert.Null(_service.RelayEpochMs);
    }
}
