using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>History's say before its approval is given, and what goes when the approval goes (docs/approvals-contract.md §4).</summary>
public sealed class HistoryApprovalRuleTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId FastDirect = Chans.DirectSide(HistoryFixture.Fast);
    private static readonly KeyedConversationId Hiking = HistoryFixture.Hiking;
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person SameNodeOne = Person.FromPrivate(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"));
    private static readonly Person SameNodeTwo = Person.FromPrivate(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"));

    private static async Task<string[]> BucketsAsync(HistoryFixture f) => (await f.Repository.GetUsageAsync()).Buckets.Select(b => b.Bucket.ToString()).ToArray();

    private static string[] Sorted(params ConversationId[] buckets) => buckets.Select(b => b.ToString()).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task OneKeyPerChannelBucket_StillHolds()
    {
        using var f = new HistoryFixture();
        var other = Chans.Sibling(Fast);
        await f.ApproveAsync(Fast, FastDirect);
        Assert.Equal(ServicesErrors.NameTaken, await f.TryApproveAsync(other));
        Assert.Equal(ServicesErrors.NameTaken, await f.TryApproveAsync(Chans.DirectSide(other), other)); // whatever else it is asked for with
        // that channel's Direct side alone is no trouble: its id is whole
        Assert.Null(await f.TryApproveAsync(Chans.DirectSide(other)));
        // ... until it is to gain the Broadcast side whose bucket is taken
        Assert.Equal(ServicesErrors.NameTaken, await f.TryApproveAsync(Chans.DirectSide(other), other));
        // another name or hash is unaffected, and so is the second key once the first is gone
        Assert.Null(await f.TryApproveAsync(KeyedConversationId.Channel("LongFast", (byte)(Fast.ChannelHash ^ 1), other.KeyId!)));
        await f.TakeBackAsync(Fast, FastDirect);
        Assert.Null(await f.TryApproveAsync(Chans.DirectSide(other), other));
    }

    [Fact]
    public async Task WhatIsApprovedAlready_MayBeCheckedAgain_AndGainASide()
    {
        using var f = new HistoryFixture();
        await f.Service.TidyAsync(); // as at every start
        await f.ApproveAsync(FastDirect);
        await f.FeedDirectChannelAsync(FastDirect, Bob, 1, at: 10);
        await f.SyncAsync(Alice, FastDirect);
        Assert.Null(await f.TryApproveAsync(FastDirect));
        Assert.Null(await f.Rule.CheckAsync(ApprovalKinds.History, [FastDirect, Fast], [FastDirect])); // named among the others by mistake: still itself
        Assert.Null(await f.TryApproveAsync(FastDirect, Fast));
        await f.FeedChannelAsync(Fast, 1, 2, at: 20);
        Assert.Equal(Sorted(Fast.Bucket, FastDirect.Bucket), await BucketsAsync(f)); // and the first side lost nothing by it
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task AStoreThatDoesNotAnswer_ApprovesNothing()
    {
        using var f = new HistoryFixture();
        f.Link.Down = true;
        foreach (var id in new[] { Fast, FastDirect, Person.Dm(Alice, Bob) }) Assert.Equal(ServicesErrors.NotReady, await f.TryApproveAsync(id));
        f.StoreIsBack();
        Assert.Null(await f.TryApproveAsync(Fast));
    }

    [Fact]
    public async Task OtherServices_AreNoneOfHistorysBusiness()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        foreach (var what in ApprovalKinds.All.Except([ApprovalKinds.History]))
        {
            f.Link.Down = true;
            Assert.Null(await f.Rule.CheckAsync(what, [Chans.Sibling(Fast)], [Fast]));
            f.StoreIsBack();
            await f.Rule.OnGoneAsync(what, [Fast], []);
        }
        Assert.Equal(1, (await f.Repository.GetUsageAsync()).Total);
        Assert.Empty(f.Nudges);
    }

    [Fact]
    public async Task TakenBack_EverythingStoredOfAllItsSidesGoesAtOnce_AndNothingElse()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast, FastDirect);
        await f.ApproveAsync(Hiking);
        await f.SyncAsync(Alice, Fast, FastDirect, Hiking);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        await f.FeedDirectChannelAsync(FastDirect, Bob, 2, at: 11);
        await f.FeedChannelAsync(Hiking, 1, 3, at: 12);
        await f.TakeBackAsync(Fast, FastDirect);
        Assert.Equal(Sorted(Hiking.Bucket), await BucketsAsync(f));
        Assert.Equal([Fast, FastDirect], f.Nudges);
        await f.FeedChannelAsync(Fast, 1, 4, at: 13); // and nothing is stored from the next packet on
        await f.FeedDirectChannelAsync(FastDirect, Bob, 5, at: 14);
        Assert.Equal(1, (await f.Repository.GetUsageAsync()).Total);
    }

    [Fact]
    public async Task TakenBack_WhileTheCallerGoesAway_StillDeletes()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.FeedChannelAsync(Fast, 1, 1, at: 10);
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        f.Approvals.Remove(ApprovalKinds.History, Fast);
        await f.Rule.OnGoneAsync(ApprovalKinds.History, [Fast], [], gone.Token);
        Assert.Empty(await BucketsAsync(f));
        Assert.Equal([Fast], f.Nudges);
    }

    [Fact]
    public async Task AMessageConversation_LeavesTheNodeBucketToAnotherThatSharesIt()
    {
        using var f = new HistoryFixture();
        Assert.Equal(SameNodeOne.Node, SameNodeTwo.Node);
        var one = Person.Dm(SameNodeOne, Bob);
        var two = Person.Dm(SameNodeTwo, Bob);          // another conversation whose keys map to the same node pair
        var nodeBucket = one.Bucket.NodeBucket!;
        Assert.Equal(nodeBucket, two.Bucket.NodeBucket);
        await f.ApproveAsync(one);
        await f.FeedPkiAsync(SameNodeOne, Bob, 1, at: 10);
        await f.FeedDirectAsync(Bob.Node, SameNodeOne.Node, 3, at: 12); // a radio's: filed by the node pair
        await f.ApproveAsync(two);
        await f.FeedPkiAsync(SameNodeTwo, Bob, 2, at: 13);
        Assert.Equal(Sorted(one.Bucket, two.Bucket, nodeBucket), await BucketsAsync(f));

        await f.TakeBackAsync(one);
        Assert.Equal(Sorted(two.Bucket, nodeBucket), await BucketsAsync(f)); // the key bucket goes, the node bucket is still two's
        await f.TakeBackAsync(two);
        Assert.Empty(await BucketsAsync(f));
    }
}
