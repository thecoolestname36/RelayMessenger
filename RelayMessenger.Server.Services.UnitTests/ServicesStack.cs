using RelayMessenger.Server.Relay.UnitTests;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Server.Relay.Approval;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>
/// A channel as a member knows it: its name and expanded PSK. Only a test holds the PSK; what a server sees is the ids of its two
/// sides, the member certificates and the text signatures made from it (<see cref="ChannelSigner"/> and
/// <see cref="DirectChannelKeys"/>, linked from the web app).
/// </summary>
internal sealed class TestChannel
{
    /// <summary>LongFast on the default key: hash 8, as <see cref="TestEnvelope"/> builds it. Its key is one of the public ones.</summary>
    public static readonly TestChannel LongFast = new("LongFast", Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901"));

    public string Name { get; }

    /// <summary>The keys of the Broadcast side, on <c>msh/</c>.</summary>
    public ChannelSigningKey Key { get; }
    public KeyedConversationId Id { get; }

    /// <summary>The keys of the Direct side, on <c>web/</c>.</summary>
    public DirectChannelKey Direct { get; }
    public KeyedConversationId DirectId { get; }

    /// <summary>A channel with the given PSK, or a random private one.</summary>
    public TestChannel(string name, byte[]? psk = null)
    {
        psk ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        Name = name;
        Key = ChannelSigner.Derive(psk)!;
        Id = ChannelSigner.ConversationId(name, psk);
        Direct = DirectChannelKeys.Derive(name, psk);
        DirectId = KeyedConversationId.DirectChannel(Direct.ChannelId);
    }

    public byte Hash => Id.ChannelHash;

    /// <summary>The Broadcast side, with the member certificate of <paramref name="member"/>.</summary>
    public ConversationProof ProofFor(TestIdentity member)
        => new(Id.ToString(), Convert.ToBase64String(ChannelSigner.SignMember(Key, member.PublicKey, Name)));

    /// <summary>The Direct side, with the member certificate of <paramref name="member"/>.</summary>
    public ConversationProof DirectProofFor(TestIdentity member)
        => new(DirectId.ToString(), Convert.ToBase64String(DirectChannelKeys.SignMember(Direct, member.PublicKey)));

    /// <summary>Both sides, as a request names a channel.</summary>
    public ConversationProof[] SidesFor(TestIdentity member) => [ProofFor(member), DirectProofFor(member)];

    /// <summary>The headers a web app puts on a Broadcast text it sends as <paramref name="sender"/> with packet id <paramref name="id"/>.</summary>
    public (string Name, string Value)[] TextHeaders(TestIdentity sender, uint id) =>
    [
        (AppHeaders.Kind, AppHeaders.KindText),
        (AppHeaders.Channel, Direct.ChannelId),
        (AppHeaders.Signature, Convert.ToBase64String(DirectChannelKeys.SignText(Direct, sender.PublicKey, id, Name))),
    ];
}

/// <summary>
/// The relay (<see cref="TestRelay"/>, in process) and the real Services host (<c>WebApplicationFactory</c>) connected to it
/// over <c>mqtt://</c> with the relay's service account, as deployed: History and Push each log in as a read-only service. With
/// <c>store</c>, the real store process in process too. With <c>registered</c>, the relay has this host registered and asks it
/// over HTTP, so the host then listens on a real port. One admin identity is configured. Helpers log identities in and call the
/// REST API.
/// </summary>
internal sealed class ServicesStack : IAsyncDisposable
{
    private const string StoreKey = "store-test-key";
    private const string RelayKey = "relay-test-key";

    private readonly string _state = Directory.CreateTempSubdirectory("services-e2e-").FullName;
    private readonly Dictionary<TestIdentity, string> _tokens = [];
    private IHost? _store;
    private string? _storeUrl;
    private string? _fakePushOrigin;
    private int? _port; // the host's own, when the relay asks it

    /// <summary>Where Services keeps its state files (<c>Services:StateDirectory</c>).</summary>
    public string StateDirectory => _state;

