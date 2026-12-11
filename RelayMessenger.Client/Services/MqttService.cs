using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// A packet went out (or tried to) and the link failed before the relay confirmed it: the relay may or may not have it. Send
/// the same bytes again once connected; the relay recognizes a packet it already passed on.
/// </summary>
public sealed class PublishUnconfirmedException(string message, Exception? inner = null) : Exception(message, inner);

public interface IMqttService
{
    event Action<bool> OnConnectionStatusChanged;
    /// <summary>A mesh message on a subscribed topic (see <see cref="MeshDelivery"/>).</summary>
    event Action<MeshDelivery> RawMessageReceived;

    /// <summary>
    /// A replayed (history) delivery has been handled (<see cref="MeshDelivery.MarkHandledAsync"/>, once per delivery), just
    /// before its PUBACK goes out. <c>HistorySync</c> moves the hole's saved top on it (docs/history-sync-plan.md §4).
    /// </summary>
    event Action<MeshDelivery>? ReplayHandled;
    Task SubscribeAsync(string topic);
    Task ConnectAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// The app is back in the foreground, or the network is back: make sure we really are connected, now. A link that
    /// only looks connected is checked with a ping and replaced; a pending retry stops waiting out its backoff and an old
    /// attempt that is still hanging is given up. Does nothing before the first <see cref="ConnectAsync"/>; never throws.
    /// </summary>
    Task ResumeAsync();
    /// <summary>
    /// Publishes raw (binary protobuf) bytes to a <c>msh/</c> topic (QoS 1, not retained) and returns once the relay has
    /// confirmed it. Throws <see cref="PublishUnconfirmedException"/> when the link failed first, and
    /// <see cref="ArgumentException"/> when the relay can never accept it.
    /// </summary>
    Task PublishAsync(string topic, byte[] payload, CancellationToken ct = default);
    /// <summary>
    /// A mesh packet crossed the relay link: one of ours (after <see cref="PublishAsync"/> was confirmed, never when it threw) or
    /// a live one that came in (never history, nor relay requests and answers). For show (the light in the Connection icon): a
    /// failing handler costs nothing.
    /// </summary>
    event Action<LinkActivity>? OnActivity;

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

    /// <summary>
    /// When the relay process started (its CONNACK <c>relay-epoch-ms</c>, Unix ms; null until known or when it did not
    /// say). The relay stores in memory only, so nothing older than this is stored.
    /// </summary>
    long? RelayEpochMs { get; }

    bool IsConnecting { get; }
    string BrokerUrl { get; }
    string Region { get; }
    DateTime? LastConnectedAtUtc { get; }
    DateTime? LastDisconnectedAtUtc { get; }
}

