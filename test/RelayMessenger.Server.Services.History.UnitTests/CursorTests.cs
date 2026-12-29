using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>
/// A DM's packets leave once every reader's cursor has passed them (docs/dm-history-cursors-plan.md §2.4): who may move a
/// cursor, which buckets it moves, and who becomes a reader (a sync, a <c>web/</c> message; never a radio).
/// </summary>
public sealed class CursorTests
{
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();
    private static readonly Person Radio = Person.New(); // a radio's key: Alice knows it from its NodeInfo, the radio never calls Services

    private static readonly KeyedConversationId AliceBob = Person.Dm(Alice, Bob);
    private static readonly KeyedConversationId AliceRadio = Person.Dm(Alice, Radio);

    private static async Task<HistoryFixture> ApprovedAsync(KeyedConversationId dm)
    {
        var f = new HistoryFixture();
        await f.ApproveAsync(dm);
        return f;
    }

    private static Task WebTextAsync(HistoryFixture f, Person from, Person to, uint id, long at)
        => f.FeedWebAsync(WebTopic.ForMessage(WebTopic.Text, to.PublicKey, from.PublicKey), id, at);

    private static Task<HistoryResult<bool>> MoveAsync(HistoryFixture f, Person who, params (KeyedConversationId Dm, long UpTo)[] cursors)
        => f.Service.SetCursorsAsync(who.Caller, new HistoryCursorsRequest(cursors.Select(c => new HistoryCursor(c.Dm.ToString(), c.UpTo)).ToArray()));

    private static async Task<long[]> StoredAsync(HistoryFixture f, ConversationId bucket)
        => (await f.StoredAsync(bucket)).Select(p => p.RelayTimeMs).ToArray();