    public TestRelay Relay { get; private set; } = null!;
    public WebApplicationFactory<Program>? Factory { get; private set; }
    public HttpClient Http { get; private set; } = null!;
    public TestIdentity Admin { get; } = TestIdentity.Create();

    /// <summary>Settings on top of the stack's own, for the next start of the host.</summary>
    public Dictionary<string, string?> Settings { get; } = [];

    public static async Task<ServicesStack> StartAsync(bool services = true, string? fakePushOrigin = null, bool store = false, bool registered = false)
    {
        var stack = new ServicesStack { _fakePushOrigin = fakePushOrigin };
        if (store)
        {
            stack._storeUrl = $"http://127.0.0.1:{TestRelay.FreePort()}";
            stack._store = Store.Program.Build([$"--Kestrel:Endpoints:Store:Url={stack._storeUrl}", $"--Store:Key={StoreKey}"]);
            await stack._store.StartAsync();
        }
        IBroadcastApproval? approval = null;
        if (registered)
        {
            stack._port = TestRelay.FreePort();
            approval = new HttpBroadcastApproval(Microsoft.Extensions.Options.Options.Create(new ApprovalOptions { Url = $"http://127.0.0.1:{stack._port}", Key = RelayKey }),
                TimeProvider.System, NullLogger<HttpBroadcastApproval>.Instance);
        }
        stack.Relay = await TestRelay.StartAsync(approval: approval);
        if (services) await stack.StartServicesAsync();
        return stack;
    }

