using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.RelayBroker.Approval;
using RelayMessenger.Server.RelayBroker.Broker;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>The relay's question on the connection Relay Services opened (docs/approvals-contract.md §3): who may open it, what counts as an answer, and that everything else is none.</summary>
public class SocketBroadcastApprovalTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(150);
    private static readonly string AboutHikers = FakeRelayServices.AboutChannel("Hikers", 113);

    private static Task<BroadcastVerdict> AskAsync(TestApprovalEndpoint relay, CancellationToken token = default) => relay.Approval.ForChannelAsync("Hikers", 113, token);

    // ---- Who may answer ----

    [Fact]
    public async Task OnlyTheHolderOfTheKey_IsAsked_AndNoPrivateKeyIsLogged()
    {
        var log = new CapturingLogger();
        await using var relay = await TestApprovalEndpoint.StartAsync(log: log);
        var (good, other) = (TestRelay.Services, TestIdentity.Create());
        async Task<bool> TryAsync(Func<ClientWebSocket, Task<bool>> logIn)
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(relay.ApprovalUrl, default);
            return await logIn(socket);
        }

        Assert.False(await TryAsync(s => FakeRelayServices.LogInAsync(s, other)));                        // another key pair
        Assert.False(await TryAsync(s => FakeRelayServices.LogInAsync(s, other, shown: good.PublicKey))); // the public key alone proves nothing
        // A proof made for another login is none here: of a web client, or for an MQTT session of Relay Services.
        Assert.False(await TryAsync(s => FakeRelayServices.LogInAsync(s, good, login: RelayIdentityProof.LoginTo.Relay)));
        Assert.False(await TryAsync(s => FakeRelayServices.LogInAsync(s, good, login: RelayIdentityProof.LoginTo.RelayAsServices)));
        Assert.False(await TryAsync(s => FakeRelayServices.LogInAsync(s, good, name: "relay-history-1")));
        foreach (var junk in new[] { "", "null", "{}", "no json", """{"publicKey":"AAAA","answer":"AAAA"}""", new string('x', 2_000) })
            Assert.False(await TryAsync(async s => { await FakeRelayServices.ReadTextAsync(s); await FakeRelayServices.SendTextAsync(s, junk); return await FakeRelayServices.ReadTextAsync(s) is not null; }));
        Assert.Equal(0, relay.Approval.Connections);

        await using var services = await FakeRelayServices.StartAsync(relay);
        services.Approve(AboutHikers);
        Assert.Equal(BroadcastVerdict.Allowed, await AskAsync(relay));
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Warning && l.Text.Contains(other.PublicKeyBase64)); // which one it was
        Assert.All(log.Snapshot(), l => Assert.DoesNotContain(Convert.ToBase64String(good.PrivateKey), l.Text));
    }

    [Fact]
    public async Task AnAnswerSeenOnce_OpensNothingAgain()
    {
        // What somebody on the network between the two servers could read and send again.
        await using var relay = await TestApprovalEndpoint.StartAsync();
        using var first = new ClientWebSocket();
        await first.ConnectAsync(relay.ApprovalUrl, default);
        var challenge = Convert.FromBase64String(System.Text.Json.Nodes.JsonNode.Parse((await FakeRelayServices.ReadTextAsync(first))!)!["challenge"]!.GetValue<string>());
        var seen = $$"""{"publicKey":"{{TestRelay.Services.PublicKeyBase64}}","answer":"{{Convert.ToBase64String(RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.RelayApproval, TestRelay.Services.PrivateKey, challenge, BroadcastCheck.LoginName)!)}}"}""";
        await FakeRelayServices.SendTextAsync(first, seen);
        Assert.NotNull(await FakeRelayServices.ReadTextAsync(first)); // the control: it is the right answer to that challenge

        using var again = new ClientWebSocket();
        await again.ConnectAsync(relay.ApprovalUrl, default);
        await FakeRelayServices.ReadTextAsync(again);
        await FakeRelayServices.SendTextAsync(again, seen);
        Assert.Null(await FakeRelayServices.ReadTextAsync(again));
    }

    [Fact]
    public async Task WithoutAKeyInTheSettings_NobodyGetsIn()
    {
        await using var relay = await TestApprovalEndpoint.StartAsync(hasKey: false);
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(relay.ApprovalUrl, default);
        Assert.False(await FakeRelayServices.LogInAsync(socket, TestRelay.Services));
        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(relay));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task ALostConnection_IsAWarningOnlyWhereTheRelayAsks(bool asks)
    {
        var log = new CapturingLogger();
        await using var relay = await TestApprovalEndpoint.StartAsync(log: log, asks: asks);
        await (await FakeRelayServices.StartAsync(relay)).DisposeAsync();
        for (var i = 0; i < 100 && !log.Snapshot().Any(l => l.Text.Contains("no longer connected")); i++) await Task.Delay(20);
        Assert.Equal(asks ? LogLevel.Warning : LogLevel.Information, Assert.Single(log.Snapshot(), l => l.Text.Contains("no longer connected")).Level);
    }

    [Fact]
    public async Task ItIsAWebSocketOnly()
    {
        await using var relay = await TestApprovalEndpoint.StartAsync();
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new UriBuilder(relay.ApprovalUrl) { Scheme = "http" }.Uri);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task TheNewestConnection_IsAsked_AndTheOneBeforeIsClosed()
    {
        await using var relay = await TestApprovalEndpoint.StartAsync();
        await using var first = await FakeRelayServices.StartAsync(relay);
        first.Answer = _ => new TaskCompletionSource<bool?>().Task;
        var open = AskAsync(relay);
        await first.WaitForQuestionsAsync(1);

        await using var second = await FakeRelayServices.StartAsync(relay);
        second.Approve(AboutHikers);

        await first.Ended.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(BroadcastVerdict.NoAnswer, await open.WaitAsync(TimeSpan.FromSeconds(1))); // not asked again: the web app sends Direct instead
        Assert.Equal(BroadcastVerdict.Allowed, await AskAsync(relay));
        Assert.True(relay.Approval.IsConnected); // the end of the first took nothing from the second
        Assert.Single(first.Questions);
    }

    // ---- The question ----

    [Fact]
    public async Task TheQuestion_CarriesNothingElseOfThePacket_AndEachHasItsNumber()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = _ => Task.FromResult<bool?>(true);
        var me = TestIdentity.Create();

        Assert.Equal(BroadcastVerdict.Allowed, await services.Relay.Approval.ForChannelAsync("Café", 0, default));
        Assert.Equal(BroadcastVerdict.Allowed, await services.Relay.Approval.ForMessageAsync(me.PublicKey, 0xAB, default));

        Assert.Equal(["""{"channel":"Caf\u00E9","hash":0,"id":1}""", $$"""{"from":"{{Convert.ToHexStringLower(me.PublicKey)}}","to":"!000000ab","id":2}"""], services.RawQuestions);
    }

    [Fact]
    public async Task AQuestionThatIsTooLong_IsNotAsked()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = _ => Task.FromResult<bool?>(true);
        Assert.Equal(BroadcastVerdict.NoAnswer, await services.Relay.Approval.ForChannelAsync(new string('x', BroadcastCheck.MaxMessageLength), 1, default));
        Assert.Empty(services.Questions);
        Assert.Equal(BroadcastVerdict.Allowed, await AskAsync(services.Relay));
    }

    // ---- The answer ----

    [Theory]
    [InlineData("""{"allowed":true,"id":#}""", BroadcastVerdict.Allowed)]
    [InlineData("""{"allowed":false,"id":#}""", BroadcastVerdict.NotApproved)]
    [InlineData("""{"id":#}""", BroadcastVerdict.NoAnswer)]
    [InlineData("""{"allowed":null,"id":#}""", BroadcastVerdict.NoAnswer)]
    [InlineData("""{"allowed":"true","id":#}""", BroadcastVerdict.NoAnswer)]
    [InlineData("""{"allowed":1,"id":#}""", BroadcastVerdict.NoAnswer)]
    [InlineData("""{"allowed":true}""", BroadcastVerdict.NoAnswer)] // to which question?
    [InlineData("""{"allowed":true,"id":99}""", BroadcastVerdict.NoAnswer)]
    [InlineData("""{"allowed":true,"id":#""", BroadcastVerdict.NoAnswer)]
    [InlineData("true", BroadcastVerdict.NoAnswer)]
    [InlineData("null", BroadcastVerdict.NoAnswer)]
    [InlineData("", BroadcastVerdict.NoAnswer)]
    [InlineData("<html>a proxy's page</html>", BroadcastVerdict.NoAnswer)]
    public async Task OnlyAYesOrNoToThatQuestion_IsAnAnswer(string text, BroadcastVerdict verdict)
    {
        foreach (var message in new[] { false, true })
        {
            await using var relay = await TestApprovalEndpoint.StartAsync(timeout: verdict == BroadcastVerdict.NoAnswer ? Short : null);
            await using var services = await FakeRelayServices.StartAsync(relay);
            services.Raw = id => text.Replace("#", id.ToString());
            Assert.Equal(verdict, message ? await relay.Approval.ForMessageAsync(new byte[32], 7, default) : await AskAsync(relay));
        }
    }

    [Fact]
    public async Task AnAnswerThatIsTooLong_EndsTheConnection()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Raw = id => $$"""{"allowed":true,"id":{{id}},"more":"{{new string('x', 100_000)}}"}""";

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(services.Relay));
        await services.Ended.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Answers_InAnotherOrder_GoToTheirOwnQuestions()
    {
        await using var services = await FakeRelayServices.StartAsync();
        var first = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Answer = question => question == AboutHikers ? first.Task : Task.FromResult<bool?>(false);

        var hikers = AskAsync(services.Relay);
        await services.WaitForQuestionsAsync(1);
        Assert.Equal(BroadcastVerdict.NotApproved, await services.Relay.Approval.ForChannelAsync("Ridge", 1, default));
        Assert.False(hikers.IsCompleted);
        first.SetResult(true);
        Assert.Equal(BroadcastVerdict.Allowed, await hikers);
    }

    [Fact]
    public async Task ALateAnswer_IsNoAnswerToTheNextQuestion()
    {
        await using var relay = await TestApprovalEndpoint.StartAsync(timeout: Short);
        await using var services = await FakeRelayServices.StartAsync(relay);
        services.Raw = _ => null;
        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(relay));

        services.Raw = id => { _ = services.SayAsync($$"""{"allowed":true,"id":{{id - 1}}}"""); return null; };
        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(relay));
    }

    [Fact]
    public async Task AfterTwoSeconds_ThereIsNoAnswer()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Raw = _ => null;
        var clock = Stopwatch.StartNew();

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(services.Relay));

        Assert.Equal(TimeSpan.FromSeconds(2), SocketBroadcastApproval.AnswerTimeout);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.8, 4.5); // a web app takes a relay that is silent for 5 s for dead
    }

    [Fact]
    public async Task WhenTheConnectionEnds_AnOpenQuestionHasNoAnswerAtOnce()
    {
        await using var relay = await TestApprovalEndpoint.StartAsync(timeout: TimeSpan.FromSeconds(30));
        var services = await FakeRelayServices.StartAsync(relay);
        services.Raw = _ => null;
        var question = AskAsync(relay);
        await services.WaitForQuestionsAsync(1);

        await services.DisposeAsync();
        Assert.Equal(BroadcastVerdict.NoAnswer, await question.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(relay).WaitAsync(TimeSpan.FromSeconds(1))); // nobody to ask: no wait
    }

    [Fact]
    public async Task With64QuestionsOpen_OneMoreIsNotAsked_AndHasNoAnswer()
    {
        await using var relay = await TestApprovalEndpoint.StartAsync(timeout: TimeSpan.FromSeconds(30));
        await using var services = await FakeRelayServices.StartAsync(relay);
        var gate = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Answer = _ => gate.Task;
        var open = Enumerable.Range(0, 64).Select(_ => AskAsync(relay)).ToArray();
        await services.WaitForQuestionsAsync(64);

        Assert.Equal(BroadcastVerdict.NoAnswer, await AskAsync(relay).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(64, services.Questions.Length);

        gate.SetResult(true);
        Assert.All(await Task.WhenAll(open), verdict => Assert.Equal(BroadcastVerdict.Allowed, verdict));
        Assert.Equal(BroadcastVerdict.Allowed, await AskAsync(relay)); // each place is free again
    }

    [Fact]
    public async Task AClientThatGoesAway_EndsItsQuestion_AndRelayServicesIsNotBlamed()
    {
        var log = new CapturingLogger();
        await using var relay = await TestApprovalEndpoint.StartAsync(log: log, timeout: TimeSpan.FromSeconds(30));
        await using var services = await FakeRelayServices.StartAsync(relay);
        services.Raw = _ => null;
        using var client = new CancellationTokenSource();
        var question = AskAsync(relay, client.Token);
        await services.WaitForQuestionsAsync(1);

        client.Cancel();

        Assert.Equal(BroadcastVerdict.NoAnswer, await question.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain(log.Snapshot(), l => l.Level >= LogLevel.Warning);
        services.Raw = null;
        Assert.Equal(BroadcastVerdict.NotApproved, await AskAsync(relay)); // the connection goes on for the others
    }

    // ---- The log ----

    /// <summary>A clock whose timestamps move when the test says so.</summary>
    private sealed class StepClock : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    [Fact]
    public async Task QuestionsWithoutAnAnswer_AreLoggedOnceAMinute()
    {
        var (log, clock) = (new CapturingLogger(), new StepClock());
        await using var relay = await TestApprovalEndpoint.StartAsync(log: log, time: clock);
        await using var services = await FakeRelayServices.StartAsync(relay);
        var works = false;
        services.Answer = _ => Task.FromResult<bool?>(works ? true : null);
        (LogLevel Level, string Text)[] Lines() => [.. log.Snapshot().Where(l => l.Text.Contains("whether a web app may broadcast"))];

        for (var i = 0; i < 20; i++) await AskAsync(relay);
        Assert.Equal(LogLevel.Error, Assert.Single(Lines()).Level);

        // Coming and going makes no more lines than being away.
        for (var i = 0; i < 20; i++) { works = i % 2 == 0; await AskAsync(relay); }
        Assert.Equal([LogLevel.Error, LogLevel.Information], Lines().Select(l => l.Level));

        works = false;
        clock.Advance(SocketBroadcastApproval.LogInterval);
        for (var i = 0; i < 5; i++) await AskAsync(relay);
        Assert.Equal([LogLevel.Error, LogLevel.Information, LogLevel.Error], Lines().Select(l => l.Level));
        Assert.Contains("last such line: 30.", Lines()[2].Text); // 19 and 10 that were not logged, and this one
    }
}
