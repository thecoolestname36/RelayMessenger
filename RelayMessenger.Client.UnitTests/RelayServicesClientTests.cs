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
        public event Action<ApprovalNews>? ApprovalChanged;
        public event Action<int>? AdminChanged;
        public event Action<string>? StatusChanged;
        public event Action? Reconnected;
        public event Action? Closed;
        public bool Disposed;
        public Task StartAsync(CancellationToken ct) { IsConnected = true; return Task.CompletedTask; }
        public Task WatchAsync(ConversationProof[] c, CancellationToken ct) { Watches.Add(c); return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; IsConnected = false; return ValueTask.CompletedTask; }
        public void RaiseApproval(ApprovalNews news) => ApprovalChanged?.Invoke(news);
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
        public string Access = "admin";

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
            if (path == ServicesRoutes.HistorySync) return Json(new HistorySyncResponse([], 12345, []));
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

    private RelayServicesClient Client(string url = Url, ILaterLibraries? libraries = null)
        => new(new HttpClient(_server), url, _identity, null, _ => { var hub = new FakeHub(); _hubs.Add(hub); return hub; }, () => _now, libraries) { RetryDelay = _ => TimeSpan.FromMilliseconds(20) };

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

    /// <summary>SignalR is fetched after the first screen: a hub made before it is there fails, and nothing would ever be told live.</summary>
    [Fact]
    public async Task TheHub_WaitsForItsLibrary()
    {
        var fetched = new TaskCompletionSource();
        var libraries = new Mock<ILaterLibraries>();
        libraries.Setup(l => l.LoadAsync()).Returns(fetched.Task);
        var client = Client(libraries: libraries.Object);
        var start = client.StartAsync();
        await Until(() => _server.Count(ServicesRoutes.AccessMe) == 1);
        await Task.Delay(50);
        Assert.Empty(_hubs);

        fetched.SetResult();
        await start;
        Assert.Single(_hubs);
    }

    [Fact]
    public async Task Token_IsProvedWithTheIdentity_AndSentAsBearer()
    {
        var client = Client();
        var r = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);

        Assert.True(r.Ok);
        Assert.Equal("admin", r.Value!.Access);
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
        _server.Override = path => path == ServicesRoutes.ApprovalRequests
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"title\":\"x\",\"status\":409,\"code\":\"name-taken\"}", Encoding.UTF8, "application/problem+json") }
            : null;
        var r = await client.SendAsync<ApprovalStatus>(HttpMethod.Post, ServicesRoutes.ApprovalRequests, new ApprovalRequestBody(ApprovalKinds.History, [new ConversationProof("dm:x")]));
        Assert.Equal(409, r.Status);
        Assert.Equal(ServicesErrors.NameTaken, r.Code);
    }

    /// <summary>An answer in pieces, one every <paramref name="gap"/>; <see cref="Timeout.InfiniteTimeSpan"/> stops after the first.</summary>
    private sealed class SlowBody(byte[] bytes, int pieces, TimeSpan gap) : Stream
    {
        private int _at, _piece;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_at >= bytes.Length) return 0;
            if (_piece++ > 0) await Task.Delay(gap, ct);
            var n = Math.Min(Math.Min(buffer.Length, bytes.Length / pieces + 1), bytes.Length - _at);
            bytes.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A large history page over a slow link takes longer than Services may stay silent. As long as it keeps coming, it is waited for.</summary>
    [Fact]
    public async Task ASlowAnswer_ThatKeepsComing_IsRead_AndOneThatStopsIsNot()
    {
        var client = Client();
        client.SilenceTimeout = TimeSpan.FromMilliseconds(400);
        var body = ServicesJson.Serialize(new AccessMeResponse("admin"));
        var gap = TimeSpan.FromMilliseconds(100);
        _server.Override = path => path == ServicesRoutes.AccessMe ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowBody(body, 8, gap)) } : null;

        var slow = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.Equal("admin", slow.Value?.Access);

        gap = Timeout.InfiniteTimeSpan;
        var stopped = await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        Assert.True(stopped.Unreachable);
    }

    /// <summary>Services that accept the hub and close it again (a restart, a full server) must not be asked in a loop.</summary>
    [Fact]
    public async Task HubsThatCloseAtOnce_AreStartedFurtherAndFurtherApart()
    {
        var client = Client();
        var waits = new List<int>();
        client.RetryDelay = n => { lock (waits) waits.Add(n); return TimeSpan.FromMilliseconds(5); };
        await client.StartAsync();

        for (var i = 1; i <= 3; i++)
        {
            await Until(() => _hubs.Count == i && _hub.IsConnected);
            await Task.Delay(30);
            _hub.RaiseClosed();
        }
        await Until(() => _hubs.Count == 4 && _hub.IsConnected);
        lock (waits) Assert.Equal([1, 2, 3], waits);

        await Task.Delay(30);
        _now += TimeSpan.FromMinutes(5); // this one lasted
        _hub.RaiseClosed();
        await Until(() => _hubs.Count == 5);
        lock (waits) Assert.Equal([1, 2, 3], waits);
        client.Dispose();
    }

    /// <summary>Two calls were refused with the same token: the second must not throw away the one the first just got.</summary>
    [Fact]
    public async Task TwoRefusedCalls_ProveTheKeyOnce()
    {
        var client = Client();
        await client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe);
        var refused = 0;
        _server.Override = path => path == ServicesRoutes.AccessMe && _server.Token == 1 && Interlocked.Increment(ref refused) <= 2 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;

        await Task.WhenAll(client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe), client.SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe));

        Assert.Equal(2, _server.Token);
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
        Assert.Equal("admin", client.Access);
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
        Assert.Equal("admin", client.Access);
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
    public async Task HubApprovalNews_IsForwarded()
    {
        var client = Client();
        await client.StartAsync();
        await Until(() => _hub.IsConnected);
        ApprovalNews? seen = null;
        client.ApprovalChanged += n => seen = n;

        _hub.RaiseApproval(new ApprovalNews(ApprovalKinds.History, "dc:x", ApprovalStates.Approved));

        await Until(() => seen is not null);
        Assert.Equal(ApprovalStates.Approved, seen!.State);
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
        Assert.Equal("admin", client.Access);
        var old = _hub;
        var seen = new List<string>();
        client.OnChanged += () => { lock (seen) seen.Add(client.Access); };
        _server.Access = "admin";

        await _identity.RegenerateAsync();

        await Until(() => _hubs.Count == 2 && _hub.IsConnected && client.Access == "admin");
        lock (seen) Assert.Equal(ServicesAccess.Anonymous, seen[0]); // told before the new key's access is known
        Assert.True(old.Disposed);
        var nudged = 0;
        client.ApprovalChanged += _ => nudged++;
        var news = new ApprovalNews(ApprovalKinds.History, "dc:x", ApprovalStates.None);
        old.RaiseApproval(news);
        await Task.Delay(50);
        Assert.Equal(0, nudged);
        _hub.RaiseApproval(news);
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
        var r = await client.SendAsync<ApprovalsOverview>(HttpMethod.Get, ServicesRoutes.ApprovalsAdmin, ct: cts.Token);
        Assert.True(r.Unreachable);
        hold.Set();
        Assert.True((await first).Ok);
    }
}
