using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>An in-memory <see cref="IMessageStore"/> (the IndexedDB module is JavaScript).</summary>
internal sealed class FakeMessageStore : IMessageStore
{
    public Dictionary<MessageKey, StoredMessage> Rows { get; } = new();
    public int Writes;
    public bool FailWrites;
    public Func<Task>? Hidden;

    public Task<IReadOnlyList<StoredMessage>> GetAllAsync() => Task.FromResult<IReadOnlyList<StoredMessage>>(Rows.Values.ToList());

    public Task WriteAsync(IReadOnlyList<StoredMessage> put, IReadOnlyList<MessageKey> remove)
    {
        Writes++;
        if (FailWrites) throw new InvalidOperationException("quota");
        foreach (var p in put) Rows[p.Key] = p;
        foreach (var k in remove) Rows.Remove(k);
        return Task.CompletedTask;
    }

    public Task ClearAsync() { Rows.Clear(); return Task.CompletedTask; }

    public Task OnPageHiddenAsync(Func<Task> flush) { Hidden = flush; return Task.CompletedTask; }
}

public class MessageTombstonesTests
{
    private static ChatMessage Msg(uint from, uint id, DateTime ts, string? channel = "LongFast", bool direct = false, bool outgoing = false, uint to = 0)
        => new(id, from, to, "n", "t", channel, direct, outgoing, ts);

    [Fact]
    public void DeletedMessage_IsHidden_LiveOrReplayed()
    {
        var t = new MessageTombstones();
        t.AddMessages([(1u, 10u)]);
        Assert.True(t.IsHidden(Msg(1, 10, DateTime.UtcNow), replayed: false));
        Assert.True(t.IsHidden(Msg(1, 10, DateTime.UtcNow), replayed: true));
        Assert.False(t.IsHidden(Msg(1, 11, DateTime.UtcNow), replayed: false));
        Assert.False(t.IsHidden(Msg(2, 10, DateTime.UtcNow), replayed: false));
    }

    [Fact]
    public void DeletedUpTo_DropsOlderHistory_ButNotLiveTrafficOrOtherConversations()
    {
        var t = new MessageTombstones();
        var now = DateTime.UtcNow;
        t.DeleteConversation(ConversationKey.ForChannel("LongFast"), now);
        Assert.True(t.IsHidden(Msg(1, 1, now.AddMinutes(-5)), replayed: true));
        Assert.False(t.IsHidden(Msg(1, 2, now.AddMinutes(-5)), replayed: false)); // live: never dropped by time
        Assert.False(t.IsHidden(Msg(1, 3, now.AddMinutes(1)), replayed: true));   // newer than the deletion
        Assert.False(t.IsHidden(Msg(1, 4, now.AddMinutes(-5), channel: "Other"), replayed: true));
    }

    [Fact]
    public void DirectConversation_IsKeyedByThePeer_ForSentAndReceived()
    {
        var t = new MessageTombstones();
        var now = DateTime.UtcNow;
        t.DeleteConversation(ConversationKey.ForDirect(7), now);
        Assert.True(t.IsHidden(Msg(7, 1, now.AddMinutes(-1), null, direct: true, to: 99), replayed: true));
        Assert.True(t.IsHidden(Msg(99, 2, now.AddMinutes(-1), null, direct: true, outgoing: true, to: 7), replayed: true));
        Assert.False(t.IsHidden(Msg(8, 3, now.AddMinutes(-1), null, direct: true, to: 99), replayed: true));
        Assert.NotNull(t.DeletedUpTo(ConversationKey.ForDirect(7)));
        Assert.Null(t.DeletedUpTo(ConversationKey.ForDirect(8)));
    }

    [Fact]
    public void DeletedConversation_StaysDeleted_UntilTheRelayStoredSomethingNewer()
    {
        var t = new MessageTombstones();
        var deletedAt = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        var ms = new DateTimeOffset(deletedAt).ToUnixTimeMilliseconds();
        var peer = ConversationKey.ForDirect(7);
        Assert.False(t.StaysDeleted(peer, ms)); // never deleted
        t.DeleteConversation(peer, deletedAt);
        Assert.True(t.StaysDeleted(peer, null));
        Assert.True(t.StaysDeleted(peer, ms));            // only what was deleted
        Assert.False(t.StaysDeleted(peer, ms + 60_000));  // written while we were away: the thread comes back
        Assert.False(t.StaysDeleted(ConversationKey.ForDirect(8), ms));

        t.DeleteAll(deletedAt.AddMinutes(5));               // also covers peers that had no record yet
        Assert.True(t.StaysDeleted(ConversationKey.ForDirect(9), ms + 60_000));
        Assert.False(t.StaysDeleted(ConversationKey.ForDirect(9), ms + 6 * 60_000));
    }

