using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Relay.Approval;
using RelayMessenger.Server.Relay.Broker;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>The relay's one call to another server (docs/approvals-contract.md §3): what counts as an answer, and that everything else is none.</summary>
public class HttpBroadcastApprovalTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(150);

    private static Task<BroadcastVerdict> AskAsync(HttpBroadcastApproval caller, CancellationToken token = default) => caller.ForChannelAsync("Hikers", 113, token);

    [Fact]
    public async Task TheQuestion_IsAPostWithTheSharedKey_AndCarriesNothingElseOfThePacket()
    {
        await using var services = await FakeRelayServices.StartAsync();
        var me = TestIdentity.Create();
        var seen = new List<string>();
        services.Answer = (context, _) =>
        {
            var request = context.Request;
            seen.Add($"{request.Method} {request.Path}{request.QueryString} {request.ContentType} {request.Headers.Authorization} origin:{request.Headers.Origin} cookie:{request.Headers.Cookie}");
            return FakeRelayServices.Say(context, true);
        };
        using var caller = FakeRelayServices.Caller(services.Url + "/"); // an origin with its slash is one, too

        Assert.Equal(BroadcastVerdict.Allowed, await caller.ForChannelAsync("Café", 0, default));
        Assert.Equal(BroadcastVerdict.Allowed, await caller.ForMessageAsync(me.PublicKey, 0xAB, default));

        Assert.All(seen, s => Assert.Equal($"POST /internal/v1/broadcast/check application/json; charset=utf-8 Bearer {FakeRelayServices.Key} origin: cookie:", s));
        Assert.Equal(2, seen.Count);
        Assert.Equal(["""{"channel":"Caf\u00E9","hash":0}""", $$"""{"from":"{{Convert.ToHexStringLower(me.PublicKey)}}","to":"!000000ab"}"""], services.Questions);
    }

    [Theory]
    [InlineData(200, """{"allowed":true}""", BroadcastVerdict.Allowed)]
    [InlineData(200, """{"allowed":false}""", BroadcastVerdict.NotApproved)]
    [InlineData(200, """{}""", BroadcastVerdict.NoAnswer)]
    [InlineData(200, """{"allowed":null}""", BroadcastVerdict.NoAnswer)]
    [InlineData(200, """{"allowed":"true"}""", BroadcastVerdict.NoAnswer)]
    [InlineData(200, """{"allowed":1}""", BroadcastVerdict.NoAnswer)]
    [InlineData(200, "true", BroadcastVerdict.NoAnswer)]
    [InlineData(200, "null", BroadcastVerdict.NoAnswer)]
    [InlineData(200, "", BroadcastVerdict.NoAnswer)]
    [InlineData(200, """{"allowed":true""", BroadcastVerdict.NoAnswer)]
    [InlineData(200, "<html>a proxy's page</html>", BroadcastVerdict.NoAnswer)]
    [InlineData(201, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    [InlineData(202, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    [InlineData(400, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    [InlineData(401, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    [InlineData(403, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    [InlineData(404, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    [InlineData(500, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    [InlineData(503, """{"allowed":true}""", BroadcastVerdict.NoAnswer)]
    public async Task OnlyA200ThatSaysAllowed_IsAnAnswer(int status, string body, BroadcastVerdict verdict)
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = async (context, _) => { context.Response.StatusCode = status; await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(body)); };
        using var caller = FakeRelayServices.Caller(services.Url);

        Assert.Equal(verdict, await AskAsync(caller));
        Assert.Equal(verdict, await caller.ForMessageAsync(new byte[32], 7, default));
    }

    [Fact]
    public async Task ARedirect_IsNotFollowed_SoTheQuestionGoesNowhereElse()
    {
        await using var elsewhere = await FakeRelayServices.StartAsync();
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = (context, _) => { context.Response.StatusCode = 307; context.Response.Headers.Location = elsewhere.Url + "/internal/v1/broadcast/check"; return Task.CompletedTask; };
        using var caller = FakeRelayServices.Caller(services.Url);

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(caller));
        Assert.Equal(0, elsewhere.Requests);
    }

    /// <summary>A proxy for one port, so the other tests that run meanwhile do not see it.</summary>
    private sealed class ProxyFor(int port, Uri proxy) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => proxy;
        public bool IsBypassed(Uri host) => host.Port != port;
    }

    [Fact]
    public async Task AProxyOfTheMachine_IsNotUsed()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Approve(FakeRelayServices.AboutChannel("Hikers", 113));
        var before = HttpClient.DefaultProxy; // what HTTP_PROXY sets
        HttpClient.DefaultProxy = new ProxyFor(new Uri(services.Url).Port, new Uri("http://127.0.0.1:1"));
        try
        {
            using var caller = FakeRelayServices.Caller(services.Url);
            Assert.Equal(BroadcastVerdict.Allowed, await AskAsync(caller));
        }
        finally { HttpClient.DefaultProxy = before; }
    }

    [Fact]
    public async Task AnAnswerThatIsTooLong_IsNone()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = (context, _) => context.Response.WriteAsync("""{"allowed":true,"more":" """ + new string('x', 100_000) + "\"}");
        using var caller = FakeRelayServices.Caller(services.Url);

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(caller));
    }

    [Fact]
    public async Task AfterTwoSeconds_ThereIsNoAnswer()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = (context, _) => Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
        using var caller = FakeRelayServices.Caller(services.Url);
        var clock = Stopwatch.StartNew();

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(caller));

        Assert.Equal(TimeSpan.FromSeconds(2), HttpBroadcastApproval.AnswerTimeout);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.8, 4.5); // a web app takes a relay that is silent for 5 s for dead
    }

    [Fact]
    public async Task TheTime_CoversTheWholeAnswer_NotOnlyItsStart()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = async (context, _) =>
        {
            await context.Response.WriteAsync("{\"allowed\":");
            await context.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
        };
        using var caller = FakeRelayServices.Caller(services.Url, timeout: Short);

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(caller).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task With64QuestionsOpen_OneMoreIsNotAsked_AndHasNoAnswer()
    {
        await using var services = await FakeRelayServices.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Answer = async (context, _) => { await gate.Task; await FakeRelayServices.Say(context, true); };
        using var caller = FakeRelayServices.Caller(services.Url, timeout: TimeSpan.FromSeconds(30));
        var open = Enumerable.Range(0, 64).Select(_ => AskAsync(caller)).ToArray();
        await services.WaitForQuestionsAsync(64);

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(caller).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(64, services.Questions.Length);

        gate.SetResult();
        Assert.All(await Task.WhenAll(open), verdict => Assert.Equal(BroadcastVerdict.Allowed, verdict));
        Assert.Equal(BroadcastVerdict.Allowed, await AskAsync(caller)); // each place is free again
    }

    [Fact]
    public async Task AClientThatGoesAway_EndsItsQuestion_AndRelayServicesIsNotBlamed()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = (context, _) => Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
        var log = new CapturingLogger();
        using var caller = FakeRelayServices.Caller(services.Url, log: log, timeout: TimeSpan.FromSeconds(30));
        using var client = new CancellationTokenSource();
        var question = AskAsync(caller, client.Token);
        await services.WaitForQuestionsAsync(1);

        client.Cancel();

        Assert.Equal(BroadcastVerdict.NoAnswer, await question.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(log.Snapshot());
    }

    [Theory]
    [InlineData("127.0.0.1:5100", FakeRelayServices.Key)]
    [InlineData("ftp://127.0.0.1", FakeRelayServices.Key)]
    [InlineData("/internal", FakeRelayServices.Key)]
    [InlineData("   ", FakeRelayServices.Key)]
    [InlineData("http://127.0.0.1:5100/services", FakeRelayServices.Key)] // an origin has no path: the question's is the relay's to add
    [InlineData("http://127.0.0.1:5100?a=b", FakeRelayServices.Key)]
    [InlineData("http://user:hidden@127.0.0.1:5100", FakeRelayServices.Key)]
    [InlineData("http://127.0.0.1:5100", null)]
    [InlineData("http://127.0.0.1:5100", "")]
    [InlineData("http://127.0.0.1:5100", "two\nlines")]
    [InlineData("http://127.0.0.1:5100", "clé")]
    public async Task SettingsThatCannotWork_AreAnErrorAtTheStart_AndGiveNoAnswer(string url, string? key)
    {
        var log = new CapturingLogger();
        using var caller = FakeRelayServices.Caller(url, key, log);

        var line = Assert.Single(log.Snapshot());
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(caller));
        Assert.All(log.Snapshot(), l => { Assert.DoesNotContain("hidden", l.Text); if (key?.Length > 0) Assert.DoesNotContain(key, l.Text); });
    }

    /// <summary>A clock whose timestamps move when the test says so.</summary>
    private sealed class StepClock : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    [Fact]
    public async Task QuestionsWithoutAnAnswer_AreLoggedOnceAMinute_AndNeverTheKey()
    {
        await using var services = await FakeRelayServices.StartAsync();
        var works = false;
        services.Answer = (context, _) => { if (works) return FakeRelayServices.Say(context, true); context.Response.StatusCode = 503; return Task.CompletedTask; };
        var (log, clock) = (new CapturingLogger(), new StepClock());
        using var caller = FakeRelayServices.Caller(services.Url, log: log, time: clock);

        for (var i = 0; i < 20; i++) await AskAsync(caller);
        var first = Assert.Single(log.Snapshot());
        Assert.Equal(LogLevel.Error, first.Level);
        Assert.Contains("503", first.Text);

        // Coming and going makes no more lines than being away.
        for (var i = 0; i < 20; i++) { works = i % 2 == 0; await AskAsync(caller); }
        Assert.Equal([LogLevel.Error, LogLevel.Information], log.Snapshot().Select(l => l.Level));

        works = false;
        clock.Advance(HttpBroadcastApproval.LogInterval);
        for (var i = 0; i < 5; i++) await AskAsync(caller);
        Assert.Equal([LogLevel.Error, LogLevel.Information, LogLevel.Error], log.Snapshot().Select(l => l.Level));
        Assert.Contains("last such line: 30.", log.Snapshot()[2].Text); // 19 and 10 that were not logged, and this one
        Assert.All(log.Snapshot(), l => Assert.DoesNotContain(FakeRelayServices.Key, l.Text));
    }

    [Fact]
    public async Task AWrongKey_IsNamedInTheLog()
    {
        await using var services = await FakeRelayServices.StartAsync();
        var log = new CapturingLogger();
        using var caller = FakeRelayServices.Caller(services.Url, "another-key", log);

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(caller));

        var line = Assert.Single(log.Snapshot());
        Assert.Contains("Approval:Key", line.Text);
        Assert.DoesNotContain("another-key", line.Text);
    }
}
