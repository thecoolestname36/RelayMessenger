using System.Net;
using System.Net.Http.Json;
using System.Text;
using RelayMessenger.Shared;

namespace RelayMessenger.Push.UnitTests;

public class ApiTests
{
    private static async Task<PushSubscribeResponse> Body(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PushSubscribeResponse>())!;
    }

    [Fact]
    public async Task Vapid_GivesThePublicKey()
    {
        await using var push = await TestPush.StartAsync();
        var vapid = await push.Http.GetFromJsonAsync<PushVapidResponse>("/vapid");
        Assert.Equal(87, vapid!.PublicKey.Length);
        Assert.Contains(push.Logs.Messages, m => m.Contains(vapid.PublicKey));
    }

    [Fact]
    public async Task Check_AllowsOnlyTheRightPskAndKey_AndNeverSaysWhy()
    {
        await using var push = await TestPush.StartAsync();
        var browser = new TestBrowser();
        var c = await push.ChallengeAsync();
        var channels = new[]
        {
            TestBrowser.Channel(c),
            TestBrowser.Channel(c, "Hiking", TestDirectory.HikingPsk, TestDirectory.ApiKey),       // another channel's key
            TestBrowser.Channel(c, "Unknown"),                                                    // no such channel
            TestBrowser.Channel(c, "mediumfast"),                                                 // names are case-sensitive
            new("NoProof", null!, null!),
        };
        var response = await push.Http.PostAsJsonAsync("/check", new PushCheckRequest(browser.Key, c.Id, browser.Answer(c), channels));
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"MediumFast\":\"allowed\"", json); // names stay as they are
        var results = (await response.Content.ReadFromJsonAsync<PushCheckResponse>())!.Results;
        Assert.Equal(PushResults.Allowed, results["MediumFast"]);
        foreach (var name in new[] { "Hiking", "Unknown", "mediumfast", "NoProof" }) Assert.Equal(PushResults.Unlisted, results[name]);

        // Wrong PSK, and a proof that is not base64.
        var wrong = TestBrowser.Channel(c, "Hiking", "AQ==", TestDirectory.HikingApiKey);
        foreach (var entry in new[] { wrong, wrong with { Proof = "!!" }, wrong with { Proof = Convert.ToBase64String(new byte[40]) } })
        {
            var again = await push.Http.PostAsJsonAsync("/check", new PushCheckRequest(browser.Key, c.Id, browser.Answer(c), [entry]));
            Assert.Equal(PushResults.Unlisted, (await again.Content.ReadFromJsonAsync<PushCheckResponse>())!.Results["Hiking"]);
        }
        Assert.Empty(push.Store.All()); // checking registers nothing
    }

    [Fact]
    public async Task AWrongIdentityProof_Is401_AndMalformedInput400()
    {
        await using var push = await TestPush.StartAsync();
        var browser = new TestBrowser();
        var other = new TestBrowser();
        var c = await push.ChallengeAsync();
        var answer = browser.Answer(c);
        PushChannelProof[] channels = [TestBrowser.Channel(c)];
        async Task<HttpStatusCode> Check(object body) => (await push.Http.PostAsJsonAsync("/check", body)).StatusCode;

        Assert.Equal(HttpStatusCode.Unauthorized, await Check(new PushCheckRequest(other.Key, c.Id, answer, channels)));   // not my key
        Assert.Equal(HttpStatusCode.Unauthorized, await Check(new PushCheckRequest(browser.Key, "x" + c.Id[1..], answer, channels)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Check(new PushCheckRequest(Convert.ToBase64String(new byte[5]), c.Id, answer, channels)));
        Assert.Equal(HttpStatusCode.BadRequest, await Check(new PushCheckRequest(null!, c.Id, answer, channels)));
        Assert.Equal(HttpStatusCode.BadRequest, await Check(new PushCheckRequest(browser.Key, null!, answer, channels)));
        Assert.Equal(HttpStatusCode.BadRequest, await Check(new PushCheckRequest(browser.Key, c.Id, "!!", channels)));
        Assert.Equal(HttpStatusCode.BadRequest, await Check(new PushCheckRequest(browser.Key, c.Id, answer, null!)));
        Assert.Equal(HttpStatusCode.BadRequest, await Check(new PushCheckRequest(browser.Key, c.Id, answer, [null!])));
        Assert.Equal(HttpStatusCode.BadRequest, await Check(new PushCheckRequest(browser.Key, c.Id, answer, [new(null!, "", "")])));
        Assert.Equal(HttpStatusCode.BadRequest, await Check(new { key = 5 }));
        foreach (var path in new[] { "/check", "/subscribe", "/unsubscribe" })
        foreach (var raw in new[] { "null", "{", "[]", "{}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await push.Http.PostAsync(path, new StringContent(raw, Encoding.UTF8, "application/json"))).StatusCode);

        var c2 = await push.ChallengeAsync();
        var subscribe = new PushSubscribeRequest(other.Key, c2.Id, browser.Answer(c2), browser.Endpoint, browser.P256dh, browser.Auth, [TestBrowser.Channel(c2)]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await push.Http.PostAsJsonAsync("/subscribe", subscribe)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await push.Http.PostAsJsonAsync("/unsubscribe", new PushUnsubscribeRequest(other.Key, c2.Id, browser.Answer(c2), browser.Endpoint))).StatusCode);
        Assert.Empty(push.Store.All());
    }

    [Fact]
    public async Task AnExpiredChallenge_Is401()
    {
        var clock = new TestClock();
        await using var push = await TestPush.StartAsync(time: clock);
        var browser = new TestBrowser();
        var c = await push.ChallengeAsync();
        clock.Now += Challenges.Lifetime;
        var request = new PushCheckRequest(browser.Key, c.Id, browser.Answer(c), [TestBrowser.Channel(c)]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await push.Http.PostAsJsonAsync("/check", request)).StatusCode);
    }

    [Fact]
    public async Task Subscribe_ReplacesTheChannelSet_AndAnEmptySetRemovesTheEndpoint()
    {
        await using var push = await TestPush.StartAsync();
        var browser = new TestBrowser();

        var first = await Body(await browser.SubscribeAsync(push, c => TestBrowser.Channel(c), c => TestBrowser.Channel(c, "Unknown")));
        Assert.Equal(["MediumFast"], first.Accepted);
        Assert.Equal(["Unknown"], first.Rejected);
        var stored = Assert.Single(push.Store.All());
        Assert.Equal(browser.Key, stored.Key);
        Assert.Equal(["MediumFast"], stored.Channels.Select(c => c.Name));
        Assert.All(stored.Channels, c => Assert.Equal(11, c.KeyId.Length));

        await Body(await browser.SubscribeAsync(push, TestBrowser.Hiking));
        Assert.Equal(["Hiking"], Assert.Single(push.Store.All()).Channels.Select(c => c.Name));
        Assert.Empty(push.Store.For("MediumFast"));

        var none = await Body(await browser.SubscribeAsync(push));
        Assert.Empty(none.Accepted);
        Assert.Empty(push.Store.All());
    }

    [Fact]
    public async Task AnEndpoint_BelongsToOneKey_AndOnlyItsKeyUnsubscribesIt()
    {
        await using var push = await TestPush.StartAsync();
        var browser = new TestBrowser();
        var newIdentity = new TestBrowser(browser.Endpoint);
        await Body(await browser.SubscribeAsync(push, c => TestBrowser.Channel(c)));
        await Body(await newIdentity.SubscribeAsync(push, c => TestBrowser.Channel(c)));
        Assert.Equal(newIdentity.Key, Assert.Single(push.Store.All()).Key);

        async Task<HttpStatusCode> Unsubscribe(TestBrowser who)
        {
            var c = await push.ChallengeAsync();
            return (await push.Http.PostAsJsonAsync("/unsubscribe", new PushUnsubscribeRequest(who.Key, c.Id, who.Answer(c), who.Endpoint))).StatusCode;
        }

        Assert.Equal(HttpStatusCode.NoContent, await Unsubscribe(browser));
        Assert.Single(push.Store.All());
        Assert.Equal(HttpStatusCode.NoContent, await Unsubscribe(newIdentity));
        Assert.Empty(push.Store.All());
    }

    [Fact]
    public async Task AKey_HasAtMostTenEndpoints()
    {
        await using var push = await TestPush.StartAsync();
        var browser = new TestBrowser();
        for (var i = 0; i < SubscriptionStore.MaxEndpointsPerKey; i++)
            await Body(await browser.WithEndpoint($"https://fcm.googleapis.com/fcm/send/{i}").SubscribeAsync(push, c => TestBrowser.Channel(c)));

        var eleventh = browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/10");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await eleventh.SubscribeAsync(push, c => TestBrowser.Channel(c))).StatusCode);
        Assert.Equal(10, push.Store.All().Length);
        // One it already has can still be replaced, and removed.
        await Body(await browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/0").SubscribeAsync(push, TestBrowser.Hiking));
        await Body(await browser.WithEndpoint("https://fcm.googleapis.com/fcm/send/0").SubscribeAsync(push));
        await Body(await eleventh.SubscribeAsync(push, c => TestBrowser.Channel(c)));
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
        await using var push = await TestPush.StartAsync();
        var browser = new TestBrowser();
        var c = await push.ChallengeAsync();
        var good = new PushSubscribeRequest(browser.Key, c.Id, browser.Answer(c), browser.Endpoint, browser.P256dh, browser.Auth, [TestBrowser.Channel(c)]);
        foreach (var bad in new[]
                 {
                     good with { Endpoint = "https://internal.example/a" }, good with { Endpoint = null! },
                     good with { P256dh = browser.Auth }, good with { P256dh = null! }, good with { P256dh = "!" },
                     good with { Auth = browser.P256dh }, good with { Auth = null! },
                     good with { Channels = null! },
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await push.Http.PostAsJsonAsync("/subscribe", bad)).StatusCode);
        Assert.Empty(push.Store.All());
        Assert.Equal(HttpStatusCode.OK, (await push.Http.PostAsJsonAsync("/subscribe", good)).StatusCode);
    }

    [Fact]
    public async Task ABodyOver16Kb_Is413()
    {
        await using var push = await TestPush.StartAsync();
        var body = "{\"key\":\"" + new string('a', PushApp.MaxBodyBytes) + "\"}";
        foreach (var path in new[] { "/check", "/subscribe", "/unsubscribe" })
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await push.Http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"))).StatusCode);
    }

    [Fact]
    public async Task OnlyAllowedOrigins_AreAnswered()
    {
        await using var push = await TestPush.StartAsync();
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, string origin)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Origin", origin);
            return await push.Http.SendAsync(request);
        }

        var allowed = await Send(HttpMethod.Get, "/vapid", TestDirectory.Origin);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(TestDirectory.Origin, allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var preflight = await Send(HttpMethod.Options, "/subscribe", TestDirectory.Origin);
        Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
        Assert.Contains("content-type", preflight.Headers.GetValues("Access-Control-Allow-Headers").Single());

        foreach (var origin in new[] { "https://evil.example", "http://app.example.com", "null" })
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/vapid"), (HttpMethod.Get, "/challenge"), (HttpMethod.Options, "/subscribe"), (HttpMethod.Post, "/check") })
        {
            var refused = await Send(method, path, origin);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.False(refused.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [Fact]
    public async Task AtStartup_RegistrationsUnderAnotherApiKey_AreDropped()
    {
        static TestBrowser Browser(int n) => new($"https://fcm.googleapis.com/fcm/send/browser-{n}");
        var (rotated, partly, current) = (Browser(1), Browser(2), Browser(3));
        static string KeyId(string apiKey) => new PushChannel(MeshChannelKey.From("MediumFast", "AQ==")!, apiKey).KeyId;
        var (mediumFast, hiking) = (KeyId(TestDirectory.ApiKey), KeyId(TestDirectory.HikingApiKey));
        await using var push = await TestPush.StartAsync(seed: dir =>
        {
            var store = new SubscriptionStore(dir.SubscriptionFile, TimeProvider.System, new LogCapture());
            void Add(TestBrowser b, params StoredChannel[] channels) => store.Replace(b.Key, b.Endpoint, b.P256dh, b.Auth, channels);
            Add(rotated, new StoredChannel("MediumFast", "old-key"), new StoredChannel("Removed", mediumFast));
            Add(partly, new StoredChannel("MediumFast", "old-key"), new StoredChannel("Hiking", hiking));
            Add(current, new StoredChannel("MediumFast", mediumFast));
        });

        var left = push.Store.All().ToDictionary(s => s.Endpoint, s => s.Channels.Select(c => c.Name).Single());
        Assert.Equal(2, left.Count);
        Assert.Equal("Hiking", left[partly.Endpoint]);
        Assert.Equal("MediumFast", left[current.Endpoint]);
        Assert.Contains(push.Logs.Messages, m => m.Contains("Dropped 3 channel registration(s)"));
    }

    [Fact]
    public async Task Subscriptions_SurviveARestart()
    {
        using var dir = new TestDirectory();
        var log = new LogCapture();
        var browser = new TestBrowser();
        var store = new SubscriptionStore(dir.SubscriptionFile, TimeProvider.System, log);
        store.Replace(browser.Key, browser.Endpoint, browser.P256dh, browser.Auth, [new("MediumFast", "id")]);

        var json = await File.ReadAllTextAsync(dir.SubscriptionFile);
        foreach (var name in new[] { "\"key\"", "\"endpoint\"", "\"p256dh\"", "\"auth\"", "\"channels\"", "\"name\"", "\"keyId\"", "\"added\"" })
            Assert.Contains(name, json);
        var read = Assert.Single(new SubscriptionStore(dir.SubscriptionFile, TimeProvider.System, log).All());
        Assert.Equal((browser.Key, browser.Endpoint, browser.Node), (read.Key, read.Endpoint, read.Node()));

        await File.WriteAllTextAsync(dir.SubscriptionFile, """[ null, { "key": "short" } ]""");
        Assert.Empty(new SubscriptionStore(dir.SubscriptionFile, TimeProvider.System, log).All());
        await File.WriteAllTextAsync(dir.SubscriptionFile, "{ broken");
        Assert.Empty(new SubscriptionStore(dir.SubscriptionFile, TimeProvider.System, log).All());
        Assert.Contains(log.Messages, m => m.Contains("Cannot read the subscriptions"));
    }
}