    [Fact]
    public void DeleteAll_CoversEveryConversation()
    {
        var t = new MessageTombstones();
        var now = DateTime.UtcNow;
        t.DeleteAll(now);
        Assert.True(t.IsHidden(Msg(1, 1, now.AddMinutes(-1), "Anything"), replayed: true));
        Assert.True(t.IsHidden(Msg(5, 2, now.AddMinutes(-1), null, direct: true, to: 99), replayed: true));
        Assert.False(t.IsHidden(Msg(1, 3, now.AddMinutes(1), "Anything"), replayed: true));
    }

    [Fact]
    public void Records_AreBounded_OldestGoFirst()
    {
        var t = new MessageTombstones();
        t.AddMessages(Enumerable.Range(0, MessageTombstones.MaxKeys + 10).Select(i => (1u, (uint)i)));
        Assert.False(t.IsHidden(Msg(1, 0, DateTime.UtcNow), replayed: false));
        Assert.True(t.IsHidden(Msg(1, (uint)(MessageTombstones.MaxKeys + 9), DateTime.UtcNow), replayed: false));
        var now = DateTime.UtcNow;
        for (var i = 0; i < MessageTombstones.MaxConversations + 5; i++)
            t.DeleteConversation(ConversationKey.ForChannel("c" + i), now.AddSeconds(i));
        Assert.Null(t.DeletedUpTo(ConversationKey.ForChannel("c0")));
        Assert.NotNull(t.DeletedUpTo(ConversationKey.ForChannel("c" + (MessageTombstones.MaxConversations + 4))));
    }

    [Fact]
    public void RoundTripsThroughItsDto()
    {
        var t = new MessageTombstones();
        var now = DateTime.UtcNow;
        t.AddMessages([(4000000000u, 5u)]);
        t.DeleteConversation(ConversationKey.ForChannel("A"), now);
        var copy = new MessageTombstones();
        copy.Load(System.Text.Json.JsonSerializer.Deserialize<MessageTombstones.Dto>(System.Text.Json.JsonSerializer.Serialize(t.ToDto())));
        Assert.True(copy.IsHidden(Msg(4000000000u, 5, now), replayed: false));
        Assert.True(copy.IsHidden(Msg(1, 1, now.AddMinutes(-1), "A"), replayed: true));
    }

    [Fact]
    public void ConversationIds_RoundTrip()
    {
        Assert.Equal(ConversationKey.ForChannel("Long:Fast"), MessageTombstones.KeyOf(MessageTombstones.ConversationId(ConversationKey.ForChannel("Long:Fast"))));
        Assert.Equal(ConversationKey.ForDirect(42), MessageTombstones.KeyOf("d:42"));
        Assert.Null(MessageTombstones.KeyOf("x:1"));
    }
}

public class MessageArchiveTests
{
    private readonly FakeMessageStore _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Dictionary<string, string> _local = new();

