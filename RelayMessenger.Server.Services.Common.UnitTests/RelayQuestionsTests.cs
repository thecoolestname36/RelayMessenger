using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>The connection on which the relay asks whether a web app may broadcast, against a stand-in for the relay's endpoint.</summary>
public class RelayQuestionsTests
{
    /// <summary>The relay's <c>/approval</c>: checks the key, notes each login and hands the test the socket.</summary>
    private sealed class FakeRelay : IAsyncDisposable
    {
        private WebApplication _app = null!;
        public ConcurrentQueue<string> Logins { get; } = new();
        public ConcurrentQueue<string> Paths { get; } = new();
        public volatile int Refuse;
        public volatile bool RefusesKey;
        public volatile WebSocket? Socket;
        public string Url { get; private set; } = "";

        /// <param name="path">Of the MQTT endpoint beside it, as <c>Services:RelayUrl</c> has it.</param>
        public static async Task<FakeRelay> StartAsync(string path = "/msh")
        {
            var relay = new FakeRelay();
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            relay._app = builder.Build();
            relay._app.UseWebSockets();
            relay._app.Run(async context =>
            {
                relay.Paths.Enqueue(context.Request.Path + (context.Request.Headers.Origin.Count > 0 ? " with an origin" : ""));
                if (relay.Refuse != 0) { context.Response.StatusCode = relay.Refuse; return; }
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
                await SendAsync(socket, new ApprovalChallenge(Convert.ToBase64String(challenge)));
                var login = JsonSerializer.Deserialize<ApprovalLogin>(await ReadAsync(socket), JsonSerializerOptions.Web)!;
                relay.Logins.Enqueue(login.PublicKey!);
                Assert.True(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.RelayApproval, oneTime, TestBroker.Key.PublicKey, challenge, BroadcastCheck.LoginName, Convert.FromBase64String(login.Answer!)));
                if (relay.RefusesKey) { await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, null, default); return; }
                await SendAsync(socket, new ApprovalReady(true));
                relay.Socket = socket;
                try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
                catch (OperationCanceledException) { }
            });
            await relay._app.StartAsync();
            relay.Url = relay._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().Replace("http://", "ws://") + path;
            return relay;
        }

        public async Task<string> AskAsync(string question)
        {
            await SendAsync(question);
            return await ReadAsync();
        }

        public Task SendAsync(string text) => Socket!.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);
        private static Task SendAsync<T>(WebSocket socket, T message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web), WebSocketMessageType.Text, true, default);

        public Task<string> ReadAsync() => ReadAsync(Socket!);

        private static async Task<string> ReadAsync(WebSocket socket)
        {
            var buffer = new byte[4_096];
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var part = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
            Assert.Equal((WebSocketMessageType.Text, true), (part.MessageType, part.EndOfMessage));
            return Encoding.UTF8.GetString(buffer, 0, part.Count);
        }

        public async ValueTask DisposeAsync() { Socket?.Abort(); await _app.DisposeAsync(); }
    }

    private sealed class Answers(Func<BroadcastQuestion, Task<bool?>> answer) : IBroadcastAnswers
    {
        public ConcurrentQueue<BroadcastQuestion> Asked { get; } = new();
        public Task<bool?> MayBroadcastAsync(BroadcastQuestion question, CancellationToken ct = default) { Asked.Enqueue(question); return answer(question); }
    }

    private sealed class Lines : ILogger
    {
        public ConcurrentQueue<string> All { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Enqueue(formatter(state, exception));
    }

    private static RelayQuestions Connection(string url, IBroadcastAnswers answers, ILogger? log = null, RelayConnectionRegistry? registry = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        => new("admin", new Uri(url), TestBroker.Key, answers, log ?? new Lines(), registry, delay ?? ((_, ct) => Task.Delay(10, ct)));

    /// <summary>A slash at the end of the address is no other endpoint: MQTT connects with it, too.</summary>
    [Theory, InlineData("/msh", "/approval"), InlineData("/msh/", "/approval"), InlineData("/relay/msh", "/relay/approval"), InlineData("/relay/msh/", "/relay/approval")]
    public async Task LogsInBesideTheMqttEndpoint_AndAnswersEachQuestionByItsNumber(string mqttPath, string path)
    {
        await using var relay = await FakeRelay.StartAsync(mqttPath);
        var answers = new Answers(q => Task.FromResult<bool?>(q.Channel == "Hikers"));
        var registry = new RelayConnectionRegistry();
        var log = new Lines();
        using var connection = Connection(relay.Url, answers, log, registry);
        Assert.Equal([("admin", false)], registry.Snapshot());
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected && relay.Socket is not null, "the connection");

        Assert.Equal([("admin", true)], registry.Snapshot());
        Assert.Equal(Convert.ToBase64String(TestBroker.Key.PublicKey), Assert.Single(relay.Logins));
        Assert.Equal(path, Assert.Single(relay.Paths));
        await Wait.UntilAsync(() => log.All.Count == 1, "the line of the connection");
        Assert.Equal("""{"allowed":true,"id":7}""", await relay.AskAsync("""{"channel":"Hikers","hash":113,"id":7}"""));
        Assert.Equal("""{"allowed":false,"id":8}""", await relay.AskAsync("""{"from":"07a3","to":"!00002601","id":8}"""));
        Assert.Equal([new BroadcastQuestion("Hikers", 113, Id: 7), new BroadcastQuestion(From: "07a3", To: "!00002601", Id: 8)], answers.Asked);
        Assert.Single(log.All); // a line for each packet would drown the rest
        await connection.StopAsync(default);
        Assert.False(connection.IsConnected);
    }

    [Fact]
    public async Task WhatCannotBeAnswered_GetsNoYesAndNoNo_AndTheNextQuestionIsAnswered()
    {
        await using var relay = await FakeRelay.StartAsync();
        var answers = new Answers(q => q.Channel switch { "breaks" => throw new InvalidOperationException("a secret detail"), "no form" => Task.FromResult<bool?>(null), _ => Task.FromResult<bool?>(true) });
        var log = new Lines();
        using var connection = Connection(relay.Url, answers, log);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected && relay.Socket is not null, "the connection");

        Assert.Equal("""{"id":1}""", await relay.AskAsync("""{"channel":"no form","id":1}"""));
        Assert.Equal("""{"id":2}""", await relay.AskAsync("""{"channel":"breaks","id":2}"""));
        // These have no number to answer by.
        foreach (var text in new[] { "", "null", "no json", """{"channel":"Hikers","hash":1}""", """{"channel":5,"hash":"x","id":3}""" }) await relay.SendAsync(text);
        Assert.Equal("""{"allowed":true,"id":4}""", await relay.AskAsync("""{"channel":"Hikers","hash":1,"id":4}"""));
        Assert.Single(relay.Logins); // on the same connection
        Assert.DoesNotContain(log.All, l => l.Contains("secret"));
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task AfterTheConnectionIsLost_ItConnectsAgain()
    {
        await using var relay = await FakeRelay.StartAsync();
        using var connection = Connection(relay.Url, new Answers(_ => Task.FromResult<bool?>(true)));
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected && relay.Socket is not null, "the connection");
        var first = relay.Socket;
        first!.Abort();
        await Wait.UntilAsync(() => relay.Socket != first && connection.IsConnected, "the connection after it was lost");
        Assert.Equal("""{"allowed":true,"id":1}""", await relay.AskAsync("""{"channel":"Hikers","hash":1,"id":1}"""));
        await connection.StopAsync(default);
    }

    [Theory, InlineData(0, "refused the key"), InlineData(404, "not the relay's endpoint for Relay Services"), InlineData(503, "503")]
    public async Task ARefusal_IsNamedInTheLog_WithoutThePrivateKey_AndTriedAgainWithABackoff(int status, string named)
    {
        await using var relay = await FakeRelay.StartAsync();
        relay.Refuse = status;
        relay.RefusesKey = status == 0;
        var (log, waits) = (new Lines(), new ConcurrentQueue<TimeSpan>());
        using var connection = Connection(relay.Url, new Answers(_ => Task.FromResult<bool?>(true)), log, delay: (wait, ct) => { waits.Enqueue(wait); return Task.Delay(5, ct); });
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => waits.Count >= 5, "some attempts");
        Assert.Single(log.All); // one reason, one line, however often it is tried
        relay.Refuse = 0;
        relay.RefusesKey = false;
        await Wait.UntilAsync(() => connection.IsConnected, "the connection");

        Assert.Equal([1, 2, 2, 2, 2], waits.Take(5).Select(w => (int)w.TotalSeconds)); // never long: without this connection no web app may broadcast
        Assert.Contains(log.All, l => l.Contains(named) && l.Contains(new Uri(relay.Url).Authority + "/approval")); // the address that was tried
        if (status == 0) Assert.Contains(log.All, l => l.Contains(named) && l.Contains(Convert.ToBase64String(TestBroker.Key.PublicKey))); // what to put into the relay's settings
        Assert.DoesNotContain(log.All, l => l.Contains(Convert.ToBase64String(TestBroker.Key.PrivateKey)));
        await connection.StopAsync(default);
    }
}
