using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>History and the store process (docs/store-plan.md): restarts of either side, and a store that does not answer.</summary>
public sealed class StoreOutageTests
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId Hiking = HistoryFixture.Hiking;
    private static readonly Person Alice = Person.New();

    private static HistoryPageRequest PageFast(Person who) => new([Chans.Entry(who, Fast)], 0, null, 10);

    [Fact]
    public async Task WhileTheStoreIsDown_ReadsAre503_AndPacketsAreSkippedWithoutAFailure()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.SyncAsync(Alice, Fast);
        await f.FeedChannelAsync(Fast, 1, 1, HistoryFixture.Epoch + 10);

        f.Link.Down = true;
        await f.FeedChannelAsync(Fast, 1, 2, HistoryFixture.Epoch + 20); // does not throw
        Assert.Equal(503, (await f.Service.SyncAsync(Alice.Caller, Chans.Sync(Alice, Fast))).Failure!.Status);
        Assert.Equal(503, (await f.Service.PageAsync(Alice.Caller, PageFast(Alice))).Failure!.Status);
        Assert.Equal(503, (await f.Service.OverviewAsync()).Failure!.Status);
        Assert.Equal(503, (await f.Service.PurgeAsync(new AdminPurgeBody(Everything: true))).Failure!.Status);
        f.Connect(HistoryFixture.Epoch + 25); // a relay reconnect meanwhile does not throw either

        f.StoreIsBack();
        await f.FeedChannelAsync(Fast, 1, 3, HistoryFixture.Epoch + 30);
        Assert.Equal([HistoryFixture.Epoch + 30, HistoryFixture.Epoch + 10], (await f.AllAsync(Alice, Fast)).Select(p => p.RelayTimeMs));
        Assert.Equal(HistoryFixture.Epoch, (await f.SyncAsync(Alice, Fast)).EpochMs);
    }

    [Fact]
    public async Task ServicesRestarts_TheStoreKeepsItsPacketsItsEpochAndItsMembers()
    {
        using var before = new HistoryFixture();
        await before.ApproveAsync(Fast, Chans.DirectSide(Fast));
        await before.SyncAsync(Alice, Fast);
        await before.FeedChannelAsync(Fast, 1, 1, HistoryFixture.Epoch + 10);

        using var after = new HistoryFixture(connected: false, store: before.Store, state: before.State);
        after.Approvals.Add(ApprovalKinds.History, Fast, Chans.DirectSide(Fast)); // Access has it saved
        after.Connect(HistoryFixture.Epoch + 60_000);
        await after.Service.TidyAsync(); // deletes nothing of it
        Assert.Equal(HistoryFixture.Epoch, (await after.SyncAsync(Alice, Fast)).EpochMs);
        Assert.Single(await after.AllAsync(Alice, Fast));
        Assert.Empty(await after.AllAsync(Person.New(), Fast));
    }

    [Fact]
    public async Task TheStoreRestarts_TheNextSyncSaysNothingOlderExists()
    {
        using var f = new HistoryFixture(connected: false);
        f.Relay.Connected(new Common.Relay.RelayConnected(HistoryFixture.Epoch, Common.Relay.Moment.Now(f.Time))); // the store came up empty after History connected
        f.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HistoryFixture.Epoch + 600_000 - HistoryRelayState.AliveMarginMs, (await f.SyncAsync(Alice, Fast)).EpochMs);
    }

    [Fact]
    public async Task ADeletionTheStoreMissed_IsMadeWhenItAnswers_AndUntilThenNothingIsApprovedOnTopOfIt()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(Fast);
        await f.ApproveAsync(Hiking);
        await f.SyncAsync(Alice, Fast, Hiking);
        await f.FeedChannelAsync(Fast, 1, 1, HistoryFixture.Epoch + 10);
        await f.FeedChannelAsync(Hiking, 1, 2, HistoryFixture.Epoch + 20);
        await f.Service.TidyAsync();
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total); // what is approved is left alone

        f.Link.Down = true;
        await f.TakeBackAsync(Fast);
        Assert.Equal([Fast], f.Nudges);
        await f.Service.TidyAsync();                         // still down: tried again later
        f.StoreIsBack();
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total);
        Assert.Empty(await f.AllAsync(Alice, Fast)); // not served, although it is there
        Assert.Equal(ServicesErrors.NotReady, await f.TryApproveAsync(Fast));
        Assert.Equal(ServicesErrors.NotReady, await f.TryApproveAsync(Chans.Sibling(Fast))); // another group's channel must never get to see it
        Assert.Null(await f.TryApproveAsync(Chans.DirectSide(Fast)));

        await f.Service.TidyAsync();
        Assert.Equal(Hiking.Bucket, Assert.Single((await f.Repository.GetUsageAsync()).Buckets).Bucket);
        Assert.Null(await f.TryApproveAsync(Fast));
    }

    [Fact]
    public async Task WhatIsLeftFromBeforeAStart_IsDeleted_AlsoABucketWithNoPacket()
    {
        using var before = new HistoryFixture();
        await before.ApproveAsync(Fast);
        await before.ApproveAsync(Hiking);
        await before.SyncAsync(Alice, Fast, Hiking);
        await before.FeedChannelAsync(Fast, 1, 1, HistoryFixture.Epoch + 10);

        using var after = new HistoryFixture(store: before.Store); // its approvals went while it was off
        Assert.Equal(ServicesErrors.NotReady, await after.TryApproveAsync(Fast));
        await after.Service.TidyAsync();
        Assert.Empty((await after.Repository.GetUsageAsync()).Buckets);
        Assert.Null(await after.TryApproveAsync(Fast));
    }

    [Theory]
    [InlineData("192.168.1.13:5200", "")]
    [InlineData("ws://192.168.1.13:5200", "")]
    [InlineData("http://192.168.1.13:5200/history", "")]
    [InlineData("http://192.168.1.13:5200", "two words")]
    public void ABadStoreSetting_FailsValidation(string url, string key)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHistoryModule(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Url"] = url, ["Store:Key"] = key }).Build());
        using var sp = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<StoreOptions>>().Value);
    }
}
