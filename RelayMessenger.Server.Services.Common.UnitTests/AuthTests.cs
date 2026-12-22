using System.Net;
using System.Net.Http.Json;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>Token issue, the authentication handler and the three policies, through the HTTP pipeline.</summary>
public class AuthTests
{
    [Fact]
    public async Task AProvenKey_GetsATokenForItsKeyAndNode_AndTheTokenOpensProvenRoutes()
    {
        await using var app = await TestApp.StartAsync();
        var who = new TestIdentity();
        var token = await app.LoginAsync(who);
        Assert.Equal("!" + who.Node.ToString("x8"), token.Node);

        var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/test/proven", token.Token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{who.Key}|{who.Node}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AWrongAnswer_IsNotProven_AnUnknownChallengeIsExpired_AndJunkIsABadRequest()
    {
        await using var app = await TestApp.StartAsync();
        var who = new TestIdentity();
        var challenge = (await app.Client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;

        var wrong = await app.Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(who.Key, challenge.Id, new TestIdentity().Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        Assert.Equal((401, ServicesErrors.NotProven), await TestApp.ErrorOf(wrong));

        var unknown = await app.Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(who.Key, "AAAA", who.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        Assert.Equal((401, ServicesErrors.ChallengeExpired), await TestApp.ErrorOf(unknown));

        app.Clock.Now += TimeSpan.FromMinutes(2);
        var expired = await app.Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(who.Key, challenge.Id, who.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        Assert.Equal((401, ServicesErrors.ChallengeExpired), await TestApp.ErrorOf(expired));

        var badKey = await app.Client.PostAsJsonAsync(ServicesRoutes.AuthToken, new TokenRequest("not base64", challenge.Id, "x"), ServicesJson.Options);
        Assert.Equal((400, ServicesErrors.BadRequest), await TestApp.ErrorOf(badKey));
        var noBody = await app.Client.PostAsync(ServicesRoutes.AuthToken, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestApp.ErrorOf(noBody));
    }

    [Fact]
    public async Task SecondKeyForATrustedNode_IsRefused()
    {
        await using var app = await TestApp.StartAsync();
        var trusted = new TestIdentity();
        app.Trust.Levels[trusted.Key] = TrustLevel.Approved;
        // A second key with the trusted key's node: stand in for a crc32 collision by making the fake bind the node to another key.
        var other = new TestIdentity();
        app.Trust.Bound[other.Node] = trusted.Key;

        var challenge = (await app.Client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var refused = await app.Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(other.Key, challenge.Id, other.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        Assert.Equal((403, ServicesErrors.NodeBound), await TestApp.ErrorOf(refused));

        // The trusted key itself, whose node is bound to it, still gets a token.
        app.Trust.Bound[trusted.Node] = trusted.Key;
        Assert.NotEmpty((await app.LoginAsync(trusted)).Token);
    }

    [Fact]
    public async Task AnonymousRoutesNeedNoToken_ProvenRoutesAnswer401_AndABadTokenIsNotProven()
    {
        await using var app = await TestApp.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/test/anonymous")).StatusCode);
        Assert.Equal((401, ServicesErrors.NotProven), await TestApp.ErrorOf(await app.Client.GetAsync("/test/proven")));
        Assert.Equal((401, ServicesErrors.NotProven), await TestApp.ErrorOf(await app.Client.SendAsync(app.Request(HttpMethod.Get, "/test/proven", "junk"))));
    }

    [Fact]
    public async Task AnExpiredToken_IsNotProven_SoTheClientProvesAgain()
    {
        await using var app = await TestApp.StartAsync();
        var token = await app.LoginAsync(new TestIdentity());
        app.Clock.Now += ServicesLimits.TokenLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal((401, ServicesErrors.NotProven), await TestApp.ErrorOf(await app.Client.SendAsync(app.Request(HttpMethod.Get, "/test/proven", token.Token))));
    }

    [Fact]
    public async Task TrustFollowsApproval_ApprovedAndAdminPoliciesAreCheckedAtRequestTime()
    {
        await using var app = await TestApp.StartAsync();
        var who = new TestIdentity();
        var token = (await app.LoginAsync(who)).Token;
        async Task<(int, string?)> Ask(string path) => await TestApp.ErrorOf(await app.Client.SendAsync(app.Request(HttpMethod.Get, path, token)));

        Assert.Equal((403, ServicesErrors.Forbidden), await Ask("/test/approved"));
        Assert.Equal((403, ServicesErrors.Forbidden), await Ask("/test/admin"));

        app.Trust.Levels[who.Key] = TrustLevel.Approved; // approved behind the open token's back
        Assert.Equal((200, null), await Ask("/test/approved"));
        Assert.Equal((403, ServicesErrors.Forbidden), await Ask("/test/admin"));

        app.Trust.Levels[who.Key] = TrustLevel.Admin;
        Assert.Equal((200, null), await Ask("/test/approved"));
        Assert.Equal((200, null), await Ask("/test/admin"));

        app.Trust.Levels[who.Key] = TrustLevel.None; // revoked
        Assert.Equal((403, ServicesErrors.Forbidden), await Ask("/test/approved"));
    }

    [Fact]
    public async Task TheQueryStringToken_IsAcceptedOnTheHubPathOnly()
    {
        await using var app = await TestApp.StartAsync();
        var token = (await app.LoginAsync(new TestIdentity())).Token;
        Assert.Equal((401, ServicesErrors.NotProven), await TestApp.ErrorOf(await app.Client.GetAsync($"/test/proven?access_token={token}")));
        // On the hub path the token is read from the query (negotiate without a token is refused).
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.PostAsync(ServicesHub.Path + "/negotiate?negotiateVersion=1", null)).StatusCode);
        var negotiate = await app.Client.PostAsync($"{ServicesHub.Path}/negotiate?negotiateVersion=1&access_token={token}", null);
        Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);
    }
}