public sealed class MqttService : IMqttService, IAsyncDisposable
{
    // Settable so tests need not wait.
    internal TimeSpan MinReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);
    internal TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>The relay cut us off for publishing too fast (MQTT 5 reason 0x96): wait longer before reconnecting.</summary>
    internal TimeSpan RateLimitedReconnectDelay { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>One connect with its subscriptions; leaves room for the relay's 10 s identity check.</summary>
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(20);
    internal TimeSpan PingTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// How long the relay may stay silent while it owes us a confirmation before the link counts as dead and is replaced. A
    /// confirmation takes one round trip; not shorter, because a new connection costs several, which would punish a link that
    /// is only slow. Anything heard starts it over: on a slow link the confirmation may sit behind streamed history.
    /// </summary>
    internal TimeSpan ConfirmTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>The longest wait for a confirmation, whatever else arrives: past it, what we send does not get out.</summary>
    internal TimeSpan ConfirmLimit { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>
    /// A link heard from this recently is not pinged again. Every click back into the window, and on a phone every time
    /// the on-screen keyboard opens or closes, "resumes" the page; only a stretch this long means it may have slept.
    /// </summary>
    internal TimeSpan TrustLinkFor { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>On resume, an attempt older than this is taken to be left over from before the app was away.</summary>
    internal TimeSpan StaleAttemptAfter { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>The wall clock: it moves on while a phone sleeps, which a tick count need not.</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    /// <summary>
    /// The tick count (monotonic, never steps back). The wall clock can be set back (time sync, a manual change), which
    /// would make an old attempt or an old silence look young; time that passed counts as the longer of the two.
    /// </summary>
    internal Func<long> Ticks { get; set; } = () => Environment.TickCount64;

    /// <summary>How long ago a moment was: the longer of the wall clock's and the tick count's answer.</summary>
    private TimeSpan Since(DateTime utc, long ticks)
    {
        var wall = Clock() - utc;
        var mono = TimeSpan.FromMilliseconds(Ticks() - ticks);
        return wall > mono ? wall : mono;
    }

    private readonly Func<IMqttClient> _createClient;
    /// <summary>Replaced (<see cref="Replace"/>) when it fails us: MQTTnet can leave a client unable ever to connect again.</summary>
    private IMqttClient _client;
    private readonly string _brokerUrl;
    private readonly string _region;
    private readonly MeshIdentityService _identity;
    private readonly ILogger<MqttService> _logger;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly HashSet<string> _subscriptions = new();
    private readonly SemaphoreSlim _wake = new(0, 1); // released to end the reconnect loop's wait early

    private CancellationTokenSource? _attempt;
    private DateTime _attemptStartedUtc;
    private long _attemptStartedTicks;
    private DateTime _lastHeardUtc;
    private long _lastHeardTicks;
    private bool _checkingLink;
    /// <summary>
    /// The current connection has finished subscribing (every SUBACK is in) and "connected" has been announced. Only then
    /// is <see cref="IsConnected"/> true for consumers: a packet published between the CONNACK and the SUBACK would
    /// otherwise fall between a history hole's top and the subscription (docs/history-sync-plan.md §4). Internal checks
    /// that decide whether the link can carry a packet (publishing, pings, the reconnect loop) look at the raw client.
    /// </summary>
    private volatile bool _subscribed;
    private Task? _connectTask;
    private Task? _reconnectTask;
    private bool _wantConnected;
    private bool _disposed;
    private bool _isConnecting;

    public event Action<bool>? OnConnectionStatusChanged;
    public event Action<MeshDelivery>? RawMessageReceived;
    public event Action<MeshDelivery>? ReplayHandled;
    public event Action<RelayResponse>? RelayResponseReceived;
    public event Action<LinkActivity>? OnActivity;

    public string RelayAccess { get; private set; } = RelayMessenger.Shared.RelayAccess.Anonymous;

    public TimeSpan MinPublishInterval { get; private set; }
    public TimeSpan RelayClockOffset { get; private set; }
    public long? RelayEpochMs { get; private set; }

    private bool _rateLimited;

    /// <summary>Connected and subscribed (see <c>_subscribed</c>).</summary>
    public bool IsConnected => _subscribed && _client.IsConnected;
    public bool IsConnecting => _isConnecting;
    public string BrokerUrl => _brokerUrl;
    public string Region => _region;
    public DateTime? LastConnectedAtUtc { get; private set; }
    public DateTime? LastDisconnectedAtUtc { get; private set; }

    public MqttService(Func<IMqttClient> createClient, string brokerUrl, string region, ILogger<MqttService> logger, MeshIdentityService identity)
    {
        _createClient = createClient;
        _brokerUrl = brokerUrl;
        _region = region;
        _logger = logger;
        _identity = identity;

        _client = createClient();
        Hook(_client);
        // A new key (regenerate, restore) must be proved to the relay: connect again so the next check uses it.
        _identity.OnIdentityChanged += OnIdentityChanged;
    }

    private void MarkHeard()
    {
        _lastHeardUtc = Clock();
        _lastHeardTicks = Ticks();
    }

    private void Hook(IMqttClient client)
    {
        client.ApplicationMessageReceivedAsync += HandleIncomingAsync;
        client.ConnectedAsync += HandleConnectedAsync;
        client.DisconnectedAsync += HandleDisconnectedAsync;
    }

    private void Unhook(IMqttClient client)
    {
        client.ApplicationMessageReceivedAsync -= HandleIncomingAsync;
        client.ConnectedAsync -= HandleConnectedAsync;
        client.DisconnectedAsync -= HandleDisconnectedAsync;
    }

    /// <summary>
    /// Throws a client away and puts a fresh one in its place. Disposing closes its socket without waiting for anything,
    /// which a disconnect would; its events are unhooked first, so nothing it still does reaches us. Callers raise the
    /// status change.
    /// </summary>
    private void Replace(IMqttClient old)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(old, _client)) return; // already replaced
            Unhook(old);
            _subscribed = false;
            _client = _createClient();
            Hook(_client);
        }
        RelayAccess = RelayMessenger.Shared.RelayAccess.Anonymous;
        // Outside the lock: disposing cancels work that may continue right here.
        try { old.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Error while disposing an MQTT client"); }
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
        _subscribed = false; // a new session starts with no subscriptions
        MarkHeard();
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
        RelayEpochMs = ReadLong(args.ConnectResult?.UserProperties, RelayProtocol.RelayEpochProperty);

        // "Connected" is announced only once subscribed. A connect started by ConnectAsync subscribes and announces itself;
        // this covers a connection nobody asked for through it (a reconnect).
        var client = _client;
        Task? initial;
        lock (_gate) { initial = _connectTask; }
        if (initial is null)
        {
            try { await SubscribeAllAsync(client, _disposeCts.Token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // A link without its subscriptions carries nothing: never announce it, replace it.
                _logger.LogWarning(ex, "Failed to restore MQTT subscriptions; reconnecting");
                Replace(client);
                StartReconnectLoop();
                return;
            }
            MarkConnected(client);
        }
    }

    /// <summary>
    /// Every subscription of this connection is acknowledged: announce "connected" (once per connection). Ignored for a
    /// client that has since been replaced.
    /// </summary>
    private void MarkConnected(IMqttClient client)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(client, _client)) return;
            _isConnecting = false;
            if (_subscribed) return;
            _subscribed = true;
        }
        OnConnectionStatusChanged?.Invoke(true);
    }

    internal Task HandleDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        _isConnecting = false;
        _subscribed = false;
        RelayAccess = RelayMessenger.Shared.RelayAccess.Anonymous;
        LastDisconnectedAtUtc = DateTime.UtcNow;
        _rateLimited = args?.Reason == MqttClientDisconnectReason.MessageRateTooHigh;
        if (_rateLimited)
        {
            ClearWake(); // an earlier wake-up must not cut this wait short
            _logger.LogWarning("The relay disconnected us for publishing too fast; reconnecting in {Delay}.", RateLimitedReconnectDelay);
        }
        StartReconnectLoop(); // before telling anyone: a failing subscriber must not cost us the reconnect
        OnConnectionStatusChanged?.Invoke(false);
        return Task.CompletedTask;
    }

    private static long? ReadLong(IEnumerable<MQTTnet.Packets.MqttUserProperty>? properties, string name)
        => long.TryParse(properties?.FirstOrDefault(p => p.Name == name)?.ReadValueAsString(), out var v) ? v : null;

    internal Task HandleIncomingAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        MarkHeard();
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
        if (!replayed) RaiseActivity(LinkActivity.Received);
        var hole = message.UserProperties?.FirstOrDefault(p => p.Name == RelayProtocol.HoleProperty)?.ReadValueAsString();
        var payload = System.Buffers.BuffersExtensions.ToArray(message.Payload);
        DateTime? relayTime = relayMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;

        // History is acknowledged (PUBACK) only once the router has handled it, so the relay's window bounds the router's
        // backlog too (docs/history-sync-plan.md §6). Live messages are QoS 0 and need nothing.
        Func<ValueTask>? handled = null;
        MeshDelivery? self = null;
        if (replayed)
        {
            args.AutoAcknowledge = false;
            handled = AcknowledgeOnce(args, () => self);
        }
        var delivery = self = new MeshDelivery(topic, payload, relayTime, replayed, string.IsNullOrEmpty(hole) ? null : hole, handled);
        try
        {
            var handler = RawMessageReceived;
            if (handler is null) _ = delivery.MarkHandledAsync(); // nobody will handle it: do not stall the relay's window
            else handler.Invoke(delivery);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RawMessageReceived handler failed for {Topic}", topic);
            _ = delivery.MarkHandledAsync(); // a failed handler must not stall the relay's window either
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// A callback that sends the PUBACK of a received message, at most once however often it is called. A client that has
    /// gone away meanwhile (the connection dropped, was replaced) cannot acknowledge: that is logged, never thrown.
    /// </summary>
    private Func<ValueTask> AcknowledgeOnce(MqttApplicationMessageReceivedEventArgs args, Func<MeshDelivery?> delivery)
    {
        var done = 0;
        return async () =>
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            if (delivery() is { } d)
            {
                try { ReplayHandled?.Invoke(d); }
                catch (Exception ex) { _logger.LogError(ex, "ReplayHandled handler failed"); }
            }
            try { await args.AcknowledgeAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Could not acknowledge a history message (the connection is gone)"); }
        };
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
        _subscribed = false; // not connected, as consumers see it, until this attempt has subscribed
        SetConnecting(true);
        // Every attempt ends: we pass MQTTnet a cancellable token, which turns its own time limit off.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        limit.CancelAfter(ConnectTimeout);
        _attempt = limit;
        _attemptStartedUtc = Clock();
        _attemptStartedTicks = Ticks();
        var client = _client;
        try
        {
            // The identity check runs inside the connect (RelayAuthHandler): the relay knows who we are before CONNACK.
            // The client id is fixed per connect because the proof is bound to it.
            var identity = await _identity.GetAsync(limit.Token).ConfigureAwait(false);
            var clientId = "web-" + Guid.NewGuid().ToString("N")[..16];
            var builder = new MqttClientOptionsBuilder()
                .WithWebSocketServer(o => o.WithUri(_brokerUrl))
                .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500) // user properties need MQTT 5
                .WithTimeout(TimeSpan.FromSeconds(15)) // also how long closing a dead socket may take (default 100 s)
                .WithCleanSession(true);
            RelayAuthHandler.Apply(builder, identity.PrivateKey, identity.PublicKey, clientId);
            // WaitAsync: the limit holds even where the client does not watch the token.
            await client.ConnectAsync(builder.Build(), limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            _connectedKey = identity.PublicKey;
            // The SUBACKs are in: only now are we connected.
            await SubscribeAllAsync(client, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            MarkConnected(client);
        }
        catch (Exception ex)
        {
            var announced = _subscribed && ReferenceEquals(client, _client);
            // Whatever state the failure left it in, the next attempt starts with a fresh client.
            Replace(client);
            StartReconnectLoop();
            if (announced)
            {
                // "Connected" was announced and the replaced client can no longer say otherwise.
                LastDisconnectedAtUtc = DateTime.UtcNow;
                OnConnectionStatusChanged?.Invoke(false);
            }
            // Our own limit, or a resume, gave the attempt up: an ordinary failure to the caller, who did not cancel it.
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested && !_disposeCts.IsCancellationRequested)
                throw new TimeoutException("The relay didn't answer in time.", ex);
            throw;
        }
        finally
        {
            lock (_gate) { _connectTask = null; _attempt = null; }
            SetConnecting(false);
        }
    }

    private async Task SubscribeAllAsync(IMqttClient client, CancellationToken ct)
    {
        string[] topics;
        lock (_gate) { topics = _subscriptions.ToArray(); }
        foreach (var topic in topics)
        {
            await client.SubscribeAsync(NewSubscribeOptions(topic), ct).ConfigureAwait(false);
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
                var woken = await _wake.WaitAsync(delay, ct).ConfigureAwait(false);
                if (_client.IsConnected) break;
                try
                {
                    Task connect;
                    lock (_gate) { connect = _connectTask ?? Task.CompletedTask; }
                    try { await connect.ConfigureAwait(false); }
                    // Woken: that attempt is the stale one being given up. Make our own now, not after another wait.
                    catch (Exception) when (woken && !ct.IsCancellationRequested) { }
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
                // A woken attempt starts the backoff over: the network may need a few more seconds.
                delay = woken ? MinReconnectDelay : TimeSpan.FromTicks(Math.Min(MaxReconnectDelay.Ticks, delay.Ticks * 2));
            }
            ClearWake(); // connected: a wake-up left over must not hurry the next loop
        }
        catch (OperationCanceledException)
        {
            // disposing
        }
    }

    /// <summary>Takes back a wake-up nobody used. With a zero timeout this never waits (the browser has no blocking Wait).</summary>
    private void ClearWake() => _ = _wake.WaitAsync(0);

    public async Task ResumeAsync()
    {
        try
        {
            if (_disposed || !_wantConnected) return;
            var client = _client;
            if (client.IsConnected) await CheckLinkAsync(client).ConfigureAwait(false);
            else RetryNow();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Checking the connection on resume failed");
        }
    }

    /// <summary>A phone that slept may hold a socket that died without saying so: ask the relay, and drop the link if it does not answer.</summary>
    private async Task CheckLinkAsync(IMqttClient client)
    {
        if (_checkingLink || Since(_lastHeardUtc, _lastHeardTicks) < TrustLinkFor) return; // resume events arrive in bunches
        _checkingLink = true;
        try
        {
            _logger.LogInformation("Resumed: checking the connection to the relay");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            limit.CancelAfter(PingTimeout);
            await client.PingAsync(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            MarkHeard();
        }
        catch (Exception ex)
        {
            if (_disposed || !ReferenceEquals(client, _client)) return;
            _logger.LogInformation(ex, "Resumed: the connection is dead; reconnecting");
            DropDeadLink(client);
        }
        finally
        {
            _checkingLink = false;
        }
    }

    /// <summary>The link looks connected but does not answer: throw it away and connect again, now.</summary>
    private void DropDeadLink(IMqttClient client)
    {
        Replace(client);
        LastDisconnectedAtUtc = DateTime.UtcNow;
        RetryNow();
        OnConnectionStatusChanged?.Invoke(false);
    }

    /// <summary>Not connected: try now instead of waiting out the backoff (even if no disconnect was ever reported).</summary>
    private void RetryNow()
    {
        if (!_rateLimited) // the relay's penalty is not cut short
        {
            CancellationTokenSource? stale = null;
            lock (_gate)
            {
                if (_connectTask is not null)
                {
                    if (Since(_attemptStartedUtc, _attemptStartedTicks) < StaleAttemptAfter) return; // a fresh attempt is already under way
                    stale = _attempt;
                }
                _logger.LogInformation("Resumed while not connected: trying now");
                if (_wake.CurrentCount == 0) _wake.Release();
            }
            stale?.Cancel();
        }
        StartReconnectLoop();
    }

    public async Task SubscribeAsync(string topic)
    {
        bool added;
        lock (_gate) { added = _subscriptions.Add(topic); }
        if (!added) return;
        if (!_client.IsConnected) return; // kept; the next connect applies it before reporting "connected"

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

        // QoS 1: a send into a link that died without saying so succeeds, so only the relay's PUBACK tells that it has the packet.
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(false)
            .Build();
        await TakePublishTokenAsync(ct).ConfigureAwait(false);
        var client = _client;
        if (!client.IsConnected) throw new InvalidOperationException("MQTT client is not connected."); // lost while waiting for our turn
        MqttClientPublishResult? result;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(ConfirmLimit);
            var silent = false;
            try
            {
                var started = Ticks();
                var publish = client.PublishAsync(message, limit.Token);
                // Not only the token: the limits hold even where the client does not watch it.
                while (!publish.IsCompleted)
                {
                    var left = ConfirmTimeout - TimeSpan.FromMilliseconds(Ticks() - Math.Max(started, _lastHeardTicks));
                    silent = left <= TimeSpan.Zero;
                    if (silent) throw new TimeoutException("The relay is silent.");
                    await Task.WhenAny(publish, Task.Delay(left, limit.Token)).ConfigureAwait(false);
                    if (!publish.IsCompleted) limit.Token.ThrowIfCancellationRequested();
                }
                result = await publish.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not ArgumentException && !ct.IsCancellationRequested)
            {
                // Any other failure is followed by the client's own disconnect; silence is not.
                if ((silent || limit.IsCancellationRequested) && !_disposed && ReferenceEquals(client, _client) && client.IsConnected)
                {
                    _logger.LogInformation("The relay did not confirm a packet in time: the connection is dead; reconnecting");
                    DropDeadLink(client);
                }
                throw new PublishUnconfirmedException("The relay did not confirm the packet.", ex);
            }
        }
        MarkHeard();
        if (result is { IsSuccess: false })
        {
            var refusal = $"The relay refused the packet: {result.ReasonCode}.";
            if (result.ReasonCode is MqttClientPublishReasonCode.NotAuthorized or MqttClientPublishReasonCode.TopicNameInvalid or MqttClientPublishReasonCode.PayloadFormatInvalid)
                throw new ArgumentException(refusal, nameof(topic)); // never accepted, however often
            throw new InvalidOperationException(refusal);
        }
        RaiseActivity(LinkActivity.Sent);
    }

    /// <summary>
    /// Never throws: a subscriber (the light in the Connection icon) must not turn a packet the relay has into a failed send, which
    /// the queue would retry and the user might resend, a duplicate on the mesh.
    /// </summary>
    private void RaiseActivity(LinkActivity kind)
    {
        try { OnActivity?.Invoke(kind); }
        catch (Exception ex) { _logger.LogWarning(ex, "An OnActivity handler failed ({Kind}).", kind); }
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

        Unhook(_client);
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
