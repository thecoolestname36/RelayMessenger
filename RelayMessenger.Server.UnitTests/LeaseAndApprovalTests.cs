using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Protocol;
using RelayMessenger.Shared;
using Xunit;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.History;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.UnitTests;

/// <summary>Phase 2a over a real broker: approved identities, leases, access requests and the admin ops for them.</summary>
public class LeaseAndApprovalTests
{
    private static string Hiking => ConversationId.Channel("Hiking", 61).ToString();
    private static string Camping => ConversationId.Channel("Camping", 7).ToString();

    /// <summary>A <c>history.set</c> naming these conversations (load off): the session then gets their statuses and status pushes.</summary>
    private static RelayRequest SetOf(params string[] conversations)
        => new() { Op = RelayOps.SyncSet, Sync = conversations.Select(c => new SyncConversation(c, false)).ToArray() };

    private static TestIdentity NewAdmin() => TestIdentity.Create();
    private static RelayAdminOptions AdminOptions(TestIdentity admin) => new() { AdminKeys = [admin.PublicKeyBase64] };

    /// <summary>Approves the identity directly in the state file, so the next connect is "approved".</summary>
    private static void Approve(TestRelay relay, TestIdentity who, string label = "Tester")
        => relay.State.AddApproved(who.PublicKeyBase64, label, "!admin");

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), what);
    }

    private static Task SendDmAsync(TestRelay relay, Probe from, uint fromNode, uint toNode, uint id)
        => from.Client.PublishBinaryAsync(TestRelay.TopicOf("PKI"), HistoryEnvelope.Build(fromNode, id, "PKI", 0, toNode), MqttQualityOfServiceLevel.AtLeastOnce);

    // ---- Leases ----

    [Fact]
    public async Task Lease_AddListRemove_AndRemoveAll()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        var web = await relay.WebAsync(alice);
        Assert.Equal(RelayAccess.Approved, TestRelayClients.Property(web.Ack, RelayProtocol.AccessProperty));

        var add = await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        Assert.Null(add.Error);
        Assert.True(add.Status!.Mine);
        Assert.True(add.Status.Stored);
        Assert.False(add.Status.Kept);
        await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Camping });
        await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Camping }); // idempotent

        Assert.Equal([Hiking, Camping], (await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseList })).Leases!);

        var removed = await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseRemove, Conversation = Hiking });
        Assert.False(removed.Status!.Mine);
        Assert.False(removed.Status.Stored);

        Assert.Equal(1, (await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseRemoveAll })).Count);
        Assert.Empty((await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseList })).Leases!);
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = "junk" })).Error);
    }

    [Fact]
    public async Task Lease_LimitPerIdentity_IsBusy()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        for (var i = 0; i < RelayStateStore.MaxLeasesPerIdentity; i++)
            relay.State.AddLease(ConversationId.Channel("C" + i, (byte)(i % 256)), alice.PublicKeyBase64);
        var web = await relay.WebAsync(alice);
        Assert.Equal(RelayErrors.Busy, (await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking })).Error);
        Assert.Null((await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = ConversationId.Channel("C0", 0).ToString() })).Error); // already held
    }

    [Fact]
    public async Task Lease_DirectMessage_MustIncludeOwnNode_AndIsStoredOnlyWhileLeased()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        var me = alice.Node;
        var web = await relay.WebAsync(alice);
        var other = await relay.WebAsync();

        var foreign = ConversationId.Direct(0x200, 0x300).ToString();
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = foreign })).Error);

        var dm = ConversationId.Direct(me, 0x200);
        await SendDmAsync(relay, other, 0x200, me, 1);
        Assert.Equal(0, relay.Store.Overview().TotalPackets); // not leased yet: not stored

        Assert.Null((await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = dm.ToString() })).Error);
        await SendDmAsync(relay, other, 0x200, me, 2);
        await SendDmAsync(relay, web, me, 0x200, 3);
        await web.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [new SyncConversation(dm.ToString(), true)] });
        await web.SendAsync(new RelayRequest { Op = RelayOps.Stream, Stream = "s", Holes = [new HoleSpec("h", 0, null, [dm.ToString()])] });
        await web.WaitForAsync(r => r.Op == RelayOps.Stream && r.Marker?.Done == true);
        Assert.Equal(2, web.Mesh().Length);
        Assert.All(web.Mesh(), m => Assert.Equal("1", m.Replay));

        await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseRemove, Conversation = dm.ToString() });
        Assert.Equal(0, relay.Store.Overview().TotalPackets); // last keeper gone: purged at once
    }

    [Fact]
    public async Task Anonymous_AndUnprovenSessions_CannotLease_AndUnprovenCannotRequest()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);

        var anon = await relay.WebAsync();
        Assert.Equal(RelayErrors.Forbidden, (await anon.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking })).Error);
        Assert.Equal(RelayErrors.Forbidden, (await anon.AskAsync(new RelayRequest { Op = RelayOps.LeaseList })).Error);

        var liar = await relay.WebAsync(TestIdentity.Create().Impersonating(alice)); // claims Alice's key but cannot prove it
        Assert.Equal(RelayAccess.Anonymous, TestRelayClients.Property(liar.Ack, RelayProtocol.AccessProperty));
        Assert.Equal(RelayErrors.Forbidden, (await liar.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking })).Error);
        Assert.Equal(RelayErrors.Forbidden, (await liar.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Alice" })).Error);
        Assert.Empty(relay.Handler.Requests.List());
    }

    [Fact]
    public async Task ApprovalIsCheckedAtRequestTime_NotOnlyAtConnect()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create();
        var web = await relay.WebAsync(alice); // connects anonymous
        Assert.Equal(RelayErrors.Forbidden, (await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking })).Error);
        Approve(relay, alice); // approved behind the open session's back
        Assert.Null((await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking })).Error);
        relay.State.RemoveApproved(alice.PublicKeyBase64);
        Assert.Equal(RelayErrors.Forbidden, (await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Camping })).Error);
    }

    [Fact]
    public async Task SessionNode_IsTheProvenKeysNode_AndAHelloCarryingANodeIsMalformed()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        var web = await relay.WebAsync(alice);
        Assert.Equal(RelayAccess.Approved, TestRelayClients.Property(web.Ack, RelayProtocol.AccessProperty));
        var session = (await relay.Server.GetSessionsAsync()).Single();
        Assert.Equal(MeshNodeNumber.FromPublicKey(alice.PublicKey), RelayIdentities.Get(session.Items)!.Node);

        // The old hello (key ‖ node) no longer parses: whatever node it names, the session is anonymous.
        var oldHello = alice.PublicKey.Concat(BitConverter.GetBytes(0x200u)).ToArray();
        var options = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .WithClientId("old-hello").WithEnhancedAuthentication(RelayProtocol.AuthMethod, oldHello)
            .WithEnhancedAuthenticationHandler(new RelayAuthHandler(alice.PrivateKey, "old-hello")).Build();
        var client = new MqttClientFactory().CreateMqttClient();
        var ack = await client.ConnectAsync(options);
        Assert.Equal(RelayAccess.Anonymous, TestRelayClients.Property(ack, RelayProtocol.AccessProperty));
        await client.DisconnectAsync();
    }

    // ---- Access requests ----

    [Fact]
    public async Task AccessRequest_OnePerIdentity_LabelCleaned_NonApprovedAndApprovedRules()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var alice = TestIdentity.Create();
        var web = await relay.WebAsync(alice);

        var first = await web.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "  Al\u0001ice " + new string('x', 60) });
        Assert.Equal(RelayRequestStates.Pending, first.Status!.Request);
        await web.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Camping, Label = "Alice" }); // replaces
        var pending = Assert.Single(relay.Handler.Requests.List());
        Assert.Equal(ConversationId.Channel("Camping", 7), pending.Conversation);

        var longLabel = AccessRequests.CleanLabel("  Al\u0001ice " + new string('x', 60));
        Assert.Equal(40, longLabel.Length);
        Assert.StartsWith("Alice", longLabel);

        // A DM request must include the requester's own node.
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = ConversationId.Direct(0x200, 0x300).ToString() })).Error);

        // The status only shows the asker's own request.
        var other = await relay.WebAsync();
        Assert.Null((await other.AskAsync(SetOf(Camping))).Statuses!.Single().Request);
        Assert.Equal(RelayRequestStates.Pending, (await web.AskAsync(SetOf(Camping))).Statuses!.Single().Request);

        // An approved identity does not request.
        var bob = TestIdentity.Create(); Approve(relay, bob);
        var approved = await relay.WebAsync(bob);
        Assert.Equal(RelayErrors.Forbidden, (await approved.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking })).Error);
    }

    [Fact]
    public async Task PendingRequests_ArePushedLiveToAdmins_Only()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var adminWeb = await relay.WebAsync(admin);
        await adminWeb.AskAsync(new RelayRequest { Op = RelayOps.AdminList }); // the admin's session is known to the handler
        var bystander = await relay.WebAsync();
        await bystander.AskAsync(SetOf(Hiking));

        var alice = TestIdentity.Create();
        var web = await relay.WebAsync(alice);
        await web.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Alice" });
        var pushed = await adminWeb.WaitForAsync(r => r.Op == RelayOps.AdminChanged && r.Count == 1);
        Assert.Null(pushed.Id);

        await adminWeb.AskAsync(new RelayRequest { Op = RelayOps.AdminDeny, Key = alice.PublicKeyBase64 });
        await adminWeb.WaitForAsync(r => r.Op == RelayOps.AdminChanged && r.Count == 0);

        // Nobody but admins hears about requests.
        Assert.DoesNotContain(bystander.Responses(), r => r.Response?.Op == RelayOps.AdminChanged);
        Assert.DoesNotContain(web.Responses(), r => r.Response?.Op == RelayOps.AdminChanged);
    }

    [Fact]
    public async Task AccessRequest_CapIsConfigurable_AndAFullListAnswersBusy()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false, history: new HistoryOptions { MaxAccessRequests = 2 });
        var a = await relay.WebAsync(); var b = await relay.WebAsync(); var c = await relay.WebAsync();
        var ask = new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "x" };
        Assert.Null((await a.AskAsync(ask)).Error);
        Assert.Null((await b.AskAsync(ask)).Error);
        Assert.Equal(RelayErrors.Busy, (await c.AskAsync(ask)).Error);
        Assert.Null((await a.AskAsync(ask with { Conversation = Camping })).Error); // replacing its own is fine
        Assert.Equal(2, relay.Handler.Requests.List().Count);
    }

    [Fact]
    public void AccessRequests_DefaultCapIs100_AndBadValuesFallBackToIt()
    {
        foreach (var cap in new[] { 100, 0, -5 })
        {
            var list = new AccessRequests(cap);
            for (var i = 0; i < 100; i++)
                Assert.True(list.Submit(new AccessRequest("k" + i, "", ConversationId.Channel("A", 1), DateTime.UtcNow)));
            Assert.False(list.Submit(new AccessRequest("k100", "", ConversationId.Channel("A", 1), DateTime.UtcNow)));
            Assert.True(list.Submit(new AccessRequest("k5", "", ConversationId.Channel("B", 1), DateTime.UtcNow)));
        }
    }

    [Fact]
    public async Task Deny_IsVisibleToTheRequester_UntilItAsksAgain()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var alice = TestIdentity.Create();
        var user = await relay.WebAsync(alice);
        var boss = await relay.WebAsync(admin);
        await user.AskAsync(SetOf(Hiking));
        await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Alice" });

        var list = await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminList });
        var info = Assert.Single(list.Admin!.Requests!);
        Assert.Equal(alice.PublicKeyBase64, info.Key);
        Assert.Equal(KeyText.Node(alice.Node), info.Node);
        Assert.Equal("Alice", info.Label);
        Assert.Equal(Hiking, info.Conversation);

        Assert.Null((await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminDeny, Key = alice.PublicKeyBase64 })).Error);
        await user.WaitForAsync(r => r.Op == RelayOps.Status && r.Status?.Request == RelayRequestStates.Denied); // pushed to the watcher
        Assert.Empty((await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminList })).Admin!.Requests!);
        Assert.Equal(RelayRequestStates.Denied, (await user.AskAsync(SetOf(Hiking))).Statuses!.Single().Request);

        var again = await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking });
        Assert.Equal(RelayRequestStates.Pending, again.Status!.Request);
        Assert.Equal(RelayErrors.BadRequest, (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminDeny, Key = "nope" })).Error);
    }

    [Fact]
    public async Task AutoApprove_ApprovesAtOnce_WithTheLease_TheRequesterStaysConnected_AndMayLeaseAtOnce()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false, history: new HistoryOptions { AutoApproveAccessRequests = true });
        var alice = TestIdentity.Create();
        var user = await relay.WebAsync(alice);
        var quiet = await relay.WebAsync(alice); // a second open session of the same key
        Assert.Equal(RelayAccess.Anonymous, TestRelayClients.Property(user.Ack, RelayProtocol.AccessProperty));

        var answer = await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Alice" });
        Assert.Null(answer.Error);
        Assert.True(answer.Status!.Mine); // our own lease: what tells the client it is approved now
        Assert.True(answer.Status.Stored);
        Assert.Null(answer.Status.Request); // never pending
        await WaitUntilAsync(() => !quiet.Client.IsConnected, "the key's other sessions are disconnected, to reconnect approved");

        var entry = Assert.Single(relay.State.Approved);
        Assert.Equal((alice.PublicKeyBase64, "Alice", HistoryOptions.AutoApprover), (entry.Key, entry.Label, entry.By));
        Assert.True(relay.State.HasLease(ConversationId.Channel("Hiking", 61), alice.PublicKeyBase64));
        Assert.Empty(relay.Handler.Requests.List());

        // The asking session stays: it may lease right away (access is checked per request).
        Assert.True(user.Client.IsConnected);
        Assert.Null((await user.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Camping })).Error);
        Assert.Equal([Hiking, Camping], (await user.AskAsync(new RelayRequest { Op = RelayOps.LeaseList })).Leases!);

        var back = await relay.WebAsync(alice);
        Assert.Equal(RelayAccess.Approved, TestRelayClients.Property(back.Ack, RelayProtocol.AccessProperty));
    }

    [Fact]
    public async Task AutoApprove_TheAnswerIsNotLost_OnABusyLink()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false, history: new HistoryOptions { AutoApproveAccessRequests = true });
        var alice = TestIdentity.Create();
        var user = await relay.WebAsync(alice);
        // A busy link: the session's queue already holds over a MB when the answer is queued behind it. Ending the session
        // after queuing (or even after writing) the answer can lose it, so the asking session must stay.
        var session = (await relay.Server.GetSessionsAsync()).Single(x => x.Id == user.Client.Options.ClientId);
        var filler = new MqttApplicationMessageBuilder().WithTopic("msh/test/filler").WithPayload(new byte[32 * 1024]).Build();
        for (var i = 0; i < 40; i++) Assert.True(session.TryEnqueueApplicationMessage(filler, out _));

        var answer = await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Alice" });

        Assert.Null(answer.Error);
        Assert.True(answer.Status!.Mine);
        Assert.Equal(40, user.Snapshot().Count(r => r.Topic == "msh/test/filler"));
        Assert.True(user.Client.IsConnected);
    }

    [Fact]
    public async Task AutoApprove_StillRefusesBadRequests_AndSomeoneElsesDm()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false, history: new HistoryOptions { AutoApproveAccessRequests = true });
        var alice = TestIdentity.Create();
        var user = await relay.WebAsync(alice);

        Assert.Equal(RelayErrors.BadRequest, (await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = "junk" })).Error);
        Assert.Equal(RelayErrors.BadRequest, (await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = ConversationId.Direct(0x200, 0x300).ToString() })).Error);
        Assert.Empty(relay.State.Approved);
        Assert.True(user.Client.IsConnected);
    }

    [Fact]
    public void AutoApprove_IsOffByDefault()
        => Assert.False(new HistoryOptions().AutoApproveAccessRequests);

    [Fact]
    public async Task Approve_CreatesApprovalAndLease_DisconnectsTheRequester_WhoReconnectsApproved()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var alice = TestIdentity.Create();
        var user = await relay.WebAsync(alice);
        var boss = await relay.WebAsync(admin);
        Assert.Equal(RelayAccess.Anonymous, TestRelayClients.Property(user.Ack, RelayProtocol.AccessProperty));
        await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Alice" });
        var quiet = await relay.WebAsync(alice); // a second open session of the same key that never sent a request

        var answer = await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminApprove, Key = alice.PublicKeyBase64 });
        Assert.Null(answer.Error);
        Assert.Equal(Hiking, answer.Status!.Conversation);
        await WaitUntilAsync(() => !user.Client.IsConnected && !quiet.Client.IsConnected, "the requester's sessions are disconnected");
        Assert.True(boss.Client.IsConnected);

        var entry = Assert.Single(relay.State.Approved);
        Assert.Equal((KeyText.Node(alice.Node), "Alice", KeyText.Node(admin.Node)), (entry.Node, entry.Label, entry.By));
        Assert.True(relay.State.HasLease(ConversationId.Channel("Hiking", 61), alice.PublicKeyBase64));
        Assert.Empty(relay.Handler.Requests.List());

        var back = await relay.WebAsync(alice);
        Assert.Equal(RelayAccess.Approved, TestRelayClients.Property(back.Ack, RelayProtocol.AccessProperty));
        Assert.Equal([Hiking], (await back.AskAsync(new RelayRequest { Op = RelayOps.LeaseList })).Leases!);

        var overview = (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminList })).Admin!;
        var approved = Assert.Single(overview.Approved!);
        Assert.Equal(1, approved.Leases);
        Assert.Equal(Hiking, Assert.Single(overview.Leases!).Conversation);
        Assert.Equal(RelayErrors.BadRequest, (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminApprove, Key = alice.PublicKeyBase64 })).Error); // no request any more
    }

    [Fact]
    public async Task Keep_DropsPendingRequestsForThatChannel_AndPushesTheNewStatus()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var a = await relay.WebAsync(); var b = await relay.WebAsync();
        var boss = await relay.WebAsync(admin);
        await a.AskAsync(SetOf(Hiking));
        await a.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "a" });
        await b.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Camping, Label = "b" });

        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = Hiking });
        var push = await a.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Kept);
        Assert.Null(push.Status!.Request);
        Assert.Equal(ConversationId.Channel("Camping", 7), Assert.Single(relay.Handler.Requests.List()).Conversation); // other channels untouched
        Assert.Equal(RelayRequestStates.Pending, (await b.AskAsync(SetOf(Camping))).Statuses!.Single().Request);
    }

    [Fact]
    public async Task Revoke_RemovesApprovalAndLeases_PurgesOrphans_AndDisconnects()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        var carol = TestIdentity.Create(); Approve(relay, carol);
        var user = await relay.WebAsync(alice);
        var boss = await relay.WebAsync(admin);
        await user.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        await user.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Camping });
        relay.State.AddLease(ConversationId.Channel("Camping", 7), carol.PublicKeyBase64); // Camping stays stored through Carol
        await relay.PublishAsync(user, 5, 1, "Hiking", 61);
        await relay.PublishAsync(user, 5, 2, "Camping", 7);
        Assert.Equal(2, relay.Store.Overview().TotalPackets);

        var answer = await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminRevoke, Key = alice.PublicKeyBase64 });
        Assert.Equal(2, answer.Count);
        await WaitUntilAsync(() => !user.Client.IsConnected, "the revoked session is disconnected");

        Assert.False(relay.State.IsApproved(alice.PublicKeyBase64));
        Assert.Equal(0, relay.State.LeaseCount(alice.PublicKeyBase64));
        var usage = relay.Store.Overview().Usage.Single();
        Assert.Equal(Camping, usage.Conversation); // Hiking purged, Camping still leased by Carol
        Assert.Equal(RelayAccess.Anonymous, TestRelayClients.Property((await relay.WebAsync(alice)).Ack, RelayProtocol.AccessProperty));
        Assert.Equal(RelayErrors.BadRequest, (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminRevoke, Key = alice.PublicKeyBase64 })).Error);
    }

    [Fact]
    public async Task ClearLease_AndClearRequests()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var alice = TestIdentity.Create(); var carol = TestIdentity.Create();
        Approve(relay, alice); Approve(relay, carol);
        var a = await relay.WebAsync(alice); var c = await relay.WebAsync(carol); var boss = await relay.WebAsync(admin);
        await a.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        await c.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        await relay.PublishAsync(a, 5, 1, "Hiking", 61);

        Assert.Equal(1, (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminClearLease, Conversation = Hiking, Key = alice.PublicKeyBase64 })).Count);
        Assert.Equal(1, relay.Store.Overview().TotalPackets); // Carol still keeps it
        Assert.Equal(RelayErrors.BadRequest, (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminClearLease, Conversation = Hiking, Key = "bad" })).Error);
        Assert.Equal(1, (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminClearLease, Conversation = Hiking })).Count); // all that remain
        Assert.Equal(0, relay.Store.Overview().TotalPackets);
        Assert.True(relay.State.IsApproved(alice.PublicKeyBase64)); // clearing leases never revokes

        var x = await relay.WebAsync(); var y = await relay.WebAsync();
        await x.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "x" });
        await y.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "y" });
        Assert.Equal(2, (await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminClearRequests })).Count);
        Assert.Empty(relay.Handler.Requests.List());
    }

    [Fact]
    public async Task AdminOps_AreForbiddenForApprovedAndAnonymous()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        foreach (var web in new[] { await relay.WebAsync(alice), await relay.WebAsync() })
            foreach (var op in new[] { RelayOps.AdminApprove, RelayOps.AdminDeny, RelayOps.AdminRevoke, RelayOps.AdminClearLease, RelayOps.AdminClearRequests, RelayOps.AdminList })
                Assert.Equal(RelayErrors.Forbidden, (await web.AskAsync(new RelayRequest { Op = op, Key = alice.PublicKeyBase64, Conversation = Hiking })).Error);
    }

    // ---- Summary, status and trust ----

    [Fact]
    public async Task SyncSet_ForApproved_IncludesStoredDirectMessagesWithOwnNode()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        var friend = TestIdentity.Create(); Approve(relay, friend);
        var web = await relay.WebAsync(alice);
        var fr = await relay.WebAsync(friend);
        var dm = ConversationId.Direct(alice.Node, friend.Node);
        await fr.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = dm.ToString() }); // the friend keeps it, not Alice
        await SendDmAsync(relay, fr, friend.Node, alice.Node, 9);
        relay.State.AddLease(ConversationId.Direct(friend.Node, 0x300), friend.PublicKeyBase64); // not Alice's

        var summary = await web.AskAsync(SetOf(Hiking)); // the set names Hiking; the relay adds the stored DM
        Assert.Equal([Hiking, dm.ToString()], summary.Statuses!.Select(s => s.Conversation).ToArray());
        var extra = summary.Statuses![1];
        Assert.True(extra.Stored);
        Assert.False(extra.Mine);

        var anon = await relay.WebAsync(TestIdentity.Create().Impersonating(alice)); // claims Alice's key (and so her node) but cannot prove it: nothing extra
        Assert.Single((await anon.AskAsync(SetOf(Hiking))).Statuses!);
    }

    [Fact]
    public async Task Status_IsPerIdentity_AndPushedToEachWatcherForItself()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); var bob = TestIdentity.Create();
        Approve(relay, alice); Approve(relay, bob);
        var a = await relay.WebAsync(alice); var b = await relay.WebAsync(bob); var anon = await relay.WebAsync();
        foreach (var p in new[] { a, b, anon }) await p.AskAsync(SetOf(Hiking));

        await a.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        var forA = await a.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        var forB = await b.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        var forAnon = await anon.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        Assert.True(forA.Status!.Mine);
        Assert.False(forB.Status!.Mine);
        Assert.False(forAnon.Status!.Mine);

        await b.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        await b.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Mine);

        await a.AskAsync(new RelayRequest { Op = RelayOps.LeaseRemove, Conversation = Hiking });
        await a.WaitForAsync(r => r.Op == RelayOps.Status && !r.Status!.Mine && r.Status.Stored); // still stored through Bob
        Assert.True((await b.AskAsync(SetOf(Hiking))).Statuses!.Single().Mine);
    }

    [Fact]
    public async Task SyncSet_PushesStatusPerIdentity_OnLeaseAndRequestChanges()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        var bob = TestIdentity.Create(); Approve(relay, bob);
        var a = await relay.WebAsync(alice); var b = await relay.WebAsync(bob); var anon = await relay.WebAsync();
        var boss = await relay.WebAsync(admin);
        var set = new RelayRequest { Op = RelayOps.SyncSet, Sync = [new SyncConversation(Hiking, true)] };
        foreach (var p in new[] { a, b, anon }) await p.AskAsync(set);

        await a.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        var forA = await a.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        var forB = await b.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        await anon.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        Assert.True(forA.Status!.Mine);
        Assert.False(forB.Status!.Mine); // each session's push is computed for its own identity

        await b.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        await b.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Mine);
        await a.AskAsync(new RelayRequest { Op = RelayOps.LeaseRemove, Conversation = Hiking });
        await a.WaitForAsync(r => r.Op == RelayOps.Status && !r.Status!.Mine && r.Status.Stored); // still stored through Bob

        // An access request is pushed to its own asker only (the others cannot see it), and so is the denial.
        await anon.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Anon" });
        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminDeny, Key = anon.Identity!.PublicKeyBase64 });
        var denied = await anon.WaitForAsync(r => r.Op == RelayOps.Status && r.Status?.Request == RelayRequestStates.Denied);
        Assert.Equal(Hiking, denied.Status!.Conversation);
        Assert.DoesNotContain(a.Responses().Select(r => r.Response!), r => r.Status?.Request is not null);
    }

    [Fact]
    public async Task ApprovedPackets_FromOwnNode_AreTrusted_OthersAreNot()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); Approve(relay, alice);
        var web = await relay.WebAsync(alice);
        var stranger = TestIdentity.Create();
        var anon = await relay.WebAsync(stranger);
        await web.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = Hiking });
        await relay.PublishAsync(web, alice.Node, 1, "Hiking", 61);     // own node: trusted
        await relay.PublishAsync(web, 0x999, 2, "Hiking", 61);          // someone else's node: untrusted
        await relay.PublishAsync(anon, stranger.Node, 3, "Hiking", 61); // anonymous: untrusted
        var usage = relay.Store.Overview().Usage.Single();
        Assert.Equal(3, usage.Packets);
        Assert.Equal(2, usage.Untrusted);
    }

    [Fact]
    public async Task ApprovalAndLeases_SurviveARestart_ThroughLeasesJson()
    {
        var admin = NewAdmin();
        await using var relay = await TestRelay.StartAsync(admin: AdminOptions(admin), keepFast: false);
        var alice = TestIdentity.Create();
        var user = await relay.WebAsync(alice);
        var boss = await relay.WebAsync(admin);
        await user.AskAsync(new RelayRequest { Op = RelayOps.AccessRequest, Conversation = Hiking, Label = "Alice" });
        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminApprove, Key = alice.PublicKeyBase64 });
        var back = await relay.WebAsync(alice);
        await back.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = ConversationId.Direct(alice.Node, 0x11223344).ToString() });

        var reloaded = new RelayStateStore(relay.StatePath, NullLogger<RelayStateStore>.Instance);
        Assert.True(reloaded.IsApproved(alice.PublicKeyBase64));
        Assert.Equal(2, reloaded.LeaseCount(alice.PublicKeyBase64));
        var store = new ConversationStore(Microsoft.Extensions.Options.Options.Create(new HistoryOptions()), reloaded);
        Assert.True(store.Add(TestRelay.TopicOf("Hiking"), HistoryEnvelope.Build(1, 1, "Hiking", 61), true)); // stored again after a restart
    }
}