    public MessageArchiveTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).Returns<string>(k => Task.FromResult(_local.GetValueOrDefault(k)));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns<string, string>((k, v) => { _local[k] = v; return Task.CompletedTask; });
    }

    private MessageArchive NewArchive() => new(_store, _storage.Object, NullLogger<MessageArchive>.Instance) { WriteDelay = TimeSpan.FromMilliseconds(5) };

    private static ChatMessage Msg(uint id, DateTime ts, string channel = "LongFast", bool outgoing = false)
        => new(id, outgoing ? 1u : 2u, 0xFFFFFFFF, "Bob", "hi " + id, channel, false, outgoing, ts);

    [Fact]
    public async Task Saved_Flushed_AndLoadedBack()
    {
        var a = NewArchive();
        var ts = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        a.Save(Msg(1, ts), pending: false);
        a.Save(Msg(2, ts.AddMinutes(1), outgoing: true), pending: true);
        await a.FlushAsync();
        Assert.Equal(2, _store.Rows.Count);

        var b = NewArchive();
        var snap = await b.LoadAsync();
        Assert.Equal(new uint[] { 1, 2 }, snap.Messages.Select(m => m.PacketId));
        Assert.Equal(ts, snap.Messages[0].TimestampUtc);
        Assert.Equal("Bob", snap.Messages[0].FromName);
        Assert.Equal(new MessageKey(1, 2), Assert.Single(snap.Unsent));
        Assert.True(b.IsLoaded);
    }

    [Fact]
    public async Task ManyChanges_AreOneWrite()
    {
        var a = NewArchive();
        for (uint i = 0; i < 50; i++) a.Save(Msg(i, DateTime.UtcNow), false);
        await a.FlushAsync();
        Assert.Equal(1, _store.Writes);
    }

    [Fact]
    public async Task Load_KeepsTheNewest500PerConversation_AndDropsTheRestFromTheStore()
    {
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (uint i = 0; i < 520; i++) _store.Rows[new(2, i)] = StoredMessage.Of(Msg(i, ts.AddSeconds(i)), false);
        for (uint i = 0; i < 3; i++) _store.Rows[new(2, 1000 + i)] = StoredMessage.Of(Msg(1000 + i, ts.AddSeconds(i), "Other"), false);
        var a = NewArchive();
        var snap = await a.LoadAsync();
        Assert.Equal(503, snap.Messages.Count);
        Assert.Equal(500, snap.Messages.Count(m => m.Channel == "LongFast"));
        Assert.DoesNotContain(snap.Messages, m => m.Channel == "LongFast" && m.PacketId < 20);
        await a.FlushAsync();
        Assert.Equal(503, _store.Rows.Count);
    }

    [Fact]
    public async Task Load_DropsDeletedMessages()
    {
        var a = NewArchive();
        a.Tombstones.AddMessages([(2u, 5u)]);
        await a.FlushAsync();
        _store.Rows[new(2, 5)] = StoredMessage.Of(Msg(5, DateTime.UtcNow), false);
        _store.Rows[new(2, 6)] = StoredMessage.Of(Msg(6, DateTime.UtcNow), false);

        var b = NewArchive();
        var snap = await b.LoadAsync();
        Assert.Equal(6u, Assert.Single(snap.Messages).PacketId);
        await b.FlushAsync();
        Assert.False(_store.Rows.ContainsKey(new(2, 5)));
    }

    [Fact]
    public async Task AFailedDelete_WipesTheSavedCopy_SoNothingDeletedComesBack()
    {
        var a = NewArchive();
        a.Save(Msg(1, DateTime.UtcNow), false);
        a.Save(Msg(2, DateTime.UtcNow, "Other"), false);
        await a.FlushAsync();
        _store.FailWrites = true;
        a.Remove([Msg(1, DateTime.UtcNow)]);
        await a.FlushAsync();
        Assert.Empty(_store.Rows); // big hammer: the other conversation goes too (best effort)

        _store.FailWrites = false;
        Assert.Empty((await NewArchive().LoadAsync()).Messages);
    }

    [Fact]
    public async Task ReadMarkers_AreSavedAndRestored()
    {
        var a = NewArchive();
        a.SaveReadMarkers(new Dictionary<string, long> { ["c:LongFast"] = 123456 });
        await a.FlushAsync();
        var b = NewArchive();
        await b.LoadAsync();
        Assert.Equal(123456, b.ReadMarkers["c:LongFast"]);
    }

    [Fact]
    public async Task Clear_EmptiesTheStore_ButKeepsTheDeletionRecords()
    {
        var a = NewArchive();
        a.Save(Msg(1, DateTime.UtcNow), false);
        await a.FlushAsync();
        a.Tombstones.DeleteAll(DateTime.UtcNow);
        await a.ClearAsync();
        Assert.Empty(_store.Rows);
        var b = NewArchive();
        await b.LoadAsync();
        Assert.NotNull(b.Tombstones.DeletedUpTo(ConversationKey.ForChannel("LongFast")));
    }

    [Fact]
    public async Task AStoreThatFails_NeverThrows()
    {
        var failing = new Mock<IMessageStore>();
        failing.Setup(s => s.GetAllAsync()).ThrowsAsync(new InvalidOperationException("boom"));
        failing.Setup(s => s.WriteAsync(It.IsAny<IReadOnlyList<StoredMessage>>(), It.IsAny<IReadOnlyList<MessageKey>>())).ThrowsAsync(new InvalidOperationException("boom"));
        var a = new MessageArchive(failing.Object, _storage.Object) { WriteDelay = TimeSpan.FromMilliseconds(5) };
        Assert.Empty((await a.LoadAsync()).Messages);
        a.Save(Msg(1, DateTime.UtcNow), false);
        await a.FlushAsync();
    }
}

