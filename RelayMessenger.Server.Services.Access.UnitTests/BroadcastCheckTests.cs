using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// The relay's question (docs/approvals-contract.md §3). A yes puts a web app's packet on the air, so these tests are about what must never
/// get one.
/// </summary>
public class BroadcastCheckTests
{
    private static readonly TestIdentity Admin = new();
    private readonly TestChannel _hikers = new("Hikers");

    /// <summary>A module's connection to a relay that is not there.</summary>
    private sealed class Listener : IRelayPacketHandler
    {
        public IReadOnlyList<string> TopicFilters => ["msh/#"];
        public Task OnPacketAsync(RelayPacket packet, CancellationToken ct) => Task.CompletedTask;
        public Task OnConnectedAsync(RelayConnected connected, CancellationToken ct) => Task.CompletedTask;
        public Task OnAliveAsync(Moment at, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task TheQuestion_IsAnsweredWithoutTheRelay()
    {
        await using var host = await TestHost.StartAsync([Admin], configure: b =>
        {
            b.Services.AddSingleton<Listener>();
            b.Services.AddRelayConnection<Listener>("test", "Test:Relay");
        }, settings: new() { ["Test:Relay:Username"] = "test", ["Test:Relay:Password"] = "test" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync(ServicesRoutes.HealthReady)).StatusCode); // its own connection is down

        Assert.False(await host.MayBroadcastAsync(_hikers));
        await (await host.AsAsync(Admin)).AskBroadcastAsync(_hikers);
        Assert.True(await host.MayBroadcastAsync(_hikers));
    }

    /// <summary>A module may wait for its store for seconds, before a yes and after an approval is gone. The relay waits two, for every packet.</summary>
    [Fact]
    public async Task WhileAModuleHangs_TheQuestionIsAnswered_WithWhatIsSaved()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        var ridge = new TestChannel("Ridge");
        await boss.AskBroadcastAsync(_hikers);
        await ann.AskBroadcastAsync(ridge);

        // Before a yes: nothing is approved yet.
        var checking = host.Rule.Hang();
        var approve = boss.ApproveAsync(Broadcast, ridge.Direct);
        await checking.Reached;
        Assert.True(await host.MayBroadcastAsync(_hikers));
        Assert.False(await host.MayBroadcastAsync(ridge));
        Assert.Equal(ApprovalStates.Pending, await ann.StateAsync(Broadcast, ridge.DirectProof(ann.Identity)));
        Assert.False(approve.IsCompleted);
        checking.GoOn();
        await approve;
        Assert.True(await host.MayBroadcastAsync(ridge));

        // After it is taken back: it is gone already, for the relay and for the modules.
        var deleting = host.Rule.Hang();
        var takeBack = boss.TakeBackAsync(Broadcast, ridge.Direct);
        await deleting.Reached;
        Assert.False(await host.MayBroadcastAsync(ridge));
        Assert.DoesNotContain(ridge.Direct, (await host.Approvals.GetApprovedAsync(Broadcast)).Select(id => id.ToString()));
        Assert.True(await host.MayBroadcastAsync(_hikers));
        Assert.False(takeBack.IsCompleted);
        deleting.GoOn();
        await takeBack;
    }

    [Fact]
    public async Task AChannel_IsAnsweredByItsNameAndHash_FromTheNextPacketOn()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskBroadcastAsync(_hikers);
        Assert.False(await host.MayBroadcastAsync(_hikers)); // asked for is not approved
        await boss.ApproveAsync(Broadcast, _hikers.Direct);
        Assert.True(await host.MayBroadcastAsync(_hikers));

        foreach (var other in new object[] { new BroadcastQuestion(_hikers.Name, _hikers.Hash ^ 1), new BroadcastQuestion("hikers", _hikers.Hash), new BroadcastQuestion("Ridge", _hikers.Hash), new BroadcastQuestion("", 0) })
            Assert.Equal("{\"allowed\":false}", await (await host.QuestionAsync(other)).Content.ReadAsStringAsync());

