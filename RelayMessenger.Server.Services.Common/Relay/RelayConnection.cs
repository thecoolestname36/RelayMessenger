using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// A module's MQTT 5 connection to the relay (from the push POC's <c>RelaySubscriber</c>): a read-only service account, subscribe
/// only, never a publish and never a will. Reconnects with backoff (1 s doubling to 30 s, back to 1 s after a connection that
/// was up); the subscription is renewed on every connect, and packets sent while it was away are lost (logged as a gap).
/// Calls into the handler are serialised.
/// </summary>
internal sealed class RelayConnection : BackgroundService
{
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly Uri _url;
    private readonly RelayAccountOptions _account;
    private readonly IRelayPacketHandler _handler;
    private readonly TimeSpan? _pingInterval;
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _handlerGate = new(1, 1);
    private volatile bool _connected;
    private long _received; // packets taken off the link; only ever compared with an earlier reading

    /// <summary>How long after a ping's answer the link must stay quiet for the ping to count (see <see cref="PingLoopAsync"/>).</summary>
    internal TimeSpan PingSettle { get; set; } = TimeSpan.FromMilliseconds(250);

    public RelayConnection(string module, Uri url, RelayAccountOptions account, IRelayPacketHandler handler, TimeSpan? pingInterval, ILogger log,
        RelayConnectionRegistry? registry = null, TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Module = module;
        _url = url;
        _account = account;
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
            .WithClientId(ClientId)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanSession()
            .WithKeepAlivePeriod(KeepAlive)
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithCredentials(_account.Username, _account.Password);
        switch (_url.Scheme)
        {
            case "ws" or "wss": builder.WithWebSocketServer(o => o.WithUri(_url.AbsoluteUri)); break;
            case "mqtts": builder.WithTcpServer(_url.Host, _url.Port < 0 ? 8883 : _url.Port).WithTlsOptions(o => o.UseTls()); break;
            default: builder.WithTcpServer(_url.Host, _url.Port < 0 ? 1883 : _url.Port); break;
        }
        return builder.Build(); // no will: a will would be a publish
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var backoff = FirstBackoff;
        long? lostAt = null;
        while (!ct.IsCancellationRequested)
        {
            using var client = new MqttClientFactory().CreateMqttClient();
            var wasConnected = false;
            try
            {
                var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.ApplicationMessageReceivedAsync += e => OnMessageAsync(e, ct);
                client.DisconnectedAsync += e => { lost.TrySetResult(e.Reason.ToString()); return Task.CompletedTask; };

                var ack = await client.ConnectAsync(BuildOptions(), ct);
                if (ack.ResultCode != MqttClientConnectResultCode.Success) throw new InvalidOperationException("the relay refused the connection: " + ack.ResultCode);
                var subscribe = new MqttClientSubscribeOptionsBuilder();
                foreach (var filter in _handler.TopicFilters) subscribe.WithTopicFilter(f => f.WithTopic(filter).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce));
                var granted = await client.SubscribeAsync(subscribe.Build(), ct);
                if (granted.Items.Any(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2))
                    throw new InvalidOperationException("the relay refused a subscription");

                wasConnected = true;
                _connected = true;
                backoff = FirstBackoff;
                if (lostAt is { } since)
                    _log.LogWarning("{Module} connected to the relay again after {Seconds:0.0} s; packets sent in that gap are lost.", Module, _time.GetElapsedTime(since).TotalSeconds);
                _log.LogInformation("{Module} subscribed on {Url}: {Filters}", Module, _url, string.Join(", ", _handler.TopicFilters));
                lostAt = null;

                await InGate(() => _handler.OnConnectedAsync(new RelayConnected(ServerTimeOf(ack.UserProperties), _time.GetUtcNow()), ct), ct);

                var connectedAt = _time.GetTimestamp();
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
                lostAt = _time.GetTimestamp();
                _log.LogWarning("{Module} disconnected from the relay after {Seconds:0} s ({Reason}).", Module, _time.GetElapsedTime(connectedAt).TotalSeconds, reason);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _connected = false;
                try { await client.DisconnectAsync(); }
                catch (Exception ex) { _log.LogDebug("Disconnecting failed: {Message}", ex.Message); }
                break;
            }
            catch (Exception ex)
            {
                lostAt ??= _time.GetTimestamp();
                _log.LogWarning("{Module} relay connection failed: {Message}", Module, ex.Message);
            }

            _connected = false;
            if (wasConnected)
            {
                backoff = FirstBackoff; // it was up: the next attempt starts again at the shortest wait
                try { await InGate(() => _handler.OnDisconnectedAsync(_time.GetUtcNow(), ct), ct); }
                catch (OperationCanceledException) { break; }
            }
            try { await _delay(backoff, ct); }
            catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
        _connected = false;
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
            var sent = _time.GetUtcNow();
            await client.PingAsync(ct);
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
            var packet = new RelayPacket(e.ApplicationMessage.Topic, e.ApplicationMessage.Payload.ToArray(), properties, _time.GetUtcNow());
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
