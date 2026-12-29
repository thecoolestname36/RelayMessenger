using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RelayMessenger.Server.RelayBroker.Settings;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>
/// Relay Services as the relay sees it: a WebSocket that proves its key on the relay's <c>/approval</c> and answers the question of
/// docs/approvals-contract.md §3 from what the test approved. It keeps every question as the bytes that came in, less the id that numbers it.
/// </summary>
internal sealed class FakeRelayServices : IAsyncDisposable
{
    private readonly TestApprovalEndpoint _relay;
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _down = new();
    private readonly HashSet<string> _approved = new();
    private readonly List<string> _questions = new();
    private readonly ConcurrentQueue<string> _raw = new();
    private readonly bool _ownsRelay;
    private Task _reading = Task.CompletedTask;
    private bool _isDown;

    private FakeRelayServices(TestApprovalEndpoint relay, bool ownsRelay) { _relay = relay; _ownsRelay = ownsRelay; }

    /// <summary>The endpoint it is connected to.</summary>
    public TestApprovalEndpoint Relay => _relay;

    /// <summary>Answers in place of the approvals, when a test sets it. It gets the question's JSON without its id. Null: an answer that says neither yes nor no.</summary>
    public volatile Func<string, Task<bool?>>? Answer;

    /// <summary>Sends this in place of an answer, when a test sets it. It gets the question's id. Null: nothing.</summary>
    public volatile Func<long, string?>? Raw;

    public string[] Questions { get { lock (_questions) return [.. _questions]; } }

    /// <summary>The questions as they came in.</summary>
    public string[] RawQuestions => [.. _raw];

    /// <summary>Done when the connection is over.</summary>
    public Task Ended => _reading;

    /// <summary>The question about a packet on a channel's topic, byte for byte.</summary>
    public static string AboutChannel(string name, byte hash) => $$"""{"channel":"{{name}}","hash":{{hash}}}""";

    /// <summary>The question about a sealed message, byte for byte.</summary>
    public static string AboutMessage(TestIdentity from, uint to) => $$"""{"from":"{{Convert.ToHexStringLower(from.PublicKey)}}","to":"!{{to:x8}}"}""";

    public void Approve(string question) { lock (_approved) _approved.Add(question); }
    public void Withdraw(string question) { lock (_approved) _approved.Remove(question); }

    /// <summary>Connected and logged in, on an endpoint of its own unless it is given one.</summary>
    public static async Task<FakeRelayServices> StartAsync(TestApprovalEndpoint? relay = null)
    {
        var fake = new FakeRelayServices(relay ?? await TestApprovalEndpoint.StartAsync(), relay is null);
        var before = fake._relay.Approval.Connections;
        await fake._socket.ConnectAsync(fake._relay.ApprovalUrl, default);
        Assert.True(await LogInAsync(fake._socket, TestRelay.Services));
        // The handshake is over here a moment before the relay has taken the connection for its questions.
        for (var i = 0; i < 500 && fake._relay.Approval.Connections == before; i++) await Task.Delay(10);
        fake._reading = Task.Run(fake.ReadAsync);
        return fake;
    }

    /// <summary>Answers the relay's challenge with <paramref name="key"/>, showing <paramref name="shown"/> as its public half. Whether the relay takes it.</summary>
    public static async Task<bool> LogInAsync(ClientWebSocket socket, TestIdentity key, byte[]? shown = null, RelayIdentityProof.LoginTo login = RelayIdentityProof.LoginTo.RelayApproval, string name = BroadcastCheck.LoginName)
    {
        var challenge = Convert.FromBase64String(JsonNode.Parse((await ReadTextAsync(socket))!)!["challenge"]!.GetValue<string>());
        var answer = RelayIdentityProof.Answer(login, key.PrivateKey, challenge, name)!;
        await SendTextAsync(socket, JsonSerializer.Serialize(new ApprovalLogin(Convert.ToBase64String(shown ?? key.PublicKey), Convert.ToBase64String(answer)), JsonSerializerOptions.Web));
        return await ReadTextAsync(socket) is { } ready && JsonNode.Parse(ready)!["ready"]!.GetValue<bool>();
    }

