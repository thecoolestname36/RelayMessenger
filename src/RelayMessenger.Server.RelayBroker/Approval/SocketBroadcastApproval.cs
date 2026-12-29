using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using RelayMessenger.Server.RelayBroker.Broker;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.Approval;

/// <summary>
/// Asks Relay Services over the WebSocket that Relay Services opened to this relay, on the endpoint for them alone, after they proved their
/// key (<see cref="BroadcastCheck"/>, docs/approvals-contract.md §3). The relay itself calls nobody.
/// <para>
/// The connection is apart from <c>/msh</c>: no MQTT runs on it, and all that ever comes in on it is a yes or a no to a question that is
/// open, so nothing on it can become a packet. Only a yes or no within <see cref="AnswerTimeout"/> is an answer. Everything else is none, also
/// no connection and no key: a mistake never turns this relay into a relay alone, it stops every broadcast of a web
/// app. Nothing is kept between two questions, and nothing is thrown.
/// </para>
/// </summary>
public sealed class SocketBroadcastApproval : IBroadcastApproval
{
    /// <summary>For the whole question. The web app takes a relay that is silent for 5 s for dead.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(2);

    /// <summary>One more question than this counts as not answered.</summary>
    public const int MaxOpenQuestions = 64;

    /// <summary>Questions without an answer are logged once in this time, with their number.</summary>
    internal static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    /// <summary>How often the relay pings a quiet connection, and how long it waits for the pong: a dead link is gone after both.</summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly byte[]? _key;
    private readonly bool _asks;
    private readonly TimeSpan _answerTimeout;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationToken _stopping;
    private Link? _link; // the newest connection; null while there is none
    private int _open;

    private readonly Lock _logGate = new();
    private int _unanswered;
    private long? _loggedAt;
    private bool _saidUnanswered;

    /// <param name="key">The public key Relay Services must prove. Null: nobody can connect.</param>
    /// <param name="asks">False when the relay takes the connection, but never asks on it (<c>RelayServices:AsksForApproval</c>).</param>
    public SocketBroadcastApproval(byte[]? key, bool asks, TimeProvider time, ILogger logger, CancellationToken stopping = default, TimeSpan? answerTimeout = null)
    {
        _key = key;
        _asks = asks;
        _time = time;
        _logger = logger;
        _answerTimeout = answerTimeout ?? AnswerTimeout;
        _stopping = stopping;
    }

    // ---- The connection ----

    /// <summary>Tests: whether Relay Services is connected.</summary>
    internal bool IsConnected => Volatile.Read(ref _link) is not null;

    /// <summary>Tests: how many connections there have been.</summary>
    internal int Connections => Volatile.Read(ref _connections);
    private int _connections;

