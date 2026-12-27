using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Store.UnitTests;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>
/// A test authentication scheme named like the real one: <c>X-Key</c>, <c>X-Node</c> and <c>X-Trust</c> (admin)
/// headers become the token's claims. No header = not authenticated (401).
/// </summary>
internal sealed class HeaderAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string TrustClaim = "test-trust";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Key", out var key)) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new(ServicesAuth.KeyClaim, key.ToString()), new(ServicesAuth.NodeClaim, Request.Headers["X-Node"].ToString()) };
        if (Request.Headers.TryGetValue("X-Trust", out var trust)) claims.Add(new Claim(TrustClaim, trust.ToString()));
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary>A small web host: the History module's real controllers over the real store, the policy names, a header-based identity, a faked Access.</summary>
internal sealed class TestHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly TestStore _store;
    private readonly string _state;

    public HttpClient Client { get; }
    public IServiceProvider Services => _app.Services;
    public FakeApprovals Approvals { get; }

    private TestHost(WebApplication app, TestStore store, string state, FakeApprovals approvals)
    {
        (_app, _store, _state, Approvals) = (app, store, state, approvals);
        Client = app.GetTestClient();
    }

    public static async Task<TestHost> StartAsync(bool connected = true)
    {
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Url"] = "http://store",
        });
        var store = TestStore.Start();
        var state = Directory.CreateTempSubdirectory("history-").FullName;
        builder.Services.Configure<Common.Options.ServicesOptions>(o => o.StateDirectory = state);
        builder.Services.AddSingleton<IHistoryRepository>(store.Repository(null));
        var others = builder.Services.Where(s => s.ServiceType == typeof(IHostedService)).ToArray();
        builder.Services.AddHistoryModule(builder.Configuration);
        // No relay here: the tests hand the ingest its packets.
        foreach (var hosted in builder.Services.Where(s => s.ServiceType == typeof(IHostedService)).Except(others).ToArray()) builder.Services.Remove(hosted);

        var approvals = new FakeApprovals();
        builder.Services.AddSingleton<IApprovals>(approvals);
        builder.Services.AddSingleton(Mock.Of<IHubNotifier>(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>()) == Task.CompletedTask));
        builder.Services.AddAuthentication(ServicesAuth.Scheme).AddScheme<AuthenticationSchemeOptions, HeaderAuthHandler>(ServicesAuth.Scheme, _ => { });
        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy(ServicesAuth.Proven, p => p.RequireAuthenticatedUser());
            o.AddPolicy(ServicesAuth.Admin, p => p.RequireAuthenticatedUser().RequireClaim(HeaderAuthHandler.TrustClaim, "admin"));
        });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        if (connected) await app.Services.GetRequiredService<HistoryIngest>()
            .OnConnectedAsync(new Common.Relay.RelayConnected(HistoryFixture.Epoch, Common.Relay.Moment.Now(TimeProvider.System)), CancellationToken.None);
        return new TestHost(app, store, state, approvals);
    }

    public HttpRequestMessage Request(HttpMethod method, string url, Person? who, string? trust = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (who is not null)
        {
            request.Headers.Add("X-Key", who.Key);
            request.Headers.Add("X-Node", who.Node.ToString());
        }
        if (trust is not null) request.Headers.Add("X-Trust", trust);
        if (body is not null) request.Content = JsonContent.Create(body, options: ServicesJson.Options);
        return request;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        _store.Dispose();
        Directory.Delete(_state, recursive: true);
    }
}
