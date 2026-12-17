using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using MQTTnet;
using MQTTnet.Protocol;
using RelayMessenger.Server.Services.Access;
using RelayMessenger.Server.Services.Common;
using RelayMessenger.Server.Services.History;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.Push;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>
/// The relay and Relay Services together (docs/relay-services-plan.md, wave 2): history over REST, radio safety, isolation
/// and trust end to end. The relay is the real broker with its guards (<see cref="TestRelay"/>); Services is the real host.
/// </summary>
public sealed class EndToEndTests
{
    private static async Task<HttpStatusCode> KeepAsync(ServicesStack stack, string conversation)
        => (await stack.CallAsync<HistoryStatus>(stack.Admin, HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, new AdminConversationBody(conversation))).Status;

    private static Task RadioSendsAsync(Probe radio, uint from, uint id, string channel = "LongFast", byte hash = 8)
        => radio.Client.PublishBinaryAsync(TestRelay.TopicOf(channel), TestEnvelope.Build(from, id, channel, hash), MqttQualityOfServiceLevel.AtMostOnce);

    [Fact]
    public async Task HistorySync_OverRest_ServesWhatTheRelayStamped_NewestFirst()
    {
        await using var stack = await ServicesStack.StartAsync();
        Assert.Equal(HttpStatusCode.OK, await KeepAsync(stack, ServicesStack.LongFast));

        var watcher = await stack.Relay.ServiceAsync("services", TestRelay.ServicePassword); // MQTT 5: sees relay-time-ms
        await watcher.SubscribeAsync();
        var radio = await stack.Relay.RadioAsync();
        await RadioSendsAsync(radio, 0x1001, 1);
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(5));
        await RadioSendsAsync(radio, 0x1002, 2);
        await watcher.WaitForMeshAsync(2);

        var user = TestIdentity.Create(); // any proven identity may sync and page a channel
        var (status, sync) = await stack.CallAsync<HistorySyncResponse>(user, HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest([ServicesStack.LongFast]));
        Assert.Equal(HttpStatusCode.OK, status);
        var longFast = Assert.Single(sync!.Statuses);
        Assert.True(longFast.Stored && longFast.Kept);
        Assert.True(sync.EpochMs > 0);