    public static Task SendTextAsync(ClientWebSocket socket, string text) => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);

    /// <summary>One message; null when the relay closes.</summary>
    public static async Task<string?> ReadTextAsync(ClientWebSocket socket)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var buffer = new byte[4_096];
        var part = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
        return part.MessageType == WebSocketMessageType.Close ? null : Encoding.UTF8.GetString(buffer, 0, part.Count);
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var length = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await _socket.ReceiveAsync(buffer.AsMemory(length), _down.Token);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    length += part.Count;
                }
                while (!part.EndOfMessage);
                var text = Encoding.UTF8.GetString(buffer, 0, length);
                _raw.Enqueue(text);
                _ = AnswerAsync(text); // each by itself, so one that is held up holds up no other
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
    }

    private async Task AnswerAsync(string text)
    {
        var id = JsonNode.Parse(text)!["id"]!.GetValue<long>();
        var question = text.Replace($",\"id\":{id}}}", "}");
        lock (_questions) _questions.Add(question);
        string? say;
        if (Raw is { } raw) say = raw(id);
        else
        {
            bool? allowed;
            if (Answer is { } answer) allowed = await answer(question);
            else lock (_approved) allowed = _approved.Contains(question);
            say = JsonSerializer.Serialize(new BroadcastAnswer(allowed, id), JsonSerializerOptions.Web);
        }
        if (say is not null) await SayAsync(say);
    }

    public async Task SayAsync(string text)
    {
        await _sending.WaitAsync();
        try { await _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, _down.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidOperationException) { }
        finally { _sending.Release(); }
    }

    public async Task WaitForQuestionsAsync(int count)
    {
        for (var i = 0; i < 250 && Questions.Length < count; i++) await Task.Delay(20);
        Assert.True(Questions.Length >= count, $"expected {count} questions, got {Questions.Length}");
    }

    /// <summary>A relay that has these Relay Services registered.</summary>
    public Task<TestRelay> RegisteredRelayAsync(RateLimitOptions? limits = null) => TestRelay.StartAsync(approval: _relay.Approval, limits: limits);

    /// <summary>Relay Services goes down: its connection ends without a goodbye.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_isDown) return;
        _isDown = true;
        await _down.CancelAsync();
        _socket.Abort();
        await _reading;
        for (var i = 0; i < 250 && _relay.Approval.IsConnected; i++) await Task.Delay(20);
        if (_ownsRelay) await _relay.DisposeAsync(); // the relay goes on asking, and finds nobody
    }
}

/// <summary>Envelopes built field by field, for what no app and no radio would send.</summary>
internal static class Proto
{
    public static byte[] Varint(int field, ulong value) => [.. Number((uint)field << 3), .. Number(value)];
    public static byte[] Fixed32(int field, uint value) => [.. Number(((uint)field << 3) | 5), .. BitConverter.GetBytes(value)];
    public static byte[] Bytes(int field, params byte[] value) => [.. Number(((uint)field << 3) | 2), .. Number((ulong)value.Length), .. value];
    public static byte[] Text(int field, string value) => Bytes(field, System.Text.Encoding.UTF8.GetBytes(value));

    public static byte[] Number(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
        bytes.Add((byte)value);
        return [.. bytes];
    }

    /// <summary>A <c>MeshPacket</c> on channel hash 113 with this payload field, an <c>encrypted</c> one unless given.</summary>
    public static byte[] Packet(uint from = 7, uint to = uint.MaxValue, uint id = 1, ulong channel = 113, byte[]? payload = null)
        => [.. Fixed32(1, from), .. Fixed32(2, to), .. Varint(3, channel), .. payload ?? Bytes(5, 1, 2, 3, 4), .. Fixed32(6, id)];

    /// <summary>An open payload: <c>decoded</c>, a text.</summary>
    public static byte[] Open => Bytes(4, [.. Varint(1, 1), .. Text(2, "hello")]);

    public static byte[] Envelope(byte[] packet, string channel = "Hikers") => [.. Bytes(1, packet), .. Text(2, channel), .. Text(3, "!gate")];
}
