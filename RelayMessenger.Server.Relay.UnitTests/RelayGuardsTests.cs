using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Server.Relay.Access;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Hosting;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

public class PublishRateLimiterTests
{
    private static PublishRateLimiter Make(RateLimitOptions? o = null) => new(Options.Create(o ?? new RateLimitOptions()));

    private static bool Allowed(PublishRateLimiter l, string clientId, ClientKind kind) => l.Check(clientId, kind) == PublishRateLimiter.Decision.Allowed;

    [Fact]
    public void Web_AcceptsTheBurst_ThenRejects()
    {
        var l = Make();
        for (var i = 0; i < RelayProtocol.WebClientBurst; i++) Assert.True(Allowed(l, "c", ClientKind.Web));
        Assert.False(Allowed(l, "c", ClientKind.Web));
    }

    [Fact]
    public async Task Web_RefillsAfterAboutASecond()
    {
        var l = Make();
        for (var i = 0; i < 3; i++) Allowed(l, "c", ClientKind.Web);
        Assert.False(Allowed(l, "c", ClientKind.Web));
        await Task.Delay(1150);
        Assert.True(Allowed(l, "c", ClientKind.Web));
        Assert.False(Allowed(l, "c", ClientKind.Web));
    }

    [Theory]
    [InlineData(ClientKind.Device)]
    [InlineData(ClientKind.Service)]
    public void DevicesAndServices_AreNeverLimited_AndWebClientsAreIndependent(ClientKind unlimited)
    {
        var l = Make();
        for (var i = 0; i < 5000; i++) Assert.True(Allowed(l, "dev", unlimited));
        for (var i = 0; i < 3; i++) Assert.True(Allowed(l, "a", ClientKind.Web));
        Assert.False(Allowed(l, "a", ClientKind.Web));
        Assert.True(Allowed(l, "b", ClientKind.Web));
    }

    [Fact]
    public void FirstExceed_IsReportedOnce_AndDisabledIsNeverLimited()
    {
        var l = Make();
        for (var i = 0; i < 3; i++) l.Check("c", ClientKind.Web);
        Assert.Equal(PublishRateLimiter.Decision.ExceededFirstTime, l.Check("c", ClientKind.Web));
        Assert.Equal(PublishRateLimiter.Decision.Exceeded, l.Check("c", ClientKind.Web));
        var off = Make(new RateLimitOptions { Enabled = false });
        for (var i = 0; i < 100; i++) Assert.True(Allowed(off, "c", ClientKind.Web));
    }

    [Fact]
    public void Remove_GivesAFreshBucket()
    {
        var l = Make();
        for (var i = 0; i < 4; i++) Allowed(l, "c", ClientKind.Web);
        l.Remove("c");
        Assert.True(Allowed(l, "c", ClientKind.Web));
    }

    [Fact]
    public void Interval_IsDerivedFromTheRate() => Assert.Equal(1000, PublishRateLimiter.IntervalMs(new RateLimitRule { PermitsPerSecond = 1, Burst = 3 }));
}

public class OriginCheckTests
{
    private static async Task<int> RunAsync(string[] allowed, string? origin, string path = "/msh", bool upgrade = true)
    {
        var called = false;
        var mw = new OriginCheckMiddleware(_ => { called = true; return Task.CompletedTask; }, "/msh", allowed, NullLogger<OriginCheckMiddleware>.Instance);
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        if (upgrade) ctx.Request.Headers.Upgrade = "websocket";
        if (origin is not null) ctx.Request.Headers.Origin = origin;
        await mw.InvokeAsync(ctx);
        return called ? 200 : ctx.Response.StatusCode;
    }