        var page = await stack.WaitStoredAsync(user, ServicesStack.LongFast, 2);
        var live = watcher.Mesh();
        Assert.Equal([live[1].Payload, live[0].Payload], page.Packets.Select(p => p.Payload)); // newest first, bytes untouched
        Assert.Equal([long.Parse(live[1].RelayTime!), long.Parse(live[0].RelayTime!)], page.Packets.Select(p => p.RelayTimeMs)); // the relay's stamp, not History's clock
        Assert.All(page.Packets, p => Assert.Equal(TestRelay.TopicOf(), p.Topic));
        Assert.False(page.More);
        Assert.True(page.AsOfMs >= page.Packets[0].RelayTimeMs);
    }

    [Fact]
    public async Task WithAStore_ServicesRestarts_AndServesWhatWasStoredBefore_ToNobodyOnTheRadio()
    {
        var url = $"http://127.0.0.1:{TestRelay.FreePort()}";
        await using var store = Store.Program.Build([$"--Kestrel:Endpoints:Store:Url={url}", $"--Store:Key={ServicesStack.StoreKey}"]);
        await store.StartAsync();
        await using var stack = await ServicesStack.StartAsync(storeUrl: url);
        Assert.Equal(HttpStatusCode.OK, await KeepAsync(stack, ServicesStack.LongFast));
        var radio = await stack.Relay.RadioAsync();
        await RadioSendsAsync(radio, 0x1001, 1);
        var user = TestIdentity.Create();
        var before = await stack.WaitStoredAsync(user, ServicesStack.LongFast, 1);
        var epoch = await EpochAsync();

        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        await stack.StopServicesAsync();
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(30));
        await RadioSendsAsync(radio, 0x1001, 2); // nobody reads the mesh now: this one is the accepted gap
        await gateway.WaitForMeshAsync(1);
        await stack.StartServicesAsync();

        Assert.Equal(before.Packets[0].Payload, Assert.Single((await stack.PageAsync(user, ServicesStack.LongFast)).Packets).Payload);
        Assert.Equal(epoch, await EpochAsync());
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(5));
        await RadioSendsAsync(radio, 0x1001, 3);
        Assert.Equal(2, (await stack.WaitStoredAsync(user, ServicesStack.LongFast, 2)).Packets.Length);
        await gateway.WaitForMeshAsync(2);
        Assert.Equal(2, gateway.Mesh().Length); // live traffic only: nothing stored came back to a radio

        async Task<long> EpochAsync() => (await stack.CallAsync<HistorySyncResponse>(user, HttpMethod.Post, ServicesRoutes.HistorySync,
            new HistorySyncRequest([ServicesStack.LongFast]))).Body!.EpochMs;
    }

    [Fact]
    public async Task EveryModule_HasItsOwnRelayConnection()
    {
        // AddHostedService dedupes by implementation type: a second module's connection was once silently dropped.
        await using var stack = await ServicesStack.StartAsync();
        string[] ids = [];
        for (var i = 0; i < 250 && ids.Length < 2; i++)
        {
            ids = [.. (await stack.Relay.Server.GetClientsAsync()).Select(c => c.Id).Where(id => id.StartsWith("relay-", StringComparison.Ordinal))];
            await Task.Delay(20);
        }
        Assert.Contains(ids, id => id.StartsWith("relay-history-", StringComparison.Ordinal));
        Assert.True(ids.Any(id => id.StartsWith("relay-push-", StringComparison.Ordinal)),
            $"clients: {string.Join(", ", ids)}; relay log: {string.Join(" | ", stack.Relay.Log.Snapshot().Select(l => l.Text))}");
    }

    [Fact]
    public async Task Dm_FromARadio_ReachesTheRecipientsPushEndpoint_EndToEnd()
    {
        var port = TestRelay.FreePort();
        using var fakePush = new System.Net.HttpListener();
        fakePush.Prefixes.Add($"http://127.0.0.1:{port}/");
        fakePush.Start();
        var arrived = new TaskCompletionSource<(string Path, string? Topic)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            var context = await fakePush.GetContextAsync();
            arrived.TrySetResult((context.Request.Url!.AbsolutePath, context.Request.Headers["Topic"]));
            context.Response.StatusCode = 201;
            context.Response.Close();
        });

        await using var stack = await ServicesStack.StartAsync(fakePushOrigin: $"http://127.0.0.1:{port}");
        var me = stack.Admin; // trusted, so it may keep the DM
        const uint radioNode = 0x0BADCAFE;
        var direct = KeyedConversationId.Direct(me.Node, radioNode).ToString();
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<HistoryStatus>(me, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct))).Status);

        using var browserKey = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var q = browserKey.ExportParameters(false).Q;
        var challenge = (await stack.CallAsync<ChallengeResponse>(me, HttpMethod.Get, ServicesRoutes.AuthChallenge)).Body!;
        var registration = new PushRegistration($"http://127.0.0.1:{port}/push/me",
            System.Buffers.Text.Base64Url.EncodeToString([0x04, .. q.X!, .. q.Y!]),
            System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
            challenge.Id, [], AllDirects: true);
        var (subscribed, states) = await stack.CallAsync<PushStatesResponse>(me, HttpMethod.Post, ServicesRoutes.PushSubscribe, registration);
        Assert.Equal(HttpStatusCode.OK, subscribed);
        Assert.Contains(direct, states!.EnabledDirects);

        var radio = await stack.Relay.RadioAsync();
        await radio.Client.PublishBinaryAsync(TestRelay.TopicOf("PKI"), TestEnvelope.Build(radioNode, 77, "PKI", 0, me.Node), MqttQualityOfServiceLevel.AtMostOnce);

        var push = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("/push/me", push.Path);
        Assert.False(string.IsNullOrEmpty(push.Topic)); // one notification per sender
    }

    [Fact]
    public async Task ServicesNeverPublish_NotInCode_AndNotWhileServingHistory()
    {
        // Code: no assembly of Services refers to any MQTT publish, Will or message builder.
        foreach (var assembly in new[] { typeof(Program).Assembly, typeof(ServicesCommonExtensions).Assembly, typeof(AccessModule).Assembly,
                     typeof(HistoryModule).Assembly, typeof(PushModule).Assembly, typeof(IHistoryRepository).Assembly, typeof(Store.Program).Assembly })
        {
            using var file = File.OpenRead(assembly.Location);
            using var pe = new PEReader(file);
            var metadata = pe.GetMetadataReader();
            var members = metadata.MemberReferences.Select(h => metadata.GetString(metadata.GetMemberReference(h).Name)).ToList();
            var types = metadata.TypeReferences.Select(h => metadata.GetString(metadata.GetTypeReference(h).Name)).ToList();
            Assert.DoesNotContain(members, m => m.Contains("Publish", StringComparison.OrdinalIgnoreCase) || m.Contains("Enqueue") && m.Contains("Message"));
            Assert.DoesNotContain(members, m => m.StartsWith("WithWill", StringComparison.Ordinal));
            Assert.DoesNotContain(types, t => t.Contains("MqttApplicationMessageBuilder") || t.Contains("ManagedMqttClient"));
        }

        // Running: while History stores and serves, no service session publishes and a radio gets only live traffic.
        await using var stack = await ServicesStack.StartAsync();
        var servicePublishes = 0;
        stack.Relay.Server.InterceptingPublishAsync += e =>
        {
            if (e.ClientId.StartsWith("relay-history", StringComparison.Ordinal) || e.ClientId.StartsWith("relay-push", StringComparison.Ordinal))
                Interlocked.Increment(ref servicePublishes);
            return Task.CompletedTask;
        };
        Assert.Equal(HttpStatusCode.OK, await KeepAsync(stack, ServicesStack.LongFast));
        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        for (uint i = 1; i <= 5; i++) await RadioSendsAsync(gateway, 0x2000 + i, i);
        await gateway.WaitForMeshAsync(5);

        var reader = TestIdentity.Create();
        await stack.WaitStoredAsync(reader, ServicesStack.LongFast, 5);
        for (var i = 0; i < 3; i++) Assert.Equal(5, (await stack.PageAsync(reader, ServicesStack.LongFast)).Packets.Length);

        var web = await stack.Relay.WebAsync();
        await stack.Relay.SentinelAsync(web, gateway); // anything sent to the gateway before this would arrive first
        Assert.Equal(6, gateway.Mesh().Length); // its own five (echoed by the broker) and the sentinel, nothing replayed
        Assert.Equal(0, servicePublishes);
    }

    [Fact]
    public async Task ServicesDown_RelayStillRelays()
    {
        await using var stack = await ServicesStack.StartAsync(services: false);
        var radio = await stack.Relay.RadioAsync();
        await radio.SubscribeAsync();
        var web = await stack.Relay.WebAsync();
        await web.SubscribeAsync();

        await stack.Relay.PublishAsync(web, web.Identity!.Node, 1); // chat works with no Services at all
        await radio.WaitForMeshAsync(1);

        await stack.StartServicesAsync();
        await stack.Relay.PublishAsync(web, web.Identity.Node, 2);
        await radio.WaitForMeshAsync(2);

        await stack.StopServicesAsync(); // Services goes away mid-session
        await stack.Relay.PublishAsync(web, web.Identity.Node, 3);
        await RadioSendsAsync(radio, 0x3003, 3);
        await radio.WaitForMeshAsync(4);
        await web.WaitForMeshAsync(4);
        Assert.True(web.Client.IsConnected);
        Assert.True(radio.Client.IsConnected);
        // The three web packets, each exactly once: Services neither held nor repeated anything.
        Assert.Equal(3, radio.Mesh().Count(m => MeshEnvelope.TryRead(m.Topic, m.Payload, out _, out var from, out _) && from == web.Identity.Node));
    }

    [Fact]
    public async Task TrustFollowsApproval_EndToEnd()
    {
        await using var stack = await ServicesStack.StartAsync();
        Assert.Equal(HttpStatusCode.OK, await KeepAsync(stack, ServicesStack.LongFast));
        var user = TestIdentity.Create();
        var session = await stack.Relay.WebAsync(user);
        var peer = TestIdentity.Create();
        var direct = KeyedConversationId.Direct(user.Node, peer.Node).ToString();

        // Not trusted yet: what the user sends is stored as untrusted, and a lease is refused.
        await stack.Relay.PublishAsync(session, user.Node, 1);
        await stack.WaitStoredAsync(user, ServicesStack.LongFast, 1);
        Assert.Equal(1, (await UsageAsync(stack)).Untrusted);
        Assert.Equal(HttpStatusCode.Forbidden, (await stack.CallAsync<HistoryStatus>(user, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct))).Status);

        // Asks, is approved: trusted at once, with no reconnect.
        var asked = await stack.CallAsync<AccessMeResponse>(user, HttpMethod.Post, ServicesRoutes.AccessRequests, new AccessRequestBody(ServicesModules.History, direct, "Bob"));
        Assert.Equal(AccessRequestStates.Pending, asked.Body!.Request!.State);
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<AccessAdminOverview>(stack.Admin, HttpMethod.Post, ServicesRoutes.AccessAdminApprove, new AdminKeyBody(user.PublicKeyBase64))).Status);
        Assert.Equal(ServicesAccess.Approved, (await stack.CallAsync<AccessMeResponse>(user, HttpMethod.Get, ServicesRoutes.AccessMe)).Body!.Access);
        await stack.Relay.PublishAsync(session, user.Node, 2);
        await stack.WaitStoredAsync(user, ServicesStack.LongFast, 2);
        Assert.Equal(1, (await UsageAsync(stack)).Untrusted); // the new packet is trusted
        var leased = await stack.CallAsync<HistoryStatus>(user, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct));
        Assert.Equal(HttpStatusCode.OK, leased.Status);
        Assert.True(leased.Body!.Mine && leased.Body.Stored);

        // Revoked: anonymous again, the lease is gone and new leases are refused.
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<AccessAdminOverview>(stack.Admin, HttpMethod.Post, ServicesRoutes.AccessAdminRevoke, new AdminKeyBody(user.PublicKeyBase64))).Status);
        Assert.Equal(ServicesAccess.Anonymous, (await stack.CallAsync<AccessMeResponse>(user, HttpMethod.Get, ServicesRoutes.AccessMe)).Body!.Access);
        Assert.Empty((await stack.CallAsync<LeaseListResponse>(user, HttpMethod.Get, ServicesRoutes.HistoryLeases)).Body!.Conversations);
        Assert.Equal(HttpStatusCode.Forbidden, (await stack.CallAsync<HistoryStatus>(user, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct))).Status);
    }

    /// <summary>A sealed Direct text from <paramref name="from"/>, published by a proven web session as the app does.</summary>
    private static Task SendDirectAsync(Probe session, TestIdentity to, uint id, string text)
    {
        var from = session.Identity!;
        var topic = WebTopic.Build(WebTopic.Text, to.PublicKey, from.PublicKey);
        var content = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new WebText(text, 1, "Sender"), ServicesJson.Options);
        return session.Client.PublishBinaryAsync(topic.Topic, WebMessage.Seal(from.PrivateKey, topic, id, content), MqttQualityOfServiceLevel.AtLeastOnce);
    }

    [Fact]
    public async Task ADirectText_FromAProvenWebClient_IsKept_PagedByBothMembers_AndRefusedToAThird()
    {
        await using var stack = await ServicesStack.StartAsync();
        var (me, peer, third) = (stack.Admin, TestIdentity.Create(), TestIdentity.Create()); // the admin may lease the DM
        var direct = KeyedConversationId.Direct(me.Node, peer.Node).ToString();
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<HistoryStatus>(me, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct))).Status);

        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        var session = await stack.Relay.WebAsync(peer);
        await SendDirectAsync(session, me, id: 5, "hello");
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(2));
        await SendDirectAsync(session, me, id: 6, "again");

        var page = await stack.WaitStoredAsync(me, direct, 2);
        Assert.All(page.Packets, p => Assert.Equal(WebTopic.Build(WebTopic.Text, me.PublicKey, peer.PublicKey).Topic, p.Topic));
        var forPeer = await stack.PageAsync(peer, direct);
        Assert.Equal(page.Packets.Select(p => p.Payload), forPeer.Packets.Select(p => p.Payload));
        var topic = WebTopic.Build(WebTopic.Text, me.PublicKey, peer.PublicKey);
        Assert.Equal("hello", System.Text.Json.JsonSerializer.Deserialize<WebText>(WebMessage.Open(me.PrivateKey, topic, page.Packets[1].Payload)!, ServicesJson.Options)!.Text);

        var (status, _) = await stack.CallAsync<HistoryPageResponse>(third, HttpMethod.Post, ServicesRoutes.HistoryPage,
            new HistoryPageRequest([new PageConversation(direct)], 0, null, ServicesLimits.MaxPageLimit));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        await stack.Relay.SentinelAsync(await stack.Relay.WebAsync(), gateway);
        Assert.Single(gateway.Mesh()); // only the sentinel: a Direct message never reaches a radio
    }

    [Fact]
    public async Task AnAck_FromAProvenWebClient_OfAKeptDm_IsPagedToItsRecipient()
    {
        await using var stack = await ServicesStack.StartAsync();
        var (me, peer) = (stack.Admin, TestIdentity.Create());
        var direct = KeyedConversationId.Direct(me.Node, peer.Node).ToString();
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<HistoryStatus>(me, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct))).Status);

        var session = await stack.Relay.WebAsync(peer);
        var topic = WebTopic.Build(WebTopic.Ack, me.PublicKey, peer.PublicKey);
        var content = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new WebAck([5]), ServicesJson.Options);
        await session.Client.PublishBinaryAsync(topic.Topic, WebMessage.Seal(peer.PrivateKey, topic, 9, content), MqttQualityOfServiceLevel.AtLeastOnce);

        var page = await stack.WaitStoredAsync(me, direct, 1);
        Assert.Equal(topic.Topic, Assert.Single(page.Packets).Topic);
        Assert.Equal(topic.Topic, Assert.Single((await stack.PageAsync(peer, direct)).Packets).Topic);
    }

    [Fact]
    public async Task AFullPageOf16KilobyteDirectMessages_PassesTheStoreAndServices_Whole()
    {
        var url = $"http://127.0.0.1:{TestRelay.FreePort()}";
        await using var store = Store.Program.Build([$"--Kestrel:Endpoints:Store:Url={url}", $"--Store:Key={ServicesStack.StoreKey}"]);
        await store.StartAsync();
        await using var stack = await ServicesStack.StartAsync(storeUrl: url);
        var (me, peer) = (stack.Admin, TestIdentity.Create());
        var direct = KeyedConversationId.Direct(me.Node, peer.Node);
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<HistoryStatus>(me, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct.ToString()))).Status);

        // What History would have stored, put in straight away: sending 500 of them through the relay would take minutes at its pace.
        var topic = WebTopic.Build(WebTopic.Text, me.PublicKey, peer.PublicKey).Topic;
        using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(5) };
        var repository = new Server.Services.History.Storage.Remote.RemoteHistoryRepository(http, ServicesStack.StoreKey);
        for (var i = 1; i <= ServicesLimits.MaxPageLimit; i++)
        {
            var payload = new byte[WebMessage.MaxPayloadLength];
            payload[0] = WebMessage.Version;
            Assert.True(await repository.AddAsync(new StoredPacket(topic, payload, 10_000_000_000 + i, peer.Node, (uint)i, direct.Bucket, true)));
        }

        var page = await stack.PageAsync(me, direct.ToString());
        Assert.Equal(ServicesLimits.MaxPageLimit, page.Packets.Length);
        Assert.All(page.Packets, p => Assert.Equal(WebMessage.MaxPayloadLength, p.Payload.Length));
    }

    private static async Task<StorageUsageEntry> UsageAsync(ServicesStack stack)
    {
        var (status, overview) = await stack.CallAsync<HistoryAdminOverview>(stack.Admin, HttpMethod.Get, ServicesRoutes.HistoryAdmin);
        Assert.Equal(HttpStatusCode.OK, status);
        return Assert.Single(overview!.Usage);
    }
}
