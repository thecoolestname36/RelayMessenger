using RelayMessenger.Server.Services.Common.Controllers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>
/// A test authentication scheme named like the real one: <c>X-Key</c>, <c>X-Node</c> and <c>X-Trust</c> (approved | admin)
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

/// <summary>A small web host: the History module's real controllers, the frozen policy names, a header-based identity, mocked Common services.</summary>
internal sealed class TestHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _stateDir;

    public HttpClient Client { get; }
    public IServiceProvider Services => _app.Services;
    public Mock<IHubNotifier> Hub { get; }

    private TestHost(WebApplication app, Mock<IHubNotifier> hub, string stateDir)
    {
        _app = app;
        _stateDir = stateDir;
        Hub = hub;
        Client = app.GetTestClient();
    }

    public static async Task<TestHost> StartAsync(bool connected = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var stateDir = Path.Combine(Path.GetTempPath(), "history-host-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["History:Enabled"] = "false",
            ["Services:StateDirectory"] = stateDir,
        }).Build();
        builder.Services.AddHistoryModule(config);
        // registered as if off, so no relay connection starts: the rest is turned on here
        builder.Services.AddModuleControllers(typeof(HistoryModule).Assembly);
        builder.Services.Configure<HistoryOptions>(o => o.Enabled = true);

        var hub = new Mock<IHubNotifier>();
        hub.Setup(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        builder.Services.AddSingleton(hub.Object);
        builder.Services.AddSingleton<Hosted.HistoryIngest>();
        builder.Services.AddSingleton(Mock.Of<IAccessRequestLookup>());
        builder.Services.AddSingleton(Mock.Of<ITrustedUsers>());
        builder.Services.AddAuthentication(ServicesAuth.Scheme).AddScheme<AuthenticationSchemeOptions, HeaderAuthHandler>(ServicesAuth.Scheme, _ => { });
        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy(ServicesAuth.Proven, p => p.RequireAuthenticatedUser());
            o.AddPolicy(ServicesAuth.Approved, p => p.RequireAuthenticatedUser().RequireClaim(HeaderAuthHandler.TrustClaim, "approved", "admin"));
            o.AddPolicy(ServicesAuth.Admin, p => p.RequireAuthenticatedUser().RequireClaim(HeaderAuthHandler.TrustClaim, "admin"));
        });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        var started = new TestHost(app, hub, stateDir);
        if (connected) await app.Services.GetRequiredService<HistoryIngest>()
            .OnConnectedAsync(new Common.Relay.RelayConnected(HistoryFixture.Epoch, Common.Relay.Moment.Now(TimeProvider.System)), CancellationToken.None);
        return started;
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
        try { Directory.Delete(_stateDir, true); } catch (IOException) { }
    }
}
