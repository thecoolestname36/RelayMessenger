using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The identity token, REST and the hub of <see cref="RelayServicesClient"/> against a fake Services.</summary>
public class RelayServicesClientTests
{
    private const string Url = "https://services.test";

    private sealed class FakeHub : IServicesHubLink
    {
        public bool IsConnected { get; set; }
        public readonly List<ConversationProof[]> Watches = [];
        public event Action? AccessChanged;
        public event Action<int>? AdminChanged;
        public event Action<string>? StatusChanged;
        public event Action? Reconnected;
        public event Action? Closed;
        public bool Disposed;
        public Task StartAsync(CancellationToken ct) { IsConnected = true; return Task.CompletedTask; }
        public Task WatchAsync(ConversationProof[] c, CancellationToken ct) { Watches.Add(c); return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; IsConnected = false; return ValueTask.CompletedTask; }
        public void RaiseAccess() => AccessChanged?.Invoke();
        public void RaiseAdmin(int n) => AdminChanged?.Invoke(n);
        public void RaiseStatus(string c) => StatusChanged?.Invoke(c);
        public void RaiseReconnected() => Reconnected?.Invoke();
        public void RaiseClosed() { IsConnected = false; Closed?.Invoke(); }
    }

    private sealed class Server : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Path, string? Auth, string Body)> Requests = [];
        public int Token = 0;
        public bool Down;
        public Func<string, HttpResponseMessage?>? Override;
        public string Access = "approved";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("down");
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            lock (Requests) Requests.Add((request.Method, path, request.Headers.Authorization?.ToString(), body));
            if (Override?.Invoke(path) is { } custom) return custom;
            if (path == ServicesRoutes.AuthChallenge)
            {
                var (_, challenge) = RelayIdentityProof.CreateChallenge();
                return Json(new ChallengeResponse("id1", Convert.ToBase64String(challenge)));
            }
            if (path == ServicesRoutes.AuthToken) return Json(new TokenResponse("tok" + Interlocked.Increment(ref Token), 0, "!00000001"));
            if (path == ServicesRoutes.AccessMe) return Json(new AccessMeResponse(Access));
            if (path == ServicesRoutes.HistorySync) return Json(new HistorySyncResponse([], 12345));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        public static HttpResponseMessage Json<T>(T value) where T : class
            => new(HttpStatusCode.OK) { Content = new ByteArrayContent(ServicesJson.Serialize(value)) { Headers = { ContentType = new("application/json") } } };

        public int Count(string path) { lock (Requests) return Requests.Count(r => r.Path == path); }
    }

    private static readonly ConversationProof[] Watched = [TestIds.DmProof(1, 2)];

    private readonly Server _server = new();
    private readonly List<FakeHub> _hubs = [];
    private FakeHub _hub => _hubs.Count > 0 ? _hubs[^1] : new FakeHub();
    private readonly MeshIdentityService _identity;
    private readonly DateTime _t0 = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private DateTime _now;

    public RelayServicesClientTests()
    {
        var storage = new Mock<IStorageInterop>();
        _identity = new MeshIdentityService(storage.Object, NullLogger<MeshIdentityService>.Instance);
        _now = _t0;
    }

    private RelayServicesClient Client(string url = Url)
        => new(new HttpClient(_server), url, _identity, null, _ => { var hub = new FakeHub(); _hubs.Add(hub); return hub; }, () => _now) { RetryDelay = _ => TimeSpan.FromMilliseconds(20) };

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task NoUrl_IsNotAvailable_AndCallsAreUnreachable()
    {
        var client = Client("");
        Assert.False(client.IsAvailable);
        var r = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.True(r.Unreachable);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Token_IsProvedWithTheIdentity_AndSentAsBearer()
    {
        var client = Client();
        var r = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);

        Assert.True(r.Ok);
        Assert.Equal("approved", r.Value!.Access);
        var tokenRequest = _server.Requests.Single(x => x.Path == ServicesRoutes.AuthToken);
        var body = ServicesJson.Deserialize<TokenRequest>(Encoding.UTF8.GetBytes(tokenRequest.Body))!;
        var me = await _identity.GetAsync();
        Assert.Equal(Convert.ToBase64String(me.PublicKey), body.Key);
        Assert.Equal("id1", body.ChallengeId);
        Assert.Equal("Bearer tok1", _server.Requests.Last(x => x.Path == ServicesRoutes.AccessMe).Auth);
    }

    [Fact]
    public async Task Token_IsReused_UntilItExpires()
    {
        var client = Client();
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.Equal(1, _server.Count(ServicesRoutes.AuthToken));

        _now = _t0 + ServicesLimits.TokenLifetime; // expired (with its margin)
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.Equal(2, _server.Count(ServicesRoutes.AuthToken));
    }

    [Fact]
    public async Task A401_ProvesAgain_AndRetriesOnce()
    {
        var client = Client();
        var first = true;
        _server.Override = path =>
        {
            if (path != ServicesRoutes.AccessMe || !first) return null;
            first = false;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        };

        var r = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);

        Assert.True(r.Ok);
        Assert.Equal(2, _server.Count(ServicesRoutes.AuthToken));
        Assert.Equal(2, _server.Count(ServicesRoutes.AccessMe));
    }

    [Fact]
    public async Task A401_Twice_IsReturned_NotRetriedForever()
    {
        var client = Client();
        _server.Override = path => path == ServicesRoutes.AccessMe ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;
        var r = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.Equal(401, r.Status);
        Assert.Equal(2, _server.Count(ServicesRoutes.AccessMe));
    }

    [Fact]
    public async Task ANewKey_ProvesAgain()
    {
        var client = Client();
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        await _identity.RegenerateAsync();
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.Equal(2, _server.Count(ServicesRoutes.AuthToken));
    }

    [Fact]
    public async Task AProblem_ItsCodeIsRead()
    {
        var client = Client();
        _server.Override = path => path == ServicesRoutes.HistoryLeases
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"title\":\"x\",\"status\":409,\"code\":\"name-taken\"}", Encoding.UTF8, "application/problem+json") }
            : null;
        var r = await client.SendAsync<HistoryStatus>(HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody("dm:00000001:00000002"));
        Assert.Equal(409, r.Status);
        Assert.Equal(ServicesErrors.NameTaken, r.Code);
    }

    [Fact]
    public async Task Unreachable_IsStatusZero_AndComingBackRaisesReconnected()
    {
        var client = Client();
        var reconnected = 0;
        client.Reconnected += () => reconnected++;
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.True(client.IsReachable);

        _server.Down = true;
        _now += ServicesLimits.TokenLifetime;
        var r = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.True(r.Unreachable);
        Assert.False(client.IsReachable);
        Assert.Equal(0, reconnected);

        _server.Down = false;
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.True(client.IsReachable);
        Assert.Equal(1, reconnected);
    }

    [Fact]
    public async Task NoUrl_IsNotSetUp_AndReconnectDoesNothing()
    {
        var client = Client("");
        Assert.Equal(ServicesState.NotSetUp, client.State);
        Assert.Equal("", client.Address);
        await client.ReconnectAsync();
        Assert.Equal(ServicesState.NotSetUp, client.State);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public void Address_IsTheHost_WithItsPortWhenNotTheDefault()
    {
        Assert.Equal("services.test", Client().Address);
        Assert.Equal("127.0.0.1:5100", Client("http://127.0.0.1:5100/").Address);
    }

    [Fact]
    public async Task State_IsConnectingAtFirst_OfflineOnceUnreachable_AndConnectedWhenBack()
    {
        var client = Client();
        var seen = new List<ServicesState>();
        client.OnChanged += () => { lock (seen) if (seen.Count == 0 || seen[^1] != client.State) seen.Add(client.State); };
        Assert.Equal(ServicesState.Connecting, client.State); // nothing heard yet

        _server.Down = true;
        _ = client.StartAsync();
        await Until(() => client.State == ServicesState.Offline);

        _server.Down = false;
        await Until(() => client.State == ServicesState.Connected && _hub.IsConnected);
        lock (seen) Assert.Equal([ServicesState.Offline, ServicesState.Connected], seen);
    }

    [Fact]
    public async Task Reconnect_WhileOffline_TriesAtOnce_InsteadOfWaitingOutTheBackoff()
    {
        var client = Client();
        client.RetryDelay = _ => TimeSpan.FromHours(1);
        var reconnected = 0;
        client.Reconnected += () => reconnected++;
        _server.Down = true;
        _ = client.StartAsync();
        await Until(() => client.State == ServicesState.Offline);
        await Task.Delay(50); // in the hour's wait now

        _server.Down = false;
        await client.ReconnectAsync();

        await Until(() => client.State == ServicesState.Connected && _hub.IsConnected);
        Assert.Equal("approved", client.Access);
        Assert.Equal(1, reconnected); // the one recovery path, as when Services come back by themselves
    }

    [Fact]
    public async Task Reconnect_WhileConnected_ProvesAgain_GetsANewHub_AndRaisesReconnected()
    {
        var client = Client();
        var reconnected = 0;
        client.Reconnected += () => reconnected++;
        await client.StartAsync();
        await Until(() => _hub.IsConnected);
        await client.WatchAsync(Watched);
        var first = _hub;
        var tokens = _server.Count(ServicesRoutes.AuthToken);

        await client.ReconnectAsync();
        Assert.True(first.Disposed);

        await Until(() => client.State == ServicesState.Connected && _hubs.Count == 2 && _hub.IsConnected && reconnected == 1);
        Assert.Equal(tokens + 1, _server.Count(ServicesRoutes.AuthToken));
        Assert.Equal(Watched, _hub.Watches[^1]); // what it watched is watched again
    }

    [Fact]
    public async Task Reconnect_ThatReachesNothing_EndsOffline_AndKeepsTrying()
    {
        var client = Client();
        await client.StartAsync();
        await Until(() => _hub.IsConnected);

        _server.Down = true;
        await client.ReconnectAsync();
        await Until(() => client.State == ServicesState.Offline);

        _server.Down = false;
        await Until(() => client.State == ServicesState.Connected && _hub.IsConnected);
    }

    [Fact]
    public async Task HistorySync_KeepsItsEpoch()
    {
        var client = Client();
        Assert.Null(client.EpochMs);
        await client.SendAsync<HistorySyncResponse>(HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest([]));
        Assert.Equal(12345, client.EpochMs);
    }

    [Fact]
    public async Task Start_ReadsAccess_AndStartsTheHub_RetryingWhileUnreachable()
    {
        var client = Client();
        _server.Down = true;
        var start = client.StartAsync();
        await Task.Delay(80);
        Assert.False(client.IsReachable);
        Assert.False(_hub.IsConnected);

        _server.Down = false;
        await start;
        await Until(() => _hub.IsConnected);
        Assert.Equal("approved", client.Access);
    }

    [Fact]
    public void TheHubsJson_KnowsConversationProof_FromTheSourceGeneratedContext()
    {
        // The trimmed Release build cannot find a record by reflection: the context must come first in the protocol's resolver chain.
        var builder = new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder();
        // Control: the default chain does not start with it, so the assertion below can fail.
        using (var plain = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder().Services))
            Assert.NotSame(ServicesJsonContext.Default, Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.SignalR.JsonHubProtocolOptions>>(plain).Value.PayloadSerializerOptions.TypeInfoResolverChain.FirstOrDefault());
        SignalRServicesHubLink.Configure(builder);
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(builder.Services);
        var protocol = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetServices<Microsoft.AspNetCore.SignalR.Protocol.IHubProtocol>(provider)
            .OfType<Microsoft.AspNetCore.SignalR.Protocol.JsonHubProtocol>().Single();
        var options = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.SignalR.JsonHubProtocolOptions>>(provider).Value.PayloadSerializerOptions;
        Assert.Same(ServicesJsonContext.Default, options.TypeInfoResolverChain[0]);

        var proofs = new[] { new ConversationProof(TestIds.Dm(1, 2)), new ConversationProof(TestIds.Channel("LongFast", "AQ=="), new string('A', 88)) };
        var message = new Microsoft.AspNetCore.SignalR.Protocol.InvocationMessage(ServicesHub.Watch, [proofs]);
        var written = new System.Buffers.ArrayBufferWriter<byte>();
        protocol.WriteMessage(message, written);
        var json = Encoding.UTF8.GetString(written.WrittenSpan);

        Assert.Contains($"\"target\":\"{ServicesHub.Watch}\"", json);
        Assert.Contains($"\"id\":\"{proofs[1].Id}\"", json);
        Assert.Contains($"\"proof\":\"{proofs[1].Proof}\"", json);
    }

    [Fact]
    public async Task Watch_IsSentAgain_AfterAHubReconnect_AndReconnectedIsRaised()
    {
        var client = Client();
        var reconnected = 0;
        client.Reconnected += () => reconnected++;
        await client.StartAsync();
        await Until(() => _hub.IsConnected);

        await client.WatchAsync(Watched);
        var before = _hub.Watches.Count;
        Assert.Equal(Watched, _hub.Watches[^1]);
        _hub.RaiseReconnected();
        await Until(() => _hub.Watches.Count == before + 1 && reconnected == 1);
        Assert.Equal(Watched, _hub.Watches[^1]);
    }

    [Fact]
    public async Task HubAccessChanged_RefreshesAccess_BeforeItIsRaised()
    {
        var client = Client();
        await client.StartAsync();
        await Until(() => _hub.IsConnected);
        _server.Access = "admin";
        string? seen = null;
        client.AccessChanged += () => seen = client.Access;

        _hub.RaiseAccess();

        await Until(() => seen is not null);
        Assert.Equal("admin", seen);
    }

    [Fact]
    public async Task HubNudges_AreForwarded()
    {
        var client = Client();
        await client.StartAsync();
        await Until(() => _hub.IsConnected);
        var statuses = new List<string>();
        var admins = new List<int>();
        client.StatusChanged += statuses.Add;
        client.AdminChanged += admins.Add;
        _hub.RaiseStatus("ch:1:0123456789abcdef:X");
        _hub.RaiseAdmin(3);
        Assert.Equal(["ch:1:0123456789abcdef:X"], statuses);
        Assert.Equal([3], admins);
    }

    [Fact]
    public async Task AHubThatGaveUp_IsReplaced_OnceServicesAreBack_AndWhatItMissedIsAskedFor()
    {
        var client = Client();
        var reconnected = 0;
        client.Reconnected += () => reconnected++;
        await client.StartAsync();
        await client.WatchAsync(Watched);

        _server.Down = true;
        var dead = _hub;
        dead.RaiseClosed(); // SignalR's own retries are over
        await Task.Delay(80);
        Assert.True(dead.Disposed);
        Assert.Equal(0, reconnected);

        _server.Down = false;
        await Until(() => _hubs.Count >= 2 && _hub.IsConnected && reconnected > 0);
        Assert.Equal(Watched, _hub.Watches[^1]);
        string? seen = null;
        client.StatusChanged += c => seen = c;
        dead.RaiseStatus("dead");
        Assert.Null(seen);
        _hub.RaiseStatus("alive");
        Assert.Equal("alive", seen);
    }

    [Fact]
    public async Task UnreachableForOneCall_IsNoticedToBeBack_WithNobodyCalling()
    {
        var client = Client();
        await client.StartAsync();
        _server.Down = true;
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.False(client.IsReachable);
        _server.Down = false;
        await Until(() => client.IsReachable);
        Assert.Single(_hubs); // the hub was never lost
    }

    [Fact]
    public async Task ANewKey_IsAnonymousAtOnce_AndGetsItsOwnHub()
    {
        var client = Client();
        await client.StartAsync();
        Assert.Equal("approved", client.Access);
        var old = _hub;
        var seen = new List<string>();
        client.OnChanged += () => { lock (seen) seen.Add(client.Access); };
        _server.Access = "admin";

        await _identity.RegenerateAsync();

        await Until(() => _hubs.Count == 2 && _hub.IsConnected && client.Access == "admin");
        lock (seen) Assert.Equal(ServicesAccess.Anonymous, seen[0]); // told before the new key's access is known
        Assert.True(old.Disposed);
        var nudged = 0;
        client.AccessChanged += () => nudged++;
        old.RaiseAccess();
        await Task.Delay(50);
        Assert.Equal(0, nudged);
        _hub.RaiseAccess();
        await Until(() => nudged == 1);
    }

    [Fact]
    public async Task ACallCancelledWhileAnotherGetsTheToken_IsUnreachable_NotAnException()
    {
        var client = Client();
        using var hold = new ManualResetEventSlim();
        _server.Override = path => { if (path == ServicesRoutes.AuthChallenge) hold.Wait(); return null; };
        var first = Task.Run(() => client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe)); // holds the token gate
        await Until(() => _server.Count(ServicesRoutes.AuthChallenge) == 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var r = await client.SendAsync<HistoryStatus>(HttpMethod.Delete, ServicesRoutes.HistoryLeases, ct: cts.Token);
        Assert.True(r.Unreachable);
        hold.Set();
        Assert.True((await first).Ok);
    }
}
