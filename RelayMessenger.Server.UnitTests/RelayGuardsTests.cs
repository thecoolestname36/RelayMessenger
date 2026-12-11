using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Server;
using RelayMessenger.Shared;
using Xunit;
using RelayMessenger.Server.Broker;
using RelayMessenger.Server.Hosting;
using RelayMessenger.Server.Settings;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.History;

namespace RelayMessenger.Server.UnitTests;

public class PublishRateLimiterTests
{
    private static PublishRateLimiter Make(RateLimitOptions? o = null) => new(Options.Create(o ?? new RateLimitOptions()));

    private static bool Allowed(PublishRateLimiter l, string? clientId, ClientKind kind) => l.Check(clientId, kind) == PublishRateLimiter.Decision.Allowed;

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

    [Fact]
    public void Device_IsNeverLimited_AndWebClientsAreIndependent()
    {
        var l = Make();
        for (var i = 0; i < 5000; i++) Assert.True(Allowed(l, "dev", ClientKind.Device));
        for (var i = 0; i < 3; i++) Assert.True(Allowed(l, "a", ClientKind.Web));
        Assert.False(Allowed(l, "a", ClientKind.Web));
        Assert.True(Allowed(l, "b", ClientKind.Web));
    }

    [Fact]
    public void FirstExceed_IsReportedOnce_AndServerInjectedAndDisabledAreNeverLimited()
    {
        var l = Make();
        for (var i = 0; i < 3; i++) l.Check("c", ClientKind.Web);
        Assert.Equal(PublishRateLimiter.Decision.ExceededFirstTime, l.Check("c", ClientKind.Web));
        Assert.Equal(PublishRateLimiter.Decision.Exceeded, l.Check("c", ClientKind.Web));
        for (var i = 0; i < 100; i++) Assert.True(Allowed(l, "", ClientKind.Web));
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
    [Fact] public async Task NonUpgradeRequests_AndOtherPaths_AreNotChecked()
    {
        Assert.Equal(200, await RunAsync(["https://a.test"], "https://x.test", upgrade: false));
        Assert.Equal(200, await RunAsync(["https://a.test"], "https://x.test", path: "/"));
    }
}

/// <summary>
/// Real broker on loopback. The broker has one TCP listener: with <c>asDevicePort</c> it is the radio port (a login is
/// required), otherwise it stands in for the WebSocket endpoint (our auth method, or the radio login forwarded by the phone app).
/// </summary>
public class RelayGuardsEndToEndTests
{
    private const string Topic = "msh/US/2/e/LongFast/!gate";

