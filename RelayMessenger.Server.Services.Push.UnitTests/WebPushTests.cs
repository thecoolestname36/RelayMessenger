using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.Push.Hosted;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

public class WebPushTests
{
    private static byte[] B(string base64Url) => Base64Url.DecodeFromChars(base64Url);

    /// <summary>The example of RFC 8291 section 5 with the values of its Appendix A.</summary>
    [Fact]
    public void Encrypt_MatchesTheRfc8291Example()
    {
        var plaintext = B("V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24");
        var asPublic = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        var asPrivate = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
        var uaPublic = B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
        var salt = B("DGv6ra1nlYgDCS1FRnbzlw");
        var auth = B("BTBZMqHH6r4Tts7J_aSIgg");
        const string expected = "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_" +
                                "yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";
        using var sender = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = asPrivate,
            Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..] },
        });

        Assert.Equal("When I grow up, I want to be a watermelon", Encoding.ASCII.GetString(plaintext));
        Assert.Equal(expected, Base64Url.EncodeToString(WebPush.Encrypt(plaintext, uaPublic, auth, sender, salt)));
    }

    [Fact]
    public void Encrypt_UsesAFreshKeyAndSalt_AndTheSubscriberCanReadIt()
    {
        var browser = new TestBrowser();
        Assert.True(WebPush.TryDecode(browser.P256dh, WebPush.PublicKeyLength, out var key));
        Assert.True(WebPush.TryDecode(browser.Auth, WebPush.AuthLength, out var auth));
        var first = WebPush.Encrypt("hello"u8.ToArray(), key, auth);
        var second = WebPush.Encrypt("hello"u8.ToArray(), key, auth);
        Assert.NotEqual(first[..16], second[..16]);
        Assert.NotEqual(first[21..86], second[21..86]);
        Assert.Equal("hello"u8.ToArray(), browser.Decrypt(first));
    }

    [Fact]
    public void SubscriberKey_MustBeAPointOnTheCurve()
    {
        var good = B(new TestBrowser().P256dh);
        Assert.True(WebPush.IsSubscriberKey(Base64Url.EncodeToString(good)));
        var off = (byte[])good.Clone();
        off[^1] ^= 1;
        Assert.False(WebPush.IsSubscriberKey(Base64Url.EncodeToString(off)));
        var compressed = (byte[])good.Clone();
        compressed[0] = 0x02;
        Assert.False(WebPush.IsSubscriberKey(Base64Url.EncodeToString(compressed)));
        Assert.False(WebPush.IsSubscriberKey(Base64Url.EncodeToString(good[..64])));
        Assert.False(WebPush.IsSubscriberKey("not base64 !"));
        Assert.False(WebPush.IsSubscriberKey(null));
    }

    [Fact]
    public void Vapid_SignsForTheAudience_WithTheKeyItPublishes()
    {
        var clock = new TestClock();
        var privateKey = Vapid.GeneratePrivateKey();
        var vapid = Vapid.Load(privateKey, "mailto:test@example.com", clock)!;
        Assert.Equal(vapid.PublicKey, Vapid.Load(privateKey, "mailto:test@example.com")!.PublicKey);

        var header = vapid.Authorization("https://fcm.googleapis.com");
        Assert.StartsWith("vapid t=", header);
        Assert.EndsWith(", k=" + vapid.PublicKey, header);
        var jwt = header["vapid t=".Length..header.IndexOf(',')].Split('.');
        var point = B(vapid.PublicKey);
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..] } });
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), B(jwt[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var claims = JsonDocument.Parse(B(jwt[1])).RootElement;
        Assert.Equal("https://fcm.googleapis.com", claims.GetProperty("aud").GetString());
        Assert.Equal("mailto:test@example.com", claims.GetProperty("sub").GetString());
        Assert.Equal(clock.Now.AddHours(12).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());

        Assert.Equal(header, vapid.Authorization("https://fcm.googleapis.com")); // reused for ~6 h
        clock.Now += TimeSpan.FromHours(7);
        Assert.NotEqual(header, vapid.Authorization("https://fcm.googleapis.com"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // zero
    [InlineData("__________________________________________8")] // not below the curve order
    public void Vapid_RefusesWhatIsNotAPrivateKey(string privateKey) => Assert.Null(Vapid.Load(privateKey, "mailto:test@example.com"));

    [Fact]
    public void Topic_IsShort_AndPerChannelOrSender()
    {
        var topic = WebPushClient.Topic(new PushAlert(1, PushKinds.Text, Channel: "MediumFast"));
        Assert.InRange(topic.Length, 1, 32);
        Assert.True(Base64Url.IsValid(topic));
        Assert.NotEqual(topic, WebPushClient.Topic(new PushAlert(1, PushKinds.Text, Channel: "Hiking")));
        Assert.NotEqual(WebPushClient.Topic(new PushAlert(1, PushKinds.Direct, From: "!00000001")), WebPushClient.Topic(new PushAlert(1, PushKinds.Direct, From: "!00000002")));
        Assert.Equal(WebPushClient.Topic(new PushAlert(1, PushKinds.Direct, From: "!00000001")), WebPushClient.Topic(new PushAlert(1, PushKinds.Direct, From: "!00000001"))); // one per sender
    }

    // ---- The sender ----

    private static (WebPushClient Client, FakePushService Pushes, MemorySubscriptionRepository Store) Sender()
    {
        var pushes = new FakePushService();
        var store = new MemorySubscriptionRepository();
        var vapid = Vapid.Load(Vapid.GeneratePrivateKey(), "mailto:test@example.com")!;
        return (new WebPushClient(new HttpClient(pushes), vapid, store, TimeProvider.System, NullLogger<WebPushClient>.Instance), pushes, store);
    }

    private static PushJob Job(Subscription to, PushAlert alert) => new(to, alert, TimeProvider.System.GetTimestamp());

    private static Subscription Sub(TestBrowser b) => new(b.Key, b.Endpoint, b.P256dh, b.Auth, [], true, [], DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task ATextPush_CarriesOnlyTheKindAndChannel_EncryptedForTheBrowser()
    {
        var (client, pushes, _) = Sender();
        var browser = new TestBrowser();
        await client.SendAsync(Job(Sub(browser), new PushAlert(1, PushKinds.Text, Channel: "Hiking")), CancellationToken.None);

        var request = Assert.Single(pushes.Requests);
        Assert.Equal(new Uri(browser.Endpoint), request.Uri);
        Assert.Equal("aes128gcm", request.Headers["Content-Encoding"]);
        Assert.StartsWith("vapid t=", request.Headers["Authorization"]);
        Assert.Equal("3600", request.Headers["TTL"]);
        Assert.Equal("high", request.Headers["Urgency"]);
        Assert.Equal(WebPushClient.Topic(new PushAlert(1, PushKinds.Text, Channel: "Hiking")), request.Headers["Topic"]);
        Assert.Equal("""{"v":1,"kind":"text","channel":"Hiking"}""", Encoding.UTF8.GetString(browser.Decrypt(request.Body)));
    }

    [Fact]
    public async Task ADirectPush_NamesTheSender_AndNoText()
    {
        var (client, pushes, _) = Sender();
        var browser = new TestBrowser();
        await client.SendAsync(Job(Sub(browser), new PushAlert(1, PushKinds.Direct, From: "!0bad0001")), CancellationToken.None);
        Assert.Equal("""{"v":1,"kind":"dm","from":"!0bad0001"}""", Encoding.UTF8.GetString(browser.Decrypt(Assert.Single(pushes.Requests).Body)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Gone, true)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task AnEndpointThePushServiceDropped_IsForgotten(HttpStatusCode status, bool forgotten)
    {
        var (client, pushes, store) = Sender();
        var browser = new TestBrowser();
        await store.ReplaceAsync(Sub(browser), 10);
        pushes.Status = status;
        await client.SendAsync(Job(Sub(browser), new PushAlert(1, PushKinds.Text, Channel: "Hiking")), CancellationToken.None);
        Assert.Equal(forgotten ? 0 : 1, await store.CountAsync());
    }

    [Fact]
    public async Task AStoredEndpointOutsideThePolicy_IsNeverSentTo_AndAFailureDoesNotThrow()
    {
        var (client, pushes, _) = Sender();
        var evil = new TestBrowser("https://internal.example/push");
        await client.SendAsync(Job(Sub(evil), new PushAlert(1, PushKinds.Text, Channel: "Hiking")), CancellationToken.None);
        Assert.Empty(pushes.Requests);
        var broken = Sub(new TestBrowser()) with { Auth = "!" };
        await client.SendAsync(Job(broken, new PushAlert(1, PushKinds.Text, Channel: "Hiking")), CancellationToken.None); // unusable keys are logged, not thrown
        Assert.Empty(pushes.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, null, false)]
    [InlineData(HttpStatusCode.Gone, null, false)]
    [InlineData(HttpStatusCode.BadRequest, null, false)]      // it would be refused again
    [InlineData(HttpStatusCode.TooManyRequests, 30, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, true)]
    public async Task ThePushServicesAnswer_SaysWhetherToTryAgain(HttpStatusCode status, int? retryAfter, bool again)
    {
        var (client, pushes, _) = Sender();
        (pushes.Status, pushes.RetryAfter) = (status, retryAfter is { } s ? TimeSpan.FromSeconds(s) : null);
        var wait = await client.SendAsync(Job(Sub(new TestBrowser()), new PushAlert(1, PushKinds.Text, Channel: "Hiking")), CancellationToken.None);
        Assert.Equal(again ? TimeSpan.FromSeconds(retryAfter ?? 0) : null, wait);
    }

    [Fact]
    public async Task APushServiceThatCannotBeReached_IsWorthAnotherTry()
    {
        var (client, pushes, _) = Sender();
        pushes.Fails = new HttpRequestException("refused");
        Assert.NotNull(await client.SendAsync(Job(Sub(new TestBrowser()), new PushAlert(1, PushKinds.Text, Channel: "Hiking")), CancellationToken.None));
    }

    [Fact]
    public async Task AFailedPush_IsTriedAgain_ALimitedNumberOfTimes_AndHoldsUpNoOther()
    {
        var queue = new PushQueue();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<PushJob>();
        var client = new Moq.Mock<IWebPushClient>();
        client.Setup(c => c.SendAsync(Moq.It.IsAny<PushJob>(), Moq.It.IsAny<CancellationToken>()))
            .Returns((PushJob job, CancellationToken _) => { sent.Enqueue(job); return Task.FromResult<TimeSpan?>(job.Alert.Channel == "Down" ? TimeSpan.Zero : null); });
        using var dispatcher = new PushDispatcher(queue, client.Object, TimeProvider.System, NullLogger<PushDispatcher>.Instance) { FirstWait = TimeSpan.FromMilliseconds(100) };
        await dispatcher.StartAsync(CancellationToken.None);
        var browser = Sub(new TestBrowser());
        for (var i = 0; i < 8; i++) queue.Writer.TryWrite(Job(browser, new PushAlert(1, PushKinds.Text, Channel: "Down"))); // more than there are workers
        queue.Writer.TryWrite(Job(browser, new PushAlert(1, PushKinds.Text, Channel: "Up")));
        for (var i = 0; i < 200 && !sent.Any(j => j.Alert.Channel == "Up"); i++) await Task.Delay(5);
        Assert.Equal(8, sent.Count(j => j.Alert.Channel == "Down")); // "Up" did not wait for their next try

        for (var i = 0; i < 300 && sent.Count < 1 + 8 * PushDispatcher.MaxAttempts; i++) await Task.Delay(20);
        await Task.Delay(300);
        await dispatcher.StopAsync(CancellationToken.None);
        Assert.Equal(1 + 8 * PushDispatcher.MaxAttempts, sent.Count);
        Assert.Equal([1, 2, 3, 4], sent.Where(j => j.Alert.Channel == "Down").Select(j => j.Attempt).Distinct().Order());
    }

    [Fact]
    public async Task AnAlertThatIsNoNewsAnyMore_IsDropped()
    {
        var clock = new TestClock();
        var queue = new PushQueue();
        var client = new Moq.Mock<IWebPushClient>();
        using var dispatcher = new PushDispatcher(queue, client.Object, clock, NullLogger<PushDispatcher>.Instance);
        queue.Writer.TryWrite(new PushJob(Sub(new TestBrowser()), new PushAlert(1, PushKinds.Text, Channel: "Hiking"), clock.GetTimestamp()));
        clock.Now += PushDispatcher.MaxAge + TimeSpan.FromSeconds(1);
        await dispatcher.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && queue.Reader.Count > 0; i++) await Task.Delay(10);
        await dispatcher.StopAsync(CancellationToken.None);
        client.Verify(c => c.SendAsync(Moq.It.IsAny<PushJob>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
    }

    [Fact]
    public async Task TheDispatcher_SendsWhatIsQueued()
    {
        var queue = new PushQueue();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<PushJob>();
        var client = new Moq.Mock<IWebPushClient>();
        client.Setup(c => c.SendAsync(Moq.It.IsAny<PushJob>(), Moq.It.IsAny<CancellationToken>()))
            .Returns((PushJob job, CancellationToken _) => { sent.Enqueue(job); return Task.FromResult<TimeSpan?>(null); });
        using var dispatcher = new PushDispatcher(queue, client.Object, TimeProvider.System, NullLogger<PushDispatcher>.Instance);
        await dispatcher.StartAsync(CancellationToken.None);
        var browser = new TestBrowser();
        for (var i = 0; i < 5; i++) queue.Writer.TryWrite(Job(Sub(browser), new PushAlert(1, PushKinds.Text, Channel: "Hiking" + i)));
        for (var i = 0; i < 200 && sent.Count < 5; i++) await Task.Delay(10);
        await dispatcher.StopAsync(CancellationToken.None);
        Assert.Equal(5, sent.Count);
    }
}
