using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// A module's MQTT 5 connection to the relay (from the push POC's <c>RelaySubscriber</c>): with the key of Relay Services, subscribe
/// only, never a publish and never a will. Reconnects with backoff (1 s doubling to 30 s, back to 1 s after a connection that
/// was up); the subscription is renewed on every connect, and packets sent while it was away are lost (logged as a gap).
/// Calls into the handler are serialised.
/// </summary>
internal sealed class RelayConnection : BackgroundService, IRelayLink
{
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly Uri _url;
    private readonly RelayKey _key;
    private readonly IRelayPacketHandler _handler;
    private readonly TimeSpan? _pingInterval;
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _handlerGate = new(1, 1);
    private volatile bool _connected;
    private long? _lostAt; // when the link went, until it is back
    private long _received; // packets taken off the link; only ever compared with an earlier reading

    /// <summary>One CONNECT with its login and its subscriptions; leaves room for the relay's own 10 s limits.</summary>
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long after a ping's answer the link must stay quiet for the ping to count (see <see cref="PingLoopAsync"/>).</summary>
    internal TimeSpan PingSettle { get; set; } = TimeSpan.FromMilliseconds(250);

    public RelayConnection(string module, Uri url, RelayKey key, IRelayPacketHandler handler, TimeSpan? pingInterval, ILogger log,
        RelayConnectionRegistry? registry = null, TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Module = module;
        _url = url;
        _key = key;
        _handler = handler;
        _pingInterval = pingInterval;
        _log = log;
        _time = time ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
        ClientId = $"relay-{module}-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        registry?.Add(this);
    }

    public string Module { get; }
    public string ClientId { get; }

    /// <summary>Connected and subscribed (what <c>/health/ready</c> asks).</summary>
    public bool IsConnected => _connected;

    public MqttClientOptions BuildOptions()
    {
        var builder = new MqttClientOptionsBuilder()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanSession()
            .WithKeepAlivePeriod(KeepAlive)
            .WithTimeout(TimeSpan.FromSeconds(10)); // for closing; the calls get theirs from WithinAsync
        RelayAuthHandler.Apply(builder, _key.PrivateKey, _key.PublicKey, ClientId, asServices: true);
        if (_url.Scheme is "ws" or "wss") builder.WithWebSocketServer(o => o.WithUri(_url.AbsoluteUri));
        else builder.WithTcpServer(_url.Host, _url.Port); // the broker of the unit tests; the settings take a WebSocket only
        return builder.Build(); // no will: a will would be a publish
    }

    protected override Task ExecuteAsync(CancellationToken ct) => KeepUpAsync(RunOnceAsync, _delay, MaxBackoff, ct);

