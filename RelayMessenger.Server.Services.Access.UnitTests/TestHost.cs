using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>Records the nudges Access sends.</summary>
internal sealed class RecordingNotifier : IHubNotifier
{
    public ConcurrentQueue<string> AccessChanged { get; } = new();
    public ConcurrentQueue<int> AdminChanged { get; } = new();

    public Task AccessChangedAsync(string key, CancellationToken ct = default) { AccessChanged.Enqueue(key); return Task.CompletedTask; }
    public Task AdminChangedAsync(int pendingRequests, CancellationToken ct = default) { AdminChanged.Enqueue(pendingRequests); return Task.CompletedTask; }
    public Task StatusChangedAsync(KeyedConversationId conversation, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>Records who was told about an approval or a revoke; one can be made to fail.</summary>
internal sealed class RecordingSubscriber(string name, bool throws = false) : IAccessSubscriber
{
    public string Name { get; } = name;
    public ConcurrentQueue<(string Key, uint Node)> Approved { get; } = new();
    public ConcurrentQueue<(string Key, uint Node)> Revoked { get; } = new();

    public Task OnApprovedAsync(string key, uint node, CancellationToken ct = default)
    {
        Approved.Enqueue((key, node));
        return throws ? throw new InvalidOperationException("boom") : Task.CompletedTask;
    }

    /// <summary>Runs inside <see cref="OnRevokedAsync"/>, with the token it was given.</summary>
    public Action<CancellationToken>? OnRevoke { get; set; }

    public Task OnRevokedAsync(string key, uint node, CancellationToken ct = default)
    {
        OnRevoke?.Invoke(ct);
        Revoked.Enqueue((key, node));
        return throws ? throw new InvalidOperationException("boom") : Task.CompletedTask;
    }
}

/// <summary>Common and Access on an in-memory test server, as the host composes them.</summary>
internal sealed class TestHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestHost(WebApplication app, string dir, bool ownsDir)
    {
        _app = app;
        Dir = dir;
        _ownsDir = ownsDir;
        Client = app.GetTestClient();
    }

    private readonly bool _ownsDir;

    public string Dir { get; }
    public HttpClient Client { get; }
    public IServiceProvider Services => _app.Services;
    public RecordingNotifier Notifier => (RecordingNotifier)Services.GetRequiredService<IHubNotifier>();
    public RecordingSubscriber Subscriber => Services.GetServices<IAccessSubscriber>().OfType<RecordingSubscriber>().First(s => !s.Name.StartsWith("bad"));

    public static async Task<TestHost> StartAsync(TestIdentity[]? admins = null, int? maxRequests = null, string? dir = null,
        bool failingSubscriber = false, Action<WebApplicationBuilder>? configure = null)
    {
        var ownsDir = dir is null;
        dir ??= Directory.CreateTempSubdirectory("access-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", ContentRootPath = dir });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var settings = new Dictionary<string, string?>
        {
            ["Services:RelayUrl"] = "ws://127.0.0.1:1/msh",
            ["Services:Region"] = "US",
            ["Services:StateDirectory"] = ".",
        };
        for (var i = 0; i < (admins?.Length ?? 0); i++) settings[$"Access:AdminKeys:{i}"] = admins![i].Key;
        if (maxRequests is { } max) settings["Access:MaxAccessRequests"] = max.ToString();
        builder.Configuration.AddInMemoryCollection(settings);

        builder.Services.AddSingleton<IHubNotifier>(new RecordingNotifier());
        builder.Services.AddSingleton<IAccessSubscriber>(new RecordingSubscriber("one"));
        if (failingSubscriber) builder.Services.AddSingleton<IAccessSubscriber>(new RecordingSubscriber("bad", throws: true));
        builder.Services.AddSingleton<IAccessSubscriber>(new RecordingSubscriber("two"));
        builder.Services.AddServicesCommon(builder.Configuration).AddAccessModule(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(TestHost).Assembly);
        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseServicesCommon();
        await app.StartAsync();
        return new TestHost(app, dir, ownsDir);
    }

    public async Task<string> LoginAsync(TestIdentity who)
    {
        var challenge = (await Client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var response = await Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(who.Key, challenge.Id, who.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ServicesJson.Options))!.Token;
    }

    /// <summary>A client for one identity: logs in once; every call carries its token.</summary>
    public async Task<Who> AsAsync(TestIdentity identity) => new(this, identity, await LoginAsync(identity));

    public static async Task<(int Status, string? Code)> ErrorOf(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length == 0 || response.Content.Headers.ContentType?.MediaType != "application/problem+json") return ((int)response.StatusCode, null);
        using var doc = JsonDocument.Parse(text);
        return ((int)response.StatusCode, doc.RootElement.TryGetProperty(ServicesErrors.CodeExtension, out var code) ? code.GetString() : null);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        if (_ownsDir)
            try { Directory.Delete(Dir, true); }
            catch (IOException) { }
    }
}

internal sealed class Who(TestHost host, TestIdentity identity, string token)
{
    public TestIdentity Identity { get; } = identity;
    public string Token { get; } = token;

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return request;
    }

    public Task<HttpResponseMessage> GetAsync(string path) => host.Client.SendAsync(Request(HttpMethod.Get, path));

    public Task<HttpResponseMessage> PostAsync(string path, object? body = null)
    {
        var request = Request(HttpMethod.Post, path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: ServicesJson.Options);
        return host.Client.SendAsync(request);
    }

    public async Task<AccessMeResponse> MeAsync() => (await (await GetAsync(ServicesRoutes.AccessMe)).Content.ReadFromJsonAsync<AccessMeResponse>(ServicesJson.Options))!;

    public Task<HttpResponseMessage> AskAsync(string subject, string? proof = null, string module = ServicesModules.History, string? label = null)
        => PostAsync(ServicesRoutes.AccessRequests, new AccessRequestBody(module, subject, label, proof));

    /// <summary>A request for a channel this identity is a member of: it shows its own certificate.</summary>
    public Task<HttpResponseMessage> AskAsync(TestChannel channel, string module = ServicesModules.History, string? label = null)
        => AskAsync(channel.Id, channel.Certificate(Identity), module, label);

    public async Task<AccessAdminOverview> OverviewAsync()
        => (await (await GetAsync(ServicesRoutes.AccessAdmin)).Content.ReadFromJsonAsync<AccessAdminOverview>(ServicesJson.Options))!;

    public Task<HttpResponseMessage> ApproveAsync(string key) => PostAsync(ServicesRoutes.AccessAdminApprove, new AdminKeyBody(key));
    public Task<HttpResponseMessage> DenyAsync(string key) => PostAsync(ServicesRoutes.AccessAdminDeny, new AdminKeyBody(key));
    public Task<HttpResponseMessage> RevokeAsync(string key) => PostAsync(ServicesRoutes.AccessAdminRevoke, new AdminKeyBody(key));
}

/// <summary>A route that needs the Approved policy, to see trust follow approval and revoke at request time.</summary>
[ApiController]
public sealed class ApprovedOnlyController : ControllerBase
{
    [HttpGet("/test/approved"), Authorize(Policy = ServicesAuth.Approved)]
    public IActionResult Get() => Ok("approved");
}