    /// <summary>Starts the Services host and waits until its relay connections are up (<c>/health/ready</c>).</summary>
    public async Task StartServicesAsync()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Services:StateDirectory"] = _state,
            ["Services:RelayUrl"] = $"mqtt://127.0.0.1:{Relay.Port}",
            ["Services:Region"] = "US",
            ["Access:AdminKeys:0"] = Admin.PublicKeyBase64,
            ["Access:RelayKey"] = RelayKey,
            ["History:Relay:Username"] = TestRelay.ServiceUser,
            ["History:Relay:Password"] = TestRelay.ServicePassword,
            ["History:PingIntervalSeconds"] = "1",
            ["Push:Enabled"] = "true",
            ["Push:VapidSubject"] = "mailto:test@example.invalid",
            ["Push:Vapid:PrivateKey"] = System.Buffers.Text.Base64Url.EncodeToString(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportParameters(true).D),
            ["Push:Relay:Username"] = TestRelay.ServiceUser,
            ["Push:Relay:Password"] = TestRelay.ServicePassword,
            ["Push:ExtraEndpointOrigins:0"] = _fakePushOrigin,
            ["Store:Url"] = _storeUrl,
            ["Store:Key"] = StoreKey,
        };
        foreach (var (key, value) in Settings) settings[key] = value;
        // In place of the fixed port of appsettings.json.
        if (_port is { } port) settings["Kestrel:Endpoints:Web:Url"] = $"http://127.0.0.1:{port}";
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            // UseSetting, not ConfigureAppConfiguration: modules read Enabled while registering, before app configuration is applied.
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });
        if (_port is not null) Factory.UseKestrel();
        Http = Factory.CreateClient();
        _tokens.Clear();
        for (var i = 0; i < 250; i++)
        {
            if ((await Http.GetAsync(ServicesRoutes.HealthReady)).StatusCode == HttpStatusCode.OK) return;
            await Task.Delay(40);
        }
        throw new TimeoutException("Services did not connect to the relay");
    }

    /// <summary>Stops the Services host (the relay and the store keep running).</summary>
    public async Task StopServicesAsync()
    {
        if (Factory is null) return;
        Http.Dispose();
        await Factory.DisposeAsync();
        Factory = null;
    }

    public async Task<string> TokenAsync(TestIdentity who)
    {
        if (_tokens.TryGetValue(who, out var token)) return token;
        var challenge = (await Http.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var answer = Convert.ToBase64String(RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Services, who.PrivateKey, Convert.FromBase64String(challenge.Challenge), challenge.Id)!);
        var response = await Http.PostAsJsonAsync(ServicesRoutes.AuthToken, new TokenRequest(who.PublicKeyBase64, challenge.Id, answer), ServicesJson.Options);
        response.EnsureSuccessStatusCode();
        return _tokens[who] = (await response.Content.ReadFromJsonAsync<TokenResponse>(ServicesJson.Options))!.Token;
    }

    /// <summary>An authenticated call; the status and, when it succeeded, the body.</summary>
    public async Task<(HttpStatusCode Status, T? Body)> CallAsync<T>(TestIdentity who, HttpMethod method, string route, object? body = null) where T : class
    {
        using var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new("Bearer", await TokenAsync(who));
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: ServicesJson.Options);
        using var response = await Http.SendAsync(request);
        return (response.StatusCode, response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NoContent
            ? await response.Content.ReadFromJsonAsync<T>(ServicesJson.Options) : null);
    }

    // ---- Approvals ----

    /// <summary>A member asks for one service for a conversation.</summary>
    public async Task<ApprovalStatus> AskAsync(TestIdentity member, string what, ConversationProof[] sides, int? number = null, string? peerNode = null)
    {
        var (status, answer) = await CallAsync<ApprovalStatus>(member, HttpMethod.Post, ServicesRoutes.ApprovalRequests,
            new ApprovalRequestBody(what, sides, "Member", number, peerNode));
        Assert.Equal(HttpStatusCode.OK, status);
        return answer!;
    }

    /// <summary>The admin says yes to the open request of <paramref name="member"/>.</summary>
    public async Task GrantAsync(TestIdentity member, string what, ConversationProof side)
    {
        var (_, overview) = await CallAsync<ApprovalsOverview>(Admin, HttpMethod.Get, ServicesRoutes.ApprovalsAdmin);
        var request = Assert.Single(overview!.Requests, r => r.What == what && r.Key == member.PublicKeyBase64 && r.Conversations.Contains(side.Id));
        var (status, _) = await CallAsync<ApprovalsOverview>(Admin, HttpMethod.Post, ServicesRoutes.ApprovalsAdminApprove, new ApprovalBody(what, side.Id, request.AtMs));
        Assert.Equal(HttpStatusCode.OK, status);
    }

    /// <summary>A member asks and the admin says yes (the admin's own request is approved by asking).</summary>
    public async Task ApproveAsync(TestIdentity member, string what, ConversationProof[] sides, int? number = null, string? peerNode = null)
    {
        var asked = await AskAsync(member, what, sides, number, peerNode);
        if (member != Admin)
        {
            Assert.Equal(ApprovalStates.Pending, asked.State);
            await GrantAsync(member, what, sides[0]);
        }
        var (status, answer) = await CallAsync<ApprovalStatusResponse>(member, HttpMethod.Post, ServicesRoutes.ApprovalStatus, new ApprovalStatusRequest(what, sides));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.All(answer!.Statuses, s => Assert.Equal(ApprovalStates.Approved, s.State));
    }

    /// <summary>The admin takes an approval back.</summary>
    public async Task TakeBackAsync(string what, ConversationProof side)
        => Assert.Equal(HttpStatusCode.OK, (await CallAsync<ApprovalsOverview>(Admin, HttpMethod.Post, ServicesRoutes.ApprovalsAdminWithdraw,
            new ApprovalBody(what, side.Id))).Status);

    // ---- History ----

    /// <summary>A member's app syncs: it has joined these channels from now on, and is a reader of its message conversations.</summary>
    public async Task<HistorySyncResponse> SyncAsync(TestIdentity who, params ConversationProof[] conversations)
    {
        var (status, sync) = await CallAsync<HistorySyncResponse>(who, HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest(conversations));
        Assert.Equal(HttpStatusCode.OK, status);
        return sync!;
    }

    /// <summary>A page of everything stored for these conversations (newest first); the caller must be a member of each.</summary>
    public async Task<HistoryPageResponse> PageAsync(TestIdentity who, params ConversationProof[] conversations)
    {
        var (status, page) = await TryPageAsync(who, conversations);
        Assert.Equal(HttpStatusCode.OK, status);
        return page!;
    }

    public Task<(HttpStatusCode Status, HistoryPageResponse? Body)> TryPageAsync(TestIdentity who, params ConversationProof[] conversations)
        => CallAsync<HistoryPageResponse>(who, HttpMethod.Post, ServicesRoutes.HistoryPage,
            new HistoryPageRequest([.. conversations.Select(c => new PageConversation(c.Id, null, c.Proof))], 0, null, ServicesLimits.MaxPageLimit));

    /// <summary>Waits until History has stored <paramref name="count"/> packets of <paramref name="conversation"/> (ingest is asynchronous).</summary>
    public async Task<HistoryPageResponse> WaitStoredAsync(TestIdentity who, ConversationProof conversation, int count)
    {
        HistoryPageResponse page = null!;
        for (var i = 0; i < 250; i++)
        {
            page = await PageAsync(who, conversation);
            if (page.Packets.Length >= count) return page;
            await Task.Delay(20);
        }
        Assert.Fail($"History stored {page.Packets.Length} of {count} packets of {conversation}");
        return page;
    }

    /// <summary>What History would have stored, put into the store as History does.</summary>
    public Server.Services.History.Storage.Remote.RemoteHistoryRepository StoreRepository(HttpClient http)
    {
        http.BaseAddress = new Uri(_storeUrl!);
        return new(http, StoreKey);
    }

    // ---- Push ----

    /// <summary>Registers a browser's push subscription at <paramref name="endpoint"/> (a <see cref="FakePush"/> address); the caller must be a member of every channel.</summary>
    public async Task<PushStatesResponse> SubscribeAsync(TestIdentity who, string endpoint, ConversationProof[] channels, bool allDirects = false, string[]? mutedDirects = null)
    {
        using var browserKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = browserKey.ExportParameters(false).Q;
        var registration = new PushRegistration(endpoint,
            System.Buffers.Text.Base64Url.EncodeToString([0x04, .. q.X!, .. q.Y!]),
            System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
            channels, allDirects, mutedDirects);
        var (status, states) = await CallAsync<PushStatesResponse>(who, HttpMethod.Post, ServicesRoutes.PushSubscribe, registration);
        Assert.Equal(HttpStatusCode.OK, status);
        return states!;
    }

    public async ValueTask DisposeAsync()
    {
        await StopServicesAsync();
        await Relay.DisposeAsync();
        if (_store is not null)
        {
            await _store.StopAsync();
            _store.Dispose();
        }
        try { Directory.Delete(_state, true); }
        catch (IOException) { }
    }
}