    private static async Task<(MqttServer Server, int Port, ConversationStore Store)> StartAsync(bool asDevicePort, RelayAuthOptions? auth = null,
        RateLimitOptions? limits = null, RelayAdminOptions? admin = null)
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        var dir = Path.Combine(Path.GetTempPath(), "guards-" + Guid.NewGuid().ToString("N"));
        var state = new RelayStateStore(Path.Combine(dir, "leases.json"), NullLogger<RelayStateStore>.Instance);
        state.AddKept(ConversationId.Channel("LongFast", 8), "!admin"); // so stored packets can be counted
        var buffer = new ConversationStore(Options.Create(new HistoryOptions()), state);
        var server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build());
        // Same order as Program.cs: guards before the history wiring.
        RelayGuards.Attach(server, new PublishRateLimiter(Options.Create(limits ?? new RateLimitOptions())), auth ?? TestRelayClients.DeviceAuth,
            admin ?? new RelayAdminOptions(), state, asDevicePort ? port : -1, NullLogger.Instance);
        HistoryWiring.Attach(server, buffer, new RelayRequestHandler(buffer, NullLogger<RelayRequestHandler>.Instance), NullLogger.Instance);
        await server.StartAsync();
        return (server, port, buffer);
    }

    private static async Task<(IMqttClient Client, List<byte[]> Got)> SubscriberAsync(int port)
    {
        var got = new List<byte[]>();
        var (c, _) = await TestRelayClients.ConnectWebAsync(port, beforeConnect: c =>
            c.ApplicationMessageReceivedAsync += e => { lock (got) got.Add(System.Buffers.BuffersExtensions.ToArray(e.ApplicationMessage.Payload)); return Task.CompletedTask; });
        await c.SubscribeAsync("msh/#");
        return (c, got);
    }

    [Fact]
    public async Task WebClient_PublishingFiveBackToBack_IsDisconnectedWith0x96_AndOnlyTheFirstThreeAreDeliveredAndStored()
    {
        // The web burst (3), refilling slowly: under heavy test load five publishes can take over a second, and the
        // normal 1/s refill would then let a fourth through. The burst-then-disconnect behaviour is what is tested.
        var slowRefill = new RateLimitOptions { Web = new RateLimitRule { PermitsPerSecond = 0.05, Burst = RelayProtocol.WebClientBurst } };
        var (server, port, buffer) = await StartAsync(asDevicePort: false, limits: slowRefill);
        try
        {
            var (sub, got) = await SubscriberAsync(port);
            var disconnected = new TaskCompletionSource<MqttClientDisconnectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (pub, _) = await TestRelayClients.ConnectWebAsync(port, beforeConnect: c => c.DisconnectedAsync += e => { disconnected.TrySetResult(e); return Task.CompletedTask; });
            try
            {
                for (uint i = 1; i <= 5; i++) await pub.PublishBinaryAsync(Topic, HistoryEnvelope.Build(i, i));
            }
            catch (Exception) { /* the broker may close the connection mid-loop */ }

            var e = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0x96, (int)e.Reason);
            await Task.Delay(300);
            lock (got) Assert.Equal(3, got.Count);
            Assert.Equal(3, buffer.Overview().TotalPackets); // the rejected publishes were not stored
            await sub.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task ARefusedPublish_IsNeverAcknowledgedAsAccepted()
    {
        var one = new RateLimitOptions { Web = new RateLimitRule { PermitsPerSecond = 0.05, Burst = 2 } };
        var (server, port, _) = await StartAsync(asDevicePort: false, limits: one);
        try
        {
            var (pub, _) = await TestRelayClients.ConnectWebAsync(port);
            Task<MqttClientPublishResult> Send(string topic, uint id) => pub.PublishBinaryAsync(topic, HistoryEnvelope.Build(id, id), MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce);

            Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, (await Send("other/topic", 1)).ReasonCode);
            Assert.True((await Send(Topic, 2)).IsSuccess);
            Assert.True((await Send(Topic, 3)).IsSuccess);
            // Over the limit: refused and disconnected. Whichever the client hears first, it is not "accepted".
            MqttClientPublishResult? over = null;
            try { over = await Send(Topic, 4); } catch (Exception) { /* the disconnect came first */ }
            Assert.True(over is null or { ReasonCode: MqttClientPublishReasonCode.QuotaExceeded });
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public void ForwardedWebPackets_KnowsExactRepeats_AndForgetsTheOldestFirst()
    {
        static System.Buffers.ReadOnlySequence<byte> B(params byte[] b) => new(b);
        var known = new ForwardedWebPackets(capacity: 2);
        Assert.True(known.TryAdd("msh/a", B(1)));
        Assert.False(known.TryAdd("msh/a", B(1)));
        Assert.True(known.TryAdd("msh/b", B(1)));  // another topic
        Assert.False(known.TryAdd("msh/b", B(1)));
        Assert.True(known.TryAdd("msh/a", B(2)));  // other bytes; the first packet is forgotten
        Assert.True(known.TryAdd("msh/a", B(1)));
    }

    [Fact]
    public async Task Device_SendingTwoHundredQuickly_IsNotLimitedOrDisconnected()
    {
        var (server, port, buffer) = await StartAsync(asDevicePort: true);
        try
        {
            var (sub, got) = await SubscriberAsync2(port);
            var (pub, _) = await TestRelayClients.ConnectRadioAsync(port);
            for (uint i = 1; i <= 200; i++) await pub.PublishBinaryAsync(Topic, HistoryEnvelope.Build(i, i));
            for (var i = 0; i < 200; i++) { lock (got) if (got.Count >= 200) break; await Task.Delay(50); }
            Assert.True(pub.IsConnected);
            lock (got) Assert.Equal(200, got.Count);
            Assert.Equal(200, buffer.Overview().TotalPackets);
            await pub.DisconnectAsync(); await sub.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    // On the radio port a web client cannot connect, so the listener of a device-port test is watched by a second radio.
    private static async Task<(IMqttClient Client, List<byte[]> Got)> SubscriberAsync2(int port)
    {
        var got = new List<byte[]>();
        var (c, _) = await TestRelayClients.ConnectRadioAsync(port, beforeConnect: c =>
            c.ApplicationMessageReceivedAsync += e => { lock (got) got.Add(System.Buffers.BuffersExtensions.ToArray(e.ApplicationMessage.Payload)); return Task.CompletedTask; });
        await c.SubscribeAsync("msh/#");
        return (c, got);
    }

    [Fact]
    public async Task Connack_AdvertisesTheLimit_ToWebClientsOnly()
    {
        var (server, port, _) = await StartAsync(asDevicePort: false);
        try
        {
            var (web, ack) = await TestRelayClients.ConnectWebAsync(port);
            Assert.Equal("1000", TestRelayClients.Property(ack, RelayProtocol.RateIntervalProperty));
            Assert.Equal("3", TestRelayClients.Property(ack, RelayProtocol.RateBurstProperty));
            Assert.NotNull(TestRelayClients.Property(ack, RelayProtocol.ServerTimeProperty)); // the history wiring adds it for every accepted session

            var (radio5, ack5) = await TestRelayClients.ConnectRadioAsync(port, version: MqttProtocolVersion.V500);
            Assert.Null(TestRelayClients.Property(ack5, RelayProtocol.RateIntervalProperty)); // devices have no limit to advertise
            Assert.Null(TestRelayClients.Property(ack5, RelayProtocol.AccessProperty));
            var (radio3, _) = await TestRelayClients.ConnectRadioAsync(port);
            Assert.True(radio3.IsConnected);
            await web.DisconnectAsync(); await radio5.DisconnectAsync(); await radio3.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task DeviceAuth_WrongPasswordRefused_RightOneAccepted_OnTheDevicePort()
    {
        var (server, port, _) = await StartAsync(asDevicePort: true);
        try
        {
            Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelayClients.RefusedWith(() => TestRelayClients.ConnectRadioAsync(port, password: "nope")));
            Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelayClients.RefusedWith(() => TestRelayClients.ConnectRadioAsync(port, user: "other")));
            // No username on the radio port: refused, with or without our method.
            Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelayClients.RefusedWith(async () =>
                await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V311).Build())));
            Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelayClients.RefusedWith(() => TestRelayClients.ConnectWebAsync(port)));

            var (good, _) = await TestRelayClients.ConnectRadioAsync(port);
            Assert.True(good.IsConnected);
            await good.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task NoRadioLoginConfigured_RefusesEveryRadio()
    {
        var (server, port, _) = await StartAsync(asDevicePort: false, auth: new RelayAuthOptions());
        try
        {
            Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelayClients.RefusedWith(() => TestRelayClients.ConnectRadioAsync(port, "anyone", "anything")));
            var (web, _) = await TestRelayClients.ConnectWebAsync(port); // web clients do not need the login
            Assert.True(web.IsConnected);
            await web.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task PhoneForwardedRadio_OnTheWebPort_WithTheDeviceLogin_IsADevice()
    {
        // The Meshtastic phone app ("MQTT Client Proxy") reaches /msh like a browser but logs in with the device credentials.
        var (server, port, buffer) = await StartAsync(asDevicePort: false);
        try
        {
            Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelayClients.RefusedWith(() => TestRelayClients.ConnectRadioAsync(port, password: "nope", version: MqttProtocolVersion.V500)));

            var (sub, got) = await SubscriberAsync(port);
            var (radio, ack) = await TestRelayClients.ConnectRadioAsync(port, version: MqttProtocolVersion.V500);
            Assert.Null(TestRelayClients.Property(ack, RelayProtocol.RateIntervalProperty));
            for (uint i = 1; i <= 20; i++) await radio.PublishBinaryAsync(Topic, HistoryEnvelope.Build(i, i)); // a browser would be cut off after 3
            for (var i = 0; i < 100; i++) { lock (got) if (got.Count >= 20) break; await Task.Delay(50); }
            Assert.True(radio.IsConnected);
            lock (got) Assert.Equal(20, got.Count);
            Assert.Equal(20, buffer.Overview().TotalPackets);
            await radio.DisconnectAsync(); await sub.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task RadioSafety_UsernameWithAuthMethodIsADevice()
    {
        // A CONNECT with a username can never become a web session: the auth method is ignored, so it cannot be admin
        // either, even when it claims (and could prove) an admin key.
        var admin = TestIdentity.Create();
        var (server, port, _) = await StartAsync(asDevicePort: false, admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] });
        try
        {
            var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500);
            RelayAuthHandler.Apply(builder, admin.PrivateKey, admin.PublicKey, "radio-with-method");
            var client = new MqttClientFactory().CreateMqttClient();

            // Without the right login: refused, even though the method would have given admin.
            Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelayClients.RefusedWith(async () => await client.ConnectAsync(builder.WithCredentials("relay", "wrong").Build())));

            var ok = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500);
            RelayAuthHandler.Apply(ok, admin.PrivateKey, admin.PublicKey, "radio-with-method-2");
            var ack = await client.ConnectAsync(ok.WithCredentials("relay", "messenger").Build());
            Assert.Null(TestRelayClients.Property(ack, RelayProtocol.AccessProperty)); // a device, not a web session
            Assert.Null(TestRelayClients.Property(ack, RelayProtocol.RateIntervalProperty));
            await client.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task Connect_WithoutMethodOrLogin_IsRefused()
    {
        var (server, port, _) = await StartAsync(asDevicePort: false);
        try
        {
            // No username and no auth method (MQTT 5, and MQTT 3.1.1 which cannot have a method): refused.
            Assert.Equal(MqttClientConnectResultCode.BadAuthenticationMethod, await TestRelayClients.RefusedWith(async () =>
                await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500).Build())));
            // MQTT 3.1.1 has no such reason code; the broker's refusal maps to a v3 code, so only "refused" is asserted.
            await TestRelayClients.RefusedWith(async () =>
                await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V311).Build()));

            // An unknown method: refused.
            Assert.Equal(MqttClientConnectResultCode.BadAuthenticationMethod, await TestRelayClients.RefusedWith(async () =>
                await new MqttClientFactory().CreateMqttClient().ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port)
                    .WithProtocolVersion(MqttProtocolVersion.V500).WithEnhancedAuthentication("GS2-KRB5", new byte[] { 1 }).Build())));
        }
        finally { await server.StopAsync(); }
    }

    private static async Task<string?> AccessAsync(int port, TestIdentity identity)
    {
        var (client, ack) = await TestRelayClients.ConnectWebAsync(port, identity);
        var access = TestRelayClients.Property(ack, RelayProtocol.AccessProperty);
        await client.DisconnectAsync();
        return access;
    }

    [Fact]
    public async Task IdentityCheck_GivesAdminOnlyToAProvenAdminKey()
    {
        var admin = TestIdentity.Create();
        var other = TestIdentity.Create();
        var (server, port, _) = await StartAsync(asDevicePort: false, admin: new RelayAdminOptions { AdminKeys = ["not base64!!", admin.PublicKeyBase64, Convert.ToBase64String(new byte[5])] });
        try
        {
            Assert.Equal(RelayAccess.Admin, await AccessAsync(port, admin));
            Assert.Equal(RelayAccess.Anonymous, await AccessAsync(port, other));                       // not listed
            Assert.Equal(RelayAccess.Anonymous, await AccessAsync(port, other.Impersonating(admin)));  // claims the admin key, cannot answer
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task IdentityCheck_NeverRefuses_AMalformedHelloIsAnonymous()
    {
        var (server, port, _) = await StartAsync(asDevicePort: false);
        try
        {
            var client = new MqttClientFactory().CreateMqttClient();
            var ack = await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500)
                .WithEnhancedAuthentication(RelayProtocol.AuthMethod, new byte[] { 1, 2, 3 }).Build());
            Assert.Equal(RelayAccess.Anonymous, TestRelayClients.Property(ack, RelayProtocol.AccessProperty));
            await client.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task DeviceAuth_DoesNotApplyToWebClients()
    {
        var (server, port, _) = await StartAsync(asDevicePort: false);
        try
        {
            var (web, ack) = await TestRelayClients.ConnectWebAsync(port);
            Assert.True(web.IsConnected);
            Assert.Equal(RelayAccess.Anonymous, TestRelayClients.Property(ack, RelayProtocol.AccessProperty));
            await web.DisconnectAsync();
        }
        finally { await server.StopAsync(); }
    }
}

public class RelayIdentitiesTests
{
    private static System.Collections.IDictionary Items(ClientKind? kind = null, RelayIdentity? identity = null)
    {
        var d = new System.Collections.Hashtable();
        if (kind is { } k) d[ClientKinds.SessionKey] = k;
        if (identity is not null) d[RelayIdentities.SessionKey] = identity;
        return d;
    }

    private static RelayIdentity Id(string access, uint node = 7) => new(new byte[32], node, access);

    [Fact]
    public void LoggedInDevice_IsTrusted_ForAnyFrom() => Assert.True(RelayIdentities.IsTrustedSource(Items(ClientKind.Device), 12345));

    [Fact]
    public void Admin_IsTrusted_OnlyForItsOwnNode()
    {
        var items = Items(ClientKind.Web, Id(RelayAccess.Admin, 7));
        Assert.True(RelayIdentities.IsTrustedSource(items, 7));
        Assert.False(RelayIdentities.IsTrustedSource(items, 8));
    }

    [Fact]
    public void Approved_IsTrusted_OnlyForItsOwnNode()
    {
        var items = Items(ClientKind.Web, Id(RelayAccess.Approved, 7));
        Assert.True(RelayIdentities.IsTrustedSource(items, 7));
        Assert.False(RelayIdentities.IsTrustedSource(items, 9));
    }

    [Fact]
    public void Anonymous_UnknownAndMissingSessions_AreNotTrusted()
    {
        Assert.False(RelayIdentities.IsTrustedSource(Items(ClientKind.Web, Id(RelayAccess.Anonymous, 7)), 7));
        Assert.False(RelayIdentities.IsTrustedSource(Items(), 7));
        Assert.False(RelayIdentities.IsTrustedSource(null, 7));
        Assert.Null(RelayIdentities.Get(null));
        Assert.Null(RelayIdentities.Get(Items(ClientKind.Device)));
    }

    [Fact]
    public void Get_ReturnsTheStoredIdentity_AndKindDefaultsToWeb()
    {
        var id = Id(RelayAccess.Admin);
        Assert.Same(id, RelayIdentities.Get(Items(ClientKind.Web, id)));
        Assert.Equal(ClientKind.Web, ClientKinds.Get(Items()));
        Assert.Equal(ClientKind.Device, ClientKinds.Get(Items(ClientKind.Device)));
    }
}

public class RelayAdminOptionsTests
{
    [Fact]
    public void ParseKeys_KeepsValidKeys_AndSkipsBadEntries()
    {
        var good = TestIdentity.Create();
        var keys = new RelayAdminOptions { AdminKeys = ["", "%%%", Convert.ToBase64String(new byte[31]), good.PublicKeyBase64, Convert.ToBase64String(new byte[33])] }.ParseKeys();
        Assert.Single(keys);
        Assert.Equal(good.PublicKey, keys[0]);
        Assert.Empty(new RelayAdminOptions().ParseKeys());
    }
}
