using RelayMessenger.Server.Relay.UnitTests;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>
/// A channel as a member knows it: its name and expanded PSK. Only a test holds the PSK; what a server sees is the id, the
/// member certificates and the text signatures made from it (<see cref="ChannelSigner"/>, linked from the web app).
/// </summary>
internal sealed class TestChannel
{
    /// <summary>LongFast on the default key: hash 8, as <see cref="TestEnvelope"/> builds it. Its key is one of the public ones.</summary>
    public static readonly TestChannel LongFast = new("LongFast", Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901"));

    public string Name { get; }
    public ChannelSigningKey Key { get; }
    public KeyedConversationId Id { get; }

    /// <summary>A channel with the given PSK, or a random private one.</summary>
    public TestChannel(string name, byte[]? psk = null)
    {
        psk ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        Name = name;
        Key = ChannelSigner.Derive(psk)!;
        Id = ChannelSigner.ConversationId(name, psk);
    }

    public string Conversation => Id.ToString();
    public byte Hash => Id.ChannelHash;

    /// <summary>The member certificate of <paramref name="member"/> (base64).</summary>
    public string Certificate(byte[] member) => Convert.ToBase64String(ChannelSigner.SignMember(Key, member, Name));

    public ConversationProof ProofFor(TestIdentity member) => new(Conversation, Certificate(member.PublicKey));

    /// <summary>The headers a web app puts on a channel text it sends as <paramref name="sender"/> with packet id <paramref name="id"/>.</summary>
    public (string Name, string Value)[] TextHeaders(TestIdentity sender, uint id) =>
    [
        (AppHeaders.Kind, AppHeaders.KindText),
        (AppHeaders.Channel, Key.KeyId),
        (AppHeaders.Signature, Convert.ToBase64String(ChannelSigner.SignText(Key, sender.PublicKey, id, Name))),
    ];
}

/// <summary>
/// The relay (<see cref="TestRelay"/>, in process) and the real Services host (<c>WebApplicationFactory</c>) connected to it
/// over <c>mqtt://</c> with the relay's service account, as deployed: History and Push each log in as a read-only service.
/// One admin identity is configured. Helpers log identities in and call the REST API.
/// </summary>
internal sealed class ServicesStack : IAsyncDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("services-e2e-").FullName;
    private readonly Dictionary<TestIdentity, string> _tokens = [];

    /// <summary>Where Services keeps its state files (<c>Services:StateDirectory</c>).</summary>
    public string StateDirectory => _state;

    public TestRelay Relay { get; private set; } = null!;
    public WebApplicationFactory<Program>? Factory { get; private set; }
    public HttpClient Http { get; private set; } = null!;
    public TestIdentity Admin { get; } = TestIdentity.Create();

    /// <summary>A fake push service origin (<c>Push:ExtraEndpointOrigins</c>), when the test runs one.</summary>
    public string? FakePushOrigin { get; init; }

    /// <summary>The store process's address (<c>Store:Url</c>), when the test runs one; its key is <see cref="StoreKey"/>.</summary>
    public string? StoreUrl { get; init; }
    public const string StoreKey = "store-test-key";

    public static async Task<ServicesStack> StartAsync(bool services = true, string? fakePushOrigin = null, string? storeUrl = null)
    {
        var stack = new ServicesStack { Relay = await TestRelay.StartAsync(), FakePushOrigin = fakePushOrigin, StoreUrl = storeUrl };
        if (services) await stack.StartServicesAsync();
        return stack;
    }

    /// <summary>Starts the Services host and waits until both relay connections are up (<c>/health/ready</c>).</summary>
    public async Task StartServicesAsync()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Services:StateDirectory"] = _state,
            ["Services:RelayUrl"] = $"mqtt://127.0.0.1:{Relay.Port}",
            ["Services:Region"] = "US",
            ["Access:AdminKeys:0"] = Admin.PublicKeyBase64,
            ["History:Relay:Username"] = TestRelay.ServiceUser,
            ["History:Relay:Password"] = TestRelay.ServicePassword,
            ["History:PingIntervalSeconds"] = "1",
            ["Push:Enabled"] = "true",
            ["Push:VapidSubject"] = "mailto:test@example.invalid",
            ["Push:Vapid:PrivateKey"] = System.Buffers.Text.Base64Url.EncodeToString(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportParameters(true).D),
            ["Push:Relay:Username"] = TestRelay.ServiceUser,
            ["Push:Relay:Password"] = TestRelay.ServicePassword,
            ["Push:ExtraEndpointOrigins:0"] = FakePushOrigin,
            ["Store:Url"] = StoreUrl,
            ["Store:Key"] = StoreKey,
        };
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            // UseSetting, not ConfigureAppConfiguration: modules read Enabled while registering, before app configuration is applied.
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });
        Http = Factory.CreateClient();
        _tokens.Clear();
        for (var i = 0; i < 250; i++)
        {
            if ((await Http.GetAsync(ServicesRoutes.HealthReady)).StatusCode == HttpStatusCode.OK) return;
            await Task.Delay(40);
        }
        throw new TimeoutException("Services did not connect to the relay");
    }

    /// <summary>Stops the Services host (the relay keeps running).</summary>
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

    /// <summary>The admin keeps a channel (the admin's own certificate); a DM is kept by a lease of a member instead.</summary>
    public async Task<HttpStatusCode> KeepAsync(TestChannel channel)
        => (await CallAsync<HistoryStatus>(Admin, HttpMethod.Post, ServicesRoutes.HistoryAdminKeep,
            new AdminKeepBody(channel.Conversation, Admin.PublicKeyBase64, channel.Certificate(Admin.PublicKey)))).Status;

    /// <summary>A member keeps a conversation by a lease.</summary>
    public async Task<HttpStatusCode> LeaseAsync(TestIdentity who, ConversationProof conversation)
        => (await CallAsync<HistoryStatus>(who, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(conversation.Id, conversation.Proof))).Status;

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

/// <summary>
/// Two real X25519 identities whose public keys have the same node number (CRC-32), found by generating keys once (copied from
/// the relay tests' <c>WebDirectSupport</c>). The mesh cannot tell them apart; a server must.
/// </summary>
internal static class SameNode
{
    public static readonly TestIdentity SameNodeOne = FromPrivate("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575");
    public static readonly TestIdentity SameNodeTwo = FromPrivate("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570");

    private static TestIdentity FromPrivate(string hex)
    {
        var priv = Convert.FromHexString(hex);
        return new TestIdentity(priv, new Org.BouncyCastle.Crypto.Parameters.X25519PrivateKeyParameters(priv, 0).GeneratePublicKey().GetEncoded());
    }
}