/// <summary>A stand-in for the browsers' push service: answers 201 to everything and records each request (its path and <c>Topic</c> header).</summary>
internal sealed class FakePush : IDisposable
{
    private readonly System.Net.HttpListener _listener = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Path, string? Topic)> _requests = new();

    public string Origin { get; } = $"http://127.0.0.1:{TestRelay.FreePort()}";

    public FakePush()
    {
        _listener.Prefixes.Add(Origin + "/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    _requests.Enqueue((context.Request.Url!.AbsolutePath, context.Request.Headers["Topic"]));
                    context.Response.StatusCode = 201;
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            }
        });
    }

    public string Endpoint(string name) => $"{Origin}/push/{name}";

    public (string Path, string? Topic)[] Requests => _requests.ToArray();

    /// <summary>Waits for <paramref name="count"/> requests, then a moment longer, and returns every request seen: one that should not be there shows up in the count.</summary>
    public async Task<(string Path, string? Topic)[]> WaitAsync(int count)
    {
        for (var i = 0; i < 500 && _requests.Count < count; i++) await Task.Delay(20);
        Assert.True(_requests.Count >= count, $"expected {count} push request(s), got {_requests.Count}");
        await Task.Delay(300);
        return Requests;
    }

    public void Dispose() => _listener.Close();
}
