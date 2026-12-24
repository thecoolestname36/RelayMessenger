using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// The connection on which the relay asks whether a web app may broadcast (<see cref="BroadcastCheck"/>, docs/approvals-contract.md §3). Opened from
/// here like the modules' own (<see cref="RelayConnection"/>), with the same key, and kept up the same way. No MQTT runs on it: all that
/// ever leaves on it is a yes or a no with the number of a question, so nothing here can put a packet on the air (radio safety).
/// </summary>
internal sealed class RelayQuestions : BackgroundService, IRelayLink
{
    /// <summary>How often a quiet connection is pinged, and how long the pong may take.</summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// The longest wait before the next attempt. Far shorter than the modules' own (<see cref="RelayConnection.MaxBackoff"/>): a packet they miss is
    /// a gap in the history, but until this connection is back every broadcast of a web app is refused, and web apps are back within seconds.
    /// </summary>
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(2);

    private readonly Uri _url;
    private string? _lastFailure; // told once, not at every attempt
    private readonly RelayKey _key;
    private readonly IBroadcastAnswers _answers;
    private readonly ILogger _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private volatile bool _connected;

    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <param name="relayUrl">The relay's MQTT WebSocket (<c>ws(s)://host/msh</c>); the question's route is beside it.</param>
    public RelayQuestions(string module, Uri relayUrl, RelayKey key, IBroadcastAnswers answers, ILogger log,
        RelayConnectionRegistry? registry = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Module = module;
        // Beside it whether or not that ends with a slash, which makes no difference to MQTT.
        _url = new Uri(new Uri(relayUrl.AbsoluteUri.TrimEnd('/')), BroadcastCheck.Route[1..]);
        _key = key;
        _answers = answers;
        _log = log;
        _delay = delay ?? Task.Delay;
        registry?.Add(this);
    }

    public string Module { get; }
    public bool IsConnected => _connected;

    protected override Task ExecuteAsync(CancellationToken ct) => RelayConnection.KeepUpAsync(RunOnceAsync, _delay, MaxBackoff, ct);

    private async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = KeepAlive;
        socket.Options.KeepAliveTimeout = KeepAlive;
        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(_url, limit.Token);
                await LogInAsync(socket, limit.Token);
            }
            _connected = true;
            _lastFailure = null;
            _log.LogInformation("{Module} is connected on {Url}: the relay asks here before a web app broadcasts.", Module, _url);
            await AnswerAsync(socket, ct);
            _log.LogWarning("{Module} disconnected from the relay: no web app may broadcast until it is connected again.", Module);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var why = socket.HttpStatusCode switch
            {
                HttpStatusCode.NotFound => "this is not the relay's endpoint for Relay Services (Services:RelayUrl, and Kestrel:Endpoints:Services at the relay)",
                _ when ex is OperationCanceledException => $"the relay did not answer within {ConnectTimeout.TotalSeconds:0} s",
                _ => ex.Message,
            };
            if (why != _lastFailure) _log.LogWarning("{Module} relay connection to {Url} failed: {Message} It is tried again every {Seconds:0} s.", Module, _url, why.TrimEnd('.') + ".", MaxBackoff.TotalSeconds);
            _lastFailure = why;
        }
        var wasUp = _connected;
        _connected = false;
        return wasUp;
    }

    /// <summary>Proves the key to the relay, which speaks first. Throws when the relay does not take it.</summary>
    private async Task LogInAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[BroadcastCheck.MaxMessageLength];
        var challenge = await ReadAsync(socket, buffer, ct) is { } first ? JsonSerializer.Deserialize<ApprovalChallenge>(first.Span, Json) : null;
        var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.RelayApproval, _key.PrivateKey, Convert.FromBase64String(challenge?.Challenge ?? ""), BroadcastCheck.LoginName)
                     ?? throw new InvalidDataException("the relay's challenge cannot be read");
        await SendAsync(socket, new ApprovalLogin(Convert.ToBase64String(_key.PublicKey), Convert.ToBase64String(answer)), ct);
        if (await ReadAsync(socket, buffer, ct) is not { } second || JsonSerializer.Deserialize<ApprovalReady>(second.Span, Json) is not { Ready: true })
            throw new InvalidOperationException("the relay refused the key: its RelayServices:PublicKey must be " + Convert.ToBase64String(_key.PublicKey));
    }

    /// <summary>One message, or null when the relay closes the connection.</summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadAsync(ClientWebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (true)
        {
            if (length == buffer.Length) throw new InvalidDataException("the relay's message is too long");
            var part = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            length += part.Count;
            if (part.EndOfMessage) return buffer.AsMemory(0, length);
        }
    }

    private static ValueTask SendAsync<T>(ClientWebSocket socket, T message, CancellationToken ct)
        => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, Json).AsMemory(), WebSocketMessageType.Text, true, ct);

    /// <summary>Answers one question after the other, until the relay closes the connection. An answer comes from memory, so none waits long for the one before.</summary>
    private async Task AnswerAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[BroadcastCheck.MaxMessageLength];
        while (await ReadAsync(socket, buffer, ct) is { } message)
        {
            // A question that cannot be read gets no answer, which the relay takes for a no.
            BroadcastQuestion? question = null;
            bool? allowed = null;
            try
            {
                question = JsonSerializer.Deserialize<BroadcastQuestion>(message.Span, Json);
                if (question?.Id is null) continue;
                allowed = await _answers.MayBroadcastAsync(question, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("{Module}: a question of the relay has no answer: {Error}", Module, ex.GetType().Name); }
            if (question?.Id is { } id) await SendAsync(socket, new BroadcastAnswer(allowed, id), ct);
        }
    }
}