        await boss.TakeBackAsync(Broadcast, _hikers.Direct);
        Assert.False(await host.MayBroadcastAsync(_hikers));
    }

    [Fact]
    public async Task ApprovedForSomethingElse_IsNotApprovedForBroadcast()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var peer = new TestIdentity();
        foreach (var what in new[] { History, Notifications })
        {
            await boss.AskAsync(what, _hikers.BothSides(Admin));
            await boss.AskAsync(what, [boss.With(peer)]);
        }
        Assert.False(await host.MayBroadcastAsync(_hikers));
        Assert.False(await host.MayBroadcastAsync(Admin, peer.Node));
    }

    [Fact]
    public async Task AMessage_IsAnsweredBothWays_AndForNobodyElse()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var radio = new TestIdentity();
        var boss = await host.AsAsync(Admin);
        await ann.AskAsync(Broadcast, [ann.With(radio)]);
        Assert.False(await host.MayBroadcastAsync(ann.Identity, radio.Node));
        await boss.ApproveAsync(Broadcast, ann.With(radio).Id);

        Assert.True(await host.MayBroadcastAsync(ann.Identity, radio.Node));
        Assert.True(await host.MayBroadcastAsync(radio, ann.Identity.Node));

        var eve = new TestIdentity();
        Assert.False(await host.MayBroadcastAsync(eve, radio.Node));
        Assert.False(await host.MayBroadcastAsync(ann.Identity, eve.Node));
        Assert.False(await host.MayBroadcastAsync(ann.Identity, ann.Identity.Node)); // to herself
        Assert.False(await host.MayBroadcastAsync(ann.Identity, MeshNodeNumber.Broadcast));
        Assert.False(await host.MayBroadcastAsync(Admin, radio.Node)); // an admin is nobody special here

        // A key made to have Ann's node number is not Ann's key.
        var forged = ann.Identity.CollidingKey();
        Assert.Equal(ann.Identity.Node, MeshNodeNumber.FromPublicKey(Convert.FromBase64String(forged)));
        Assert.False(await host.MayBroadcastAsync(forged, radio.Node));

        await boss.TakeBackAsync(Broadcast, ann.With(radio).Id);
        Assert.False(await host.MayBroadcastAsync(ann.Identity, radio.Node));
    }

    [Fact]
    public async Task APacketOnAChannelsTopic_IsAnsweredByItsChannelAlone_NeverByAConversation()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var radio = new TestIdentity();
        await boss.AskAsync(Broadcast, [boss.With(radio)]);

        // A NodeInfo to that one radio goes on a channel's topic: the approved conversation does not cover it, and the question cannot say both.
        Assert.False(await host.MayBroadcastAsync(_hikers));
        var from = Convert.ToHexStringLower(Admin.PublicKey);
        var to = "!" + radio.Node.ToString("x8");
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await host.QuestionAsync(new BroadcastQuestion(_hikers.Name, _hikers.Hash, from, to))));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await host.QuestionAsync(new BroadcastQuestion(_hikers.Name, _hikers.Hash, To: to))));

        await boss.AskBroadcastAsync(_hikers);
        Assert.True(await host.MayBroadcastAsync(_hikers));
    }

    [Fact]
    public async Task AnythingButOneOfTheTwoForms_IsNoAnswer()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var key = Convert.ToHexStringLower(Admin.PublicKey);
        object[] malformed =
        [
            new BroadcastQuestion(), new BroadcastQuestion("Hikers"), new BroadcastQuestion(Hash: 1), new BroadcastQuestion("Hikers", 256), new BroadcastQuestion("Hikers", -1),
            new BroadcastQuestion(From: key), new BroadcastQuestion(To: "!00002601"), new BroadcastQuestion(From: key[1..], To: "!00002601"),
            new BroadcastQuestion(From: "z" + key[1..], To: "!00002601"), new BroadcastQuestion(From: key, To: "00002601"), new BroadcastQuestion(From: key, To: "!2601"),
            new BroadcastQuestion(From: key, To: "!0000260x"), new BroadcastQuestion(From: Admin.Key, To: "!00002601"), new { channel = 5, hash = "x" },
        ];
        foreach (var question in malformed) Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await host.QuestionAsync(question)));
    }

    [Fact]
    public async Task OnlyTheSharedKey_OpensTheRoute()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        await boss.AskBroadcastAsync(_hikers);
        var question = new BroadcastQuestion(_hikers.Name, _hikers.Hash);
        foreach (var key in new[] { null, "", "wrong", TestHost.RelayKey + "x", TestHost.RelayKey[1..], TestHost.RelayKey.ToUpperInvariant(), boss.Token }) // no identity token, not even an admin's
            Assert.Equal((401, ServicesErrors.NotProven), await TestHost.ErrorOf(await host.QuestionAsync(question, key)));
        Assert.Equal(HttpStatusCode.OK, (await host.QuestionAsync(question)).StatusCode);

        // And the shared key opens nothing else.
        foreach (var path in new[] { ServicesRoutes.AccessMe, ServicesRoutes.ApprovalsAdmin })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestHost.RelayKey);
            Assert.Equal((401, ServicesErrors.NotProven), await TestHost.ErrorOf(await host.Client.SendAsync(request)));
        }
    }

    [Fact]
    public async Task ARequestWithAnOrigin_IsRefused_AnAllowedOneToo()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        await (await host.AsAsync(Admin)).AskBroadcastAsync(_hikers);
        var question = new BroadcastQuestion(_hikers.Name, _hikers.Hash);
        foreach (var origin in new[] { TestHost.WebApp, "https://evil.example.com", "null" })
            Assert.Equal(HttpStatusCode.Forbidden, (await host.QuestionAsync(question, origin: origin)).StatusCode);

        var allowed = new HttpRequestMessage(HttpMethod.Get, ServicesRoutes.AuthChallenge);
        allowed.Headers.Add("Origin", TestHost.WebApp);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(allowed)).StatusCode); // it is the route, not the origin
    }

    [Fact]
    public async Task WithoutAKey_TheRouteDoesNotExist()
    {
        await using var host = await TestHost.StartAsync([Admin], relayKey: "");
        await (await host.AsAsync(Admin)).AskBroadcastAsync(_hikers);
        var question = new BroadcastQuestion(_hikers.Name, _hikers.Hash);
        foreach (var key in new[] { null, "", TestHost.RelayKey }) Assert.Equal(HttpStatusCode.NotFound, (await host.QuestionAsync(question, key)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(BroadcastCheck.Route)).StatusCode);
    }

    [Fact]
    public async Task TheKey_IsNeverLogged_AndAQuestionLeavesNoLine()
    {
        var log = new RecordingLogs();
        await using var host = await TestHost.StartAsync([Admin], configure: b => b.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(log));
        await host.MayBroadcastAsync(_hikers);
        Assert.DoesNotContain(log.Lines, l => l.StartsWith("RelayMessenger", StringComparison.Ordinal)); // one of ours for each packet would drown the rest
        await host.QuestionAsync(new BroadcastQuestion(_hikers.Name, _hikers.Hash), "a-wrong-key");
        Assert.DoesNotContain(log.Lines, l => l.Contains(TestHost.RelayKey, StringComparison.Ordinal) || l.Contains("a-wrong-key", StringComparison.Ordinal));
    }

    /// <summary>Every line at Information or above, with its category.</summary>
    private sealed class RecordingLogs : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(categoryName, Lines);
        public void Dispose() { }

        private sealed class Logger(string category, System.Collections.Concurrent.ConcurrentQueue<string> lines) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Information;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
            }
        }
    }
}
