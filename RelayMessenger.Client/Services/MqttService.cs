using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

public interface IMqttService
{
    event Action<bool> OnConnectionStatusChanged;
    /// <summary>
    /// A message on a subscribed topic: topic, payload, the relay's stored time for it (null if absent) and whether it is
    /// replayed history (the relay's <c>relay-replay</c> flag: delivered by a history fetch, not live). Receivers must
    /// never act on replayed packets as if they were new (no answers, never forwarded to a radio).
    /// </summary>
    event Action<string, byte[], DateTime?, bool> RawMessageReceived;
    Task SubscribeAsync(string topic);
    Task ConnectAsync(CancellationToken cancellationToken = default);
    /// <summary>Publishes raw (binary protobuf) bytes to a <c>msh/</c> topic. QoS 0, not retained.</summary>
    Task PublishAsync(string topic, byte[] payload, CancellationToken ct = default);

    bool IsConnected { get; }

    /// <summary>
    /// What the identity check proved at the last connect: one of <see cref="RelayAccess"/>'s values (anonymous until
    /// the relay says otherwise, and again after a disconnect).
    /// </summary>
    string RelayAccess { get; }

    /// <summary>
    /// Publishes a relay request (JSON, <see cref="RelayProtocol.RequestTopic"/>, QoS 0, not retained). Throws when not
    /// connected. Paced together with mesh publishes so the relay's web publish limit is never exceeded.
    /// </summary>
    Task SendRelayRequestAsync(RelayRequest request, CancellationToken ct = default);

    /// <summary>An answer or push from the relay (<see cref="RelayProtocol.ResponseTopic"/>); malformed ones are dropped.</summary>
    event Action<RelayResponse> RelayResponseReceived;

    /// <summary>The shortest average time between publishes the relay accepts from us (its CONNACK); zero if it did not say.</summary>
    TimeSpan MinPublishInterval { get; }

    /// <summary>
    /// The relay's clock minus ours, from its CONNACK (zero until known). Our own messages are stamped in relay time,
    /// so they sort and count against received ones (relay or gateway time) even when this device's clock is off.
    /// </summary>
    TimeSpan RelayClockOffset { get; }

    bool IsConnecting { get; }
    string BrokerUrl { get; }
    string Region { get; }
    DateTime? LastConnectedAtUtc { get; }
    DateTime? LastDisconnectedAtUtc { get; }
}

public sealed class MqttService : IMqttService, IAsyncDisposable
{
    private static readonly TimeSpan MinReconnectDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly IMqttClient _client;
    private readonly string _brokerUrl;
    private readonly string _region;
    private readonly MeshIdentityService _identity;
    private readonly ILogger<MqttService> _logger;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly HashSet<string> _subscriptions = new();

    private Task? _connectTask;
    private Task? _reconnectTask;
    private bool _wantConnected;
    private bool _disposed;
    private bool _isConnecting;

    public event Action<bool>? OnConnectionStatusChanged;
    public event Action<string, byte[], DateTime?, bool>? RawMessageReceived;
    public event Action<RelayResponse>? RelayResponseReceived;

    public string RelayAccess { get; private set; } = RelayMessenger.Shared.RelayAccess.Anonymous;

    public TimeSpan MinPublishInterval { get; private set; }
    public TimeSpan RelayClockOffset { get; private set; }

    /// <summary>The relay cut us off for publishing too fast (MQTT 5 reason 0x96): wait longer before reconnecting.</summary>
    private static readonly TimeSpan RateLimitedReconnectDelay = TimeSpan.FromSeconds(15);
    private bool _rateLimited;

    public bool IsConnected => _client.IsConnected;
    public bool IsConnecting => _isConnecting;
    public string BrokerUrl => _brokerUrl;
    public string Region => _region;
    public DateTime? LastConnectedAtUtc { get; private set; }
    public DateTime? LastDisconnectedAtUtc { get; private set; }