    [Fact]
    public async Task AWebMessage_MakesBothKeysReaders_SoOneCursorAloneDeletesNothing()
    {
        using var f = await ApprovedAsync(AliceBob);
        await WebTextAsync(f, Alice, Bob, 1, 100);
        await WebTextAsync(f, Alice, Bob, 2, 200);

        Assert.True((await MoveAsync(f, Alice, (AliceBob, 200))).IsOk);
        Assert.Equal(new long[] { 200L, 100L }, await StoredAsync(f, AliceBob.Bucket)); // Bob has not said he has them

        Assert.True((await MoveAsync(f, Bob, (AliceBob, 100))).IsOk);
        Assert.Equal(new long[] { 200L }, await StoredAsync(f, AliceBob.Bucket));
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 200))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task AMeshPacket_NamesNoReader_SoAKeyThatNeverShowedUpHoldsNothingBack()
    {
        using var f = await ApprovedAsync(AliceBob);
        await f.FeedPkiAsync(Alice, Bob, 1, 100); // Direct off: on msh/, filed by the two keys
        await f.SyncAsync(Alice);

        Assert.True((await MoveAsync(f, Alice, (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task ASync_MakesTheCallerAReader_BeforeItCanPage()
    {
        using var f = await ApprovedAsync(AliceBob);
        await f.FeedPkiAsync(Alice, Bob, 1, 100); // on msh/: names no reader
        await f.SyncAsync(Bob);   // Bob's app shows up: from now on his cursor counts
        await f.SyncAsync(Alice); // Alice sent it, so she waits for nothing; Bob does

        Assert.True((await MoveAsync(f, Alice, (AliceBob, 100))).IsOk);
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceBob.Bucket));
        Assert.Single(await f.AllAsync(Bob, AliceBob));
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task ASyncAgain_LeavesAReadersCursorWhereItWas()
    {
        using var f = await ApprovedAsync(AliceBob);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 1, 100, RelayProperties.SourceWeb); // an unproven session's: no sender key, both wait for it
        await f.SyncAsync(Alice);
        await f.SyncAsync(Bob);
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 100))).IsOk);
        await f.SyncAsync(Bob);
        Assert.True((await MoveAsync(f, Alice, (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket.NodeBucket!));
    }

    [Fact]
    public async Task TheSender_IsNeverWaitedFor_SoTheRecipientsCursorAloneClearsItsText()
    {
        using var f = await ApprovedAsync(AliceBob);
        await WebTextAsync(f, Alice, Bob, 1, 100); // Alice never hears her own text back: her cursor stays below it
        await f.FeedPkiAsync(Alice, Bob, 2, 200);
        await f.SyncAsync(Bob);
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 200))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task AnUnprovenSendersPacket_WaitsForEveryReader()
    {
        using var f = await ApprovedAsync(AliceBob);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, 100, RelayProperties.SourceWeb);
        await f.SyncAsync(Alice);
        await f.SyncAsync(Bob);
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 100))).IsOk);
        Assert.Equal(new long[] { 100 }, await StoredAsync(f, AliceBob.Bucket.NodeBucket!)); // nobody proved it was Alice
    }

    [Fact]
    public async Task ADmWithARadio_IsClearedByTheWebAppAlone_BothBuckets()
    {
        using var f = await ApprovedAsync(AliceRadio);
        await f.FeedDirectAsync(Radio.Node, Alice.Node, 1, 100);       // the radio's: filed by the node pair
        await f.FeedPkiAsync(Alice, Radio, 2, 200);                     // Alice's: filed by the two keys
        Assert.Equal(new long[] { 200L }, await StoredAsync(f, AliceRadio.Bucket));
        await f.SyncAsync(Alice); // her only reader is herself, and she sent it: nobody waits for it
        Assert.Empty(await StoredAsync(f, AliceRadio.Bucket));
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceRadio.Bucket.NodeBucket!)); // the radio's waits for her

        Assert.True((await MoveAsync(f, Alice, (AliceRadio, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceRadio.Bucket.NodeBucket!));
        Assert.Empty(await StoredAsync(f, AliceRadio.Bucket));
    }

    [Fact]
    public async Task ADmThatIsNotStored_IsSkipped_AndTheRestMoves()
    {
        using var f = await ApprovedAsync(AliceBob);
        await f.FeedPkiAsync(Alice, Bob, 1, 100);
        Assert.True((await MoveAsync(f, Alice, (Person.Dm(Alice, Carol), 100), (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task ANonMember_Is403_AndNothingMoves()
    {
        using var f = await ApprovedAsync(AliceBob);
        await f.FeedPkiAsync(Alice, Bob, 1, 100);
        var r = await MoveAsync(f, Alice, (AliceBob, 100), (Person.Dm(Bob, Carol), 100));
        Assert.Equal(403, r.Failure?.Status);
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task AChannel_ABadEntry_OrANegativeTime_Is400_AndNothingMoves()
    {
        using var f = await ApprovedAsync(AliceBob);
        await f.FeedPkiAsync(Alice, Bob, 1, 100);
        var good = new HistoryCursor(AliceBob.ToString(), 100);
        foreach (var bad in new[] { new HistoryCursor(HistoryFixture.Fast.ToString(), 100), new HistoryCursor(Chans.DirectSide(HistoryFixture.Fast).ToString(), 100), new HistoryCursor("nonsense", 100), new HistoryCursor(AliceBob.ToString(), -1), null })
        {
            var r = await f.Service.SetCursorsAsync(Alice.Caller, new HistoryCursorsRequest([good, bad!]));
            Assert.Equal(400, r.Failure?.Status);
        }
        Assert.Equal(400, (await f.Service.SetCursorsAsync(Alice.Caller, new HistoryCursorsRequest(null!))).Failure?.Status);
        Assert.Equal(400, (await f.Service.SetCursorsAsync(Alice.Caller, new HistoryCursorsRequest(Enumerable.Repeat(good, ServicesLimits.MaxConversations + 1).ToArray()))).Failure?.Status);
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task AChannelsPackets_WaitForNobody_AndNoCursorDeletesThem()
    {
        var direct = Chans.DirectSide(HistoryFixture.Fast);
        using var f = new HistoryFixture();
        await f.ApproveAsync(direct, HistoryFixture.Fast);
        await f.SyncAsync(Alice, direct, HistoryFixture.Fast);
        await f.SyncAsync(Bob, direct, HistoryFixture.Fast);
        await f.FeedDirectChannelAsync(direct, Bob, 1, 100);
        await f.FeedDirectChannelAsync(direct, Alice, 2, 200);
        Assert.Equal([200L, 100L], (await f.AllAsync(Alice, direct)).Select(p => p.RelayTimeMs));
        Assert.Equal([200L, 100L], (await f.AllAsync(Bob, direct)).Select(p => p.RelayTimeMs));
        Assert.Equal(400, (await MoveAsync(f, Alice, (direct, 200))).Failure?.Status);
        Assert.Equal(new long[] { 200L, 100L }, await StoredAsync(f, direct.Bucket)); // both people have both now, and they stay
        // neither the messages nor the syncs made anybody a reader: a first cursor, put there by hand, waits for no other
        Assert.Equal(2, await f.Repository.SetCursorsAsync("nobody", [new Storage.CursorMove(direct.Bucket, 200)]));
    }

    [Fact]
    public async Task BeforeTheFirstConnack_Is503()
    {
        using var f = new HistoryFixture(connected: false);
        Assert.Equal(503, (await MoveAsync(f, Alice, (AliceBob, 1))).Failure?.Status);
    }

    [Fact]
    public async Task AStoreThatDoesNotAnswer_Is503_ForACursorAndForASyncThatWouldMakeAReader()
    {
        using var f = await ApprovedAsync(AliceBob);
        f.Link.Down = true;
        Assert.Equal(503, (await MoveAsync(f, Alice, (AliceBob, 1))).Failure?.Status);
        Assert.Equal(503, (await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest([]))).Failure?.Status);
    }
}