    [Fact] public async Task AllowedOrigin_Passes() => Assert.Equal(200, await RunAsync(["https://app.example.com"], "https://APP.example.com"));
    [Fact] public async Task OtherOrigin_Gets403() => Assert.Equal(403, await RunAsync(["https://app.example.com"], "https://evil.example.org"));
    // Routing takes "/msh/" to the broker too.
    [Theory, InlineData("/msh/"), InlineData("/MSH/"), InlineData("/Msh")]
    public async Task AnotherSpellingOfThePath_IsCheckedToo(string path)
    {
        Assert.Equal(403, await RunAsync(["https://app.example.com"], "https://evil.example.org", path));
        Assert.Equal(200, await RunAsync(["https://app.example.com"], "https://app.example.com", path));
    }
    // No Origin = not a browser (e.g. the Meshtastic phone app forwarding a radio): let through; MQTT login decides.
    [Fact] public async Task MissingOrigin_Passes_NotABrowser()
    {
        Assert.Equal(200, await RunAsync(["https://app.example.com"], null));
        Assert.Equal(200, await RunAsync(["https://app.example.com"], ""));
    }
    [Fact] public async Task EmptyList_AllowsAll() => Assert.Equal(200, await RunAsync([], "https://anything.test"));
    [Fact] public async Task Wildcard_MatchesSubdomains_NotTheLookalike()
    {
        Assert.Equal(200, await RunAsync(["*.example.com"], "https://a.example.com:8443"));
        Assert.Equal(403, await RunAsync(["*.example.com"], "https://badexample.com"));
    }
    // Over HTTP/2 a WebSocket has no Upgrade header.
    [Fact] public async Task ARequestWithoutAnUpgradeHeader_IsCheckedToo() => Assert.Equal(403, await RunAsync(["https://a.test"], "https://x.test", upgrade: false));
    [Fact] public async Task OtherPaths_AreNotChecked() => Assert.Equal(200, await RunAsync(["https://a.test"], "https://x.test", path: "/"));
}

/// <summary>
/// Real broker on loopback. The broker has one TCP listener: with <c>asDevicePort</c> it is the radio port (a login is
/// required), otherwise it stands in for the WebSocket endpoint (our auth method, or a login forwarded by the phone app).
/// </summary>
public class RelayGuardsEndToEndTests
{
    private static readonly string Topic = TestRelay.TopicOf();

