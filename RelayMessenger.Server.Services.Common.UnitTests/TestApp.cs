using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>A controllable <see cref="ITrustedUsers"/>.</summary>
internal sealed class FakeTrust : ITrustedUsers
{
    public Dictionary<string, TrustLevel> Levels { get; } = new(StringComparer.Ordinal);

    /// <summary>Nodes bound to a key explicitly (to stand in for a crc32 collision).</summary>
    public Dictionary<uint, string> Bound { get; } = new();

    public Task<TrustLevel> GetTrustAsync(string key, CancellationToken ct = default)
        => Task.FromResult(Levels.GetValueOrDefault(key));

    public Task<string?> GetBoundKeyAsync(uint node, CancellationToken ct = default)
        => Task.FromResult(Bound.TryGetValue(node, out var bound) ? bound : Levels.Where(l => l.Value != TrustLevel.None)
            .Select(l => l.Key).FirstOrDefault(k => RelayMessenger.Shared.MeshNodeNumber.FromPublicKey(Convert.FromBase64String(k)) == node));
}

/// <summary>Common on an in-memory test server, with a few controllers of its own to exercise the policies.</summary>
internal sealed class TestApp : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestApp(WebApplication app, FakeTrust trust, TestClock clock)
    {
        _app = app;
        Trust = trust;
        Clock = clock;
        Client = app.GetTestClient();
    }

    public FakeTrust Trust { get; }
    public TestClock Clock { get; }
    public HttpClient Client { get; }
    public IServiceProvider Services => _app.Services;

    public static async Task<TestApp> StartAsync(string[]? origins = null, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var settings = new Dictionary<string, string?>
        {
            ["Services:RelayUrl"] = "ws://127.0.0.1:1/msh",
            ["Services:Region"] = "US",
        };
        for (var i = 0; i < (origins?.Length ?? 0); i++) settings[$"Services:AllowedOrigins:{i}"] = origins![i];
        builder.Configuration.AddInMemoryCollection(settings);

        var trust = new FakeTrust();
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        builder.Services.AddSingleton<ITrustedUsers>(trust);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddServicesCommon(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(TestApp).Assembly);
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseServicesCommon();
        await app.StartAsync();
        return new TestApp(app, trust, clock);
    }

    /// <summary>Proves the identity and returns its bearer token.</summary>
    public async Task<TokenResponse> LoginAsync(TestIdentity who)
    {
        var challenge = (await Client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var response = await Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(who.Key, challenge.Id, who.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ServicesJson.Options))!;
    }

    public HttpRequestMessage Request(HttpMethod method, string path, string? token = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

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
    }
}

public sealed record EchoBody([System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.MaxLength(5)] string Text);

[ApiController]
public sealed class TestPolicyController : ControllerBase
{
    [HttpGet("/test/anonymous"), AllowAnonymous]
    public IActionResult Anonymous() => Ok("anyone");

    [HttpGet("/test/proven"), Authorize(Policy = ServicesAuth.Proven)]
    public IActionResult Proven() => Ok(User.GetIdentityKey() + "|" + User.GetNode());

    [HttpGet("/test/approved"), Authorize(Policy = ServicesAuth.Approved)]
    public IActionResult Approved() => Ok("approved");

    [HttpGet("/test/admin"), Authorize(Policy = ServicesAuth.Admin)]
    public IActionResult Admin() => Ok("admin");

    [HttpPost("/test/echo"), AllowAnonymous]
    public IActionResult Echo(EchoBody body) => Ok(body);

    [HttpPost("/test/size"), AllowAnonymous]
    public async Task<IActionResult> Size()
    {
        using var reader = new StreamReader(Request.Body);
        return Ok((await reader.ReadToEndAsync()).Length);
    }

    [HttpGet("/test/throw"), AllowAnonymous]
    public IActionResult Throw() => throw new InvalidOperationException("secret detail");
}
