using RelayMessenger.Server.Relay.UnitTests;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using MQTTnet;
using MQTTnet.Formatter;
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

    private static Task RadioSendsAsync(Probe radio, uint from, uint id, string channel = "LongFast", byte hash = 8)
        => radio.Client.PublishBinaryAsync(TestRelay.TopicOf(channel), TestEnvelope.Build(from, id, channel, hash), MqttQualityOfServiceLevel.AtMostOnce);

    private static async Task PublishWithAsync(Probe from, string topic, byte[] payload, params (string Name, string Value)[] props)
    {
        var builder = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        foreach (var (name, value) in props) builder.WithUserProperty(name, (ReadOnlyMemory<byte>)System.Text.Encoding.UTF8.GetBytes(value));
        await from.Client.PublishAsync(builder.Build());
    }

    /// <summary>What a web app sends for a channel text: the packet and the signed app headers.</summary>
    private static Task WebTextAsync(Probe session, TestChannel channel, uint id)
        => PublishWithAsync(session, TestRelay.TopicOf(channel.Name), TestEnvelope.Build(session.Identity!.Node, id, channel.Name, channel.Hash), channel.TextHeaders(session.Identity, id));

    /// <summary>What a web app sends for a DM text on the mesh: a PKI packet to <paramref name="to"/>, with <c>app-to</c> unless <paramref name="withKey"/> is false.</summary>
    private static Task WebPkiTextAsync(Probe session, TestIdentity to, uint id, bool withKey = true)
        => PublishWithAsync(session, TestRelay.TopicOf("PKI"), TestEnvelope.Build(session.Identity!.Node, id, "PKI", 0, to.Node),
            withKey ? [(AppHeaders.Kind, AppHeaders.KindText), (AppHeaders.To, Convert.ToHexStringLower(to.PublicKey))] : [(AppHeaders.Kind, AppHeaders.KindText)]);

    private static ConversationProof DirectOf(TestIdentity a, TestIdentity b) => new(KeyedConversationId.Direct(a.PublicKey, b.PublicKey).ToString());

    [Fact]
    public async Task HistorySync_OverRest_ServesWhatTheRelayStamped_NewestFirst()
    {
        await using var stack = await ServicesStack.StartAsync();
        Assert.Equal(HttpStatusCode.OK, await stack.KeepAsync(TestChannel.LongFast));

        var watcher = await stack.Relay.ServiceAsync("services", TestRelay.ServicePassword); // MQTT 5: sees relay-time-ms
        await watcher.SubscribeAsync();
        var radio = await stack.Relay.RadioAsync();
        await RadioSendsAsync(radio, 0x1001, 1);
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(5));
        await RadioSendsAsync(radio, 0x1002, 2);
        await watcher.WaitForMeshAsync(2);

        var user = TestIdentity.Create(); // a member (it holds the channel's key) may sync and page it
        var proof = TestChannel.LongFast.ProofFor(user);
        var (status, sync) = await stack.CallAsync<HistorySyncResponse>(user, HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest([proof]));
        Assert.Equal(HttpStatusCode.OK, status);
        var longFast = Assert.Single(sync!.Statuses);
        Assert.True(longFast.Stored && longFast.Kept);
        Assert.True(sync.EpochMs > 0);

        var page = await stack.WaitStoredAsync(user, proof, 2);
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
        Assert.Equal(HttpStatusCode.OK, await stack.KeepAsync(TestChannel.LongFast));
        var radio = await stack.Relay.RadioAsync();
        await RadioSendsAsync(radio, 0x1001, 1);
        var user = TestIdentity.Create();
        var proof = TestChannel.LongFast.ProofFor(user);
        var before = await stack.WaitStoredAsync(user, proof, 1);
        var epoch = await EpochAsync();

        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        await stack.StopServicesAsync();
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(30));
        await RadioSendsAsync(radio, 0x1001, 2); // nobody reads the mesh now: this one is the accepted gap
        await gateway.WaitForMeshAsync(1);
        await stack.StartServicesAsync();

        Assert.Equal(before.Packets[0].Payload, Assert.Single((await stack.PageAsync(user, proof)).Packets).Payload);
        Assert.Equal(epoch, await EpochAsync());
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(5));
        await RadioSendsAsync(radio, 0x1001, 3);
        Assert.Equal(2, (await stack.WaitStoredAsync(user, proof, 2)).Packets.Length);
        await gateway.WaitForMeshAsync(2);
        Assert.Equal(2, gateway.Mesh().Length); // live traffic only: nothing stored came back to a radio

        async Task<long> EpochAsync() => (await stack.CallAsync<HistorySyncResponse>(user, HttpMethod.Post, ServicesRoutes.HistorySync,
            new HistorySyncRequest([proof]))).Body!.EpochMs;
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
    public async Task Dm_FromAWebApp_ReachesTheRecipientsPushEndpoint_EndToEnd()
    {
        using var fakePush = new FakePush();
        await using var stack = await ServicesStack.StartAsync(fakePushOrigin: fakePush.Origin);
        var (me, sender) = (stack.Admin, TestIdentity.Create()); // the admin is trusted, so it may keep the DM
        var direct = DirectOf(me, sender);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));
        var states = await stack.SubscribeAsync(me, fakePush.Endpoint("me"), [], allDirects: true);
        Assert.Contains(direct.Id, states.EnabledDirects);

        await WebPkiTextAsync(await stack.Relay.WebAsync(sender), me, 77);

        var requests = await fakePush.WaitAsync(1);
        Assert.Equal("/push/me", Assert.Single(requests).Path);
        Assert.False(string.IsNullOrEmpty(requests[0].Topic)); // one notification per sender
    }

    [Fact]
    public async Task AWebAppsSignedText_AlertsThroughRelayAndPush()
    {
        using var fakePush = new FakePush();
        await using var stack = await ServicesStack.StartAsync(fakePushOrigin: fakePush.Origin);
        var channel = new TestChannel("Hiking");
        Assert.Equal(HttpStatusCode.OK, await stack.KeepAsync(channel));
        var (listener, sender) = (TestIdentity.Create(), TestIdentity.Create());
        var states = await stack.SubscribeAsync(listener, fakePush.Endpoint("listener"), [channel.ProofFor(listener)]);
        Assert.True(Assert.Single(states.Channels).Enabled);
        var session = await stack.Relay.WebAsync(sender);

        // Said to be a text but not signed by the channel's key, signed by another channel's key, or sent with no headers at all: no alert.
        await PublishWithAsync(session, TestRelay.TopicOf("Hiking"), TestEnvelope.Build(sender.Node, 1, "Hiking", channel.Hash), (AppHeaders.Kind, AppHeaders.KindText));
        var other = new TestChannel("Hiking");
        await PublishWithAsync(session, TestRelay.TopicOf("Hiking"), TestEnvelope.Build(sender.Node, 2, "Hiking", channel.Hash), other.TextHeaders(sender, 2));
        await session.Client.PublishBinaryAsync(TestRelay.TopicOf("Hiking"), TestEnvelope.Build(sender.Node, 3, "Hiking", channel.Hash), MqttQualityOfServiceLevel.AtLeastOnce);
        await WebTextAsync(session, channel, 4);

        var requests = await fakePush.WaitAsync(1);
        Assert.Equal("/push/listener", Assert.Single(requests).Path);
        await stack.WaitStoredAsync(listener, channel.ProofFor(listener), 4); // every packet was stored: the alert is the headers' doing
        Assert.False(File.Exists(Path.Combine(stack.StateDirectory, "push.json"))); // no key, no lease: Push keeps subscriptions only
        Assert.True(File.Exists(Path.Combine(stack.StateDirectory, "subscriptions.json")));
    }

    [Fact]
    public async Task TheSameText_ReachesAnotherWebSession_WithoutAppHeaders()
    {
        await using var stack = await ServicesStack.StartAsync();
        var channel = new TestChannel("Hiking");
        var sender = TestIdentity.Create();
        var (service, web, radio) = (await stack.Relay.ServiceAsync("services", TestRelay.ServicePassword), await stack.Relay.WebAsync(), await stack.Relay.RadioAsync());
        foreach (var p in new[] { service, web, radio }) await p.SubscribeAsync();

        await WebTextAsync(await stack.Relay.WebAsync(sender), channel, 1);
        foreach (var p in new[] { service, web, radio }) await p.WaitForMeshAsync(1);

        Assert.Equal(AppHeaders.KindText, service.Mesh().Single().Get(AppHeaders.Kind)); // the headers were there: only a service account sees them
        Assert.DoesNotContain(web.Mesh().Single().Props, p => p.Name.StartsWith(AppHeaders.Prefix, StringComparison.Ordinal));
        Assert.DoesNotContain(radio.Mesh().Single().Props, p => p.Name.StartsWith(AppHeaders.Prefix, StringComparison.Ordinal));
        Assert.Equal(service.Mesh().Single().Payload, web.Mesh().Single().Payload); // the payload is untouched
    }

    [Fact]
    public async Task ARadiosText_AlertsNobody()
    {
        using var fakePush = new FakePush();
        await using var stack = await ServicesStack.StartAsync(fakePushOrigin: fakePush.Origin);
        var channel = new TestChannel("Hiking");
        Assert.Equal(HttpStatusCode.OK, await stack.KeepAsync(channel));
        var (listener, member) = (TestIdentity.Create(), TestIdentity.Create());
        await stack.SubscribeAsync(listener, fakePush.Endpoint("listener"), [channel.ProofFor(listener)]);

        // A radio on MQTT 5 puts a member's exact, valid headers on its text: the relay strips them, and a radio is never proven.
        var radio = await stack.Relay.RadioAsync(version: MqttProtocolVersion.V500);
        await PublishWithAsync(radio, TestRelay.TopicOf("Hiking"), TestEnvelope.Build(member.Node, 1, "Hiking", channel.Hash), channel.TextHeaders(member, 1));
        await PublishWithAsync(await stack.Relay.RadioAsync(), TestRelay.TopicOf("Hiking"), TestEnvelope.Build(0x0BADCAFE, 2, "Hiking", channel.Hash));
        // The same member's text from a web app after it: the one alert, so nothing before it was alerted (Push handles packets in order).
        await WebTextAsync(await stack.Relay.WebAsync(member), channel, 3);

        Assert.Equal("/push/listener", Assert.Single(await fakePush.WaitAsync(1)).Path);
        await stack.WaitStoredAsync(listener, channel.ProofFor(listener), 3); // the radio's packets were delivered and stored as always
    }

    [Fact]
    public async Task AWebDm_IsStoredUnderItsKeys_AndPagedByItsTwoPartiesOnly()
    {
        await using var stack = await ServicesStack.StartAsync();
        var (me, peer, third) = (stack.Admin, SameNode.SameNodeOne, SameNode.SameNodeTwo); // third has the peer's node number
        Assert.Equal(peer.Node, third.Node);
        var direct = DirectOf(me, peer);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));

        var session = await stack.Relay.WebAsync(peer);
        await WebPkiTextAsync(session, me, 10);                   // stored under the two keys
        await WebPkiTextAsync(session, me, 11, withKey: false);   // a web app's PKI packet with no recipient key is not stored at all
        await SendDirectAsync(session, me, id: 12, "hello");      // a web/ message: the topic names both keys

        var page = await stack.WaitStoredAsync(me, direct, 2); // 11 went before 12, so it was refused by now
        Assert.Equal([WebTopic.Build(WebTopic.Text, me.PublicKey, peer.PublicKey).Topic, TestRelay.TopicOf("PKI")], page.Packets.Select(p => p.Topic));
        Assert.Equal(page.Packets.Select(p => p.Payload), (await stack.PageAsync(peer, direct)).Packets.Select(p => p.Payload));

        // A third key that shares the peer's node number is no member of this DM, and its own DM with me holds nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(third, direct)).Status);
        Assert.Empty((await stack.PageAsync(third, DirectOf(me, third))).Packets);
        var (status, sync) = await stack.CallAsync<HistorySyncResponse>(third, HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest([direct]));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(sync!.Statuses); // skipped: not a member
    }

    [Fact]
    public async Task ARadiosDm_IsStoredAndPaged()
    {
        await using var stack = await ServicesStack.StartAsync();
        var (me, radioKey, stranger) = (stack.Admin, TestIdentity.Create(), TestIdentity.Create()); // the radio's public key, as its NodeInfo told the app
        var direct = DirectOf(me, radioKey);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));

        var radio = await stack.Relay.RadioAsync();
        await radio.Client.PublishBinaryAsync(TestRelay.TopicOf("PKI"), TestEnvelope.Build(radioKey.Node, 5, "PKI", 0, me.Node), MqttQualityOfServiceLevel.AtLeastOnce);

        var page = await stack.WaitStoredAsync(me, direct, 1); // filed under the two node numbers: a radio sends no key
        Assert.Equal(TestRelay.TopicOf("PKI"), Assert.Single(page.Packets).Topic);
        Assert.Single((await stack.PageAsync(radioKey, direct)).Packets);
        Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(stranger, direct)).Status);
    }

    [Fact]
    public async Task AnIdentityWithOnlyAChannelsId_PagesNothing()
    {
        await using var stack = await ServicesStack.StartAsync();
        var channel = new TestChannel("Hiking");
        Assert.Equal(HttpStatusCode.OK, await stack.KeepAsync(channel));
        var (member, outsider) = (TestIdentity.Create(), TestIdentity.Create());
        var memberProof = channel.ProofFor(member);
        await stack.Relay.PublishAsync(await stack.Relay.WebAsync(member), member.Node, 1, "Hiking", channel.Hash);
        await stack.WaitStoredAsync(member, memberProof, 1);

        // Knowing the id is not enough: no certificate, a member's certificate (made for another key) or one made up.
        foreach (var proof in new[] { new ConversationProof(channel.Conversation), memberProof, new ConversationProof(channel.Conversation, new string('A', 88)) })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(outsider, proof)).Status);
            var (status, sync) = await stack.CallAsync<HistorySyncResponse>(outsider, HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest([proof]));
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Empty(sync!.Statuses);
        }
        Assert.Single((await stack.PageAsync(outsider, channel.ProofFor(outsider))).Packets); // its own certificate: a member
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
        Assert.Equal(HttpStatusCode.OK, await stack.KeepAsync(TestChannel.LongFast));
        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        for (uint i = 1; i <= 5; i++) await RadioSendsAsync(gateway, 0x2000 + i, i);
        await gateway.WaitForMeshAsync(5);

        var reader = TestIdentity.Create();
        var readerProof = TestChannel.LongFast.ProofFor(reader);
        await stack.WaitStoredAsync(reader, readerProof, 5);
        for (var i = 0; i < 3; i++) Assert.Equal(5, (await stack.PageAsync(reader, readerProof)).Packets.Length);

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
        Assert.Equal(3, radio.Mesh().Count(m => MeshEnvelope.TryReadHeader(m.Topic, m.Payload, out var h) && h.From == web.Identity.Node));
    }

    [Fact]
    public async Task TrustFollowsApproval_EndToEnd()
    {
        await using var stack = await ServicesStack.StartAsync();
        Assert.Equal(HttpStatusCode.OK, await stack.KeepAsync(TestChannel.LongFast));
        var user = TestIdentity.Create();
        var session = await stack.Relay.WebAsync(user);
        var peer = TestIdentity.Create();
        var direct = DirectOf(user, peer);
        var longFast = TestChannel.LongFast.ProofFor(user);

        // Not trusted yet: what the user sends is stored as untrusted, and a lease is refused.
        await stack.Relay.PublishAsync(session, user.Node, 1);
        await stack.WaitStoredAsync(user, longFast, 1);
        Assert.Equal(1, (await UsageAsync(stack)).Untrusted);
        Assert.Equal(HttpStatusCode.Forbidden, await stack.LeaseAsync(user, direct));

        // Asks, is approved: trusted at once, with no reconnect.
        var asked = await stack.CallAsync<AccessMeResponse>(user, HttpMethod.Post, ServicesRoutes.AccessRequests, new AccessRequestBody(ServicesModules.History, direct.Id, "Bob"));
        Assert.Equal(AccessRequestStates.Pending, asked.Body!.Request!.State);
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<AccessAdminOverview>(stack.Admin, HttpMethod.Post, ServicesRoutes.AccessAdminApprove, new AdminKeyBody(user.PublicKeyBase64))).Status);
        Assert.Equal(ServicesAccess.Approved, (await stack.CallAsync<AccessMeResponse>(user, HttpMethod.Get, ServicesRoutes.AccessMe)).Body!.Access);
        await stack.Relay.PublishAsync(session, user.Node, 2);
        await stack.WaitStoredAsync(user, longFast, 2);
        Assert.Equal(1, (await UsageAsync(stack)).Untrusted); // the new packet is trusted
        var leased = await stack.CallAsync<HistoryStatus>(user, HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(direct.Id));
        Assert.Equal(HttpStatusCode.OK, leased.Status);
        Assert.True(leased.Body!.Mine && leased.Body.Stored);

        // Revoked: anonymous again, the lease is gone and new leases are refused.
        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<AccessAdminOverview>(stack.Admin, HttpMethod.Post, ServicesRoutes.AccessAdminRevoke, new AdminKeyBody(user.PublicKeyBase64))).Status);
        Assert.Equal(ServicesAccess.Anonymous, (await stack.CallAsync<AccessMeResponse>(user, HttpMethod.Get, ServicesRoutes.AccessMe)).Body!.Access);
        Assert.Empty((await stack.CallAsync<LeaseListResponse>(user, HttpMethod.Get, ServicesRoutes.HistoryLeases)).Body!.Conversations);
        Assert.Equal(HttpStatusCode.Forbidden, await stack.LeaseAsync(user, direct));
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
        var direct = DirectOf(me, peer);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));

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

        Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(third, direct)).Status);
        await stack.Relay.SentinelAsync(await stack.Relay.WebAsync(), gateway);
        Assert.Single(gateway.Mesh()); // only the sentinel: a Direct message never reaches a radio
    }

    [Fact]
    public async Task AnAck_FromAProvenWebClient_OfAKeptDm_IsPagedToItsRecipient()
    {
        await using var stack = await ServicesStack.StartAsync();
        var (me, peer) = (stack.Admin, TestIdentity.Create());
        var direct = DirectOf(me, peer);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));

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
        var direct = KeyedConversationId.Direct(me.PublicKey, peer.PublicKey);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, new ConversationProof(direct.ToString())));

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

        var page = await stack.PageAsync(me, new ConversationProof(direct.ToString()));
        Assert.Equal(ServicesLimits.MaxPageLimit, page.Packets.Length);
        Assert.All(page.Packets, p => Assert.Equal(WebMessage.MaxPayloadLength, p.Payload.Length));
    }

    // ---- cursors (docs/dm-history-cursors-plan.md) ----

    private static async Task MoveCursorAsync(ServicesStack stack, TestIdentity who, ConversationProof dm, long upToMs)
    {
        var (status, _) = await stack.CallAsync<CountResponse>(who, HttpMethod.Post, ServicesRoutes.HistoryCursors,
            new HistoryCursorsRequest([new HistoryCursor(dm.Id, upToMs)]));
        Assert.Equal(HttpStatusCode.NoContent, status);
    }

    [Fact]
    public async Task AWebDm_LeavesTheServer_OnceTheOtherPartyHasIt()
    {
        await using var stack = await ServicesStack.StartAsync();
        var (me, peer) = (stack.Admin, TestIdentity.Create());
        var direct = DirectOf(me, peer);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));
        await SendDirectAsync(await stack.Relay.WebAsync(me), peer, id: 5, "hello");
        var mine = Assert.Single((await stack.WaitStoredAsync(me, direct, 1)).Packets).RelayTimeMs;
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(2));
        await SendDirectAsync(await stack.Relay.WebAsync(peer), me, id: 6, "hi");
        var theirs = (await stack.WaitStoredAsync(me, direct, 2)).Packets[0].RelayTimeMs;

        await MoveCursorAsync(stack, me, direct, theirs); // the peer's reply was only waiting for me
        Assert.Equal(mine, Assert.Single((await stack.PageAsync(peer, direct)).Packets).RelayTimeMs); // mine waits for the peer
        await MoveCursorAsync(stack, peer, direct, mine); // the peer never hears its own reply: its cursor stays below it
        Assert.Empty((await stack.PageAsync(me, direct)).Packets);
    }

    [Fact]
    public async Task ARadiosDm_LeavesTheServer_OnTheWebAppsCursorAlone()
    {
        await using var stack = await ServicesStack.StartAsync();
        var (me, radioKey) = (stack.Admin, TestIdentity.Create());
        var direct = DirectOf(me, radioKey);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));
        var radio = await stack.Relay.RadioAsync();
        await radio.Client.PublishBinaryAsync(TestRelay.TopicOf("PKI"), TestEnvelope.Build(radioKey.Node, 5, "PKI", 0, me.Node), MqttQualityOfServiceLevel.AtLeastOnce);
        var at = Assert.Single((await stack.WaitStoredAsync(me, direct, 1)).Packets).RelayTimeMs;

        Assert.Equal(HttpStatusCode.OK, (await stack.CallAsync<HistorySyncResponse>(me, HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest([direct]))).Status);
        await MoveCursorAsync(stack, me, direct, at);
        Assert.Empty((await stack.PageAsync(me, direct)).Packets);
    }

    [Fact]
    public async Task WithAStore_ServicesRestarts_AndTheReadersAreStillThere()
    {
        var url = $"http://127.0.0.1:{TestRelay.FreePort()}";
        await using var store = Store.Program.Build([$"--Kestrel:Endpoints:Store:Url={url}", $"--Store:Key={ServicesStack.StoreKey}"]);
        await store.StartAsync();
        await using var stack = await ServicesStack.StartAsync(storeUrl: url);
        var (me, peer) = (stack.Admin, TestIdentity.Create());
        var direct = DirectOf(me, peer);
        Assert.Equal(HttpStatusCode.OK, await stack.LeaseAsync(me, direct));
        await SendDirectAsync(await stack.Relay.WebAsync(me), peer, id: 5, "hello"); // names both keys as readers
        var at = Assert.Single((await stack.WaitStoredAsync(me, direct, 1)).Packets).RelayTimeMs;

        await stack.StopServicesAsync();
        await stack.StartServicesAsync();

        await MoveCursorAsync(stack, me, direct, at);
        Assert.Single((await stack.PageAsync(me, direct)).Packets); // the peer is still a reader: the store kept it
        await MoveCursorAsync(stack, peer, direct, at);
        Assert.Empty((await stack.PageAsync(me, direct)).Packets);
    }

    private static async Task<StorageUsageEntry> UsageAsync(ServicesStack stack)
    {
        var (status, overview) = await stack.CallAsync<HistoryAdminOverview>(stack.Admin, HttpMethod.Get, ServicesRoutes.HistoryAdmin);
        Assert.Equal(HttpStatusCode.OK, status);
        return Assert.Single(overview!.Usage);
    }
}