    /// <summary>How long Relay Services gets to prove its key.</summary>
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The route <see cref="BroadcastCheck.Route"/>: Relay Services proves its key and stays for the questions.</summary>
    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = KeepAlive, KeepAliveTimeout = KeepAlive });
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping);
        if (!await LogsInAsync(socket, context.Connection.RemoteIpAddress, ends.Token)) return;
        var link = new Link(socket);
        // The newest wins: when Relay Services comes back, the connection it had may not have ended here yet.
        if (Interlocked.Exchange(ref _link, link) is { } earlier)
        {
            _logger.LogWarning("Relay Services connected its admin module again; the connection before is closed.");
            earlier.End();
        }
        else _logger.LogInformation("The admin module of Relay Services is connected.");
        Interlocked.Increment(ref _connections);
        var why = await link.RunAsync(ends.Token);
        if (Interlocked.CompareExchange(ref _link, null, link) == link)
        {
            if (_asks) _logger.LogWarning("The admin module of Relay Services is no longer connected ({Why}): no web app may broadcast until it is back. Radios and web/ go on.", why);
            else _logger.LogInformation("The admin module of Relay Services is no longer connected ({Why}).", why);
        }
    }

    /// <summary>Challenges whoever connected to prove the private half of the key in the settings, and ends the connection when it does not.</summary>
    private async Task<bool> LogsInAsync(WebSocket socket, System.Net.IPAddress? remote, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LoginTimeout);
        var (oneTimePrivateKey, challenge) = RelayIdentityProof.CreateChallenge();
        try
        {
            await socket.SendAsync(Bytes(new ApprovalChallenge(Convert.ToBase64String(challenge))), WebSocketMessageType.Text, true, limit.Token);
            var buffer = new byte[1_024];
            var part = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
            if (part is { MessageType: WebSocketMessageType.Text, EndOfMessage: true } && Read<ApprovalLogin>(buffer.AsSpan(0, part.Count)) is { } login
                && TryRead(login.PublicKey, RelayIdentityProof.KeyLength, out var shown) && TryRead(login.Answer, RelayIdentityProof.AnswerLength, out var answer))
            {
                if (_key is null || !shown.AsSpan().SequenceEqual(_key))
                    _logger.LogWarning("Refused {Remote} on the endpoint for Relay Services: its public key {Key} is not RelayServices:PublicKey.", remote, Convert.ToBase64String(shown));
                else if (!RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.RelayApproval, oneTimePrivateKey, _key, challenge, BroadcastCheck.LoginName, answer))
                    _logger.LogWarning("Refused {Remote} on the endpoint for Relay Services: it does not hold the private key.", remote);
                else
                {
                    await socket.SendAsync(Bytes(new ApprovalReady(true)), WebSocketMessageType.Text, true, limit.Token);
                    return true;
                }
            }
            else _logger.LogWarning("Refused {Remote} on the endpoint for Relay Services: it does not log in as they do.", remote);
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "not the key in RelayServices:PublicKey", limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            _logger.LogInformation("A connection from {Remote} on the endpoint for Relay Services ended before it logged in.", remote);
        }
        finally { Array.Clear(oneTimePrivateKey); }
        return false;
    }

    private static byte[] Bytes<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, Json);

    private static T? Read<T>(ReadOnlySpan<byte> message) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(message, Json); }
        catch (JsonException) { return null; }
    }

    private static bool TryRead(string? base64, int length, out byte[] value)
    {
        value = new byte[length];
        return base64 is not null && Convert.TryFromBase64String(base64, value, out var written) && written == length;
    }

    /// <summary>One connection of Relay Services, and the questions that are open on it.</summary>
    private sealed class Link(WebSocket socket)
    {
        private readonly ConcurrentDictionary<long, TaskCompletionSource<bool?>> _waiting = new();
        // One sender: a WebSocket takes one message at a time. What does not fit is not asked.
        private readonly Channel<byte[]> _outbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxOpenQuestions) { SingleReader = true });
        private readonly CancellationTokenSource _end = new();
        private long _lastId;
        private volatile bool _ended;

        public void End()
        {
            try { _end.Cancel(); }
            catch (ObjectDisposedException) { } // it has ended by itself
        }

        /// <summary>Yes, no, or null when the answer says neither or the connection ends. Throws when <paramref name="ct"/> is cancelled.</summary>
        public async Task<bool?> AskAsync(BroadcastQuestion question, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _lastId);
            var message = Bytes(question with { Id = id });
            if (message.Length > BroadcastCheck.MaxMessageLength) return null; // no admin can have approved a name of that length
            var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting[id] = answer;
            try
            {
                if (_ended || !_outbox.Writer.TryWrite(message)) return null; // looked at after the question is in the list, which the end empties
                return await answer.Task.WaitAsync(ct);
            }
            finally { _waiting.TryRemove(id, out _); }
        }

        /// <summary>Runs until the connection ends, and says why it did.</summary>
        public async Task<string> RunAsync(CancellationToken ct)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _end.Token);
            var sending = SendAsync(both.Token);
            var why = "closed";
            try { why = await ReceiveAsync(both.Token); }
            catch (OperationCanceledException) { why = "closed here"; }
            catch (Exception ex) { why = ex.Message; } // whatever broke it, it is over, and the relay must not go on asking here
            _ended = true;
            foreach (var open in _waiting.Values) open.TrySetResult(null);
            await both.CancelAsync();
            await sending;
            socket.Abort();
            _end.Dispose();
            return why;
        }

        private async Task SendAsync(CancellationToken ct)
        {
            try { await foreach (var message in _outbox.Reader.ReadAllAsync(ct)) await socket.SendAsync(message, WebSocketMessageType.Text, true, ct); }
            catch (Exception) { _end.Cancel(); } // a connection that takes no question is over
        }

        private async Task<string> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[BroadcastCheck.MaxMessageLength];
            while (true)
            {
                var length = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    if (length == buffer.Length) return "its message is too long";
                    part = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                        return "closed by Relay Services";
                    }
                    length += part.Count;
                }
                while (!part.EndOfMessage);

                BroadcastAnswer? answer;
                try { answer = JsonSerializer.Deserialize<BroadcastAnswer>(buffer.AsSpan(0, length), Json); }
                catch (JsonException) { return "its message cannot be read"; }
                // One that is not waited for any more came too late.
                if (answer?.Id is { } id && _waiting.TryGetValue(id, out var question)) question.TrySetResult(answer.Allowed);
            }
        }
    }

    // ---- The questions ----

    public Task<BroadcastVerdict> ForChannelAsync(string channel, byte hash, CancellationToken cancellationToken)
        => AskAsync(new BroadcastQuestion(Channel: channel, Hash: hash), cancellationToken);

    public Task<BroadcastVerdict> ForMessageAsync(ReadOnlyMemory<byte> provenKey, uint to, CancellationToken cancellationToken)
        => AskAsync(new BroadcastQuestion(From: Convert.ToHexStringLower(provenKey.Span), To: "!" + to.ToString("x8", CultureInfo.InvariantCulture)), cancellationToken);

    private async Task<BroadcastVerdict> AskAsync(BroadcastQuestion question, CancellationToken cancellationToken)
    {
        try
        {
            if (Interlocked.Increment(ref _open) > MaxOpenQuestions) return Unanswered($"{MaxOpenQuestions} questions are open");
            if (Volatile.Read(ref _link) is not { } link) return Unanswered("it is not connected");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_answerTimeout);
            if (await link.AskAsync(question, limit.Token) is not { } allowed) return Unanswered("it did not say yes or no");
            Answered();
            return allowed ? BroadcastVerdict.Allowed : BroadcastVerdict.NotApproved;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return BroadcastVerdict.NoAnswer; } // the client is gone, and Relay Services is not to blame
        catch (OperationCanceledException) { return Unanswered($"nothing within {_answerTimeout.TotalSeconds:0.#} s"); }
        catch (Exception ex) { return Unanswered(ex.Message); }
        finally { Interlocked.Decrement(ref _open); }
    }

    private BroadcastVerdict Unanswered(string why)
    {
        int count;
        lock (_logGate)
        {
            _unanswered++;
            if (_loggedAt is { } last && _time.GetElapsedTime(last) < LogInterval) return BroadcastVerdict.NoAnswer;
            _loggedAt = _time.GetTimestamp();
            _saidUnanswered = true;
            (count, _unanswered) = (_unanswered, 0);
        }
        _logger.LogError("Relay Services gave no answer whether a web app may broadcast ({Why}), so it may not. Questions without an answer since the last such line: {Count}. Radios and web/ go on.", why, count);
        return BroadcastVerdict.NoAnswer;
    }

    private void Answered()
    {
        lock (_logGate)
        {
            if (!_saidUnanswered) return;
            _saidUnanswered = false;
        }
        _logger.LogInformation("Relay Services answers again whether a web app may broadcast.");
    }
}