    /// <summary>
    /// Runs one connection after the other. <paramref name="once"/> is one from its start to its end, and says whether it was up. The wait between
    /// two doubles from <see cref="FirstBackoff"/> to <paramref name="longest"/>.
    /// </summary>
    internal static async Task KeepUpAsync(Func<CancellationToken, Task<bool>> once, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan longest, CancellationToken ct)
    {
        var backoff = FirstBackoff;
        while (!ct.IsCancellationRequested)
        {
            if (await once(ct)) backoff = FirstBackoff; // it was up: the next attempt starts again at the shortest wait
            if (ct.IsCancellationRequested) return;
            try { await delay(backoff, ct); }
            catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, longest.Ticks));
        }
    }

    /// <summary>One connection from its CONNECT to its end; true when it was up. Its client is closed when this returns, so nothing arrives between two connections.</summary>
    private async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        try
        {
            var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.ApplicationMessageReceivedAsync += e => OnMessageAsync(e, ct);
            client.DisconnectedAsync += e => { lost.TrySetResult(e.Reason.ToString()); return Task.CompletedTask; };

            var serverTimeMs = await WithinAsync(ConnectTimeout, token => ConnectAsync(client, token), ct);
            _connected = true;
            if (_lostAt is { } since)
                _log.LogWarning("{Module} connected to the relay again after {Seconds:0.0} s; packets sent in that gap are lost.", Module, _time.GetElapsedTime(since).TotalSeconds);
            _log.LogInformation("{Module} subscribed on {Url}: {Filters}", Module, _url, string.Join(", ", _handler.TopicFilters));
            _lostAt = null;

            var connectedAt = Moment.Now(_time);
            await InGate(() => _handler.OnConnectedAsync(new RelayConnected(serverTimeMs, connectedAt), ct), ct);

            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var ping = _pingInterval is { } every ? PingLoopAsync(client, every, pingCts.Token) : Task.Delay(Timeout.Infinite, pingCts.Token);
            string reason;
            try
            {
                var first = await Task.WhenAny(lost.Task, ping).WaitAsync(ct);
                if (first == ping) await ping; // a failed ping throws: reconnect
                reason = await lost.Task;
            }
            finally { await pingCts.CancelAsync(); }
            _log.LogWarning("{Module} disconnected from the relay after {Seconds:0} s ({Reason}).", Module, _time.GetElapsedTime(connectedAt.Timestamp).TotalSeconds, reason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { await client.DisconnectAsync(); }
            catch (Exception ex) { _log.LogDebug("Disconnecting failed: {Message}", ex.Message); }
        }
        catch (Exception ex) { _log.LogWarning("{Module} relay connection failed: {Message}", Module, ex.Message); }

        var wasUp = _connected;
        _connected = false;
        _lostAt ??= _time.GetTimestamp();
        return wasUp;
    }

    /// <summary>Connects and subscribes; the relay's clock from the CONNACK. Throws when the relay refuses either.</summary>
    private async Task<long> ConnectAsync(IMqttClient client, CancellationToken ct)
    {
        var ack = await client.ConnectAsync(BuildOptions(), ct);
        if (ack.ResultCode != MqttClientConnectResultCode.Success) throw new InvalidOperationException("the relay refused the connection: " + ack.ResultCode);
        var subscribe = new MqttClientSubscribeOptionsBuilder();
        foreach (var filter in _handler.TopicFilters) subscribe.WithTopicFilter(f => f.WithTopic(filter).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce));
        var granted = await client.SubscribeAsync(subscribe.Build(), ct);
        if (granted.Items.Any(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2))
            throw new InvalidOperationException("the relay refused a subscription");
        return ServerTimeOf(ack.UserProperties);
    }

    /// <summary>A time limit of our own: MQTTnet drops its own (<c>WithTimeout</c>) for a call that is given a token.</summary>
    private static async Task<T> WithinAsync<T>(TimeSpan time, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(time);
        try { return await call(limit.Token).WaitAsync(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"the relay did not answer within {time.TotalSeconds:0} s"); }
    }

    private async Task PingLoopAsync(IMqttClient client, TimeSpan every, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(every, _time);
        while (await timer.WaitForNextTickAsync(ct))
        {
            // The relay answers a ping on a queue of its own, so the answer can overtake packets it had ready before it: a
            // link that stalled delivers the answer first and its backlog right behind. A ping therefore says "everything
            // up to when it was sent has arrived" only on a quiet link: no packet from when it was sent until a moment
            // after its answer. On a busy link the packets themselves say how far we are.
            var before = Interlocked.Read(ref _received);
            var sent = Moment.Now(_time);
            await WithinAsync(PingTimeout, async token => { await client.PingAsync(token); return true; }, ct);
            await Task.Delay(PingSettle, ct);
            if (Interlocked.Read(ref _received) != before) continue;
            await InGate(() => _handler.OnAliveAsync(sent, ct), ct);
        }
    }

    private async Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e, CancellationToken ct)
    {
        Interlocked.Increment(ref _received);
        try
        {
            var properties = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in e.ApplicationMessage.UserProperties ?? []) properties[p.Name] = p.ReadValueAsString();
            var packet = new RelayPacket(e.ApplicationMessage.Topic, e.ApplicationMessage.Payload.ToArray(), properties);
            await InGate(() => _handler.OnPacketAsync(packet, ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _log.LogWarning("{Module}: packet skipped: {Error}", Module, ex.GetType().Name); }
    }

    private async Task InGate(Func<Task> call, CancellationToken ct)
    {
        await _handlerGate.WaitAsync(ct);
        try { await call(); }
        finally { _handlerGate.Release(); }
    }

    private long ServerTimeOf(IReadOnlyCollection<MqttUserProperty>? properties)
    {
        var text = properties?.FirstOrDefault(p => p.Name == RelayProperties.ServerTime)?.ReadValueAsString();
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)) return ms;
        _log.LogWarning("{Module}: the relay's CONNACK has no {Property}; using this machine's clock.", Module, RelayProperties.ServerTime);
        return _time.GetUtcNow().ToUnixTimeMilliseconds();
    }
}
