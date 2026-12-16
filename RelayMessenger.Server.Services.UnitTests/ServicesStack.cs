using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>
/// The relay (<see cref="TestRelay"/>, in process) and the real Services host (<c>WebApplicationFactory</c>) connected to it
/// over <c>mqtt://</c> with the relay's service account, as deployed: History and Push each log in as a read-only service.
/// One admin identity is configured. Helpers log identities in and call the REST API.
/// </summary>
internal sealed class ServicesStack : IAsyncDisposable
{
    /// <summary>LongFast on the default key: hash 8, as <see cref="TestEnvelope"/> builds it.</summary>
    public static readonly byte[] LongFastKey = Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901");
    public static readonly string LongFast = KeyedConversationId.ForChannel("LongFast", LongFastKey).ToString();

    private readonly string _state = Directory.CreateTempSubdirectory("services-e2e-").FullName;
    private readonly Dictionary<TestIdentity, string> _tokens = [];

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
        var answer = Convert.ToBase64String(RelayIdentityProof.Answer(who.PrivateKey, Convert.FromBase64String(challenge.Challenge), challenge.Id)!);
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

    /// <summary>A page of everything stored for these conversations (newest first).</summary>
    public async Task<HistoryPageResponse> PageAsync(TestIdentity who, params string[] conversations)
    {
        var (status, page) = await CallAsync<HistoryPageResponse>(who, HttpMethod.Post, ServicesRoutes.HistoryPage,
            new HistoryPageRequest([.. conversations.Select(c => new PageConversation(c))], 0, null, ServicesLimits.MaxPageLimit));
        Assert.Equal(HttpStatusCode.OK, status);
        return page!;
    }

    /// <summary>Waits until History has stored <paramref name="count"/> packets of <paramref name="conversation"/> (ingest is asynchronous).</summary>
    public async Task<HistoryPageResponse> WaitStoredAsync(TestIdentity who, string conversation, int count)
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

    public async ValueTask DisposeAsync()
    {
        await StopServicesAsync();
        await Relay.DisposeAsync();
        try { Directory.Delete(_state, true); }
        catch (IOException) { }
    }
}