    [Fact]
    public async Task WebClient_PublishingFiveBackToBack_IsDisconnectedWith0x96_AndOnlyTheFirstThreeAreDelivered()
    {
        // The web burst (3), refilling slowly: under heavy test load five publishes can take over a second, and the
        // normal 1/s refill would then let a fourth through. The burst-then-disconnect behaviour is what is tested.
        var slowRefill = new RateLimitOptions { Web = new RateLimitRule { PermitsPerSecond = 0.05, Burst = RelayProtocol.WebClientBurst } };
        await using var relay = await TestRelay.StartAsync(limits: slowRefill);
        var sub = await relay.WebAsync();
        await sub.SubscribeAsync();
        var disconnected = new TaskCompletionSource<MqttClientDisconnectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pub = await relay.WebAsync(beforeConnect: c => c.DisconnectedAsync += e => { disconnected.TrySetResult(e); return Task.CompletedTask; });
        try
        {
            for (uint i = 1; i <= 5; i++) await pub.Client.PublishBinaryAsync(Topic, TestEnvelope.Build(i, i));
        }
        catch (Exception) { /* the broker may close the connection mid-loop */ }

        var e = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0x96, (int)e.Reason);
        await Task.Delay(300);
        Assert.Equal(3, sub.Mesh().Length);
    }

    [Fact]
    public async Task ARefusedPublish_IsNeverAcknowledgedAsAccepted()
    {
        var one = new RateLimitOptions { Web = new RateLimitRule { PermitsPerSecond = 0.05, Burst = 3 } };
        await using var relay = await TestRelay.StartAsync(limits: one);
        var pub = await relay.WebAsync();
        Task<MqttClientPublishResult> Send(string topic, uint id) => pub.Client.PublishBinaryAsync(topic, TestEnvelope.Build(id, id), MqttQualityOfServiceLevel.AtLeastOnce);

        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await Send("other/topic", 1)).ReasonCode);
        Assert.True((await Send(Topic, 2)).IsSuccess);
        Assert.True((await Send(Topic, 3)).IsSuccess);
        // Over the limit (the refused one counted too): refused and disconnected. Whichever the client hears first, it is not "accepted".
        MqttClientPublishResult? over = null;
        try { over = await Send(Topic, 4); } catch (Exception) { /* the disconnect came first */ }
        Assert.True(over is null or { ReasonCode: MqttClientPublishReasonCode.QuotaExceeded });
    }

    [Fact]
    public void ForwardedWebPackets_KnowsExactRepeats_AndForgetsTheOldestFirst()
    {
        static UInt128 P(string topic, params byte[] b) => ForwardedWebPackets.Fingerprint(topic, new(b));
        var known = new ForwardedWebPackets(capacity: 2);
        Assert.False(known.Contains(P("msh/a", 1)));
        Assert.True(known.TryAdd(P("msh/a", 1))); // looking it up did not remember it
        Assert.True(known.Contains(P("msh/a", 1)));
        Assert.False(known.TryAdd(P("msh/a", 1)));
        Assert.True(known.TryAdd(P("msh/b", 1)));  // another topic
        Assert.False(known.TryAdd(P("msh/b", 1)));
        Assert.True(known.TryAdd(P("msh/a", 2)));  // other bytes; the first packet is forgotten
        Assert.False(known.Contains(P("msh/a", 1)));
        Assert.True(known.TryAdd(P("msh/a", 1)));
    }

    [Fact]
    public async Task Device_SendingTwoHundredQuickly_IsNotLimitedOrDisconnected()
    {
        await using var relay = await TestRelay.StartAsync(asDevicePort: true, limits: new RateLimitOptions());
        // On the radio port a web client cannot connect, so the listener is watched by a second radio.
        var sub = await relay.RadioAsync();
        await sub.SubscribeAsync();
        var pub = await relay.RadioAsync();
        for (uint i = 1; i <= 200; i++) await pub.Client.PublishBinaryAsync(Topic, TestEnvelope.Build(i, i));
        await sub.WaitForMeshAsync(200);
        Assert.True(pub.Client.IsConnected);
        Assert.Equal(200, sub.Mesh().Length);
    }

    [Fact]
    public async Task Connack_AdvertisesTheLimit_ToWebClientsOnly_AndTheServerTimeToEveryone()
    {
        await using var relay = await TestRelay.StartAsync(limits: new RateLimitOptions());
        var web = await relay.WebAsync();
        Assert.Equal("1000", TestRelay.Property(web.Ack, RelayProtocol.RateIntervalProperty));
        Assert.Equal("3", TestRelay.Property(web.Ack, RelayProtocol.RateBurstProperty));
        Assert.True(long.Parse(TestRelay.Property(web.Ack, RelayProperties.ServerTime)!) >= relay.Time.GetUtcNow().ToUnixTimeMilliseconds());

        var radio5 = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        Assert.Null(TestRelay.Property(radio5.Ack, RelayProtocol.RateIntervalProperty)); // devices have no limit to advertise
        Assert.NotNull(TestRelay.Property(radio5.Ack, RelayProperties.ServerTime));
        var service = await relay.ServiceAsync();
        Assert.Null(TestRelay.Property(service.Ack, RelayProtocol.RateIntervalProperty));
        Assert.NotNull(TestRelay.Property(service.Ack, RelayProperties.ServerTime));
        // The old relay's per-session properties are gone.
        Assert.Null(TestRelay.Property(web.Ack, "relay-access"));
        Assert.Null(TestRelay.Property(web.Ack, "relay-epoch-ms"));
        var radio3 = await relay.RadioAsync();
        Assert.True(radio3.Client.IsConnected);
    }

    [Fact]
    public async Task DeviceAuth_WrongPasswordRefused_RightOneAccepted_OnTheDevicePort()
    {
        await using var relay = await TestRelay.StartAsync(asDevicePort: true);
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.RadioAsync(password: "nope")));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.RadioAsync(user: "other")));
        // No username on the radio port: refused, with or without our method.
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(async () =>
            await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V311).Build())));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.WebAsync()));

        var good = await relay.RadioAsync();
        Assert.True(good.Client.IsConnected);
    }

    [Fact]
    public async Task NoRadioLoginConfigured_RefusesEveryRadio_ButNotWebClientsOrServices()
    {
        var auth = new RelayAuthOptions { Services = [new ServiceAccountOptions { Username = "svc", Password = "pw" }] };
        await using var relay = await TestRelay.StartAsync(auth: auth);
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.RadioAsync("anyone", "anything")));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.RadioAsync("", "")));
        Assert.True((await relay.WebAsync()).Client.IsConnected); // web clients do not need the login
        Assert.True((await relay.ServiceAsync("svc", "pw")).Client.IsConnected);
    }

    [Fact]
    public async Task PhoneForwardedRadio_OnTheWebPort_WithTheDeviceLogin_IsADevice()
    {
        // The Meshtastic phone app ("MQTT Client Proxy") reaches /msh like a browser but logs in with the device credentials.
        await using var relay = await TestRelay.StartAsync(limits: new RateLimitOptions());
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.RadioAsync(password: "nope", version: MqttProtocolVersion.V500)));

        var sub = await relay.WebAsync();
        await sub.SubscribeAsync();
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        Assert.Null(TestRelay.Property(radio.Ack, RelayProtocol.RateIntervalProperty));
        for (uint i = 1; i <= 20; i++) await radio.Client.PublishBinaryAsync(Topic, TestEnvelope.Build(i, i)); // a browser would be cut off after 3
        await sub.WaitForMeshAsync(20);
        Assert.True(radio.Client.IsConnected);
        Assert.Equal(20, sub.Mesh().Length);
    }

    [Fact]
    public async Task Connect_WithoutMethodOrLogin_IsRefused()
    {
        await using var relay = await TestRelay.StartAsync();
        // No username and no auth method (MQTT 5, and MQTT 3.1.1 which cannot have a method): refused.
        Assert.Equal(MqttClientConnectResultCode.BadAuthenticationMethod, await TestRelay.RefusedWith(async () =>
            await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500).Build())));
        // MQTT 3.1.1 has no such reason code; the broker's refusal maps to a v3 code, so only "refused" is asserted.
        await TestRelay.RefusedWith(async () =>
            await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V311).Build()));

        // An unknown method: refused.
        Assert.Equal(MqttClientConnectResultCode.BadAuthenticationMethod, await TestRelay.RefusedWith(async () =>
            await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port)
                .WithProtocolVersion(MqttProtocolVersion.V500).WithEnhancedAuthentication("GS2-KRB5", new byte[] { 1 }).Build())));
    }

    [Fact]
    public async Task IdentityCheck_NeverRefuses_AMalformedHelloIsAnUnprovenWebSession()
    {
        await using var relay = await TestRelay.StartAsync();
        var sub = await relay.WebAsync();
        await sub.SubscribeAsync();
        var client = new MqttClientFactory().CreateMqttClient();
        var ack = await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500)
            .WithClientId(RelayProtocol.WebClientIdPrefix + "malformed").WithEnhancedAuthentication(RelayProtocol.AuthMethod, new byte[] { 1, 2, 3 }).Build());
        Assert.Equal(MqttClientConnectResultCode.Success, ack.ResultCode);
        await client.PublishBinaryAsync(Topic, TestEnvelope.Build(0x1234, 1));
        await sub.WaitForMeshAsync(1);
        Assert.Equal(RelayProperties.SourceWeb, sub.Mesh()[0].Source);
        Assert.Null(sub.Mesh()[0].Key);
    }

    [Fact]
    public async Task DeviceAuth_DoesNotApplyToWebClients()
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        Assert.True(web.Client.IsConnected);
    }
}

