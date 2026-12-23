using System.Net;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

public class OriginTests
{
    private const string WebApp = "https://app.example.com";

    private static HttpRequestMessage From(string path, string? origin, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return request;
    }

    [Fact]
    public async Task AnAllowedOrigin_Passes_WithTheCorsHeader()
    {
        await using var app = await TestApp.StartAsync([WebApp]);
        var response = await app.Client.SendAsync(From("/test/anonymous", WebApp));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(WebApp, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
    }

    [Fact]
    public async Task AnUnknownOrigin_Is403_OnEveryRoute_TheHubIncluded()
    {
        await using var app = await TestApp.StartAsync([WebApp]);
        foreach (var path in new[] { "/test/anonymous", ServicesRoutes.AuthChallenge, ServicesHub.Path + "/negotiate?negotiateVersion=1", ServicesRoutes.HealthLive })
        {
            var response = await app.Client.SendAsync(From(path, "https://evil.example.com", path.Contains("negotiate") ? HttpMethod.Post : null));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    /// <summary>One server asks another there (docs/approvals-contract.md §3): no browser has any business on it.</summary>
    [Fact]
    public async Task OnInternalPaths_EveryOriginIsRefused_AnAllowedOneAndItsPreflightToo()
    {
        await using var app = await TestApp.StartAsync([WebApp]);
        foreach (var path in new[] { "/internal/test", "/INTERNAL/test", RelayMessenger.Shared.BroadcastCheck.Route })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(From(path, WebApp))).StatusCode);
            var preflight = From(path, WebApp, HttpMethod.Options);
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            var refused = await app.Client.SendAsync(preflight);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.False(refused.Headers.Contains("Access-Control-Allow-Origin"));
        }
        Assert.Equal(HttpStatusCode.OK, (await app.Client.SendAsync(From("/internal/test", null))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.SendAsync(From("/internalish", WebApp))).StatusCode); // only that folder
    }

    [Fact]
    public async Task AnEmptyList_RefusesEveryBrowser_ButNotARequestWithoutAnOrigin()
    {
        await using var app = await TestApp.StartAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(From("/test/anonymous", WebApp))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.SendAsync(From("/test/anonymous", null))).StatusCode);
    }

    [Fact]
    public async Task APreflight_AllowsAuthorization_AndAnUnknownOriginsIsRefused()
    {
        await using var app = await TestApp.StartAsync([WebApp]);
        var preflight = From("/test/proven", WebApp, HttpMethod.Options);
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        var response = await app.Client.SendAsync(preflight);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(WebApp, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Contains("authorization", string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers")), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("7200", Assert.Single(response.Headers.GetValues("Access-Control-Max-Age"))); // else a browser asks again every 5 s

        var evil = From("/test/proven", "https://evil.example.com", HttpMethod.Options);
        evil.Headers.Add("Access-Control-Request-Method", "GET");
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(evil)).StatusCode);
    }

    [Theory]
    [InlineData("https://app.example.com", "https://APP.example.com/", true)]
    [InlineData("*.example.com", "https://app.example.com", true)]
    [InlineData("*.example.com", "https://example.org", false)]
    [InlineData("https://app.example.com", "http://app.example.com", false)]
    [InlineData("https://app.example.com", "", false)]
    public void IsAllowed_MatchesExactAndWildcard(string allowed, string origin, bool expected)
        => Assert.Equal(expected, RelayMessenger.Shared.OriginRule.IsAllowed(origin, [allowed]));
}