public class SavedMessagesFlowTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Dictionary<string, string> _local = new();
    private readonly FakeMessageStore _store = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    public SavedMessagesFlowTests()
    {
        _mqtt.SetupGet(m => m.Region).Returns("US");
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).Returns<string>(k => Task.FromResult(_local.GetValueOrDefault(k)));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns<string, string>((k, v) => { _local[k] = v; return Task.CompletedTask; });
    }

    private sealed record App(MessageRouterService Router, ConversationService Conversations, MessageArchive Archive);

    private async Task<App> StartAsync()
    {
        var archive = new MessageArchive(_store, _storage.Object, NullLogger<MessageArchive>.Instance) { WriteDelay = TimeSpan.FromMilliseconds(5) };
        var identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        var channels = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
        var router = new MessageRouterService(_mqtt.Object, _nodes, identity, channels, NullLogger<MessageRouterService>.Instance,
            new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero), archive) { InboundSlice = TimeSpan.MaxValue };
        var conversations = new ConversationService(router, channels, _nodes, archive);
        await router.StartAsync();
        return new App(router, conversations, archive);
    }

    private void Raise(MeshPublish pub, DateTime? relayTime = null, bool replayed = false)
        => _mqtt.Raise(m => m.RawMessageReceived += null, new object[] { pub.Topic, pub.Payload, relayTime!, replayed });

    private MeshPublish ChannelText(MeshIdentity from, string text)
        => MeshPacketCodec.BuildChannelPacket("US", from, _chan, MeshPacketCodec.TextData(text));

    [Fact]
    public async Task Messages_SurviveARestart_WithReadStateAndNoDuplicates()
    {
        var other = MeshPacketCodecTests.NewIdentity();
        var first = await StartAsync();
        var pub = ChannelText(other, "hello");
        Raise(pub, DateTime.UtcNow.AddMinutes(-3));
        first.Conversations.MarkRead(ConversationKey.ForChannel("LongFast"));
        Raise(ChannelText(other, "unread one"), DateTime.UtcNow.AddMinutes(-1));
        await first.Archive.FlushAsync();

        var second = await StartAsync();
        Assert.Equal(new[] { "hello", "unread one" }, second.Router.Messages.Select(m => m.Text));
        var c = Assert.Single(second.Conversations.GetConversations());
        Assert.Equal(1, c.UnreadCount); // "hello" was read, the other was not
        Assert.EndsWith("unread one", c.Subtitle);

        Raise(pub, DateTime.UtcNow.AddMinutes(-3), replayed: true); // the same packet again from the relay's history
        Assert.Equal(2, second.Router.Messages.Count);
    }

    [Fact]
    public async Task OurOwnMessageStillQueuedAtClose_ComesBackAsNotSent_AndCanBeResent()
    {
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("offline"));
        var first = await StartAsync();
        await first.Router.SendTextAsync("never went out");
        await first.Archive.FlushAsync();
        Assert.True(Assert.Single(_store.Rows.Values).Pending);

        _mqtt.Reset();
        _mqtt.SetupGet(m => m.Region).Returns("US");
        var second = await StartAsync();
        var m = Assert.Single(second.Router.Messages);
        Assert.True(second.Router.IsFailed(m));
        Assert.False(second.Router.IsQueued(m));

        Assert.True(await second.Router.ResendAsync(m));
        await second.Archive.FlushAsync();
        var row = Assert.Single(_store.Rows.Values);
        Assert.NotEqual(m.PacketId, row.Id);
    }

    [Fact]
    public async Task NotSentAfterAReload_ButTheRelayHasIt_IsSent()
    {
        var published = new List<(string Topic, byte[] Payload)>();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], CancellationToken>((t, p, _) => published.Add((t, p)))
            .Returns(Task.CompletedTask);
        var first = await StartAsync();
        await first.Router.SendTextAsync("did go out");
        await Task.Delay(100);
        await first.Archive.FlushAsync();
        // It reached the relay, but the page closed before "sent" was saved.
        var row = Assert.Single(_store.Rows.Values);
        _store.Rows[row.Key] = row with { Pending = true };

        var second = await StartAsync();
        var m = Assert.Single(second.Router.Messages);
        Assert.True(second.Router.IsFailed(m));
        var changed = 0;
        second.Router.OnSendQueueChanged += () => changed++;

        // The relay's history has it.
        foreach (var (topic, payload) in published) _mqtt.Raise(x => x.RawMessageReceived += null, new object[] { topic, payload, DateTime.UtcNow, true });
        Assert.False(second.Router.IsFailed(Assert.Single(second.Router.Messages)));
        Assert.True(changed > 0); // the bubble re-renders
        await second.Archive.FlushAsync();
        Assert.False(Assert.Single(_store.Rows.Values).Pending);
        Assert.False(await second.Router.ResendAsync(m)); // nothing to resend
    }

    [Fact]
    public async Task ASentMessage_IsNoLongerPending()
    {
        var app = await StartAsync();
        await app.Router.SendTextAsync("out it goes");
        await Task.Delay(100);
        await app.Archive.FlushAsync();
        Assert.False(Assert.Single(_store.Rows.Values).Pending);
    }

    [Fact]
    public async Task DeletedConversation_IsGone_AndHistoryDoesNotBringItBack()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var old = ChannelText(other, "old");
        Raise(old, DateTime.UtcNow.AddMinutes(-5));
        Assert.Equal(1, app.Conversations.DeleteConversations([ConversationKey.ForChannel("LongFast")]));
        Assert.Empty(app.Router.Messages);
        Assert.Single(app.Conversations.GetConversations()); // the channel stays, empty

        Raise(old, DateTime.UtcNow.AddMinutes(-5), replayed: true);
        Raise(ChannelText(other, "older"), DateTime.UtcNow.AddMinutes(-9), replayed: true);
        Assert.Empty(app.Router.Messages);

        Raise(ChannelText(other, "fresh"), null, replayed: false);
        Assert.Equal("fresh", Assert.Single(app.Router.Messages).Text);

        await app.Archive.FlushAsync();
        var again = await StartAsync();
        Assert.Equal("fresh", Assert.Single(again.Router.Messages).Text);
    }

    [Fact]
    public async Task DeletedDirectConversation_LeavesTheList()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var me = (await new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance).GetAsync());
        _nodes.UpdateUser(new MeshUser(other.NodeNum, "Bob", "BOB", other.PublicKey, "", DateTime.UtcNow));
        Raise(MeshPacketCodec.BuildPkiPacket("US", other, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("psst")));
        Assert.Equal(2, app.Conversations.GetConversations().Count);
        app.Conversations.DeleteConversations([ConversationKey.ForDirect(other.NodeNum)]);
        Assert.Single(app.Conversations.GetConversations());
        Assert.NotNull(app.Archive.Tombstones.DeletedUpTo(ConversationKey.ForDirect(other.NodeNum)));
    }

    [Fact]
    public async Task DeletedMessage_StaysDeleted_EvenWhenSentAgain()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var a = ChannelText(other, "keep");
        var b = ChannelText(other, "drop");
        Raise(a); Raise(b);
        var drop = app.Router.Messages.Single(m => m.Text == "drop");
        Assert.Equal(1, app.Conversations.DeleteMessages([drop]));
        Raise(b); // the same packet again (another gateway, or history)
        Raise(b, DateTime.UtcNow.AddMinutes(-1), replayed: true);
        Assert.Equal("keep", Assert.Single(app.Router.Messages).Text);
        await app.Archive.FlushAsync();
        Assert.Single(_store.Rows);
    }

    [Fact]
    public async Task DeleteAll_EmptiesEverything_AndOlderHistoryStaysOut()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        Raise(ChannelText(other, "one"));
        Raise(ChannelText(other, "two"));
        Assert.Equal(2, await app.Conversations.DeleteAllAsync());
        Assert.Empty(app.Router.Messages);
        Assert.Empty(_store.Rows);
        Raise(ChannelText(other, "from history"), DateTime.UtcNow.AddMinutes(-2), replayed: true);
        Assert.Empty(app.Router.Messages);
        Assert.Equal(0, app.Conversations.TotalUnread);
    }

    [Fact]
    public async Task EachConversation_KeepsOnlyItsNewest500()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var t0 = DateTime.UtcNow.AddHours(-2);
        for (var i = 0; i < 510; i++) Raise(ChannelText(other, "m" + i), t0.AddSeconds(i));
        var msgs = app.Router.Messages;
        Assert.Equal(500, msgs.Count);
        Assert.Equal("m10", msgs[0].Text);
        Assert.Equal("m509", msgs[^1].Text);
        await app.Archive.FlushAsync();
        Assert.Equal(500, _store.Rows.Count);
    }

    [Fact]
    public async Task RemovingAChannel_DeletesItsSavedMessages()
    {
        var app = await StartAsync();
        Raise(ChannelText(MeshPacketCodecTests.NewIdentity(), "bye"));
        await app.Archive.FlushAsync();
        Assert.Single(_store.Rows);
        Assert.Equal(1, app.Router.RemoveChannelMessages("LongFast"));
        await app.Archive.FlushAsync();
        Assert.Empty(_store.Rows);
    }
}
