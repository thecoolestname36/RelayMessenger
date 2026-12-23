using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Client.Services.Mesh;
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
        _host.Approve(TestChannel.Hiking);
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
        foreach (var route in new[] { ServicesRoutes.PushSubscribe, ServicesRoutes.PushUnsubscribe })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(route, new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ServicesRoutes.PushAdmin)).StatusCode);
    }

    private async Task<HttpResponseMessage> RegisterAsync(TestBrowser who, params ConversationProof[] channels)
        => await _host.SubscribeAsync(who, channels);

    [Fact]
    public async Task Register_NeedsACertificatePerChannel()
    {
        var browser = new TestBrowser();
        var other = new TestBrowser();
        var hiking = TestChannel.Hiking;

        var states = await Body<PushStatesResponse>(await RegisterAsync(browser, hiking.Proof(browser)));
        Assert.Equal(new PushChannelState(hiking.IdText, true), Assert.Single(states.Channels));
        Assert.Equal([hiking.IdText], Assert.Single(await _host.Subscriptions.GetByKeyAsync(browser.Key)).Channels);

        // Someone else's certificate, no certificate, a made-up one, another channel's: each is refused whole.
        var stored = await _host.Subscriptions.CountAsync();
        foreach (var bad in new[]
                 {
                     hiking.Proof(other),
                     new ConversationProof(hiking.IdText, null),
                     new ConversationProof(hiking.IdText, Convert.ToBase64String(new byte[64])),
                     new ConversationProof(hiking.IdText, "!!"),
                     TestChannel.Other.Proof(browser) with { Id = hiking.IdText },
                 })
            await AssertProblem(await RegisterAsync(browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/other"), bad), HttpStatusCode.BadRequest, ServicesErrors.WrongKey);
        Assert.Equal(stored, await _host.Subscriptions.CountAsync());
    }

    [Fact]
    public async Task Register_TakesADirectSideOnly_AndOneBadEntryRefusesItWhole()
    {
        var browser = new TestBrowser();
        var good = TestChannel.Hiking.Proof(browser);
        var keyless = KeyedConversationId.Channel("Open", TestChannel.Open.Hash, ChannelKeyId.Keyless); // any proven key is its member
        foreach (var bad in new[]
                 {
                     new ConversationProof("nonsense", null), new ConversationProof("dc:00", null),
                     new ConversationProof(keyless.ToString(), null),
                     new ConversationProof(KeyedConversationId.Channel("Hiking", TestChannel.Hiking.Hash, TestChannel.Hiking.ChannelId).ToString(), good.Proof),
                     new ConversationProof(KeyedConversationId.Direct(browser.PublicKey, new TestBrowser().PublicKey).ToString(), null),
                     new ConversationProof("dm:0badcafe:0badcaff", null),
                 })
            await AssertProblem(await RegisterAsync(browser, good, bad), HttpStatusCode.BadRequest, ServicesErrors.BadRequest);
        Assert.Equal(0, await _host.Subscriptions.CountAsync());
        Assert.Single((await Body<PushStatesResponse>(await RegisterAsync(browser, good))).Channels);
    }

    [Fact]
    public async Task AChannelWithNoKey_IsRegisteredByItsDirectSide()
    {
        var browser = new TestBrowser();
        var states = await Body<PushStatesResponse>(await RegisterAsync(browser, TestChannel.Open.Proof(browser)));
        Assert.Equal(new PushChannelState(TestChannel.Open.IdText, false), Assert.Single(states.Channels));
    }

    [Fact]
    public async Task Register_WithABadMute_IsRefused()
    {
        var browser = new TestBrowser();
        foreach (var bad in new[] { "5", new string('A', 64), new string('g', 64), new string('a', 63) })
            await AssertProblem(await _host.SubscribeAsync(browser, [], allDirects: true, muted: [bad]), HttpStatusCode.BadRequest, ServicesErrors.BadRequest);
        Assert.Equal(0, await _host.Subscriptions.CountAsync());
    }

    [Fact]
    public async Task Register_ShowsWhetherAChannelNotifiesNow()
    {
        var medium = TestChannel.MediumFast; // a public key: its approval is the gate, as for any channel
        var browser = new TestBrowser();
        async Task<PushChannelState> Check() => Assert.Single((await Body<PushStatesResponse>(await RegisterAsync(browser, medium.Proof(browser)))).Channels);

        _host.Approve(medium, ApprovalKinds.History); // another service's approval
        Assert.Equal(new PushChannelState(medium.IdText, false), await Check());
        _host.Approve(medium);
        Assert.Equal(new PushChannelState(medium.IdText, true), await Check());
        _host.Bound[browser.Node] = new TestBrowser().Key;
        Assert.False((await Check()).Enabled); // the node belongs to another key
        _host.Bound[browser.Node] = browser.Key;
        Assert.True((await Check()).Enabled);
        _host.Withdraw(medium.Id);
        Assert.False((await Check()).Enabled);
    }

    [Fact]
    public async Task AnUnapprovedChannel_IsStoredNotRefused()
    {
        var browser = new TestBrowser();
        var states = await Body<PushStatesResponse>(await RegisterAsync(browser, TestChannel.Other.Proof(browser)));
        Assert.Equal(new PushChannelState(TestChannel.Other.IdText, false), Assert.Single(states.Channels));
        Assert.Equal([TestChannel.Other.IdText], Assert.Single(await _host.Subscriptions.GetByKeyAsync(browser.Key)).Channels);
    }

    [Fact]
    public async Task EnabledDirects_AreTheCallersMessagesApprovedForNotifications()
    {
        var browser = new TestBrowser();
        var peer = new TestBrowser();
        var dm = KeyedConversationId.Direct(browser.PublicKey, peer.PublicKey);
        _host.Approve(dm);
        _host.Approve(KeyedConversationId.Direct(new TestBrowser().PublicKey, peer.PublicKey));
        _host.Approve(KeyedConversationId.Direct(browser.PublicKey, new TestBrowser().PublicKey), ApprovalKinds.Broadcast);
        Assert.Equal([dm.ToString()], (await Body<PushStatesResponse>(await RegisterAsync(browser))).EnabledDirects);
        Assert.Empty((await Body<PushStatesResponse>(await RegisterAsync(new TestBrowser()))).EnabledDirects);
    }

    [Fact]
    public async Task MalformedBodies_Are400()
    {
        var browser = new TestBrowser();
        foreach (var path in new[] { ServicesRoutes.PushSubscribe, ServicesRoutes.PushUnsubscribe })
        foreach (var raw in new[] { "null", "{", "[]", "{}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _host.As(browser).PostAsync(path, new StringContent(raw, Encoding.UTF8, "application/json"))).StatusCode);
    }

    [Fact]
    public async Task ASubscriptionFile_HoldsNoKeyButPublicOnes()
    {
        var browser = new TestBrowser();
        var hiking = TestChannel.Hiking;
        var peer = new TestBrowser();
        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, [hiking.Proof(browser)], allDirects: true, muted: [peer.Hex]));

        // Read as data: the writer escapes characters of base64 (+), so the raw text would not match a key.
        var stored = Assert.Single(System.Text.Json.JsonSerializer.Deserialize<List<Storage.Subscription>>(
            await File.ReadAllTextAsync(Path.Combine(_host.Directory, PushModule.SubscriptionFile)), System.Text.Json.JsonSerializerOptions.Web)!);
        var file = string.Join('\n', [stored.Key, stored.Endpoint, stored.P256dh, stored.Auth, .. stored.Channels, .. stored.MutedDirects]);
        Assert.DoesNotContain("push.json", Directory.GetFiles(_host.Directory).Select(Path.GetFileName));
        // What may be there: the identity's public key, the channel's id (its public signing key), a peer's public key.
        Assert.Contains(browser.Key, file);
        Assert.Contains(hiking.IdText, file);
        Assert.Contains(peer.Hex, file);
        // What may not: the PSK, the signing key's private half, a private identity key, the member certificate.
        foreach (var secret in new[]
                 {
                     hiking.Expanded, hiking.Keys.PrivateKey, hiking.Keys.SealingKey, hiking.Keys.Secret, browser.PrivateKey,
                     DirectChannelKeys.SignMember(hiking.Keys, browser.PublicKey),
                 })
        {
            Assert.DoesNotContain(Convert.ToHexStringLower(secret), file, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String(secret), file);
        }
    }

    [Fact]
    public async Task Subscribe_ReplacesTheChannelSet_AndAnEmptyRegistrationRemovesTheEndpoint()
    {
        var browser = new TestBrowser();
        var response = await Body<PushStatesResponse>(await RegisterAsync(browser, TestChannel.Hiking.Proof(browser), TestChannel.Other.Proof(browser), TestChannel.Hiking.Proof(browser)));
        Assert.Equal([TestChannel.Hiking.IdText, TestChannel.Other.IdText], response.Channels.Select(s => s.Conversation));
        Assert.Equal([true, false], response.Channels.Select(s => s.Enabled));
        var stored = Assert.Single(await _host.Subscriptions.GetByKeyAsync(browser.Key));
        Assert.Equal([TestChannel.Hiking.IdText, TestChannel.Other.IdText], stored.Channels);

        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, [], allDirects: true));
        var directs = Assert.Single(await _host.Subscriptions.GetByKeyAsync(browser.Key));
        Assert.Empty(directs.Channels);
        Assert.True(directs.AllDirects);

        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser, []));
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

        // A new browser is never refused: the one unheard from longest makes room (a dead endpoint is dropped only when something is sent to it).
        await Body<PushStatesResponse>(await _host.SubscribeAsync(browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/10"), TestChannel.Hiking));
        Assert.Equal(10, await _host.Subscriptions.CountAsync());
        Assert.Contains(await _host.Subscriptions.GetByKeyAsync(browser.Key), s => s.Endpoint.EndsWith("/10"));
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
        PushRegistration Good() => new(browser.Endpoint, browser.P256dh, browser.Auth, [TestChannel.Hiking.Proof(browser)], false);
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
