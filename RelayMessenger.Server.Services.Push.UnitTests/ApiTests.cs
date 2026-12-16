using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>The registration API through the controllers: vapid, subscribe, unsubscribe, check.</summary>
public sealed class ApiTests : IAsyncLifetime
{
    private PushHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await PushHost.StartAsync();
        await _host.EnableAsync(new TestBrowser("https://fcm.googleapis.com/fcm/send/owner"), TestChannel.Hiking);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(ServicesJson.Options))!;
    }

    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = (await response.Content.ReadFromJsonAsync<ProblemDetails>())!;
        Assert.Equal((int)status, problem.Status);
        Assert.Equal(code, problem.Extensions[ServicesErrors.CodeExtension]?.ToString());
    }

    [Fact]
    public async Task Vapid_GivesThePublicKey_ToAnyone()
    {
        var vapid = await _host.As().GetFromJsonAsync<VapidResponse>(ServicesRoutes.PushVapid, ServicesJson.Options);
        Assert.Equal(87, vapid!.PublicKey.Length);
        Assert.Contains(_host.Logs.Messages, m => m.Contains(vapid.PublicKey));
    }

    [Fact]
    public async Task EveryRegistrationRoute_NeedsAProvenIdentity()
    {
        var client = _host.As();
        foreach (var route in new[] { ServicesRoutes.PushSubscribe, ServicesRoutes.PushUnsubscribe, ServicesRoutes.PushCheck })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(route, new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ServicesRoutes.PushLeases)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ServicesRoutes.PushAdmin)).StatusCode);
    }

    [Fact]
    public async Task Check_AnswersOnlyForTheRightProof_AndNeverSaysWhy()
    {
        var browser = new TestBrowser();
        var hiking = TestChannel.Hiking;
        var c = _host.NewChallenge();
        var entries = new[]
        {
            _host.Entry(c, browser, hiking),
            _host.Entry(c, browser, "Unknown", hiking.Expanded),                  // no such channel
            _host.Entry(c, browser, "hiking", hiking.Expanded),                   // names are case-sensitive
            new PushChannelEntry("NoProof", "!!"),
            new PushChannelEntry("ShortProof", Convert.ToBase64String(new byte[5])),
        };
        var states = await Body<PushStatesResponse>(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushCheck, new PushCheckBody(c.Id, entries), ServicesJson.Options));
        var first = states.Channels.Single(s => s.Name == "Hiking");
        Assert.Equal(hiking.IdText, first.Conversation);
        Assert.True(first.Enabled);
        Assert.False(first.TrustedOnly);
        foreach (var name in new[] { "Unknown", "hiking", "NoProof", "ShortProof" })
            Assert.Equal(new PushChannelState(name, null, false, false), states.Channels.Single(s => s.Name == name));

        // A wrong PSK for a real channel looks like an unknown one.
        var wrong = await Body<PushStatesResponse>(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushCheck,
            new PushCheckBody(c.Id, [_host.Entry(c, browser, "Hiking", new byte[32])]), ServicesJson.Options));
        Assert.Equal(new PushChannelState("Hiking", null, false, false), Assert.Single(wrong.Channels));
        Assert.Equal(0, await _host.Subscriptions.CountAsync()); // checking registers nothing
    }

    [Fact]
    public async Task Check_ShowsWhetherAChannelIsEnabledNow_AndTrustedOnly()
    {
        var owner = new TestBrowser("https://fcm.googleapis.com/fcm/send/o2");
        var medium = TestChannel.MediumFast;
        await _host.EnableAsync(owner, medium);
        var browser = new TestBrowser();
        async Task<PushChannelState> Check(TestChannel channel)
        {
            var c = _host.NewChallenge();
            var r = await Body<PushStatesResponse>(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushCheck,
                new PushCheckBody(c.Id, [_host.Entry(c, browser, channel)]), ServicesJson.Options));
            return Assert.Single(r.Channels);
        }

        var state = await Check(medium);
        Assert.True(state.TrustedOnly);
        Assert.False(state.Enabled); // not approved
        _host.Trust(browser);
        Assert.True((await Check(medium)).Enabled);
        _host.Unkeep(medium.IdText); // History stopped keeping it
        Assert.False((await Check(medium)).Enabled);
    }

    [Fact]
    public async Task Check_UnleasedDefaultKeyChannel_IsTrustedOnly()
    {
        var browser = new TestBrowser();
        var medium = TestChannel.MediumFast; // nobody leased it
        var c = _host.NewChallenge();
        var entries = new[] { _host.Entry(c, browser, medium), _host.Entry(c, browser, "Wild", TestChannel.Hiking.Expanded) };
        var states = await Body<PushStatesResponse>(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushCheck, new PushCheckBody(c.Id, entries), ServicesJson.Options));
        Assert.Equal(new PushChannelState("MediumFast", medium.IdText, false, true), states.Channels[0]);
        Assert.Equal(new PushChannelState("Wild", null, false, false), states.Channels[1]);

        // Subscribe says the same, and stores no key and no channel entry for it.
        var sub = await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, medium));
        Assert.Equal(new PushChannelState("MediumFast", medium.IdText, false, true), Assert.Single(sub.Channels));
        Assert.Empty(await _host.Leases.GetKeysByNameAsync("MediumFast"));
        Assert.Empty(await _host.Subscriptions.GetForChannelAsync(medium.IdText));
    }

    [Fact]
    public async Task Check_ListsTheKeptDirectsOfTheTokensNode()
    {
        var browser = new TestBrowser();
        _host.Keep(KeyedConversationId.Direct(browser.Node, 0x1234));
        _host.Keep(KeyedConversationId.Direct(0x1111, 0x2222));
        var c = _host.NewChallenge();
        var r = await Body<PushStatesResponse>(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushCheck, new PushCheckBody(c.Id, []), ServicesJson.Options));
        Assert.Equal([KeyedConversationId.Direct(browser.Node, 0x1234).ToString()], r.EnabledDirects);
    }

    [Fact]
    public async Task AnExpiredOrUnknownChallenge_Is401WithItsCode()
    {
        var browser = new TestBrowser();
        var c = _host.NewChallenge();
        var entries = new[] { _host.Entry(c, browser, TestChannel.Hiking) };
        _host.Challenges.Expire(c.Id);
        await AssertProblem(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushCheck, new PushCheckBody(c.Id, entries), ServicesJson.Options),
            HttpStatusCode.Unauthorized, ServicesErrors.ChallengeExpired);
        await AssertProblem(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushCheck, new PushCheckBody("nothing", entries), ServicesJson.Options),
            HttpStatusCode.Unauthorized, ServicesErrors.ChallengeExpired);
    }

    [Fact]
    public async Task MalformedBodies_Are400()
    {
        var browser = new TestBrowser();
        foreach (var path in new[] { ServicesRoutes.PushCheck, ServicesRoutes.PushSubscribe, ServicesRoutes.PushUnsubscribe })
        foreach (var raw in new[] { "null", "{", "[]", "{}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _host.As(browser).PostAsync(path, new StringContent(raw, Encoding.UTF8, "application/json"))).StatusCode);
    }

    [Fact]
    public async Task Subscribe_ReplacesTheChannelSet_AndAnEmptyRegistrationRemovesTheEndpoint()
    {
        var browser = new TestBrowser();
        var response = await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, c => [_host.Entry(c, browser, TestChannel.Hiking), _host.Entry(c, browser, "Unknown", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16])]));
        Assert.Equal(["Hiking", "Unknown"], response.Channels.Select(s => s.Name));
        Assert.Equal([true, false], response.Channels.Select(s => s.Enabled));
        var stored = Assert.Single(await _host.Subscriptions.GetByKeyAsync(browser.Key));
        Assert.Equal(["Hiking"], stored.Channels.Select(c => c.Name)); // only entries whose proof matched a stored key are kept
        Assert.Equal(TestChannel.Hiking.IdText, stored.Channels.Single().Conversation);

        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, c => [], allDirects: true));
        var directs = Assert.Single(await _host.Subscriptions.GetByKeyAsync(browser.Key));
        Assert.Empty(directs.Channels);
        Assert.True(directs.AllDirects);

        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, c => []));
        Assert.Empty(await _host.Subscriptions.GetByKeyAsync(browser.Key));
    }

    [Fact]
    public async Task AnEndpoint_BelongsToOneKey_AndOnlyItsKeyUnsubscribesIt()
    {
        var browser = new TestBrowser();
        var newIdentity = new TestBrowser(browser.Endpoint);
        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, TestChannel.Hiking));
        await Body<PushStatesResponse>(await _host.SubscribeAsync(newIdentity, TestChannel.Hiking));
        Assert.Equal(newIdentity.Key, Assert.Single(await _host.Subscriptions.GetByKeyAsync(newIdentity.Key)).Key);
        Assert.Equal(1, await _host.Subscriptions.CountAsync());

        async Task<HttpStatusCode> Unsubscribe(TestBrowser who)
            => (await _host.As(who).PostAsJsonAsync(ServicesRoutes.PushUnsubscribe, new PushUnregisterBody(who.Endpoint), ServicesJson.Options)).StatusCode;

        Assert.Equal(HttpStatusCode.NoContent, await Unsubscribe(browser));
        Assert.Equal(1, await _host.Subscriptions.CountAsync());
        Assert.Equal(HttpStatusCode.NoContent, await Unsubscribe(newIdentity));
        Assert.Equal(0, await _host.Subscriptions.CountAsync());
    }

    [Fact]
    public async Task AKey_HasAtMostTenEndpoints()
    {
        var browser = new TestBrowser();
        for (var i = 0; i < ServicesLimits.MaxEndpointsPerKey; i++)
            await Body<PushStatesResponse>(await _host.SubscribeAsync(browser.WithEndpoint($"https://fcm.googleapis.com/fcm/send/{i}"), TestChannel.Hiking));

        var eleventh = browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/10");
        await AssertProblem(await _host.SubscribeAsync(eleventh, TestChannel.Hiking), HttpStatusCode.TooManyRequests, ServicesErrors.Busy);
        Assert.Equal(10, await _host.Subscriptions.CountAsync());
        // One it already has can still be replaced, and removed.
        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/0"), c => [], allDirects: true));
        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/0"), c => []));
        await Body<PushStatesResponse>(await _host.SubscribeAsync(eleventh, TestChannel.Hiking));
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/a", true)]
    [InlineData("https://web.push.apple.com/a", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/a", true)]
    [InlineData("https://wns2-db5p.notify.windows.com/w/?token=a", true)]
    [InlineData("http://fcm.googleapis.com/fcm/send/a", false)]
    [InlineData("https://fcm.googleapis.com.evil.example/a", false)]
    [InlineData("https://evilpush.apple.com/a", false)]
    [InlineData("https://fcm.googleapis.com@evil.example/a", false)]
    [InlineData("https://127.0.0.1/a", false)]
    [InlineData("https://localhost/a", false)]
    [InlineData("not a url", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Endpoints_OnlyOfTheBrowserVendors(string? endpoint, bool allowed) => Assert.Equal(allowed, EndpointPolicy.IsAllowed(endpoint));

    [Fact]
    public async Task Subscribe_RefusesABadEndpointOrKeys()
    {
        var browser = new TestBrowser();
        var c = _host.NewChallenge();
        PushRegistration Good() => new(browser.Endpoint, browser.P256dh, browser.Auth, c.Id, [_host.Entry(c, browser, TestChannel.Hiking)], false);
        foreach (var bad in new[]
                 {
                     Good() with { Endpoint = "https://internal.example/a" }, Good() with { P256dh = browser.Auth }, Good() with { P256dh = "!" },
                     Good() with { Auth = browser.P256dh }, Good() with { Auth = "!" },
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushSubscribe, bad, ServicesJson.Options)).StatusCode); // some by DataAnnotations (Common adds their code), some by the service
        Assert.Equal(0, await _host.Subscriptions.CountAsync());
        Assert.Equal(HttpStatusCode.OK, (await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushSubscribe, Good(), ServicesJson.Options)).StatusCode);
        await AssertProblem(await _host.As(browser).PostAsJsonAsync(ServicesRoutes.PushSubscribe, Good() with { Endpoint = "https://internal.example/a" }, ServicesJson.Options),
            HttpStatusCode.BadRequest, ServicesErrors.BadRequest);
    }
}

public class ExtraEndpointOriginTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5199/push/abc", true)]
    [InlineData("http://127.0.0.1:5198/push/abc", false)]
    [InlineData("https://127.0.0.1:5199/push/abc", false)]
    [InlineData("http://localhost:5199/push/abc", false)]
    public void AnExtraOrigin_IsAllowedExactly(string endpoint, bool allowed)
        => Assert.Equal(allowed, RelayMessenger.Server.Services.Push.Services.EndpointPolicy.IsAllowed(endpoint, ["http://127.0.0.1:5199"]));

    [Fact]
    public void WithoutExtraOrigins_PlainHttpIsRefused()
        => Assert.False(RelayMessenger.Server.Services.Push.Services.EndpointPolicy.IsAllowed("http://127.0.0.1:5199/push/abc"));
}
