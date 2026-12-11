using MQTTnet;
using MQTTnet.Protocol;
using RelayMessenger.Shared;
using Xunit;
using RelayMessenger.Server.Broker;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.UnitTests;

/// <summary>
/// <c>history.set</c> and <c>history.stream</c> over a real broker and real MQTT clients (docs/history-sync-plan.md section 5):
/// the statuses and their pushes, the stream's markers, order and properties, the acknowledgment window and the guard.
/// The relay-side engine itself is covered by <see cref="HistoryStreamerTests"/>; the radio-safety checks by
/// <see cref="ReplayEndToEndTests"/>.
/// </summary>
public class HistorySyncEndToEndTests
{
    private static string Fast => TestRelay.Fast.ToString();
    private static string Hiking => ConversationId.Channel("Hiking", 61).ToString();
    private static string Camping => ConversationId.Channel("Camping", 7).ToString();

    private static RelayRequest Set(params SyncConversation[] conversations) => new() { Op = RelayOps.SyncSet, Sync = conversations };
    private static SyncConversation Load(string id, long? fromMs = null) => new(id, true, fromMs);

    private static RelayRequest StreamOf(string stream, params HoleSpec[] holes) => new() { Op = RelayOps.Stream, Stream = stream, Holes = holes };
    private static HoleSpec Hole(string id, long after, long? before, params string[] conversations) => new(id, after, before, conversations);

