using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Meshtastic.Crypto;
using RelayMessenger.Shared;

namespace RelayMessenger.RegressionTests;

/// <summary>
/// A raw web session on a LOCAL test relay: MQTT 5 over the relay's WebSocket with the identity proof, as the web client's
/// <c>MqttService</c> connects. Used by the tool's <c>webstream</c> (history stream guard) and <c>weblease</c> (a DM lease for
/// a conversation the browser has no thread for yet). Like the fake radio it refuses a relay that is not on loopback.
/// Requests are paced to the relay's web rate limit (one a second on average, burst 3), so it is never cut off for that.
/// </summary>
internal sealed class WebSession : IDisposable
{
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(1100);

    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RelayResponse>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private long _packets;
    private int _requests;
    private DateTime _lastSend = DateTime.MinValue;

    private WebSession() { }

    /// <summary>The CONNACK's <c>relay-access</c>: admin, approved or anonymous.</summary>
    public string Access { get; private set; } = "";

    /// <summary>History packets received (those tagged <c>relay-hole</c>); each is acknowledged by the client after it is handled here.</summary>
    public long Packets => Interlocked.Read(ref _packets);

    /// <summary>Completes with the reason when the relay ends the session (0x97 = quota exceeded).</summary>
    public TaskCompletionSource<MqttClientDisconnectReason> Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Raised for each stream marker (<c>relay/resp</c> with a marker).</summary>
    public event Action<StreamMarker>? Marker;

    public static Uri Endpoint()
    {
        var uri = new Uri(Environment.GetEnvironmentVariable("RELAY_WS") ?? "ws://127.0.0.1:5000/msh");
        var loopback = uri.Host == "localhost" || (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip));
        if (!loopback) throw new InvalidOperationException($"RELAY_WS host {uri.Host} is not a loopback address: this tool only talks to a local test relay.");
        return uri;
    }

    public static async Task<WebSession> ConnectAsync(byte[] privateKey)
    {
        var session = new WebSession();
        var publicKey = PKIEncryption.GetPublicKeyFromPrivateKey(privateKey);
        session._client.ApplicationMessageReceivedAsync += session.OnMessage;
        session._client.DisconnectedAsync += e => { session.Disconnected.TrySetResult(e.Reason); return Task.CompletedTask; };
        var builder = new MqttClientOptionsBuilder()
            .WithWebSocketServer(o => o.WithUri(Endpoint().ToString()))
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithTimeout(TimeSpan.FromSeconds(15))
            .WithCleanSession(true);
        RelayAuthHandler.Apply(builder, privateKey, publicKey, "web-" + Guid.NewGuid().ToString("N")[..16]);
        var ack = await session._client.ConnectAsync(builder.Build());
        session.Access = ack.UserProperties?.FirstOrDefault(p => p.Name == RelayProtocol.AccessProperty)?.ReadValueAsString() ?? "";
        // As the app does: subscribe before anything else, so what the relay streams has a subscription to ride on.
        await session._client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic("msh/US/2/e/#").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce).Build());
        return session;
    }

    private Task OnMessage(MqttApplicationMessageReceivedEventArgs e)
    {
        var message = e.ApplicationMessage;
        if (message.Topic == RelayProtocol.ResponseTopic)
        {
            var response = RelayJson.Deserialize<RelayResponse>(message.Payload.ToArray());
            if (response is null) return Task.CompletedTask;
            if (response.Id is { } id && _pending.TryRemove(id, out var waiting)) waiting.TrySetResult(response);
            else if (response.Op == RelayOps.Stream && response.Marker is { } marker) Marker?.Invoke(marker);
        }
        else if (message.UserProperties?.Any(p => p.Name == RelayProtocol.HoleProperty) == true) Interlocked.Increment(ref _packets);
        return Task.CompletedTask;
    }

    /// <summary>Sends a relay request. Paced: after the first two it waits so the relay's web rate limit is never reached.</summary>
    public async Task SendAsync(RelayRequest request)
    {
        await _send.WaitAsync();
        try
        {
            if (_requests++ >= 2)
            {
                var wait = _lastSend + Pace - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
            }
            _lastSend = DateTime.UtcNow;
            await _client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(RelayProtocol.RequestTopic)
                .WithPayload(RelayJson.Serialize(request)).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce).Build());
        }
        finally { _send.Release(); }
    }

    /// <summary>A request with an id, and its answer (null when the session ended or nothing came within 30 s).</summary>
    public async Task<RelayResponse?> AskAsync(RelayRequest request)
    {
        var id = request.Id ?? throw new ArgumentException("A request to ask needs an id.");
        var waiting = new TaskCompletionSource<RelayResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiting;
        await SendAsync(request);
        var finished = await Task.WhenAny(waiting.Task, Disconnected.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        return finished == waiting.Task ? waiting.Task.Result : null;
    }

    /// <summary>
    /// <c>history.set</c> naming one conversation with loading on, then one <c>history.stream</c> of everything stored for it
    /// (<c>after</c> 0), until its hole is done, the stream ends another way or the relay ends the session.
    /// Returns the reason the session ended, or null when the stream finished.
    /// </summary>
    public async Task<MqttClientDisconnectReason?> StreamAllAsync(string conversation, string stream)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnMarker(StreamMarker m) { if (m.Stream == stream && (m.Done || m.Ended is not null)) finished.TrySetResult(); }
        Marker += OnMarker;
        try
        {
            await SendAsync(new RelayRequest
            {
                Op = RelayOps.Stream, Id = "r-" + stream, Stream = stream,
                Holes = [new HoleSpec("h", 0, null, [conversation])],
            });
            var ended = await Task.WhenAny(finished.Task, Disconnected.Task, Task.Delay(TimeSpan.FromMinutes(2)));
            return ended == Disconnected.Task ? Disconnected.Task.Result : null;
        }
        finally { Marker -= OnMarker; }
    }

    public async Task SetAsync(string conversation) => await AskAsync(new RelayRequest
    {
        Op = RelayOps.SyncSet, Id = "set-" + Guid.NewGuid().ToString("N")[..6], Sync = [new SyncConversation(conversation, true, 0)],
    });

    public void Dispose() => _client.Dispose();
}