    public MqttService(IMqttClient client, string brokerUrl, string region, ILogger<MqttService> logger, MeshIdentityService identity)
    {
        _client = client;
        _brokerUrl = brokerUrl;
        _region = region;
        _logger = logger;
        _identity = identity;

        _client.ApplicationMessageReceivedAsync += HandleIncomingAsync;
        _client.ConnectedAsync += HandleConnectedAsync;
        _client.DisconnectedAsync += HandleDisconnectedAsync;
        // A new key (regenerate, restore) must be proved to the relay: connect again so the next check uses it.
        _identity.OnIdentityChanged += OnIdentityChanged;
    }

    /// <summary>The public key the current connection proved (the node number follows from it).</summary>
    private byte[]? _connectedKey;

    private async void OnIdentityChanged()
    {
        try
        {
            if (_disposed || !_wantConnected || !_client.IsConnected) return; // an unconnected client reads the new identity on its next connect
            // A rename changes nothing the relay sees (the hello is only the key): keep the connection.
            if (_identity.Current is { } now && _connectedKey is { } proved && now.PublicKey.AsSpan().SequenceEqual(proved)) return;
            await _client.DisconnectAsync().ConfigureAwait(false);
            await ConnectAsync(_disposeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reconnecting after an identity change failed; the reconnect loop will retry");
        }
    }

    private void SetConnecting(bool value)
    {
        if (_isConnecting == value) return;
        _isConnecting = value;
        OnConnectionStatusChanged?.Invoke(IsConnected);
    }

    internal async Task HandleConnectedAsync(MqttClientConnectedEventArgs args)
    {
        _isConnecting = false;
        LastConnectedAtUtc = DateTime.UtcNow;
        // The relay says how fast it lets us publish (RelayProtocol); the OutboundQueue never goes faster.
        var intervalMs = ReadLong(args.ConnectResult?.UserProperties, RelayProtocol.RateIntervalProperty);
        MinPublishInterval = intervalMs is > 0 ? TimeSpan.FromMilliseconds(intervalMs.Value) : TimeSpan.Zero;
        var burst = ReadLong(args.ConnectResult?.UserProperties, RelayProtocol.RateBurstProperty);
        _publishBurst = burst is > 0 ? (int)Math.Min(burst.Value, 100) : RelayProtocol.WebClientBurst;
        lock (_bucketGate) { _tokens = PublishBucketCapacity; _bucketTicks = Environment.TickCount64; }
        var access = args.ConnectResult?.UserProperties?.FirstOrDefault(p => p.Name == RelayProtocol.AccessProperty)?.ReadValueAsString();
        RelayAccess = access is RelayMessenger.Shared.RelayAccess.Admin or RelayMessenger.Shared.RelayAccess.Approved ? access : RelayMessenger.Shared.RelayAccess.Anonymous;
        _rateLimited = false;
        if (ReadLong(args.ConnectResult?.UserProperties, RelayProtocol.ServerTimeProperty) is { } relayNowMs)
            RelayClockOffset = DateTimeOffset.FromUnixTimeMilliseconds(relayNowMs).UtcDateTime - DateTime.UtcNow;

        // The initial ConnectAsync subscribes itself; this covers reconnects.
        Task? initial;
        lock (_gate) { initial = _connectTask; }
        if (initial is null)
        {
            try { await SubscribeAllAsync(_disposeCts.Token).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to restore MQTT subscriptions"); }
        }
        OnConnectionStatusChanged?.Invoke(true);
    }

    internal Task HandleDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        _isConnecting = false;
        RelayAccess = RelayMessenger.Shared.RelayAccess.Anonymous;
        LastDisconnectedAtUtc = DateTime.UtcNow;
        _rateLimited = args?.Reason == MqttClientDisconnectReason.MessageRateTooHigh;
        if (_rateLimited) _logger.LogWarning("The relay disconnected us for publishing too fast; reconnecting in {Delay}.", RateLimitedReconnectDelay);
        OnConnectionStatusChanged?.Invoke(false);
        StartReconnectLoop();
        return Task.CompletedTask;
    }

    private static long? ReadLong(IEnumerable<MQTTnet.Packets.MqttUserProperty>? properties, string name)
        => long.TryParse(properties?.FirstOrDefault(p => p.Name == name)?.ReadValueAsString(), out var v) ? v : null;

    internal Task HandleIncomingAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var message = args.ApplicationMessage;
        var topic = message.Topic;
        if (topic == RelayProtocol.ResponseTopic)
        {
            var response = RelayJson.Deserialize<RelayResponse>(System.Buffers.BuffersExtensions.ToArray(message.Payload));
            if (response is null)
            {
                _logger.LogDebug("Ignored a malformed relay response");
                return Task.CompletedTask;
            }
            try { RelayResponseReceived?.Invoke(response); }
            catch (Exception ex) { _logger.LogError(ex, "RelayResponseReceived handler failed"); }
            return Task.CompletedTask;
        }

        var relayMs = ReadLong(message.UserProperties, RelayProtocol.RelayTimeProperty);
        var replayed = ReadLong(message.UserProperties, RelayProtocol.ReplayFlagProperty) == 1;
        var payload = System.Buffers.BuffersExtensions.ToArray(message.Payload);
        DateTime? relayTime = relayMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;
        try
        {
            RawMessageReceived?.Invoke(topic, payload, relayTime, replayed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RawMessageReceived handler failed for {Topic}", topic);
        }
        return Task.CompletedTask;
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            _wantConnected = true;
            if (_client.IsConnected) return Task.CompletedTask;
            if (_connectTask is not null) return _connectTask;
            var task = ConnectCoreAsync(cancellationToken);
            if (!task.IsCompleted) _connectTask = task;
            return task;
        }
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        SetConnecting(true);
        try
        {
            // The identity check runs inside the connect (RelayAuthHandler): the relay knows who we are before CONNACK.
            // The client id is fixed per connect because the proof is bound to it.
            var identity = await _identity.GetAsync(cancellationToken).ConfigureAwait(false);
            var clientId = "web-" + Guid.NewGuid().ToString("N")[..16];
            var builder = new MqttClientOptionsBuilder()
                .WithWebSocketServer(o => o.WithUri(_brokerUrl))
                .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500) // user properties need MQTT 5
                .WithCleanSession(true);
            RelayAuthHandler.Apply(builder, identity.PrivateKey, identity.PublicKey, clientId);
            await _client.ConnectAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            _connectedKey = identity.PublicKey;
            await SubscribeAllAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            StartReconnectLoop();
            throw;
        }
        finally
        {
            lock (_gate) { _connectTask = null; }
            SetConnecting(false);
        }
    }

    private async Task SubscribeAllAsync(CancellationToken ct)
    {
        string[] topics;
        lock (_gate) { topics = _subscriptions.ToArray(); }
        foreach (var topic in topics)
        {
            await _client.SubscribeAsync(NewSubscribeOptions(topic), ct).ConfigureAwait(false);
        }
    }

    private static MqttClientSubscribeOptions NewSubscribeOptions(string topic)
        => new()
        {
            TopicFilters = [new MqttTopicFilter { Topic = topic, QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce, NoLocal = true }]
        };

    private void StartReconnectLoop()
    {
        lock (_gate)
        {
            if (_disposed || !_wantConnected || _reconnectTask is { IsCompleted: false }) return;
            _reconnectTask = Task.Run(() => ReconnectLoopAsync(_disposeCts.Token));
        }
    }

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        var delay = _rateLimited ? RateLimitedReconnectDelay : MinReconnectDelay;
        try
        {
            while (!ct.IsCancellationRequested && !_client.IsConnected)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                try
                {
                    Task connect;
                    lock (_gate) { connect = _connectTask ?? Task.CompletedTask; }
                    await connect.ConfigureAwait(false);
                    if (_client.IsConnected) break;
                    await ConnectAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "MQTT reconnect failed; retrying in {Delay}", delay);
                }
                delay = TimeSpan.FromTicks(Math.Min(MaxReconnectDelay.Ticks, delay.Ticks * 2));
            }
        }
        catch (OperationCanceledException)
        {
            // disposing
        }
    }

    public async Task SubscribeAsync(string topic)
    {
        bool added;
        lock (_gate) { added = _subscriptions.Add(topic); }
        if (!added) return;

        try
        {
            await _client.SubscribeAsync(NewSubscribeOptions(topic)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Kept in memory; it is applied again when the connection (re)establishes.
            _logger.LogWarning(ex, "Subscribe to {Topic} deferred until connected", topic);
        }
    }

    public async Task PublishAsync(string topic, byte[] payload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(topic);
        ArgumentNullException.ThrowIfNull(payload);
        if (!topic.StartsWith("msh/", StringComparison.Ordinal))
            throw new ArgumentException("Topic must be within the msh/ namespace.", nameof(topic));
        if (!_client.IsConnected)
            throw new InvalidOperationException("MQTT client is not connected.");

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .WithRetainFlag(false)
            .Build();
        await TakePublishTokenAsync(ct).ConfigureAwait(false);
        await _client.PublishAsync(message, ct).ConfigureAwait(false);
    }

    public async Task SendRelayRequestAsync(RelayRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_client.IsConnected)
            throw new InvalidOperationException("MQTT client is not connected.");
        var payload = RelayJson.Serialize(request);
        if (payload.Length > RelayProtocol.MaxRequestBytes)
            throw new ArgumentException("Relay request is too large.", nameof(request));

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(RelayProtocol.RequestTopic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .WithRetainFlag(false)
            .Build();
        await TakePublishTokenAsync(ct).ConfigureAwait(false);
        await _client.PublishAsync(message, ct).ConfigureAwait(false);
    }

    // ---- Publish pacing ----
    // The relay lets a web client publish about one message per second with a short burst (RelayProtocol), counting
    // mesh packets and relay requests alike, and disconnects one that goes over. The OutboundQueue already spaces mesh
    // packets; this token bucket sits underneath it so requests (opening a thread = watch + fetch) can use the burst
    // but the two together never exceed the relay's limit. One token is kept in reserve for network jitter.
    private readonly object _bucketGate = new();
    private readonly SemaphoreSlim _bucketTurn = new(1, 1);
    private int _publishBurst = RelayProtocol.WebClientBurst;
    private double _tokens = Math.Max(1, RelayProtocol.WebClientBurst - 1);
    private long _bucketTicks = Environment.TickCount64;

    private int PublishBucketCapacity => Math.Max(1, _publishBurst - 1);

    private TimeSpan PublishInterval => MinPublishInterval > RelayProtocol.ClientSendInterval ? MinPublishInterval : RelayProtocol.ClientSendInterval;

    private async Task TakePublishTokenAsync(CancellationToken ct)
    {
        await _bucketTurn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (_bucketGate)
                {
                    var now = Environment.TickCount64;
                    _tokens = Math.Min(PublishBucketCapacity, _tokens + (now - _bucketTicks) / PublishInterval.TotalMilliseconds);
                    _bucketTicks = now;
                    if (_tokens >= 1) { _tokens -= 1; return; }
                    wait = TimeSpan.FromMilliseconds((1 - _tokens) * PublishInterval.TotalMilliseconds);
                }
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _bucketTurn.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? reconnect;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            reconnect = _reconnectTask;
        }
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        if (reconnect is not null)
        {
            try { await reconnect.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        _client.ApplicationMessageReceivedAsync -= HandleIncomingAsync;
        _client.ConnectedAsync -= HandleConnectedAsync;
        _client.DisconnectedAsync -= HandleDisconnectedAsync;
        _identity.OnIdentityChanged -= OnIdentityChanged;
        try
        {
            if (_client.IsConnected) await _client.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error while disconnecting MQTT client");
        }
        _client.Dispose();
        _disposeCts.Dispose();
    }
}
