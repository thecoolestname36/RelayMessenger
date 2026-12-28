using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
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
    /// <summary>Reading waits for this one, when set: the app is still starting.</summary>
    public TaskCompletionSource? Reading;

    public async Task<IReadOnlyList<StoredMessage>> GetAllAsync()
    {
        if (Reading is { } reading) await reading.Task;
        return Rows.Values.ToList();
    }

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
    public void DeleteConversation_DropsOlderHistory_ButNotLiveTrafficOrOtherConversations()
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
    }

    [Fact]
    public void DeletedConversation_RecordsUpToWhen_PerConversationAndForAll()
    {
        // Streamed history older than this is dropped (replayed packets only), so a deleted DM thread stays away
        // unless someone wrote after the deletion.
        var t = new MessageTombstones();
        var deletedAt = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        var peer = ConversationKey.ForDirect(7);
        Assert.False(t.IsHidden(Msg(7, 1, deletedAt, null, direct: true, to: 99), replayed: true)); // never deleted
        t.DeleteConversation(peer, deletedAt);
        Assert.True(t.IsHidden(Msg(7, 2, deletedAt, null, direct: true, to: 99), replayed: true));
        Assert.False(t.IsHidden(Msg(7, 3, deletedAt.AddSeconds(1), null, direct: true, to: 99), replayed: true));
        Assert.False(t.IsHidden(Msg(8, 4, deletedAt, null, direct: true, to: 99), replayed: true));

        t.DeleteAll(deletedAt.AddMinutes(5));               // also covers peers that had no record yet
        Assert.True(t.IsHidden(Msg(9, 5, deletedAt.AddMinutes(5), null, direct: true, to: 99), replayed: true));
        Assert.False(t.IsHidden(Msg(9, 6, deletedAt.AddMinutes(5).AddSeconds(1), null, direct: true, to: 99), replayed: true));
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
        Assert.False(t.IsHidden(Msg(1, 1, now.AddSeconds(-1), "c0"), replayed: true)); // the oldest record went
        Assert.True(t.IsHidden(Msg(1, 2, now.AddSeconds(-1), "c" + (MessageTombstones.MaxConversations + 4)), replayed: true));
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
        a.WriteDelay = TimeSpan.FromMinutes(5); // the burst always fits in the wait, however slow the machine; the flush writes it
        for (uint i = 0; i < 50; i++) a.Save(Msg(i, DateTime.UtcNow), false);
        await a.FlushAsync();
        Assert.Equal(1, _store.Writes);
    }

    private const uint Cap = MessageArchive.MaxPerConversation;

    [Fact]
    public async Task Load_KeepsTheNewestPerConversation_AndDropsTheRestFromTheStore()
    {
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (uint i = 0; i < Cap + 20; i++) _store.Rows[new(2, i)] = StoredMessage.Of(Msg(i, ts.AddSeconds(i)), false);
        for (uint i = 0; i < 3; i++) _store.Rows[new(2, 90_000 + i)] = StoredMessage.Of(Msg(90_000 + i, ts.AddSeconds(i), "Other"), false);
        var a = NewArchive();
        var snap = await a.LoadAsync();
        Assert.Equal((int)Cap + 3, snap.Messages.Count);
        Assert.Equal((int)Cap, snap.Messages.Count(m => m.Channel == "LongFast"));
        Assert.DoesNotContain(snap.Messages, m => m.Channel == "LongFast" && m.PacketId < 20);
        await a.FlushAsync();
        Assert.Equal((int)Cap + 3, _store.Rows.Count);
    }

    [Fact]
    public async Task RelayMs_IsSavedAndLoaded()
    {
        var a = NewArchive();
        var ts = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        a.Save(Msg(1, ts), pending: false, relayMs: 1_780_000_000_123);
        a.Save(Msg(2, ts), pending: false);
        await a.FlushAsync();
        Assert.Equal(1_780_000_000_123, _store.Rows[new(2, 1)].RelayMs);
        Assert.Null(_store.Rows[new(2, 2)].RelayMs);

        // The store hands rows back; a second archive reads the same values and keeps them for its next save.
        var b = NewArchive();
        Assert.Equal(2, (await b.LoadAsync()).Messages.Count);
        Assert.Equal(1_780_000_000_123, _store.Rows[new(2, 1)].RelayMs);
    }

    [Fact]
    public void RelayMs_SurvivesTheJsonRoundTripOfTheInterop()
    {
        // MessageStoreInterop sends and reads StoredMessage through System.Text.Json with the web defaults (camelCase).
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var row = StoredMessage.Of(Msg(5, DateTime.UtcNow), false, 1_780_000_000_123);
        var json = System.Text.Json.JsonSerializer.Serialize(row, options);
        Assert.Contains("\"relayMs\":1780000000123", json);
        Assert.Equal(row, System.Text.Json.JsonSerializer.Deserialize<StoredMessage>(json, options));

        // A row saved before the field existed (no relayMs) loads with null.
        var old = System.Text.Json.JsonSerializer.Deserialize<StoredMessage>(
            "{\"from\":2,\"id\":5,\"to\":4294967295,\"fromName\":\"Bob\",\"text\":\"hi\",\"channel\":\"LongFast\",\"direct\":false,\"out\":false,\"ts\":1,\"pending\":false}", options);
        Assert.Null(old!.RelayMs);
    }

    [Fact]
    public void TheMode_AndTheReceipt_SurviveTheJsonRoundTrip_AndARowWithoutThemIsBroadcastAndUnheard()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var message = new ChatMessage(7, 2, 4, "n", "t", null, true, true, DateTime.UtcNow) with { Mode = DeliveryMode.Direct, Receipt = Receipt.Delivered };
        var json = System.Text.Json.JsonSerializer.Serialize(StoredMessage.Of(message, false), options);

        var back = System.Text.Json.JsonSerializer.Deserialize<StoredMessage>(json, options)!.ToChat();
        Assert.Equal((DeliveryMode.Direct, Receipt.Delivered), (back.Mode, back.Receipt));

        var old = System.Text.Json.JsonSerializer.Deserialize<StoredMessage>(
            "{\"from\":2,\"id\":5,\"to\":4,\"fromName\":\"Bob\",\"text\":\"hi\",\"channel\":null,\"direct\":true,\"out\":false,\"ts\":1,\"pending\":false}", options)!.ToChat();
        Assert.Equal((DeliveryMode.Broadcast, Receipt.None), (old.Mode, old.Receipt));
    }

    [Fact]
    public async Task MoreThanTheLimitInOneConversation_LeaveTheNewestSaved_WithoutAnyHelpFromTheCaller()
    {
        var a = NewArchive();
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (uint i = 0; i < Cap + 700; i++) a.Save(Msg(i, ts.AddSeconds(i)), false); // never calls Remove, as when the router keeps them all
        for (uint i = 0; i < 3; i++) a.Save(Msg(90_000 + i, ts.AddSeconds(i), "Other"), false);
        await a.FlushAsync();

        var kept = _store.Rows.Values.Where(r => r.Channel == "LongFast").Select(r => r.Id).OrderBy(x => x).ToList();
        Assert.Equal((int)Cap, kept.Count);
        Assert.Equal(700u, kept.First());
        Assert.Equal(Cap + 699u, kept.Last());
        Assert.Equal(3, _store.Rows.Values.Count(r => r.Channel == "Other"));
    }

    [Fact]
    public async Task TheTrim_IsByRelayTime_SoStreamingBelowTheKeptOnesFindsEverythingTrimmed()
    {
        var a = NewArchive();
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        // A gateway with a slow clock: its texts look an hour older than when the relay got them.
        for (uint i = 0; i < Cap + 20; i++) a.Save(Msg(i, ts.AddSeconds(i).AddHours(i % 7 == 0 ? -1 : 0)), false, relayMs: 1_000_000 + i);
        await a.FlushAsync();
        Assert.Equal((int)Cap, _store.Rows.Count);
        Assert.Equal(1_000_020, _store.Rows.Values.Min(r => r.RelayMs)); // exactly the 20 lowest relay times went
        Assert.Equal((int)Cap, (await NewArchive().LoadAsync()).Messages.Count);
    }

    [Fact]
    public async Task TheTrim_IsByNewest_NotByArrival()
    {
        var a = NewArchive();
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (uint i = 0; i < Cap; i++) a.Save(Msg(i, ts.AddSeconds(1000 + i)), false);
        a.Save(Msg(90_000, ts), false);                          // older than all of them (a history packet): not kept
        a.Save(Msg(90_001, ts.AddSeconds(50_000)), false);         // newer: kept, the oldest goes
        await a.FlushAsync();

        Assert.False(_store.Rows.ContainsKey(new(2, 90_000)));
        Assert.True(_store.Rows.ContainsKey(new(2, 90_001)));
        Assert.False(_store.Rows.ContainsKey(new(2, 0)));
        Assert.True(_store.Rows.ContainsKey(new(2, 1)));
        Assert.Equal((int)Cap, _store.Rows.Count);
    }

    [Fact]
    public async Task TheTrim_CountsWhatWasAlreadySavedAndLoaded_AndAChangedMessageCountsOnce()
    {
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (uint i = 0; i < Cap; i++) _store.Rows[new(2, i)] = StoredMessage.Of(Msg(i, ts.AddSeconds(i)), false);
        var a = NewArchive();
        await a.LoadAsync();
        a.Save(Msg(Cap - 1, ts.AddSeconds(Cap - 1), outgoing: false), pending: false); // the same message again: still one
        await a.FlushAsync();
        Assert.Equal((int)Cap, _store.Rows.Count);

        a.Save(Msg(90_000, ts.AddSeconds(90_000)), false);
        await a.FlushAsync();
        Assert.Equal((int)Cap, _store.Rows.Count);
        Assert.False(_store.Rows.ContainsKey(new(2, 0)));
        Assert.True(_store.Rows.ContainsKey(new(2, 90_000)));
    }

    [Fact]
    public async Task ARemovedMessage_MakesRoomForAnOlderOne()
    {
        var a = NewArchive();
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (uint i = 0; i < Cap; i++) a.Save(Msg(i, ts.AddSeconds(i)), false);
        a.Remove([Msg(10, ts.AddSeconds(10))]);
        a.Save(Msg(90_000, ts.AddSeconds(-5)), false);
        await a.FlushAsync();
        Assert.Equal((int)Cap, _store.Rows.Count);
        Assert.True(_store.Rows.ContainsKey(new(2, 90_000)));
        Assert.False(_store.Rows.ContainsKey(new(2, 10)));
    }

    [Fact]
    public async Task OverTheTotal_TheLargestConversationLosesItsOldest_QuietOnesLoseNothing()
    {
        var a = NewArchive();
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        uint id = 0;
        for (var i = 0; i < 40; i++) a.Save(Msg(id++, ts.AddSeconds(i), "Quiet"), false); // the oldest of all
        foreach (var name in new[] { "Busy1", "Busy2", "Busy3" })
            for (var i = 0; i < 4_000; i++) a.Save(Msg(id++, ts.AddHours(1).AddSeconds(i), name), false);
        await a.FlushAsync();

        Assert.Equal(MessageArchive.MaxTotal, _store.Rows.Count);
        Assert.Equal(40, _store.Rows.Values.Count(r => r.Channel == "Quiet"));
        Assert.All(new[] { "Busy1", "Busy2", "Busy3" }, n => Assert.InRange(_store.Rows.Values.Count(r => r.Channel == n), 3_319, 3_321));
    }

    [Fact]
    public async Task Load_AppliesTheTotalToo_TheSameWay()
    {
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        uint id = 0;
        for (var i = 0; i < 40; i++) { _store.Rows[new(2, id)] = StoredMessage.Of(Msg(id, ts.AddSeconds(i), "Quiet"), false); id++; }
        for (var c = 0; c < 10; c++) // what a device with a higher limit could have left behind
            for (var i = 0; i < 2_000; i++) { _store.Rows[new(2, id)] = StoredMessage.Of(Msg(id, ts.AddSeconds(i), "Busy" + c), false); id++; }
        var snap = await NewArchive().LoadAsync();
        Assert.InRange(snap.Messages.Count, MessageArchive.MaxTotal - 10, MessageArchive.MaxTotal);
        Assert.Equal(40, snap.Messages.Count(m => m.Channel == "Quiet"));
        Assert.Equal(996, snap.Messages.Count(m => m.Channel == "Busy3"));
    }

    [Fact]
    public async Task WasTrimmed_IsRememberedAcrossLoads_ForTheTrimmedConversationOnly()
    {
        var ts = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var full = ConversationKey.ForChannel("LongFast");
        var a = NewArchive();
        await a.LoadAsync();
        for (uint i = 0; i <= Cap; i++) a.Save(Msg(i, ts.AddSeconds(i)), false);
        a.Save(Msg(90_000, ts, "Other"), false);
        Assert.False(a.WasTrimmed(full)); // still in memory in this page load: nothing to ask the relay for
        await a.FlushAsync();

        var b = NewArchive();
        var loaded = await b.LoadAsync();
        Assert.True(b.WasTrimmed(full));
        Assert.False(b.WasTrimmed(ConversationKey.ForChannel("Other")));

        b.Remove(loaded.Messages.Where(m => m.Channel == "LongFast")); // the user deletes the conversation
        await b.FlushAsync();
        var c = NewArchive();
        await c.LoadAsync();
        Assert.False(c.WasTrimmed(full));
    }

    [Fact]
    public async Task PageHide_FlushesTheArchive_ThenTheRegisteredCallbacks()
    {
        var a = NewArchive();
        a.WriteDelay = TimeSpan.FromMinutes(5);
        var order = new List<string>();
        a.AddPageHideFlush(() => { order.Add("extra:" + _store.Rows.Count); return Task.CompletedTask; });
        await a.LoadAsync();
        Assert.NotNull(_store.Hidden);
        a.Save(Msg(1, DateTime.UtcNow), false);
        Assert.Empty(_store.Rows);
        await _store.Hidden!();
        Assert.Equal(["extra:1"], order); // the archive had written before the callback ran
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
        var lost = 0;
        a.DataLost += () => lost++;
        a.Remove([Msg(1, DateTime.UtcNow)]);
        await a.FlushAsync();
        Assert.Equal(1, lost); // the next page load must get them from the relay again
        Assert.Empty(_store.Rows); // big hammer: the other conversation goes too (best effort)

        _store.FailWrites = false;
        Assert.Empty((await NewArchive().LoadAsync()).Messages);
    }

    [Fact]
    public async Task AFailedWrite_IsReportedAsLost()
    {
        var a = NewArchive();
        var lost = 0;
        a.DataLost += () => lost++;
        a.Save(Msg(1, DateTime.UtcNow), false);
        await a.FlushAsync();
        Assert.Equal(0, lost);
        _store.FailWrites = true;
        a.Save(Msg(2, DateTime.UtcNow), false);
        await a.FlushAsync();
        Assert.Equal(1, lost);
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
        Assert.True(b.Tombstones.IsHidden(new ChatMessage(1, 1, 0, "n", "t", "LongFast", false, false, DateTime.UtcNow.AddMinutes(-1)), replayed: true));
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
        var channels = TestChannels.WithLongFast(_storage.Object).OnBroadcast();
        var router = new MessageRouterService(_mqtt.Object, _nodes, identity, channels, NullLogger<MessageRouterService>.Instance,
            new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero), archive) { InboundSlice = TimeSpan.MaxValue };
        var conversations = new ConversationService(router, channels, _nodes, archive);
        await router.StartAsync();
        return new App(router, conversations, archive);
    }

    private void Raise(MeshPublish pub, DateTime? relayTime = null, bool replayed = false)
        => _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, relayTime!, replayed));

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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("offline"));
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
        Assert.Equal(m.PacketId, row.Id); // the same packet: the relay may have had it when the page closed
        Assert.False(row.Pending);
    }

    [Fact]
    public async Task ADirectMessageNotConfirmedAtClose_IsResentWithTheSameBytes()
    {
        var peer = MeshPacketCodecTests.NewIdentity();
        _nodes.UpdateUser(new MeshUser(peer.NodeNum, "Bob", "BOB", peer.PublicKey, "", DateTime.UtcNow), channel: "LongFast");
        var sent = new List<byte[]>();
        _mqtt.Setup(m => m.PublishAsync(It.Is<string>(t => t.Contains("/PKI/")), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, p, _, _) => { sent.Add(p); return sent.Count == 1 ? new TaskCompletionSource().Task : Task.CompletedTask; });
        var first = await StartAsync();
        await first.Router.SendDirectTextAsync(peer.NodeNum, "psst");
        for (var i = 0; i < 300 && sent.Count == 0; i++) await Task.Delay(10);
        await first.Archive.FlushAsync(); // the page closes before the confirmation

        var second = await StartAsync();
        var m = Assert.Single(second.Router.Messages);
        Assert.True(await second.Router.ResendAsync(m));
        for (var i = 0; i < 300 && second.Router.IsQueued(m); i++) await Task.Delay(10);
        await second.Archive.FlushAsync();

        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0], sent[1]); // so the relay drops it if it had the first
        var row = Assert.Single(_store.Rows.Values);
        Assert.False(row.Pending);
        Assert.Null(row.Sealed);
    }

    [Fact]
    public async Task NotSentAfterAReload_ButTheRelayHasIt_IsSent()
    {
        var published = new List<(string Topic, byte[] Payload)>();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((t, p, _, _) => published.Add((t, p)))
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
        foreach (var (topic, payload) in published) _mqtt.Raise(x => x.RawMessageReceived += null, new MeshDelivery(topic, payload, DateTime.UtcNow, true, second.Router.Me!.PublicKey));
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
        Assert.True(app.Archive.Tombstones.IsHidden(new ChatMessage(1, other.NodeNum, me.NodeNum, "n", "t", null, true, false, DateTime.UtcNow.AddMinutes(-1)), replayed: true));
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
    public async Task EachConversation_KeepsOnlyItsNewestOnDisk_AllInMemory()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var t0 = DateTime.UtcNow.AddHours(-2);
        for (var i = 0; i < MessageArchive.MaxPerConversation + 10; i++) Raise(ChannelText(other, "m" + i), t0.AddSeconds(i));
        for (var i = 0; i < 1000 && !app.Router.InboundIdle; i++) await Task.Delay(10); // the last may still be handled
        var msgs = app.Router.Messages;
        Assert.Equal((int)MessageArchive.MaxPerConversation + 10, msgs.Count); // memory keeps what a stream brings (docs/history-sync-plan.md §6)
        Assert.Equal("m0", msgs[0].Text);
        Assert.Equal($"m{MessageArchive.MaxPerConversation + 9}", msgs[^1].Text);
        await app.Archive.FlushAsync();
        Assert.Equal((int)MessageArchive.MaxPerConversation, _store.Rows.Count);
        Assert.DoesNotContain(_store.Rows.Values, r => r.Text is "m0" or "m9");
        Assert.All(_store.Rows.Values, r => Assert.NotNull(r.RelayMs)); // the relay time reaches the disk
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
