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
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>The host as deployed: composition, start-up validation, auth and the access flow end to end, through <c>WebApplicationFactory</c>.</summary>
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

        public Identity()
        {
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
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(ServicesRoutes.HealthReady)).StatusCode); // History's relay connection: no relay here
        var services = _factories[0].Services.GetRequiredService<IOptions<ServicesOptions>>().Value;
        Assert.Equal("US", services.Region);
        Assert.StartsWith("ws", services.RelayUrl);
        Assert.Equal(ServicesLimits.MaxAccessRequests, _factories[0].Services.GetRequiredService<IOptions<AccessOptions>>().Value.MaxAccessRequests);
    }

    [Theory]
    [InlineData("Services:RelayUrl", "http://not-a-relay")]
    [InlineData("Services:Region", "US/2")]
    [InlineData("Access:MaxAccessRequests", "0")]
    [InlineData("Access:AdminKeys:0", "not a key")]
    public void ABadOption_StopsStartUp_WithAClearMessage(string key, string value)
    {
        using var factory = Factory(settings: new() { [key] = value });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains(key.Split(':')[0], ex.ToString());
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

    /// <summary>404, not "not ready": an app would ask again for ever for what never comes.</summary>
    [Fact]
    public async Task WithHistoryOff_ItsRoutesAreNotThere()
    {
        using var client = Factory(settings: new() { ["History:Enabled"] = "false" }).CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(ServicesRoutes.HistorySync, new HistorySyncRequest([]), ServicesJson.Options)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(ServicesRoutes.HistoryLeases)).StatusCode);
    }

    [Fact]
    public async Task ARevoke_WhileHistoryIsOff_StillRemovesTheUsersLeasesFromItsFile()
    {
        var alice = new Identity();
        var chat = new TestChannel("Hiking");
        await File.WriteAllTextAsync(Path.Combine(_state, "history.json"),
            $$"""{"kept":[],"leases":[{"channel":"Hiking","hash":{{chat.Hash}},"keyId":"{{chat.Key.KeyId}}","ownerKey":"{{alice.Key}}","at":1}]}""");
        var factory = Factory(settings: new() { ["History:Enabled"] = "false" }); // Push is off by default
        foreach (var module in factory.Services.GetServices<Common.Access.IAccessSubscriber>())
            await module.OnRevokedAsync(alice.Key);

        Assert.DoesNotContain("Hiking", await File.ReadAllTextAsync(Path.Combine(_state, "history.json")));
        Assert.False(File.Exists(Path.Combine(_state, "push.json"))); // Push holds no leases and no keys: it has no such file
    }

    [Fact]
    public async Task AnAdminApprovesAUser_EndToEnd_AndTheUsersTrustFollows()
    {
        var admin = new Identity();
        var alice = new Identity();
        using var client = Factory(admins: [admin.Key]).CreateClient();
        var adminToken = await LoginAsync(client, admin);
        var aliceToken = await LoginAsync(client, alice);

        var me = await (await client.SendAsync(Authorized(HttpMethod.Get, ServicesRoutes.AccessMe, aliceToken))).Content.ReadFromJsonAsync<AccessMeResponse>(ServicesJson.Options);
        Assert.Equal(ServicesAccess.Anonymous, me!.Access);

        var channel = new TestChannel("Hiking");
        var notAMember = await client.SendAsync(Authorized(HttpMethod.Post, ServicesRoutes.AccessRequests, aliceToken,
            new AccessRequestBody(ServicesModules.History, channel.Conversation, "Alice"))); // no certificate: she does not hold the channel's key
        Assert.Equal(HttpStatusCode.BadRequest, notAMember.StatusCode);
        var asked = await client.SendAsync(Authorized(HttpMethod.Post, ServicesRoutes.AccessRequests, aliceToken,
            new AccessRequestBody(ServicesModules.History, channel.Conversation, "Alice", channel.Certificate(alice.Public))));
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Authorized(HttpMethod.Get, ServicesRoutes.AccessAdmin, aliceToken))).StatusCode);

        var overview = await (await client.SendAsync(Authorized(HttpMethod.Get, ServicesRoutes.AccessAdmin, adminToken))).Content.ReadFromJsonAsync<AccessAdminOverview>(ServicesJson.Options);
        var pending = Assert.Single(overview!.Requests);
        Assert.Equal("Alice", pending.Label);
        Assert.Equal(channel.Certificate(alice.Public), pending.Proof); // kept with the request, so the admin's app can answer it with a keep
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Authorized(HttpMethod.Post, ServicesRoutes.AccessAdminApprove, adminToken, new AdminKeyBody(alice.Key)))).StatusCode);

        me = await (await client.SendAsync(Authorized(HttpMethod.Get, ServicesRoutes.AccessMe, aliceToken))).Content.ReadFromJsonAsync<AccessMeResponse>(ServicesJson.Options);
        Assert.Equal(ServicesAccess.Approved, me!.Access);
        Assert.True(File.Exists(Path.Combine(_state, "access.json")));
    }
}
