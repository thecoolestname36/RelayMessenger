using Moq;
using MQTTnet;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// What the history sync needs from the MQTT service (docs/history-sync-plan.md §4 connect step 2, §6): "connected"
/// means subscribed.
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
        _service = MqttServiceTestKit.Service(() => _client.Object);
        _service.MinReconnectDelay = _service.MaxReconnectDelay = TimeSpan.FromHours(1);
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

}
