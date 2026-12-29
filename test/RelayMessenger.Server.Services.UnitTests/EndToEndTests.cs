using RelayMessenger.Server.RelayBroker.UnitTests;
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
/// notifications and approvals end to end. The relay is the real broker with its guards (<see cref="TestRelay"/>); Services is the
/// real host, and history is in the real store. The relay is a relay alone here: <see cref="TogetherTests"/> has it ask.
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

    /// <summary>The admin approves history for the channel; then these members' apps sync, and have joined it.</summary>
    private static async Task ApproveHistoryAsync(ServicesStack stack, TestChannel channel, params TestIdentity[] members)
    {
        await stack.ApproveAsync(stack.Admin, ApprovalKinds.History, channel.SidesFor(stack.Admin));
        foreach (var member in members) await stack.SyncAsync(member, channel.SidesFor(member));
    }

    private static Task ApproveHistoryAsync(ServicesStack stack, TestIdentity member, ConversationProof direct)
        => stack.ApproveAsync(member, ApprovalKinds.History, [direct]);

    [Fact]
    public async Task HistorySync_OverRest_ServesWhatTheRelayStamped_NewestFirst()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var user = TestIdentity.Create(); // a member (it holds the channel's key) may sync and page it
        await ApproveHistoryAsync(stack, TestChannel.LongFast, user);
        var proof = TestChannel.LongFast.ProofFor(user);
        var sync = await stack.SyncAsync(user, proof);
        Assert.True(Assert.Single(sync.Statuses).Stored);
        Assert.True(sync.EpochMs > 0);

        var watcher = await stack.Relay.ServiceAsync(); // MQTT 5: sees relay-time-ms
        await watcher.SubscribeAsync();
        var radio = await stack.Relay.RadioAsync();
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));
        await RadioSendsAsync(radio, 0x1001, 1);
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(5));
        await RadioSendsAsync(radio, 0x1002, 2);
        await watcher.WaitForMeshAsync(2);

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
        await using var stack = await ServicesStack.StartAsync(store: true);
        var user = TestIdentity.Create();
        await ApproveHistoryAsync(stack, TestChannel.LongFast, user);
        var radio = await stack.Relay.RadioAsync();
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));
        await RadioSendsAsync(radio, 0x1001, 1);
        var proof = TestChannel.LongFast.ProofFor(user);
        var before = await stack.WaitStoredAsync(user, proof, 1);
        var epoch = (await stack.SyncAsync(user, proof)).EpochMs;

        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        await stack.StopServicesAsync();
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(30));
        await RadioSendsAsync(radio, 0x1001, 2); // nobody reads the mesh now: this one is the accepted gap
        await gateway.WaitForMeshAsync(1);
        await stack.StartServicesAsync();

        // The approval and when the user joined are still there.
        Assert.Equal(before.Packets[0].Payload, Assert.Single((await stack.PageAsync(user, proof)).Packets).Payload);
        Assert.Equal(epoch, (await stack.SyncAsync(user, proof)).EpochMs);
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(5));
        await RadioSendsAsync(radio, 0x1001, 3);
        Assert.Equal(2, (await stack.WaitStoredAsync(user, proof, 2)).Packets.Length);
        await gateway.WaitForMeshAsync(2);
        Assert.Equal(2, gateway.Mesh().Length); // live traffic only: nothing stored came back to a radio
    }

    [Fact]
    public async Task HistoryTakenBack_DeletesWhatWasStored_AlsoWhileHistoryIsOff()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var channel = new TestChannel("Hiking");
        var user = TestIdentity.Create();
        await ApproveHistoryAsync(stack, channel, user);
        var radio = await stack.Relay.RadioAsync();
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));
        await RadioSendsAsync(radio, 0x1001, 1, "Hiking", channel.Hash);
        await stack.WaitStoredAsync(user, channel.ProofFor(user), 1);

        using var http = new HttpClient();
        var store = stack.StoreRepository(http);
        Assert.Equal(1, (await store.GetUsageAsync()).Total);

        await stack.StopServicesAsync();
        stack.Settings["History:Enabled"] = "false";
        await stack.StartServicesAsync();
        await stack.TakeBackAsync(ApprovalKinds.History, channel.ProofFor(user));

        Assert.Equal(0, (await store.GetUsageAsync()).Total);
    }

    /// <summary>
    /// History is on or off for a whole channel. It was approved while nothing had been on the air; a radio writes, a member's app names that side,
    /// and what radios write is stored as well, with no second answer of the admin. Turned off, nothing of either side is left.
    /// </summary>
    [Fact]
    public async Task AChannelsHistory_IsOneSetting_ForWhatIsDirectAndWhatRadiosWrite()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var channel = new TestChannel("Hiking");
        var user = TestIdentity.Create();
        var (direct, air) = (channel.DirectProofFor(user), channel.ProofFor(user));
        await stack.ApproveAsync(user, ApprovalKinds.History, [direct]);
        await stack.SyncAsync(user, direct);
        var (radio, gateway) = (await stack.Relay.RadioAsync(), await stack.Relay.RadioAsync());
        await gateway.SubscribeAsync();
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));

        var (status, covered) = await stack.CallAsync<ApprovalStatus>(user, HttpMethod.Post, ServicesRoutes.ApprovalSides, new ApprovalSidesBody(ApprovalKinds.History, [direct, air]));
        Assert.Equal((HttpStatusCode.OK, ApprovalStates.Approved), (status, covered!.State));
        await stack.SyncAsync(user, direct, air);
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));
        await RadioSendsAsync(radio, 0x1001, 1, "Hiking", channel.Hash);
        var session = await stack.Relay.WebAsync(user);
        await session.JoinAsync(channel.Direct);
        await SendToChannelAsync(session, channel, id: 7, "hello");
        await stack.WaitStoredAsync(user, air, 1);
        await stack.WaitStoredAsync(user, direct, 1);

        using var http = new HttpClient();
        var store = stack.StoreRepository(http);
        Assert.Equal(2, (await store.GetUsageAsync()).Total);
        await stack.TakeBackAsync(ApprovalKinds.History, direct);
        Assert.Equal(0, (await store.GetUsageAsync()).Total);
        Assert.Empty((await stack.PageAsync(user, direct, air)).Packets);
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));
        await RadioSendsAsync(radio, 0x1001, 2, "Hiking", channel.Hash);
        await SendToChannelAsync(session, channel, id: 8, "still there?");
        await stack.Relay.SentinelAsync(radio, gateway); // the radio's has been through the relay, and the web app's was acknowledged
        await Task.Delay(100);
        Assert.Equal(0, (await store.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task ADirectChannelsTexts_AreStored_AndServedToMembersOnly_FromWhenTheyJoined()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var channel = new TestChannel("Hiking");
        var (writer, late, outsider) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        await ApproveHistoryAsync(stack, channel, writer);

        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        var session = await stack.Relay.WebAsync(writer);
        await session.JoinAsync(channel.Direct);
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));
        var topic = await SendToChannelAsync(session, channel, id: 7, "hello");

        var page = await stack.WaitStoredAsync(writer, channel.DirectProofFor(writer), 1);
        var stored = Assert.Single(page.Packets);
        Assert.Equal(topic.Topic, stored.Topic);
        Assert.Equal("hello", ReadText(WebMessage.OpenForChannel(channel.Direct.SealingKey, topic, stored.Payload)!));

        // A certificate of the other side is worth nothing here.
        var wrongSide = new ConversationProof(channel.DirectId.ToString(), channel.ProofFor(outsider).Proof);
        Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(outsider, wrongSide)).Status);
        // Somebody who joins now gets nothing from before.
        Assert.Empty((await stack.PageAsync(late, channel.DirectProofFor(late))).Packets);

        await stack.Relay.SentinelAsync(await stack.Relay.RadioAsync(), gateway);
        Assert.Single(gateway.Mesh()); // only the sentinel: nothing on web/ reaches a radio
    }

    [Fact]
    public async Task EveryModule_HasItsOwnRelayConnection()
    {
        // AddHostedService dedupes by implementation type: a second module's connection was once silently dropped.
        await using var stack = await ServicesStack.StartAsync(store: true); // History connects only with a store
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
        await using var stack = await ServicesStack.StartAsync(fakePushOrigin: fakePush.Origin); // no store: notifications need none
        var (me, sender) = (TestIdentity.Create(), TestIdentity.Create());
        var direct = DirectOf(me, sender);
        await stack.ApproveAsync(me, ApprovalKinds.Notifications, [direct]);
        var states = await stack.SubscribeAsync(me, fakePush.Endpoint("me"), [], allDirects: true);
        Assert.Contains(direct.Id, states.EnabledDirects);

        await WebPkiTextAsync(await stack.Relay.WebAsync(sender), me, 77);

        var requests = await fakePush.WaitAsync(1);
        Assert.Equal("/push/me", Assert.Single(requests).Path);
        Assert.False(string.IsNullOrEmpty(requests[0].Topic)); // one notification per sender
    }

    [Fact]
    public async Task AWebAppsTextInAChannel_AlertsThroughRelayAndPush_SignedOnBroadcast_AndOnWeb()
    {
        using var fakePush = new FakePush();
        await using var stack = await ServicesStack.StartAsync(fakePushOrigin: fakePush.Origin, store: true);
        var channel = new TestChannel("Hiking");
        var (listener, sender) = (TestIdentity.Create(), TestIdentity.Create());
        await stack.ApproveAsync(stack.Admin, ApprovalKinds.Notifications, channel.SidesFor(stack.Admin));
        await ApproveHistoryAsync(stack, channel, listener);
        var states = await stack.SubscribeAsync(listener, fakePush.Endpoint("listener"), [channel.DirectProofFor(listener)]);
        Assert.True(Assert.Single(states.Channels).Enabled);
        var session = await stack.Relay.WebAsync(sender);
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));

        // Said to be a text but not signed by the channel's key, signed by another channel's key, or sent with no headers at all: no alert.
        await PublishWithAsync(session, TestRelay.TopicOf("Hiking"), TestEnvelope.Build(sender.Node, 1, "Hiking", channel.Hash), (AppHeaders.Kind, AppHeaders.KindText));
        var other = new TestChannel("Hiking");
        await PublishWithAsync(session, TestRelay.TopicOf("Hiking"), TestEnvelope.Build(sender.Node, 2, "Hiking", channel.Hash), other.TextHeaders(sender, 2));
        await session.Client.PublishBinaryAsync(TestRelay.TopicOf("Hiking"), TestEnvelope.Build(sender.Node, 3, "Hiking", channel.Hash), MqttQualityOfServiceLevel.AtLeastOnce);
        await WebTextAsync(session, channel, 4);

        Assert.Equal("/push/listener", Assert.Single(await fakePush.WaitAsync(1)).Path);
        await stack.WaitStoredAsync(listener, channel.ProofFor(listener), 4); // every packet was stored: the alert is the headers' doing

        await session.JoinAsync(channel.Direct);
        await SendToChannelAsync(session, channel, id: 5, "hello"); // Direct: no headers, only a member can publish there
        Assert.Equal(2, (await fakePush.WaitAsync(2)).Length);
        Assert.True(File.Exists(Path.Combine(stack.StateDirectory, "subscriptions.json")));
    }

    [Fact]
    public async Task TheSameText_ReachesAnotherWebSession_WithoutAppHeaders()
    {
        await using var stack = await ServicesStack.StartAsync();
        var channel = new TestChannel("Hiking");
        var sender = TestIdentity.Create();
        var (service, web, radio) = (await stack.Relay.ServiceAsync(), await stack.Relay.WebAsync(), await stack.Relay.RadioAsync());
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
        await using var stack = await ServicesStack.StartAsync(fakePushOrigin: fakePush.Origin, store: true);
        var channel = new TestChannel("Hiking");
        var (listener, member) = (TestIdentity.Create(), TestIdentity.Create());
        await stack.ApproveAsync(stack.Admin, ApprovalKinds.Notifications, channel.SidesFor(stack.Admin));
        await ApproveHistoryAsync(stack, channel, listener);
        await stack.SubscribeAsync(listener, fakePush.Endpoint("listener"), [channel.DirectProofFor(listener)]);
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));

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
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, peer, third) = (TestIdentity.Create(), WebDirect.SameNodeOne, WebDirect.SameNodeTwo); // third has the peer's node number
        Assert.Equal(peer.Node, third.Node);
        var direct = DirectOf(me, peer);
        await ApproveHistoryAsync(stack, me, direct);

        var session = await stack.Relay.WebAsync(peer);
        await WebPkiTextAsync(session, me, 10);                   // stored under the two keys
        await WebPkiTextAsync(session, me, 11, withKey: false);   // a web app's PKI packet with no recipient key is not stored at all
        await SendDirectAsync(session, me, id: 12, "hello");      // a web/ message: the topic names both keys

        var page = await stack.WaitStoredAsync(me, direct, 2); // 11 went before 12, so it was refused by now
        Assert.Equal([WebTopic.ForMessage(WebTopic.Text, me.PublicKey, peer.PublicKey).Topic, TestRelay.TopicOf("PKI")], page.Packets.Select(p => p.Topic));
        Assert.Equal(page.Packets.Select(p => p.Payload), (await stack.PageAsync(peer, direct)).Packets.Select(p => p.Payload));

        // A third key that shares the peer's node number is no member of this DM, and its own DM with me holds nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(third, direct)).Status);
        Assert.Empty((await stack.PageAsync(third, DirectOf(me, third))).Packets);
        Assert.Empty((await stack.SyncAsync(third, direct)).Statuses); // skipped: not a member
    }

    [Fact]
    public async Task ARadiosDm_IsStoredAndPaged()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, radioKey, stranger) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create()); // the radio's public key, as its NodeInfo told the app
        var direct = DirectOf(me, radioKey);
        await ApproveHistoryAsync(stack, me, direct);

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
        await using var stack = await ServicesStack.StartAsync(store: true);
        var channel = new TestChannel("Hiking");
        var (member, outsider) = (TestIdentity.Create(), TestIdentity.Create());
        await ApproveHistoryAsync(stack, channel, member, outsider); // the outsider's app has the key too, later: its join is from now
        var memberProof = channel.ProofFor(member);
        await stack.Relay.PublishAsync(await stack.Relay.WebAsync(member), member.Node, 1, "Hiking", channel.Hash);
        await stack.WaitStoredAsync(member, memberProof, 1);

        // Knowing the id is not enough: no certificate, a member's certificate (made for another key) or one made up.
        foreach (var proof in new[] { new ConversationProof(memberProof.Id), memberProof, new ConversationProof(memberProof.Id, new string('A', 88)) })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(outsider, proof)).Status);
            Assert.Empty((await stack.SyncAsync(outsider, proof)).Statuses);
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
        await using var stack = await ServicesStack.StartAsync(store: true);
        var servicePublishes = 0;
        stack.Relay.Server.InterceptingPublishAsync += e =>
        {
            if (e.ClientId.StartsWith("relay-history", StringComparison.Ordinal) || e.ClientId.StartsWith("relay-push", StringComparison.Ordinal))
                Interlocked.Increment(ref servicePublishes);
            return Task.CompletedTask;
        };
        var reader = TestIdentity.Create();
        await ApproveHistoryAsync(stack, TestChannel.LongFast, reader);
        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        stack.Relay.Time.Advance(TimeSpan.FromMinutes(1));
        for (uint i = 1; i <= 5; i++) await RadioSendsAsync(gateway, 0x2000 + i, i);
        await gateway.WaitForMeshAsync(5);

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

    private static string ReadText(byte[] content) => System.Text.Json.JsonSerializer.Deserialize<WebText>(content, ServicesJson.Options)!.Text;

    private static byte[] TextContent(string text) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new WebText(text, 1, "Sender", "S"), ServicesJson.Options);

    /// <summary>A sealed Direct text from <paramref name="from"/>, published by a proven web session as the app does.</summary>
    private static Task SendDirectAsync(Probe session, TestIdentity to, uint id, string text)
    {
        var from = session.Identity!;
        var topic = WebTopic.ForMessage(WebTopic.Text, to.PublicKey, from.PublicKey);
        return session.Client.PublishBinaryAsync(topic.Topic, WebMessage.Seal(from.PrivateKey, topic, id, TextContent(text)), MqttQualityOfServiceLevel.AtLeastOnce);
    }

    /// <summary>A sealed text in a Direct channel; the session holds the channel.</summary>
    private static async Task<WebTopic> SendToChannelAsync(Probe session, TestChannel channel, uint id, string text)
    {
        var topic = WebTopic.ForChannel(WebTopic.Text, channel.Direct.ChannelId, session.Identity!.PublicKey);
        await session.Client.PublishBinaryAsync(topic.Topic, WebMessage.SealForChannel(channel.Direct.SealingKey, topic, id, TextContent(text)), MqttQualityOfServiceLevel.AtLeastOnce);
        return topic;
    }

    [Fact]
    public async Task ADirectText_FromAProvenWebClient_IsStored_PagedByBothMembers_AndRefusedToAThird()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, peer, third) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        var direct = DirectOf(me, peer);
        await ApproveHistoryAsync(stack, me, direct);

        var gateway = await stack.Relay.RadioAsync();
        await gateway.SubscribeAsync();
        var session = await stack.Relay.WebAsync(peer);
        await SendDirectAsync(session, me, id: 5, "hello");
        stack.Relay.Time.Advance(TimeSpan.FromSeconds(2));
        await SendDirectAsync(session, me, id: 6, "again");

        var page = await stack.WaitStoredAsync(me, direct, 2);
        Assert.All(page.Packets, p => Assert.Equal(WebTopic.ForMessage(WebTopic.Text, me.PublicKey, peer.PublicKey).Topic, p.Topic));
        var forPeer = await stack.PageAsync(peer, direct);
        Assert.Equal(page.Packets.Select(p => p.Payload), forPeer.Packets.Select(p => p.Payload));
        var topic = WebTopic.ForMessage(WebTopic.Text, me.PublicKey, peer.PublicKey);
        Assert.Equal("hello", ReadText(WebMessage.Open(me.PrivateKey, topic, page.Packets[1].Payload)!));

        Assert.Equal(HttpStatusCode.Forbidden, (await stack.TryPageAsync(third, direct)).Status);
        await stack.Relay.SentinelAsync(await stack.Relay.WebAsync(), gateway);
        Assert.Single(gateway.Mesh()); // only the sentinel: a Direct message never reaches a radio
    }

    [Fact]
    public async Task AnAck_FromAProvenWebClient_OfAStoredDm_IsPagedToItsRecipient()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, peer) = (TestIdentity.Create(), TestIdentity.Create());
        var direct = DirectOf(me, peer);
        await ApproveHistoryAsync(stack, me, direct);

        var session = await stack.Relay.WebAsync(peer);
        var topic = WebTopic.ForMessage(WebTopic.Ack, me.PublicKey, peer.PublicKey);
        var content = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new WebAck([5]), ServicesJson.Options);
        await session.Client.PublishBinaryAsync(topic.Topic, WebMessage.Seal(peer.PrivateKey, topic, 9, content), MqttQualityOfServiceLevel.AtLeastOnce);

        var page = await stack.WaitStoredAsync(me, direct, 1);
        Assert.Equal(topic.Topic, Assert.Single(page.Packets).Topic);
        Assert.Equal(topic.Topic, Assert.Single((await stack.PageAsync(peer, direct)).Packets).Topic);
    }

    [Fact]
    public async Task AFullPageOfTheLargestDirectMessages_PassesTheStoreAndServices_Whole()
    {
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, peer) = (TestIdentity.Create(), TestIdentity.Create());
        var direct = DirectOf(me, peer);
        await ApproveHistoryAsync(stack, me, direct);

        // What History would have stored, put in straight away: sending 500 of them through the relay would take minutes at its pace.
        var topic = WebTopic.ForMessage(WebTopic.Text, me.PublicKey, peer.PublicKey).Topic;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var repository = stack.StoreRepository(http);
        var bucket = ConversationId.DirectKeys(me.PublicKey, peer.PublicKey);
        for (var i = 1; i <= ServicesLimits.MaxPageLimit; i++)
        {
            var payload = new byte[WebMessage.MaxPayloadLength];
            payload[0] = WebMessage.Version;
            Assert.True(await repository.AddAsync(new StoredPacket(topic, payload, 10_000_000_000 + i, peer.Node, (uint)i, bucket, true)));
        }

        var page = await stack.PageAsync(me, direct);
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
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, peer) = (TestIdentity.Create(), TestIdentity.Create());
        var direct = DirectOf(me, peer);
        await ApproveHistoryAsync(stack, me, direct);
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
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, radioKey) = (TestIdentity.Create(), TestIdentity.Create());
        var direct = DirectOf(me, radioKey);
        await ApproveHistoryAsync(stack, me, direct);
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
        await using var stack = await ServicesStack.StartAsync(store: true);
        var (me, peer) = (TestIdentity.Create(), TestIdentity.Create());
        var direct = DirectOf(me, peer);
        await ApproveHistoryAsync(stack, me, direct);
        await SendDirectAsync(await stack.Relay.WebAsync(me), peer, id: 5, "hello"); // names both keys as readers
        var at = Assert.Single((await stack.WaitStoredAsync(me, direct, 1)).Packets).RelayTimeMs;

        await stack.StopServicesAsync();
        await stack.StartServicesAsync();

        await MoveCursorAsync(stack, me, direct, at);
        Assert.Single((await stack.PageAsync(me, direct)).Packets); // the peer is still a reader: the store kept it
        await MoveCursorAsync(stack, peer, direct, at);
        Assert.Empty((await stack.PageAsync(me, direct)).Packets);
    }
}
