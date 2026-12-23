using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Store.UnitTests;

/// <summary>
/// What every <see cref="IHistoryRepository"/> must do; every
/// implementation derives from this class and supplies <see cref="Create"/>.
/// </summary>
public abstract class HistoryRepositoryContract
{
    protected abstract IHistoryRepository Create(int maxPackets = 50_000);

    private static readonly ConversationId Fast = ConversationId.Channel("LongFast", 8);
    private static readonly ConversationId Hiking = ConversationId.Channel("Hiking", 61);

    private static StoredPacket Pkt(uint from, uint id, long at, bool proven = true, ConversationId? bucket = null)
        => new("msh/US/2/e/x/!g", [1, 2, 3], at, from, id, bucket ?? Fast, proven);

    private static async Task<uint[]> IdsAsync(IHistoryRepository r, ConversationId bucket, long after = 0, long? before = null, int limit = 500)
        => (await r.GetPageAsync([new PageSource(bucket, after)], before, limit)).Packets.Select(p => p.Id).ToArray();

    [Fact]
    public async Task Add_StoresSamePacketOnce_PerBucket()
    {
        var r = Create();
        Assert.True(await r.AddAsync(Pkt(1, 100, 10)));
        Assert.False(await r.AddAsync(Pkt(1, 100, 11)));                    // the same packet via another gateway
        Assert.True(await r.AddAsync(Pkt(2, 100, 12)));                     // another sender
        Assert.True(await r.AddAsync(Pkt(1, 100, 13, bucket: Hiking)));     // another bucket
        Assert.True(await r.AddAsync(Pkt(1, 0, 14)));                       // id 0 is never a duplicate
        Assert.True(await r.AddAsync(Pkt(1, 0, 15)));
        Assert.Equal(5, (await r.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task AProvenPacket_TakesThePlaceOfAnUnprovenOneUnderItsIds()
    {
        // Anybody can send junk under a radio's number and its next id, before the radio does.
        var r = Create();
        Assert.True(await r.AddAsync(Pkt(1, 100, 10, proven: false) with { Payload = [9] }));
        Assert.False(await r.AddAsync(Pkt(1, 100, 11, proven: false)));
        Assert.True(await r.AddAsync(Pkt(1, 100, 12)));
        Assert.False(await r.AddAsync(Pkt(1, 100, 13, proven: false)));
        Assert.False(await r.AddAsync(Pkt(1, 100, 14)));

        var stored = Assert.Single((await r.GetPageAsync([new PageSource(Fast, 0)], null, 10)).Packets);
        Assert.Equal((12L, true, 3), (stored.RelayTimeMs, stored.Proven, stored.Payload.Length));
        var usage = await r.GetUsageAsync();
        Assert.Equal((1, 0), (usage.Total, usage.Buckets.Single().Unproven));
    }

    [Fact]
    public async Task AFullStore_CountsBytesToo()
    {
        var r = Create(maxPackets: 10); // 10 KB
        for (uint i = 1; i <= 5; i++) await r.AddAsync(Pkt(1, i, i) with { Payload = new byte[4096] });
        Assert.Equal(new uint[] { 5, 4 }, await IdsAsync(r, Fast));
        await r.PurgeAsync(Fast);
        for (uint i = 1; i <= 10; i++) await r.AddAsync(Pkt(1, i, i)); // what went no longer counts
        Assert.Equal(10, (await r.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task GetPage_IsNewestFirst_AndSortedByRelayTimeWhateverTheArrivalOrder()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 10)); // the later stamp reaches the store first
        await r.AddAsync(Pkt(2, 2, 5));
        await r.AddAsync(Pkt(3, 3, 20));
        await r.AddAsync(Pkt(4, 4, 7));
        Assert.Equal(new uint[] { 3, 1, 4, 2 }, await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task GetPage_BoundsAreAfterExclusive_BeforeInclusive()
    {
        var r = Create();
        for (uint i = 1; i <= 10; i++) await r.AddAsync(Pkt(1, i, i * 10)); // times 10..100
        Assert.Equal(new uint[] { 7, 6, 5 }, await IdsAsync(r, Fast, after: 40, before: 70));
        Assert.Equal(new uint[] { 10 }, await IdsAsync(r, Fast, after: 90));
        Assert.Empty(await IdsAsync(r, Fast, after: 100));
        Assert.Equal(new uint[] { 1 }, await IdsAsync(r, Fast, before: 10));
        Assert.Empty(await IdsAsync(r, Fast, before: 9));
    }

    [Fact]
    public async Task GetPage_LimitCutsTheNewest_AndSaysMore()
    {
        var r = Create();
        for (uint i = 1; i <= 10; i++) await r.AddAsync(Pkt(1, i, i));
        var page = await r.GetPageAsync([new PageSource(Fast, 0)], null, 4);
        Assert.Equal(new uint[] { 10, 9, 8, 7 }, page.Packets.Select(p => p.Id));
        Assert.True(page.More);
        var next = await r.GetPageAsync([new PageSource(Fast, 0)], page.Packets[^1].RelayTimeMs - 1, 4);
        Assert.Equal(new uint[] { 6, 5, 4, 3 }, next.Packets.Select(p => p.Id));
        var exact = await r.GetPageAsync([new PageSource(Fast, 0)], null, 10);
        Assert.Equal(10, exact.Packets.Count);
        Assert.False(exact.More);
    }

    [Fact]
    public async Task GetPage_MergesBucketsNewestFirst_EachFromItsOwnLowerBound()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 10)); await r.AddAsync(Pkt(1, 2, 30)); await r.AddAsync(Pkt(1, 3, 50));
        await r.AddAsync(Pkt(2, 4, 20, bucket: Hiking)); await r.AddAsync(Pkt(2, 5, 40, bucket: Hiking)); await r.AddAsync(Pkt(2, 6, 60, bucket: Hiking));
        var page = await r.GetPageAsync([new PageSource(Fast, 0), new PageSource(Hiking, 30)], null, 10);
        Assert.Equal(new uint[] { 6, 3, 5, 2, 1 }, page.Packets.Select(p => p.Id));
        var limited = await r.GetPageAsync([new PageSource(Fast, 0), new PageSource(Hiking, 0)], null, 3);
        Assert.Equal(new uint[] { 6, 3, 5 }, limited.Packets.Select(p => p.Id));
        Assert.True(limited.More);
    }

    [Fact]
    public async Task AKeyPairBucket_AndItsNodePairBucket_AreTwoBuckets_ThatSurviveTheWire()
    {
        var keyA = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var keyB = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();
        var keys = ConversationId.DirectKeys(keyA, keyB);
        var nodes = keys.NodeBucket!;
        Assert.True(keys.HasKeys);
        Assert.NotEqual(keys, nodes);
        var r = Create();
        Assert.True(await r.AddAsync(Pkt(1, 1, 10, bucket: keys)));
        Assert.True(await r.AddAsync(Pkt(1, 1, 20, bucket: nodes))); // the same sender and id in the other bucket is not a duplicate
        Assert.Equal(new uint[] { 1 }, await IdsAsync(r, keys));
        Assert.Equal(new uint[] { 1 }, await IdsAsync(r, nodes));
        Assert.Equal(new[] { keys.ToString(), nodes.ToString() }.Order(StringComparer.Ordinal), (await r.GetUsageAsync()).Buckets.Select(b => b.Bucket.ToString()));
        Assert.Equal(1, await r.PurgeAsync(keys));
        Assert.Empty(await IdsAsync(r, keys));
        Assert.Equal(new uint[] { 1 }, await IdsAsync(r, nodes));
    }

    [Fact]
    public async Task ADirectChannelsBucket_IsApartFromEveryOther_AndSurvivesTheWire()
    {
        var hikers = ConversationId.DirectChannel("64dd86f2a965393ea5e1f0d22d65f4c6f929d200712a9df8ce9fbbbbe642fae2");
        var ridge = ConversationId.DirectChannel("5a9a1696ddc6e604851b1178c59c52fa541a9f50577e806f108373f0444dec02");
        var r = Create();
        Assert.True(await r.AddAsync(Pkt(1, 1, 10, bucket: hikers)));
        Assert.True(await r.AddAsync(Pkt(1, 1, 20, bucket: ridge)));
        Assert.True(await r.AddAsync(Pkt(1, 1, 30, bucket: ConversationId.Channel("Hikers", 1)))); // a channel's two sides are two buckets
        Assert.Equal(hikers, Assert.Single((await r.GetPageAsync([new PageSource(hikers, 0)], null, 10)).Packets).Bucket);
        Assert.Equal(1, await r.ForgetAsync(hikers));
        Assert.Empty(await IdsAsync(r, hikers));
        Assert.Equal(new uint[] { 1 }, await IdsAsync(r, ridge));
    }

    [Fact]
    public async Task GetPage_UnknownBucket_IsEmpty()
    {
        var r = Create();
        Assert.Empty(await IdsAsync(r, Hiking));
        var page = await r.GetPageAsync([], null, 5);
        Assert.Empty(page.Packets);
        Assert.False(page.More);
    }

    [Fact]
    public async Task Add_KeepsTheStoredFields()
    {
        var r = Create();
        await r.AddAsync(new StoredPacket("msh/US/2/e/LongFast/!g", [9, 8], 77, 7, 9, Fast, false, "c2VuZGVy"));
        var p = Assert.Single((await r.GetPageAsync([new PageSource(Fast, 0)], null, 5)).Packets);
        Assert.Equal(("msh/US/2/e/LongFast/!g", 77L, 7u, 9u, false, "c2VuZGVy"), (p.Topic, p.RelayTimeMs, p.From, p.Id, p.Proven, p.SenderKey));
        Assert.Equal(new byte[] { 9, 8 }, p.Payload);
        Assert.Equal(Fast, p.Bucket);
    }

    [Fact]
    public async Task Purge_OneBucket_OrEverything_AndAllowsTheSamePacketsAgain()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 1)); await r.AddAsync(Pkt(1, 2, 2)); await r.AddAsync(Pkt(1, 3, 3, bucket: Hiking));
        Assert.Equal(2, await r.PurgeAsync(Fast));
        Assert.Equal(0, await r.PurgeAsync(Fast));
        Assert.Equal(1, (await r.GetUsageAsync()).Total);
        Assert.Equal(1, await r.PurgeAsync(null));
        Assert.Equal(0, (await r.GetUsageAsync()).Total);
        Assert.True(await r.AddAsync(Pkt(1, 1, 5))); // the duplicate keys were cleared too
    }

    [Fact]
    public async Task Usage_ListsBucketsWithCountsAndRange()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 100)); await r.AddAsync(Pkt(2, 2, 300, proven: false)); await r.AddAsync(Pkt(2, 3, 200, bucket: Hiking));
        var usage = await r.GetUsageAsync();
        Assert.Equal(3, usage.Total);
        var fast = Assert.Single(usage.Buckets, b => b.Bucket == Fast);
        Assert.Equal((2, 1, 100L, 300L), (fast.Packets, fast.Unproven, fast.OldestMs, fast.NewestMs));
        Assert.Equal(2, usage.Buckets.Count);
    }

    [Fact]
    public async Task Newest_IsTheHighestRelayTimeEverStored_OrNullWhenNothingWas()
    {
        var r = Create();
        Assert.Null(await r.GetNewestRelayTimeAsync());
        await r.AddAsync(Pkt(1, 1, 50)); await r.AddAsync(Pkt(1, 2, 90, bucket: Hiking)); await r.AddAsync(Pkt(1, 3, 70));
        Assert.Equal(90, await r.GetNewestRelayTimeAsync());
        await r.PurgeAsync(Hiking); // the packet goes, its time stays: no later packet may be stamped at or below it
        Assert.Equal(90, await r.GetNewestRelayTimeAsync());
        await r.SetCursorsAsync("A", [new CursorMove(Fast, 90)]);
        Assert.Equal(0, (await r.GetUsageAsync()).Total);
        Assert.Equal(90, await r.GetNewestRelayTimeAsync());
    }

    // ---- readers' cursors (docs/dm-history-cursors-plan.md §2.2) ----

    private static async Task FillAsync(IHistoryRepository r, ConversationId bucket, string[]? readers = null, params long[] times)
    {
        foreach (var t in times) await r.AddAsync(Pkt(1, (uint)t, t, bucket: bucket), readers);
    }

    [Fact]
    public async Task OneReader_ClearsItsBucketUpToItsCursor_AndNothingElse()
    {
        var r = Create();
        await FillAsync(r, Fast, null, 10, 20, 30, 40, 50);
        await FillAsync(r, Hiking, null, 15, 25);
        Assert.Equal(3, await r.SetCursorsAsync("A", [new CursorMove(Fast, 30)]));
        Assert.Equal(new uint[] { 50, 40 }, await IdsAsync(r, Fast));
        Assert.Equal(new uint[] { 25, 15 }, await IdsAsync(r, Hiking));
        Assert.Equal(4, (await r.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task TheLowestCursor_IsTheLine()
    {
        var r = Create();
        await FillAsync(r, Fast, ["A", "B"], 10, 20, 30, 40, 50);
        Assert.Equal(0, await r.SetCursorsAsync("A", [new CursorMove(Fast, 50)])); // B has nothing yet
        Assert.Equal(2, await r.SetCursorsAsync("B", [new CursorMove(Fast, 20)]));
        Assert.Equal(3, await r.SetCursorsAsync("B", [new CursorMove(Fast, 50)]));
        Assert.Empty(await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task OneCall_MovesSeveralBuckets_AndCountsWhatWentInAll()
    {
        var r = Create();
        await FillAsync(r, Fast, null, 10, 20);
        await FillAsync(r, Hiking, null, 15, 25);
        Assert.Equal(3, await r.SetCursorsAsync("A", [new CursorMove(Fast, 20), new CursorMove(Hiking, 15)]));
        Assert.Equal(new uint[] { 25 }, await IdsAsync(r, Hiking));
    }

    [Fact]
    public async Task AReaderNamedByAPacket_HoldsDeletionBack_EvenWhenThePacketWasADuplicate()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 10));
        Assert.False(await r.AddAsync(Pkt(1, 1, 11), ["B"])); // the same packet again, now naming B
        Assert.Equal(0, await r.SetCursorsAsync("A", [new CursorMove(Fast, 10)]));
        Assert.Equal(1, await r.SetCursorsAsync("B", [new CursorMove(Fast, 10)]));
    }

    [Fact]
    public async Task NamingAReaderAgain_LeavesItsCursorWhereItWas()
    {
        var r = Create();
        await FillAsync(r, Fast, ["A", "B"], 10, 20);
        await r.SetCursorsAsync("B", [new CursorMove(Fast, 20)]);
        await FillAsync(r, Fast, ["A", "B"], 30);
        Assert.Equal(2, await r.SetCursorsAsync("A", [new CursorMove(Fast, 20)]));
    }

    [Fact]
    public async Task ACursor_NeverGoesBack()
    {
        var r = Create();
        await FillAsync(r, Fast, ["A", "B"], 10, 20, 30, 40);
        await r.SetCursorsAsync("A", [new CursorMove(Fast, 40)]);
        await r.SetCursorsAsync("A", [new CursorMove(Fast, 10)]);
        Assert.Equal(4, await r.SetCursorsAsync("B", [new CursorMove(Fast, 40)]));
    }

    [Fact]
    public async Task ACursor_IsCappedAtTheNewestTimeStored_SoALaterPacketIsNeverDeletedByAnOldMove()
    {
        var r = Create();
        await FillAsync(r, Fast, null, 10);
        Assert.Equal(1, await r.SetCursorsAsync("A", [new CursorMove(Fast, 1_000)]));
        await FillAsync(r, Fast, null, 20);
        Assert.Equal(0, await r.SetCursorsAsync("A", [new CursorMove(Fast, 5)]));
        Assert.Equal(new uint[] { 20 }, await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task ACursor_BeforeAnythingWasStored_DeletesNothingLater()
    {
        var r = Create();
        await r.SetCursorsAsync("A", [new CursorMove(Fast, 1_000)]);
        await FillAsync(r, Fast, null, 20);
        Assert.Equal(0, await r.SetCursorsAsync("A", [new CursorMove(Fast, 0)]));
        Assert.Equal(new uint[] { 20 }, await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task AnEmptiedBucket_KeepsItsCursors()
    {
        var r = Create();
        await FillAsync(r, Fast, ["A", "B"], 10);
        await r.SetCursorsAsync("A", [new CursorMove(Fast, 10)]);
        Assert.Equal(1, await r.SetCursorsAsync("B", [new CursorMove(Fast, 10)]));
        await FillAsync(r, Fast, null, 20); // names nobody: B is still a reader
        Assert.Equal(0, await r.SetCursorsAsync("A", [new CursorMove(Fast, 20)]));
        Assert.Equal(new uint[] { 20 }, await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task APurge_DropsTheBucketsCursors_AndPurgingEverythingDropsAll()
    {
        var r = Create();
        await FillAsync(r, Fast, ["A", "B"], 10);
        await FillAsync(r, Hiking, ["A", "B"], 15);
        await r.PurgeAsync(Fast);
        await FillAsync(r, Fast, null, 20);
        Assert.Equal(1, await r.SetCursorsAsync("A", [new CursorMove(Fast, 20)])); // B was forgotten with the bucket
        Assert.Equal(0, await r.SetCursorsAsync("A", [new CursorMove(Hiking, 20)])); // B still reads Hiking
        await r.PurgeAsync(null);
        await FillAsync(r, Hiking, null, 30);
        Assert.Equal(1, await r.SetCursorsAsync("A", [new CursorMove(Hiking, 30)]));
    }

    [Fact]
    public async Task Eviction_LeavesTheCursors()
    {
        var r = Create(maxPackets: 2);
        await FillAsync(r, Fast, ["A", "B"], 10, 20, 30); // 10 is evicted
        Assert.Equal(0, await r.SetCursorsAsync("A", [new CursorMove(Fast, 30)]));
        Assert.Equal(2, await r.SetCursorsAsync("B", [new CursorMove(Fast, 30)]));
    }

    [Fact]
    public async Task AReader_IsNeverWaitedForOnItsOwnPackets()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 10) with { SenderKey = "A" }, ["A", "B"]);
        await r.AddAsync(Pkt(2, 2, 20) with { SenderKey = "B" }, ["A", "B"]);
        await r.AddAsync(Pkt(1, 3, 30) with { SenderKey = "A" }, ["A", "B"]); // A never hears its own packet: its cursor stays below it
        Assert.Equal(1, await r.SetCursorsAsync("A", [new CursorMove(Fast, 20)])); // B's own 20: only A had to have it
        Assert.Equal(new uint[] { 3, 1 }, await IdsAsync(r, Fast));
        Assert.Equal(2, await r.SetCursorsAsync("B", [new CursorMove(Fast, 30)]));
        Assert.Empty(await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task ASoleReader_WaitsForNothingItSent_EvenAboveItsCursor()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 10) with { SenderKey = "A" });
        await r.AddAsync(Pkt(2, 2, 20)); // a radio's: no sender key, so every reader waits for it
        await r.AddAsync(Pkt(1, 3, 30) with { SenderKey = "A" });
        Assert.Equal(2, await r.SetCursorsAsync("A", [new CursorMove(Fast, 5)]));
        Assert.Equal(new uint[] { 2 }, await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task ADeletedPacket_MayBeStoredAgain()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 7, 10));
        await r.SetCursorsAsync("A", [new CursorMove(Fast, 10)]);
        Assert.True(await r.AddAsync(Pkt(1, 7, 20)));
    }

    [Fact]
    public async Task ADeletion_KeepsTheCountsAndTheRemovalOrderRight()
    {
        var r = Create(maxPackets: 4);
        await r.AddAsync(Pkt(1, 1, 10, proven: false)); await r.AddAsync(Pkt(2, 2, 20, proven: false));
        await r.AddAsync(Pkt(3, 3, 30)); await r.AddAsync(Pkt(3, 4, 40));
        await r.SetCursorsAsync("A", [new CursorMove(Fast, 10)]);
        var usage = Assert.Single((await r.GetUsageAsync()).Buckets);
        Assert.Equal((3, 1, 20L, 40L), (usage.Packets, usage.Unproven, usage.OldestMs, usage.NewestMs));
        await r.AddAsync(Pkt(4, 5, 50)); await r.AddAsync(Pkt(4, 6, 60)); // full: the unproven one goes first
        Assert.Equal(new uint[] { 6, 5, 4, 3 }, await IdsAsync(r, Fast));
    }

    // ---- when a member joined (docs/conversation-modes-plan.md §7) ----

    private static async Task<long> JoinAsync(IHistoryRepository r, string key, ConversationId bucket, long now) => Assert.Single(await r.JoinAsync(key, [bucket], now));

    [Fact]
    public async Task AMember_JoinsOnce_AndTheTimeStays()
    {
        var r = Create();
        Assert.Equal(100, await JoinAsync(r, "A", Fast, 100));
        Assert.Equal(100, await JoinAsync(r, "A", Fast, 500));
        Assert.Equal(500, await JoinAsync(r, "B", Fast, 500));
        Assert.Equal(100, await JoinAsync(r, "A", Fast, 50));
    }

    [Fact]
    public async Task AMember_JoinsEachBucketForItself_InTheOrderAsked()
    {
        var r = Create();
        await JoinAsync(r, "A", Hiking, 100);
        Assert.Equal(new long[] { 300, 100 }, await r.JoinAsync("A", [Fast, Hiking], 300));
        Assert.Equal(new long[] { 100, 300 }, await r.JoinAsync("A", [Hiking, Fast], 900));
        Assert.Empty(await r.JoinAsync("A", [], 900));
    }

    [Fact]
    public async Task AMember_NeverJoinsBeforeWhatIsThereAlready()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 200));
        Assert.Equal(200, await JoinAsync(r, "A", Fast, 150)); // whoever asks may be a little behind the newest packet
        await r.PurgeAsync(Fast);
        Assert.Equal(200, await JoinAsync(r, "B", Hiking, 150)); // any bucket's, and also when that packet is gone
    }

    [Fact]
    public async Task APurge_LeavesTheJoinedTimes_ForgettingTheBucketDoesNot()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 10), ["A", "B"]);
        await r.AddAsync(Pkt(1, 2, 20, bucket: Hiking));
        await r.JoinAsync("A", [Fast, Hiking], 100);
        await r.PurgeAsync(Fast);
        await r.PurgeAsync(null);
        Assert.Equal(new long[] { 100, 100 }, await r.JoinAsync("A", [Fast, Hiking], 300));

        await r.AddAsync(Pkt(1, 3, 310), ["A", "B"]);
        Assert.Equal(1, await r.ForgetAsync(Fast));
        Assert.Equal(new long[] { 400, 100 }, await r.JoinAsync("A", [Fast, Hiking], 400)); // Hiking's is not touched
        await r.AddAsync(Pkt(1, 4, 410));
        Assert.Equal(1, await r.SetCursorsAsync("A", [new CursorMove(Fast, 410)])); // the cursors went too: B is waited for no longer
    }

    [Fact]
    public async Task Usage_ListsABucketThatHoldsNoPacket_SoThatItCanBeForgotten()
    {
        var r = Create();
        await JoinAsync(r, "A", Fast, 100);
        await r.SetCursorsAsync("A", [new CursorMove(Hiking, 0)]);
        Assert.Equal([new BucketUsage(Hiking, 0, 0, null, null), new BucketUsage(Fast, 0, 0, null, null)], (await r.GetUsageAsync()).Buckets);
        await r.ForgetAsync(Fast);
        await r.ForgetAsync(Hiking);
        Assert.Empty((await r.GetUsageAsync()).Buckets);
    }

    // ---- removal order when full ----

    [Fact]
    public async Task Full_RemovesOldestUnproven_FromBucketWithMostUnproven()
    {
        var r = Create(6);
        await r.AddAsync(Pkt(1, 1, 1));                                    // Fast: proven
        await r.AddAsync(Pkt(2, 2, 2, proven: false));                    // Fast unproven
        await r.AddAsync(Pkt(3, 3, 3, proven: false, bucket: Hiking));    // Hiking unproven (the oldest of the most)
        await r.AddAsync(Pkt(3, 4, 4, proven: false, bucket: Hiking));
        await r.AddAsync(Pkt(4, 5, 5, bucket: Hiking));
        await r.AddAsync(Pkt(5, 6, 6));
        await r.AddAsync(Pkt(6, 7, 7)); // over: Hiking holds the most unproven, so its oldest unproven (id 3) goes
        Assert.Equal(new uint[] { 5, 4 }, await IdsAsync(r, Hiking));
        Assert.Equal(new uint[] { 7, 6, 2, 1 }, await IdsAsync(r, Fast));
        Assert.Equal(6, (await r.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task Full_AllProven_RemovesBusiestSendersOldest_FromBiggestBucket()
    {
        var r = Create(7);
        await r.AddAsync(Pkt(1, 1, 1)); await r.AddAsync(Pkt(1, 2, 2)); await r.AddAsync(Pkt(1, 3, 3));
        await r.AddAsync(Pkt(2, 4, 4)); await r.AddAsync(Pkt(2, 5, 5));
        await r.AddAsync(Pkt(9, 6, 6, bucket: Hiking)); await r.AddAsync(Pkt(9, 7, 7, bucket: Hiking));
        await r.AddAsync(Pkt(3, 8, 8)); // 8 > 7: biggest = Fast (6), busiest sender = 1, its oldest = id 1
        Assert.Equal(new uint[] { 8, 5, 4, 3, 2 }, await IdsAsync(r, Fast));
        Assert.Equal(2, (await IdsAsync(r, Hiking)).Length);
    }

    [Fact]
    public async Task Flooding_SenderAndBusyBucket_TrimThemselves_QuietOneKeepsItsPackets()
    {
        var r = Create(20);
        for (uint i = 1; i <= 3; i++) await r.AddAsync(Pkt(100 + i, 5000 + i, i, bucket: Hiking)); // quiet
        await r.AddAsync(Pkt(50, 1, 10)); // a normal sender in the busy bucket
        for (uint i = 1; i <= 500; i++) await r.AddAsync(Pkt(7, 1000 + i, 100 + i)); // flood from one node
        Assert.Equal(20, (await r.GetUsageAsync()).Total);
        Assert.Equal(3, (await IdsAsync(r, Hiking)).Length);
        var fast = await IdsAsync(r, Fast);
        Assert.Contains(1u, fast); // the flooder trims itself, not the normal sender
        Assert.Equal(17, fast.Length);
        Assert.Equal(1500u, fast[0]);
    }

    [Fact]
    public async Task Full_RemovedPackets_CanBeStoredAgain()
    {
        var r = Create(2);
        await r.AddAsync(Pkt(1, 1, 1)); await r.AddAsync(Pkt(1, 2, 2)); await r.AddAsync(Pkt(1, 3, 3)); // id 1 pushed out
        Assert.True(await r.AddAsync(Pkt(1, 1, 4)));                                                  // its duplicate key was released
        Assert.Equal(new uint[] { 1, 3 }, await IdsAsync(r, Fast));
    }

    [Fact]
    public async Task EqualTimes_KeepArrivalOrder_AndCanBeEvicted()
    {
        var r = Create(3);
        for (uint i = 1; i <= 5; i++) Assert.True(await r.AddAsync(Pkt(7, i, 100)));
        var page = await r.GetPageAsync([new PageSource(Fast, 0)], null, 10);
        Assert.Equal(3, page.Packets.Count);
        Assert.Equal(new uint[] { 3, 4, 5 }, page.Packets.Select(p => p.Id).Order());
    }

    [Fact]
    public async Task Eviction_KeepsTheListSortedAndTheTotalAtTheCap()
    {
        var r = Create(50);
        var rng = new Random(7);
        uint id = 1;
        foreach (var n in Enumerable.Range(0, 400).OrderBy(_ => rng.Next())) // arrival order shuffled against relay time
        {
            await r.AddAsync(Pkt((uint)(id % 5 + 1), id, n + 1, proven: id % 2 == 0));
            id++;
        }
        var page = await r.GetPageAsync([new PageSource(Fast, 0)], null, 500);
        Assert.Equal(50, page.Packets.Count);
        Assert.Equal(page.Packets.OrderByDescending(p => p.RelayTimeMs).Select(p => p.Id), page.Packets.Select(p => p.Id));
        Assert.Equal(50, (await r.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task ManyPacketsAndBuckets_AreHandledQuickly()
    {
        var r = Create(5_000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        uint id = 1;
        for (var round = 0; round < 150; round++)
            for (var c = 0; c < 200; c++)
                await r.AddAsync(Pkt((uint)(round % 7 + 1), id, id++, proven: id % 3 != 0, bucket: ConversationId.Channel("C" + c, (byte)c)));
        Assert.Equal(5_000, (await r.GetUsageAsync()).Total);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task ParallelWritersAndReaders_ThrowNothing_AndPagesStaySorted()
    {
        var r = Create(300);
        var done = false;
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            while (!Volatile.Read(ref done))
            {
                var page = await r.GetPageAsync([new PageSource(Fast, 0), new PageSource(Hiking, 0)], null, 100);
                for (var i = 1; i < page.Packets.Count; i++)
                    if (page.Packets[i].RelayTimeMs > page.Packets[i - 1].RelayTimeMs) failures.Add("unsorted page");
                await r.GetUsageAsync();
            }
        })).ToArray();
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            var rng = new Random(w);
            for (uint i = 1; i <= 1000; i++)
                await r.AddAsync(Pkt((uint)w + 1, (uint)w * 100_000 + i, rng.Next(0, 5000), proven: i % 3 != 0, bucket: (w + i) % 2 == 0 ? Fast : Hiking));
        })).ToArray();
        await Task.WhenAll(writers);
        Volatile.Write(ref done, true);
        await Task.WhenAll(readers);
        Assert.Empty(failures);
        Assert.Equal(300, (await r.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task Epoch_IsTheFirstOneGiven_AndStays()
    {
        var r = Create();
        Assert.Equal(1_000, await r.GetOrSetEpochAsync(1_000));
        await r.AddAsync(Pkt(1, 1, 1_500));
        await r.PurgeAsync(null);
        Assert.Equal(1_000, await r.GetOrSetEpochAsync(2_000));
    }

    [Fact]
    public async Task Epoch_IsNeverLaterThanAPacketStoredBeforeItWasAskedFor()
    {
        var r = Create();
        await r.AddAsync(Pkt(1, 1, 1_500));
        Assert.Equal(1_500, await r.GetOrSetEpochAsync(2_000));
    }

    [Fact]
    public async Task Usage_NamesTheLimit() => Assert.Equal(123, (await Create(123).GetUsageAsync()).MaxPackets);
}
