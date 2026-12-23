using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Server.Services.Access;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>The host as deployed: composition, start-up validation, auth and an approval end to end, through <c>WebApplicationFactory</c>.</summary>
public sealed class HostTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("services-host-").FullName;
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
        try { Directory.Delete(_state, true); }
        catch (IOException) { }
    }

    private static readonly string TestVapidKey = System.Buffers.Text.Base64Url.EncodeToString(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportParameters(true).D);

    private sealed class Identity
    {
        public byte[] Private { get; } = RandomNumberGenerator.GetBytes(32);
        public byte[] Public { get; }
        public string Key => Convert.ToBase64String(Public);

        public Identity(byte[]? privateKey = null)
        {
            if (privateKey is not null) Private = privateKey;
            Public = new byte[32];
            X25519.GeneratePublicKey(Private, 0, Public, 0);
        }
    }

    private WebApplicationFactory<Program> Factory(string environment = "Testing", Dictionary<string, string?>? settings = null, string[]? admins = null)
    {
        var all = new Dictionary<string, string?>
        {
            ["Services:StateDirectory"] = _state,
            // The committed appsettings.json has no relay accounts (secrets); History is on by default and needs one.
            ["History:Relay:Username"] = "history",
            ["History:Relay:Password"] = "history-test",
            // A key of its own, so Push (on in Development) never generates one into the host's appsettings.Local.json.
            ["Push:Vapid:PrivateKey"] = TestVapidKey,
        };
        for (var i = 0; i < (admins?.Length ?? 0); i++) all[$"Access:AdminKeys:{i}"] = admins![i];
        foreach (var (k, v) in settings ?? []) all[k] = v;
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            // UseSetting, not ConfigureAppConfiguration: modules read Enabled while registering, before app configuration is applied.
            foreach (var (k, v) in all) b.UseSetting(k, v);
        });
        _factories.Add(factory);
        return factory;
    }

    private static async Task<string> LoginAsync(HttpClient client, Identity who)
    {
        var challenge = (await client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var answer = Convert.ToBase64String(RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Services, who.Private, Convert.FromBase64String(challenge.Challenge), challenge.Id)!);
        var response = await client.PostAsJsonAsync(ServicesRoutes.AuthToken, new TokenRequest(who.Key, challenge.Id, answer), ServicesJson.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ServicesJson.Options))!.Token;
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: ServicesJson.Options);
        return request;
    }

    [Fact]
    public async Task TheHostComposes_AndTheCommittedConfigurationBinds()
    {
        using var client = Factory().CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(ServicesRoutes.AuthChallenge)).StatusCode); // one endpoint per route
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(ServicesRoutes.HealthLive)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(ServicesRoutes.HealthReady)).StatusCode); // no store and no Push: no relay connection to wait for
        using var withStore = Factory(settings: new() { ["Store:Url"] = "http://127.0.0.1:1" }).CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await withStore.GetAsync(ServicesRoutes.HealthReady)).StatusCode); // History's relay connection: no relay here
        var services = _factories[0].Services.GetRequiredService<IOptions<ServicesOptions>>().Value;
        Assert.Equal("US", services.Region);
        Assert.StartsWith("ws", services.RelayUrl);
        Assert.Equal(ServicesLimits.MaxApprovalRequests, _factories[0].Services.GetRequiredService<IOptions<AccessOptions>>().Value.MaxApprovalRequests);
    }

    [Theory]
    [InlineData("Services:RelayUrl", "http://not-a-relay")]
    [InlineData("Services:Region", "US/2")]
    [InlineData("Access:MaxApprovalRequests", "0")]
    [InlineData("Access:RelayKey", "two words")]
    [InlineData("Access:AdminKeys:0", "not a key")]
    public void ABadOption_StopsStartUp_WithAClearMessage(string key, string value)
    {
        using var factory = Factory(settings: new() { [key] = value });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains(key.Split(':')[0], ex.ToString());
        if (key == "Access:RelayKey") Assert.DoesNotContain(value, ex.ToString()); // a secret is never printed
    }

    [Fact]
    public async Task EveryBrowserIsRefused_UntilTheWebAppsOriginIsListed()
    {
        using var closed = Factory().CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Get, ServicesRoutes.AuthChallenge);
        request.Headers.Add("Origin", "https://app.example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await closed.SendAsync(request)).StatusCode);

        using var open = Factory(settings: new() { ["Services:AllowedOrigins:0"] = "https://app.example.com" }).CreateClient();
        var allowed = new HttpRequestMessage(HttpMethod.Get, ServicesRoutes.AuthChallenge);
        allowed.Headers.Add("Origin", "https://app.example.com");
        Assert.Equal(HttpStatusCode.OK, (await open.SendAsync(allowed)).StatusCode);
    }

    [Fact]
    public async Task TheOpenApiDocument_IsServedInDevelopmentOnly()
    {
        using var development = Factory("Development").CreateClient();
        var document = await development.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, document.StatusCode);
        Assert.Contains(ServicesRoutes.AccessMe, await document.Content.ReadAsStringAsync());

        using var production = Factory("Production").CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await production.GetAsync("/openapi/v1.json")).StatusCode);
    }

    /// <summary>A module that is off serves nothing. Its controllers used to be found anyway and fail with a 500 for want of its services.</summary>
    [Fact]
    public async Task WithPushOff_ItsRoutesAreNotThere()
    {
        using var client = Factory(settings: new() { ["Push:Enabled"] = "false" }).CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(ServicesRoutes.PushVapid)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(ServicesRoutes.PushUnsubscribe, new PushUnregisterBody("https://fcm.googleapis.com/x"), ServicesJson.Options)).StatusCode);
    }

    /// <summary>404, not "not ready": an app would ask again for ever for what never comes. Without a store there is no History.</summary>
    [Theory]
    [InlineData("History:Enabled", "false")]
    [InlineData("Store:Url", "")]
    public async Task WithHistoryOff_ItsRoutesAreNotThere_AndNoHistoryIsApproved(string key, string value)
    {
        var admin = new Identity();
        using var client = Factory(settings: new() { ["Store:Url"] = "http://127.0.0.1:1", [key] = value }, admins: [admin.Key]).CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(ServicesRoutes.HistorySync, new HistorySyncRequest([]), ServicesJson.Options)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(ServicesRoutes.HistoryCursors, new HistoryCursorsRequest([]), ServicesJson.Options)).StatusCode);

        var token = await LoginAsync(client, admin);
        var chat = new TestChannel("Hiking");
        var member = new RelayMessenger.Server.Relay.UnitTests.TestIdentity(admin.Private, admin.Public);
        Task<HttpResponseMessage> Ask(string what) => client.SendAsync(Authorized(HttpMethod.Post, ServicesRoutes.ApprovalRequests, token,
            new ApprovalRequestBody(what, chat.SidesFor(member), "Admin")));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Ask(ApprovalKinds.History)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Ask(ApprovalKinds.Notifications)).StatusCode); // needs no store
    }

    [Fact]
    public async Task ARequestIsApproved_EndToEnd_AndSaved()
    {
        var admin = new Identity();
        var alice = RelayMessenger.Server.Relay.UnitTests.TestIdentity.Create();
        using var client = Factory(admins: [admin.Key]).CreateClient();
        var adminToken = await LoginAsync(client, admin);
        var aliceToken = await LoginAsync(client, new Identity(alice.PrivateKey));
        var channel = new TestChannel("Hiking");

        var notAMember = await client.SendAsync(Authorized(HttpMethod.Post, ServicesRoutes.ApprovalRequests, aliceToken,
            new ApprovalRequestBody(ApprovalKinds.Broadcast, [new ConversationProof(channel.Id.ToString())], "Alice", 2))); // no certificate
        Assert.Equal(HttpStatusCode.Forbidden, notAMember.StatusCode);
        var asked = await client.SendAsync(Authorized(HttpMethod.Post, ServicesRoutes.ApprovalRequests, aliceToken,
            new ApprovalRequestBody(ApprovalKinds.Broadcast, channel.SidesFor(alice), "Alice", 2)));
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Authorized(HttpMethod.Get, ServicesRoutes.ApprovalsAdmin, aliceToken))).StatusCode);

        var overview = await (await client.SendAsync(Authorized(HttpMethod.Get, ServicesRoutes.ApprovalsAdmin, adminToken))).Content.ReadFromJsonAsync<ApprovalsOverview>(ServicesJson.Options);
        var pending = Assert.Single(overview!.Requests);
        Assert.Equal(("Alice", 2), (pending.Label, pending.Number));
        var approved = await client.SendAsync(Authorized(HttpMethod.Post, ServicesRoutes.ApprovalsAdminApprove, adminToken,
            new ApprovalBody(ApprovalKinds.Broadcast, channel.Id.ToString(), pending.AtMs)));
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.True(File.Exists(Path.Combine(_state, "approvals.json")));
    }

    /// <summary>The routes that are there only when they can do something (<see cref="AccessModule"/>), in the composed host.</summary>
    [Fact]
    public async Task TheApprovalRoutes_NeedAnAdmin_AndTheQuestionItsKey_AndNoBrowserAsksIt()
    {
        var question = new BroadcastQuestion("Hiking", 1);
        static HttpRequestMessage Ask(BroadcastQuestion question, string? key, string? origin = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, BroadcastCheck.Route) { Content = JsonContent.Create(question) }; // the relay's contract, not the web app's
            if (key is not null) request.Headers.Authorization = new("Bearer", key);
            if (origin is not null) request.Headers.Add("Origin", origin);
            return request;
        }

        using var bare = Factory().CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await bare.SendAsync(Ask(question, "relay-key"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bare.GetAsync(ServicesRoutes.ApprovalsAdmin)).StatusCode);

        const string app = "https://app.example.com";
        using var client = Factory(settings: new() { ["Access:RelayKey"] = "relay-key", ["Services:AllowedOrigins:0"] = app }, admins: [new Identity().Key]).CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ServicesRoutes.ApprovalsAdmin)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Ask(question, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Ask(question, "another-key"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Ask(question, "relay-key", app))).StatusCode);
        var answer = await client.SendAsync(Ask(question, "relay-key"));
        Assert.False((await answer.Content.ReadFromJsonAsync<BroadcastAnswer>())!.Allowed);
    }
}
