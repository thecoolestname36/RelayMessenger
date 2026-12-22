using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.Push.Hosted;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>The identity token scheme, faked: <c>X-Test-Key</c> (base64 identity key) sets the claims; no header = anonymous.</summary>
internal sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Header = "X-Test-Key";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var key)) return Task.FromResult(AuthenticateResult.NoResult());
        var node = MeshNodeNumber.FromPublicKey(Convert.FromBase64String(key.ToString()));
        var identity = new ClaimsIdentity([new Claim(ServicesAuth.KeyClaim, key.ToString()), new Claim(ServicesAuth.NodeClaim, node.ToString())], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

internal sealed class TrustRequirement(TrustLevel level) : IAuthorizationRequirement
{
    public TrustLevel Level { get; } = level;
}

internal sealed class TrustHandler(ITrustedUsers trust) : AuthorizationHandler<TrustRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, TrustRequirement requirement)
    {
        if (context.User.GetIdentityKey() is { } key && await trust.GetTrustAsync(key) >= requirement.Level) context.Succeed(requirement);
    }
}

/// <summary>
/// The Push module on a test server: its real services, storage in a temp directory, the controllers behind a fake token
/// scheme with the three policies, and Moq for <c>IKeptConversations</c> and <c>ITrustedUsers</c>.
/// The relay connection is not started: tests feed <see cref="RelayPacket"/>s to the ingest handler.
/// </summary>
internal sealed class PushHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HashSet<string> _kept = [];
    private bool _owns = true;

    private PushHost(WebApplication app, string dir, TestClock clock, LogCapture logs, Mock<IKeptConversations> keptMock,
        Mock<ITrustedUsers> trustMock)
    {
        _app = app;
        Directory = dir;
        Clock = clock;
        Logs = logs;
        KeptMock = keptMock;
        TrustMock = trustMock;
    }

    public string Directory { get; }
    public TestClock Clock { get; }
    public LogCapture Logs { get; }
    public Mock<IKeptConversations> KeptMock { get; }
    public Mock<ITrustedUsers> TrustMock { get; }
    public bool HistoryEnabled { get; set; } = true;
    public Dictionary<string, TrustLevel> Levels { get; } = [];
    public Dictionary<uint, string> Bound { get; } = [];

    public IServiceProvider Services => _app.Services;
    public T Get<T>() where T : notnull => _app.Services.GetRequiredService<T>();
    public PushIngestHandler Handler => Get<PushIngestHandler>();
    public ISubscriptionRepository Subscriptions => Get<ISubscriptionRepository>();

    public static async Task<PushHost> StartAsync(Action<IServiceCollection>? configure = null, string? dir = null, bool startHosted = true)
    {
        var owns = dir is null;
        dir ??= System.IO.Directory.CreateTempSubdirectory("push-test-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = dir, EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Services:Region"] = "US",
            ["Services:StateDirectory"] = ".",
            ["Push:Enabled"] = "true",
            ["Push:VapidSubject"] = "mailto:test@example.com",
            ["Push:Vapid:PrivateKey"] = Vapid.GeneratePrivateKey(),
        });
        builder.WebHost.UseTestServer();
        var logs = new LogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);

        var clock = new TestClock();
        var keptMock = new Mock<IKeptConversations>();
        var trustMock = new Mock<ITrustedUsers>();
        PushHost? host = null;
        keptMock.SetupGet(k => k.IsEnabled).Returns(() => host!.HistoryEnabled);
        keptMock.Setup(k => k.IsKeptAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((KeyedConversationId c, CancellationToken _) => host!._kept.Contains(c.ToString()));
        keptMock.Setup(k => k.GetKeptDirectsAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] key, CancellationToken _) => (IReadOnlyList<KeyedConversationId>)host!._kept
                .Select(t => KeyedConversationId.TryParse(t, out var id) ? id : null!).Where(id => id is { IsDirect: true } && id.IncludesKey(key)).ToArray());
        trustMock.Setup(t => t.GetTrustAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) => host!.Levels.GetValueOrDefault(key, TrustLevel.None));
        trustMock.Setup(t => t.GetBoundKeyAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((uint node, CancellationToken _) => host!.Bound.GetValueOrDefault(node));

        var services = builder.Services;
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(keptMock.Object);
        services.AddSingleton(trustMock.Object);
        services.AddPushServices(builder.Configuration);
        services.AddModuleControllers(typeof(PushModule).Assembly);
        // Tests read the queue themselves.
        services.RemoveAll<IHostedService>();
        if (startHosted) services.AddHostedService<PushStartup>();
        services.AddAuthentication(ServicesAuth.Scheme).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(ServicesAuth.Scheme, _ => { });
        services.AddSingleton<IAuthorizationHandler, TrustHandler>();
        services.AddAuthorizationBuilder()
            .AddPolicy(ServicesAuth.Proven, p => p.AddAuthenticationSchemes(ServicesAuth.Scheme).RequireAuthenticatedUser())
            .AddPolicy(ServicesAuth.Approved, p => p.AddAuthenticationSchemes(ServicesAuth.Scheme).RequireAuthenticatedUser().AddRequirements(new TrustRequirement(TrustLevel.Approved)))
            .AddPolicy(ServicesAuth.Admin, p => p.AddAuthenticationSchemes(ServicesAuth.Scheme).RequireAuthenticatedUser().AddRequirements(new TrustRequirement(TrustLevel.Admin)));
        configure?.Invoke(services);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        host = new PushHost(app, dir, clock, logs, keptMock, trustMock) { _owns = owns };
        await app.StartAsync();
        return host;
    }

    /// <summary>A client of the test server; <paramref name="who"/> sets the identity token (none = anonymous).</summary>
    public HttpClient As(TestBrowser? who = null)
    {
        var client = _app.GetTestClient();
        if (who is not null) client.DefaultRequestHeaders.Add(TestAuthHandler.Header, who.Key);
        return client;
    }

    public void Keep(string conversation) => _kept.Add(conversation);
    public void Keep(KeyedConversationId conversation) => _kept.Add(conversation.ToString());
    public void Unkeep(string conversation) => _kept.Remove(conversation);
    public void Trust(TestBrowser who, TrustLevel level = TrustLevel.Approved) => Levels[who.Key] = level;

    /// <summary>Approves <paramref name="who"/> and keeps the channel: the channel is push-enabled for them once they subscribe.</summary>
    public void Enable(TestBrowser who, TestChannel channel)
    {
        Trust(who);
        Keep(channel.Id);
    }

    public async Task<HttpResponseMessage> SubscribeAsync(TestBrowser who, ConversationProof[] channels, bool allDirects = false, string[]? muted = null)
        => await As(who).PostAsJsonAsync(ServicesRoutes.PushSubscribe,
            new PushRegistration(who.Endpoint, who.P256dh, who.Auth, channels, allDirects, muted), ServicesJson.Options);

    public Task<HttpResponseMessage> SubscribeAsync(TestBrowser who, params TestChannel[] channels)
        => SubscribeAsync(who, [.. channels.Select(c => c.Proof(who))]);

    /// <summary>Feeds one packet to the ingest handler and returns the alerts it queued.</summary>
    public async Task<List<PushJob>> FeedAsync(RelayPacket packet)
    {
        await Handler.OnPacketAsync(packet, CancellationToken.None);
        var jobs = new List<PushJob>();
        while (Get<PushQueue>().Reader.TryRead(out var job)) jobs.Add(job);
        return jobs;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        if (!_owns) return; // the test that passed the directory deletes it
        try { System.IO.Directory.Delete(Directory, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
