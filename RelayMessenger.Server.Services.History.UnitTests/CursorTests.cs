using System.Buffers.Binary;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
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

    private static async Task<HistoryFixture> LeasedAsync(KeyedConversationId dm, Person by)
    {
        var f = new HistoryFixture();
        Assert.True((await f.Service.AddLeaseAsync(by.Caller, Chans.Lease(by, dm))).IsOk);
        return f;
    }

    private static Task WebTextAsync(HistoryFixture f, Person from, Person to, uint id, long at)
    {
        var payload = new byte[60];
        payload[0] = WebMessage.Version;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(1), id);
        return f.FeedAsync(WebTopic.Build(WebTopic.Text, to.PublicKey, from.PublicKey).Topic, payload, HistoryFixture.Props(RelayProperties.SourceWebProven, at, from.Key));
    }

    private static Task<HistoryResult<bool>> MoveAsync(HistoryFixture f, Person who, params (KeyedConversationId Dm, long UpTo)[] cursors)
        => f.Service.SetCursorsAsync(who.Caller, new HistoryCursorsRequest(cursors.Select(c => new HistoryCursor(c.Dm.ToString(), c.UpTo)).ToArray()));

    private static async Task SyncAsync(HistoryFixture f, Person who) => Assert.True((await f.Service.SyncAsync(who.Caller, new HistorySyncRequest([]))).IsOk);

    private static async Task<long[]> StoredAsync(HistoryFixture f, ConversationId bucket)
        => (await f.Repository.GetPageAsync([new PageSource(bucket, 0)], null, 500)).Packets.Select(p => p.RelayTimeMs).ToArray();

    [Fact]
    public async Task AWebMessage_MakesBothKeysReaders_SoOneCursorAloneDeletesNothing()
    {
        var f = await LeasedAsync(AliceBob, Alice);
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
        var f = await LeasedAsync(AliceBob, Alice);
        await f.FeedPkiAsync(Alice, Bob, 1, 100); // Direct off: on msh/, filed by the two keys
        await SyncAsync(f, Alice);

        Assert.True((await MoveAsync(f, Alice, (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task ASync_MakesTheCallerAReader_BeforeItCanPage()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        await f.FeedPkiAsync(Alice, Bob, 1, 100); // on msh/: names no reader
        await SyncAsync(f, Bob);   // Bob's app shows up: from now on his cursor counts
        await SyncAsync(f, Alice); // Alice sent it, so she waits for nothing; Bob does

        Assert.True((await MoveAsync(f, Alice, (AliceBob, 100))).IsOk);
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceBob.Bucket));
        Assert.Single(await f.AllAsync(Bob, AliceBob));
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task ASyncAgain_LeavesAReadersCursorWhereItWas()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        await f.FeedDirectAsync(Bob.Node, Alice.Node, 1, 100, RelayProperties.SourceWeb); // an unproven session's: no sender key, both wait for it
        await SyncAsync(f, Alice);
        await SyncAsync(f, Bob);
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 100))).IsOk);
        await SyncAsync(f, Bob);
        Assert.True((await MoveAsync(f, Alice, (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket.NodeBucket!));
    }

    [Fact]
    public async Task TheSender_IsNeverWaitedFor_SoTheRecipientsCursorAloneClearsItsText()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        await WebTextAsync(f, Alice, Bob, 1, 100); // Alice never hears her own text back: her cursor stays below it
        await f.FeedPkiAsync(Alice, Bob, 2, 200);
        await SyncAsync(f, Bob);
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 200))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task AnUnprovenSendersPacket_WaitsForEveryReader()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, 100, RelayProperties.SourceWeb);
        await SyncAsync(f, Alice);
        await SyncAsync(f, Bob);
        Assert.True((await MoveAsync(f, Bob, (AliceBob, 100))).IsOk);
        Assert.Equal(new long[] { 100 }, await StoredAsync(f, AliceBob.Bucket.NodeBucket!)); // nobody proved it was Alice
    }

    [Fact]
    public async Task ADmWithARadio_IsClearedByTheWebAppAlone_BothBuckets()
    {
        var f = await LeasedAsync(AliceRadio, Alice);
        await f.FeedDirectAsync(Radio.Node, Alice.Node, 1, 100);       // the radio's: filed by the node pair
        await f.FeedPkiAsync(Alice, Radio, 2, 200);                     // Alice's: filed by the two keys
        Assert.Equal(new long[] { 200L }, await StoredAsync(f, AliceRadio.Bucket));
        await SyncAsync(f, Alice); // her only reader is herself, and she sent it: nobody waits for it
        Assert.Empty(await StoredAsync(f, AliceRadio.Bucket));
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceRadio.Bucket.NodeBucket!)); // the radio's waits for her

        Assert.True((await MoveAsync(f, Alice, (AliceRadio, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceRadio.Bucket.NodeBucket!));
        Assert.Empty(await StoredAsync(f, AliceRadio.Bucket));
    }

    [Fact]
    public async Task ADmThatIsNotStored_IsSkipped_AndTheRestMoves()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        await f.FeedPkiAsync(Alice, Bob, 1, 100);
        Assert.True((await MoveAsync(f, Alice, (Person.Dm(Alice, Carol), 100), (AliceBob, 100))).IsOk);
        Assert.Empty(await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task ANonMember_Is403_AndNothingMoves()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        await f.FeedPkiAsync(Alice, Bob, 1, 100);
        var r = await MoveAsync(f, Alice, (AliceBob, 100), (Person.Dm(Bob, Carol), 100));
        Assert.Equal(403, r.Failure?.Status);
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task AChannel_ABadEntry_OrANegativeTime_Is400_AndNothingMoves()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        await f.FeedPkiAsync(Alice, Bob, 1, 100);
        var good = new HistoryCursor(AliceBob.ToString(), 100);
        foreach (var bad in new[] { new HistoryCursor(HistoryFixture.Fast.ToString(), 100), new HistoryCursor("nonsense", 100), new HistoryCursor(AliceBob.ToString(), -1), null })
        {
            var r = await f.Service.SetCursorsAsync(Alice.Caller, new HistoryCursorsRequest([good, bad!]));
            Assert.Equal(400, r.Failure?.Status);
        }
        Assert.Equal(400, (await f.Service.SetCursorsAsync(Alice.Caller, new HistoryCursorsRequest(null!))).Failure?.Status);
        Assert.Equal(400, (await f.Service.SetCursorsAsync(Alice.Caller, new HistoryCursorsRequest(Enumerable.Repeat(good, ServicesLimits.MaxConversations + 1).ToArray()))).Failure?.Status);
        Assert.Equal(new long[] { 100L }, await StoredAsync(f, AliceBob.Bucket));
    }

    [Fact]
    public async Task BeforeTheFirstConnack_OrWithHistoryOff_Is503()
    {
        Assert.Equal(503, (await MoveAsync(new HistoryFixture(connected: false), Alice, (AliceBob, 1))).Failure?.Status);
        Assert.Equal(503, (await MoveAsync(new HistoryFixture(enabled: false), Alice, (AliceBob, 1))).Failure?.Status);
    }

    [Fact]
    public async Task AStoreThatDoesNotAnswer_Is503_ForACursorAndForASyncThatWouldMakeAReader()
    {
        var f = await LeasedAsync(AliceBob, Alice);
        f.Flaky.Down = true;
        Assert.Equal(503, (await MoveAsync(f, Alice, (AliceBob, 1))).Failure?.Status);
        Assert.Equal(503, (await f.Service.SyncAsync(Alice.Caller, new HistorySyncRequest([]))).Failure?.Status);
    }
}