    private static Task<RelayResponse> DoneAsync(Probe p, string stream, string hole)
        => p.WaitForAsync(r => r.Op == RelayOps.Stream && r.Marker is { Done: true } m && m.Stream == stream && m.Hole == hole);

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), what);
    }

    /// <summary>Stores a packet with the next relay time, without publishing it (the clock is manual, so stamps are explicit).</summary>
    private static long Store(TestRelay relay, uint node, uint id, string channel = "LongFast", byte hash = 8)
    {
        var at = relay.Store.NextStamp();
        Assert.True(relay.Store.Add(TestRelay.TopicOf(channel), HistoryEnvelope.Build(node, id, channel, hash), true, at));
        return RelayWire.ToUnixMs(at);
    }

    private static Task SendDmAsync(Probe from, uint fromNode, uint toNode, uint id)
        => from.Client.PublishBinaryAsync(TestRelay.TopicOf("PKI"), HistoryEnvelope.Build(fromNode, id, "PKI", 0, toNode), MqttQualityOfServiceLevel.AtLeastOnce);

    // ---- history.set ----

    [Fact]
    public async Task Set_AnswersAStatusForEveryConversation_IncludingOnesThatLoadIsOffFor()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        for (uint i = 1; i <= 3; i++) await relay.PublishAsync(publisher, 100 + i, i);
        var web = await relay.WebAsync();

        var answer = await web.AskAsync(Set(Load(Fast), new SyncConversation("ch:9:Other", false), Load(Fast, 5))); // the repeat is ignored
        Assert.Null(answer.Error);
        Assert.Equal([Fast, "ch:9:Other"], answer.Statuses!.Select(s => s.Conversation).ToArray());
        Assert.True(answer.Statuses![0].Stored && answer.Statuses[0].Kept);
        Assert.False(answer.Statuses[1].Stored);
    }

    [Fact]
    public async Task Set_IsRefusedWhole_OnlyForTooManyConversations_OrNoSetAtAll()
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        var many = Enumerable.Range(0, RelayProtocol.MaxSyncConversations + 1).Select(i => Load(ConversationId.Channel("C" + i, 1).ToString())).ToArray();
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(Set(many))).Error);
        Assert.Null((await web.AskAsync(Set(many.Take(RelayProtocol.MaxSyncConversations).ToArray()))).Error); // exactly the maximum is fine
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.SyncSet })).Error); // no set at all
    }

    [Fact]
    public async Task Set_SkipsInvalidEntries_AndKeepsTheValidOnes_SoAStaleDmCannotCutOffAllHistory()
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var publisher = await relay.WebAsync();
        for (uint i = 1; i <= 3; i++) await relay.PublishAsync(publisher, 100 + i, i);
        var web = await relay.WebAsync(me);
        var mine = ConversationId.Direct(me.Node, 0x300).ToString();

        var stale = ConversationId.Direct(0x200, 0x300).ToString(); // a DM that is not mine (e.g. left over from an old key)
        var answer = await web.AskAsync(Set(Load(stale), Load("garbage"), Load(Fast), Load(mine)));
        Assert.Null(answer.Error);
        Assert.Equal([Fast, mine], answer.Statuses!.Select(s => s.Conversation).ToArray()); // the bad ones simply get no status
        Assert.True(answer.Statuses![0].Stored);

        await web.SendAsync(StreamOf("s", Hole("h", 0, null, Fast)));
        await DoneAsync(web, "s", "h");
        Assert.Equal(new uint[] { 103, 102, 101 }, web.Mesh().Select(m => m.From));

        // A skipped DM is not in the set: a hole naming it and a good channel still streams the channel.
        await web.SendAsync(StreamOf("t", Hole("h", 0, null, stale, Fast)));
        await DoneAsync(web, "t", "h");
        Assert.Equal(6, web.Mesh().Length);

        // Claiming a key it cannot prove does not make a DM its own: skipped too.
        var other = TestIdentity.Create();
        var impostor = await relay.WebAsync(TestIdentity.Create().Impersonating(other));
        var forImpostor = await impostor.AskAsync(Set(Load(ConversationId.Direct(other.Node, 0x300).ToString()), Load(Fast)));
        Assert.Equal([Fast], forImpostor.Statuses!.Select(s => s.Conversation).ToArray());
    }

    [Fact]
    public async Task Set_ForAnApprovedIdentity_AddsStoredDirectMessagesWithItsOwnNode()
    {
        await using var relay = await TestRelay.StartAsync(keepFast: false);
        var alice = TestIdentity.Create(); relay.State.AddApproved(alice.PublicKeyBase64, "Alice", "!admin");
        var friend = TestIdentity.Create(); relay.State.AddApproved(friend.PublicKeyBase64, "Friend", "!admin");
        var web = await relay.WebAsync(alice);
        var fr = await relay.WebAsync(friend);
        var dm = ConversationId.Direct(alice.Node, friend.Node);
        await fr.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = dm.ToString() }); // the friend keeps it, not Alice
        await SendDmAsync(fr, friend.Node, alice.Node, 9);
        relay.State.AddLease(ConversationId.Direct(friend.Node, 0x300), friend.PublicKeyBase64); // not Alice's

        var answer = await web.AskAsync(Set(Load(Hiking)));
        Assert.Equal([Hiking, dm.ToString()], answer.Statuses!.Select(s => s.Conversation).ToArray());
        Assert.True(answer.Statuses![1].Stored);
        Assert.False(answer.Statuses[1].Mine);

        // And it streams: a first DM from someone Alice has no thread with must reach her (she puts it in her holes).
        await web.SendAsync(StreamOf("s", Hole("h", 0, null, Hiking, dm.ToString())));
        await DoneAsync(web, "s", "h");
        Assert.Equal(friend.Node, Assert.Single(web.Mesh()).From);

        // Unless she named it with loading off.
        await web.AskAsync(Set(Load(Hiking), new SyncConversation(dm.ToString(), false)));
        await web.SendAsync(StreamOf("off", Hole("h", 0, null, Hiking, dm.ToString())));
        await DoneAsync(web, "off", "h");
        Assert.Single(web.Mesh());

        var anon = await relay.WebAsync();
        Assert.Single((await anon.AskAsync(Set(Load(Hiking)))).Statuses!); // nothing extra without approval
    }

    [Fact]
    public async Task Set_PushesStatus_WhenKeepOrLeaseOrPurgeChange_ButNeverPerStoredPacket_OrForOtherConversations()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] });
        var boss = await relay.WebAsync(admin);
        var watcher = await relay.WebAsync();
        await watcher.SubscribeAsync();
        var publisher = await relay.WebAsync();

        await watcher.AskAsync(Set(Load(Hiking), Load(Fast)));
        var before = watcher.Responses().Length;

        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = Hiking });
        var kept = await watcher.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Conversation == Hiking && r.Status.Kept);
        Assert.Null(kept.Id);
        Assert.True(kept.Status!.Stored);

        await relay.PublishAsync(publisher, 7, 1); // a stored packet is not a push
        await relay.PublishAsync(publisher, 7, 2);

        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminPurge, Conversation = Fast });
        await watcher.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Conversation == Fast);

        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminUnkeep, Conversation = Hiking });
        await watcher.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Conversation == Hiking && !r.Status.Stored);

        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = Camping }); // not in the set
        await relay.SentinelAsync(publisher, watcher);
        var pushes = watcher.Responses().Skip(before).Select(r => r.Response!).ToArray();
        Assert.All(pushes, p => Assert.Equal(RelayOps.Status, p.Op));
        Assert.Equal([Hiking, Fast, Hiking], pushes.Select(p => p.Status!.Conversation).ToArray()); // keep, purge, unkeep; no packet, no Camping
    }

    [Fact]
    public async Task Set_ReplacesThePreviousSet_ForPushes()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] }, keepFast: false);
        var boss = await relay.WebAsync(admin);
        var web = await relay.WebAsync();
        await web.AskAsync(Set(Load(Hiking)));
        await web.AskAsync(Set(Load(Camping))); // Hiking is gone from the set

        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = Hiking });
        await boss.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = Camping });
        var push = await web.WaitForAsync(r => r.Op == RelayOps.Status);
        Assert.Equal(Camping, push.Status!.Conversation);
        Assert.Equal(3, web.Responses().Length); // the two set answers and that one push
    }

    // ---- history.stream ----

    [Fact]
    public async Task Stream_SendsAStartMarker_ThePacketsNewestFirstAsQos1_ThenDone()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        var times = new List<long>();
        for (uint i = 1; i <= 5; i++) { await relay.PublishAsync(publisher, 100 + i, i); times.Add(RelayWire.ToUnixMs(relay.Store.NowUtc)); }
        var web = await relay.WebAsync();

        // Sent back to back, without waiting for the set's answer: the relay handles them in the order sent.
        await web.SendAsync(Set(Load(Fast)) with { Id = "set" });
        await web.SendAsync(StreamOf("s1", Hole("h1", 0, null, Fast)));
        await DoneAsync(web, "s1", "h1");

        var log = web.Snapshot();
        Assert.Equal(8, log.Length); // the set's answer, the start marker, five packets and the done marker, in this order
        Assert.Equal(RelayOps.SyncSet, log[0].Response!.Op);
        Assert.Equal(new StreamMarker("s1", "h1", AsOfMs: RelayWire.ToUnixMs(relay.Store.NowUtc)), log[1].Response!.Marker);
        Assert.All(log.Skip(2).Take(5), m => Assert.StartsWith("msh/", m.Topic));
        Assert.Equal(new StreamMarker("s1", "h1", Done: true), log[7].Response!.Marker);

        var packets = web.Mesh();
        Assert.Equal(new uint[] { 105, 104, 103, 102, 101 }, packets.Select(m => m.From)); // newest first
        Assert.Equal(times.AsEnumerable().Reverse().Select(t => t.ToString()), packets.Select(m => m.RelayTime));
        Assert.All(packets, m =>
        {
            Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, m.Qos);
            Assert.Equal("1", m.Replay);
            Assert.Equal("s1:h1", m.Hole);
            Assert.Equal(TestRelay.TopicOf(), m.Topic); // on the original topic
        });
    }

    [Fact]
    public async Task Stream_RespectsAfterBefore_AndEachConversationsOwnFromMs()
    {
        await using var relay = await TestRelay.StartAsync();
        relay.State.AddKept(ConversationId.Channel("Hiking", 61), "!admin");
        var publisher = await relay.WebAsync();
        var fast = new List<long>(); var hiking = new List<long>();
        for (uint i = 1; i <= 4; i++) { await relay.PublishAsync(publisher, 100 + i, i); fast.Add(RelayWire.ToUnixMs(relay.Store.NowUtc)); }
        for (uint i = 1; i <= 4; i++) { await relay.PublishAsync(publisher, 200 + i, 10 + i, "Hiking", 61); hiking.Add(RelayWire.ToUnixMs(relay.Store.NowUtc)); }
        var web = await relay.WebAsync();
        await web.AskAsync(Set(Load(Fast, fast[1]), Load(Hiking))); // LongFast: nothing at or before its second packet

        await web.SendAsync(StreamOf("s", Hole("h", hiking[0], hiking[2], Fast, Hiking)));
        await DoneAsync(web, "s", "h");

        // After hiking[0] (exclusive), up to hiking[2] (inclusive): Hiking 202 and 203; LongFast has nothing in that range.
        Assert.Equal(new uint[] { 203, 202 }, web.Mesh().Select(m => m.From));

        await web.SendAsync(StreamOf("t", Hole("h", 0, null, Fast)));
        await DoneAsync(web, "t", "h");
        Assert.Equal(new uint[] { 104, 103 }, web.Mesh().Skip(2).Select(m => m.From)); // the set's fromMs cuts off 101 and 102
    }

    [Fact]
    public async Task Stream_IgnoresConversationsNotLoaded_AndAnEmptiedHoleIsAnsweredAsAnEmptyHole()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        await relay.PublishAsync(publisher, 7, 1);
        var web = await relay.WebAsync();
        await web.AskAsync(Set(new SyncConversation(Fast, false))); // known, but loading is off

        await web.SendAsync(StreamOf("s", Hole("h", 0, null, Fast)));
        await DoneAsync(web, "s", "h");
        Assert.Equal(new StreamMarker("s", "h", AsOfMs: RelayWire.ToUnixMs(relay.Store.NowUtc)), web.Markers()[0]);
        Assert.DoesNotContain(web.Markers(), m => m.Ended is not null);
        Assert.Empty(web.Mesh());

        var fresh = await relay.WebAsync();
        await fresh.SendAsync(StreamOf("t", Hole("h", 0, null, Fast))); // a session that never sent a set
        await DoneAsync(fresh, "t", "h");
        Assert.Empty(fresh.Mesh());

        // Structural errors are still refused.
        await fresh.SendAsync(StreamOf("u", Hole("h", 10, 5, Fast)));
        await fresh.WaitForAsync(r => r.Op == RelayOps.Stream && r.Marker is { Stream: "u", Ended: StreamEnds.BadRequest });
    }

    [Fact]
    public async Task Stream_ANewRequestReplacesTheRunningStream_AndAnEmptyOneStopsIt()
    {
        await using var relay = await TestRelay.StartAsync();
        for (uint i = 1; i <= 400; i++) Store(relay, i, i);
        var web = await relay.WebAsync();
        await web.AskAsync(Set(Load(Fast)));
        web.AutoAck = false; // the first stream cannot finish: it waits for acknowledgments

        await web.SendAsync(StreamOf("a", Hole("h", 0, null, Fast)));
        await WaitUntilAsync(() => web.Unacked == RelayProtocol.HistoryWindow, "the window to fill");
        await web.SendAsync(StreamOf("b", Hole("h", 0, null, Fast)));
        await web.WaitForAsync(r => r.Op == RelayOps.Stream && r.Marker is { Stream: "a", Ended: StreamEnds.Replaced });
        await web.SendAsync(StreamOf("c"));
        await web.WaitForAsync(r => r.Op == RelayOps.Stream && r.Marker is { Stream: "b", Ended: StreamEnds.Stopped });
        await Task.Delay(100);
        Assert.Equal(RelayProtocol.HistoryWindow, web.Unacked); // the window stays full: the replaced stream's packets count until acknowledged
        Assert.Equal(RelayProtocol.HistoryWindow, web.Mesh().Length);
    }

    [Fact]
    public async Task Stream_NeverHasMoreThanTheWindowUnacknowledged_UntilTheClientAcknowledges()
    {
        await using var relay = await TestRelay.StartAsync();
        const int count = 250;
        for (uint i = 1; i <= count; i++) Store(relay, i, i);
        var web = await relay.WebAsync();
        await web.AskAsync(Set(Load(Fast)));
        web.AutoAck = false; // as the web client does for history: it acknowledges after its router handled the packet

        await web.SendAsync(StreamOf("s", Hole("h", 0, null, Fast)));
        await WaitUntilAsync(() => web.Unacked == RelayProtocol.HistoryWindow, "the window to fill");
        await Task.Delay(300); // nothing more may come while nothing is acknowledged
        Assert.Equal(RelayProtocol.HistoryWindow, web.Mesh().Length);
        Assert.Equal(RelayProtocol.HistoryWindow, web.Unacked);

        // Acknowledging frees room one for one; the hole is done only once the client has acknowledged all of it.
        Assert.Equal(10, await web.AckAsync(10));
        await WaitUntilAsync(() => web.Mesh().Length == RelayProtocol.HistoryWindow + 10, "ten more to arrive");
        await Task.Delay(100);
        Assert.Equal(RelayProtocol.HistoryWindow + 10, web.Mesh().Length);

        for (var i = 0; i < 500 && !web.Markers().Any(m => m.Done); i++)
        {
            await web.AckAsync();
            await Task.Delay(10);
        }
        Assert.Contains(web.Markers(), m => m.Done);
        Assert.True(web.MaxUnacked <= RelayProtocol.HistoryWindow, $"{web.MaxUnacked} unacknowledged at once");
        Assert.Equal(Enumerable.Range(1, count).Reverse().Select(i => (uint)i), web.Mesh().Select(m => m.From)); // all of them, newest first, once
    }

    [Fact]
    public async Task Stream_LiveTrafficKeepsFlowing_WhileAHoleWaitsForAcknowledgments()
    {
        await using var relay = await TestRelay.StartAsync();
        for (uint i = 1; i <= 300; i++) Store(relay, i, i);
        var publisher = await relay.WebAsync();
        var web = await relay.WebAsync();
        await web.SubscribeAsync();
        await web.AskAsync(Set(Load(Fast)));
        web.AutoAck = false;
        await web.SendAsync(StreamOf("s", Hole("h", 0, null, Fast)));
        await WaitUntilAsync(() => web.Unacked == RelayProtocol.HistoryWindow, "the window to fill");

        await relay.PublishAsync(publisher, 9999, 9999); // live, QoS 0 for the subscriber: never held up by the history behind it
        await WaitUntilAsync(() => web.Mesh().Any(m => m.From == 9999), "the live packet");
        Assert.Null(web.Mesh().Single(m => m.From == 9999).Replay);
    }

    [Fact]
    public async Task Stream_Guard_DisconnectsWith0x97_WhenAClientKeepsReStreamingTheWholeStore()
    {
        await using var relay = await TestRelay.StartAsync();
        const int stored = 200;
        for (uint i = 1; i <= stored; i++) Store(relay, i, i);
        var disconnected = new TaskCompletionSource<MqttClientDisconnectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var web = await relay.WebAsync(beforeConnect: c => c.DisconnectedAsync += e => { disconnected.TrySetResult(e); return Task.CompletedTask; });
        await web.AskAsync(Set(Load(Fast)));

        // Honest bound: 3 x stored + 100 per request. Each full pass sends 200, so the seventh pass goes over.
        var passes = 0;
        for (; passes < 12 && !disconnected.Task.IsCompleted; passes++)
        {
            var stream = "s" + passes;
            await web.SendAsync(StreamOf(stream, Hole("h", 0, null, Fast)));
            var finished = await Task.WhenAny(disconnected.Task, DoneAsync(web, stream, "h"));
            if (finished == disconnected.Task) break;
        }

        var ended = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(ended.Reason == MqttClientDisconnectReason.QuotaExceeded, $"passes={passes} sent={web.Mesh().Length} reason={ended.Reason} str={ended.ReasonString} ex={ended.Exception}");
        Assert.False(web.Client.IsConnected);
        Assert.InRange(passes, 4, 8);
        Assert.InRange(web.Mesh().Length, 3 * stored, 3 * stored + 100 * (passes + 1)); // never more than the quota
    }

    [Fact]
    public async Task Stream_Guard_DoesNotTrip_ForAnHonestClientThatSwitchesStreamsOften()
    {
        await using var relay = await TestRelay.StartAsync();
        for (uint i = 1; i <= 10; i++) Store(relay, i, i); // a small store: the per-request allowance carries it
        var web = await relay.WebAsync();
        await web.AskAsync(Set(Load(Fast)));

        for (var n = 0; n < 40; n++)
        {
            await web.SendAsync(StreamOf("s" + n, Hole("h", 0, null, Fast)));
            await DoneAsync(web, "s" + n, "h");
        }
        Assert.True(web.Client.IsConnected);
        Assert.Equal(400, web.Mesh().Length);
    }

    [Fact]
    public async Task Stream_ASessionThatGoesAwayMidStream_LeavesTheRelayWorking()
    {
        await using var relay = await TestRelay.StartAsync();
        for (uint i = 1; i <= 300; i++) Store(relay, i, i);
        var gone = await relay.WebAsync();
        await gone.AskAsync(Set(Load(Fast)));
        gone.AutoAck = false;
        await gone.SendAsync(StreamOf("s", Hole("h", 0, null, Fast)));
        await WaitUntilAsync(() => gone.Unacked == RelayProtocol.HistoryWindow, "the window to fill");
        await gone.Client.DisconnectAsync();

        var web = await relay.WebAsync();
        await web.AskAsync(Set(Load(Fast)));
        await web.SendAsync(StreamOf("s", Hole("h", 0, null, Fast)));
        await DoneAsync(web, "s", "h");
        Assert.Equal(300, web.Mesh().Length);
    }
}