public class RelayIdentitiesTests
{
    [Fact]
    public void Get_ReturnsTheStoredIdentity_AndKindDefaultsToWeb()
    {
        var id = new RelayIdentity(new byte[32], 7, true);
        var items = new System.Collections.Hashtable { [RelayIdentities.SessionKey] = id, [ClientKinds.SessionKey] = ClientKind.Web };
        Assert.Same(id, RelayIdentities.Get(items));
        Assert.Null(RelayIdentities.Get(null));
        Assert.Null(RelayIdentities.Get(new System.Collections.Hashtable()));
        Assert.Equal(ClientKind.Web, ClientKinds.Get(new System.Collections.Hashtable()));
        Assert.Equal(ClientKind.Device, ClientKinds.Get(new System.Collections.Hashtable { [ClientKinds.SessionKey] = ClientKind.Device }));
        Assert.Equal(ClientKind.Service, ClientKinds.Get(new System.Collections.Hashtable { [ClientKinds.SessionKey] = ClientKind.Service }));
    }
}

public class RelayClockTests
{
    [Fact]
    public void Next_IsStrictlyIncreasing_EvenWhenTheClockStandsStillOrGoesBack()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var clock = new RelayClock(time);
        var start = time.GetUtcNow().ToUnixTimeMilliseconds();
        Assert.Equal(start, clock.Next());
        Assert.Equal(start + 1, clock.Next());
        Assert.Equal(start + 2, clock.Next());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(start + 1000, clock.Next());
        time.Advance(TimeSpan.FromSeconds(-5)); // a clock set back never repeats or reverses a stamp
        Assert.Equal(start + 1001, clock.Next());
        Assert.Equal(start - 4000, clock.NowMs);
    }

    [Fact]
    public async Task Next_IsUniqueAcrossThreads()
    {
        var clock = new RelayClock(new ManualTime(DateTimeOffset.UnixEpoch.AddDays(20000)));
        var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Enumerable.Range(0, 2000).Select(_ => clock.Next()).ToArray())));
        Assert.Equal(16000, all.SelectMany(x => x).Distinct().Count());
    }

    [Fact]
    public void WithoutATimeProvider_ItUsesTheSystemClock()
    {
        var clock = new RelayClock();
        Assert.InRange(clock.Next(), DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeMilliseconds());
    }
}
