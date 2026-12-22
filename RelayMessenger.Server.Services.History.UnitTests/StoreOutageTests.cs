using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>History with its packets in the store process (docs/store-plan.md): restarts of either side, and a store that does not answer.</summary>
public sealed class StoreOutageTests
{
    private static HistorySyncRequest SyncFast(Person who) => Chans.Sync(who, HistoryFixture.Fast);

    private static HistoryPageRequest PageFast(Person who) => new([Chans.Page(who, HistoryFixture.Fast)], 0, null, 10);

    [Fact]
    public async Task WhileTheStoreIsDown_ReadsAre503_AndPacketsAreSkippedWithoutAFailure()
    {
        using var f = new HistoryFixture();
        var who = Person.New();
        await f.KeepAsync(HistoryFixture.Fast);
        await f.FeedChannelAsync(HistoryFixture.Fast, 1, 1, HistoryFixture.Epoch + 10);

        f.Flaky.Down = true;
        await f.FeedChannelAsync(HistoryFixture.Fast, 1, 2, HistoryFixture.Epoch + 20); // does not throw
        Assert.Equal(503, (await f.Service.SyncAsync(who.Caller, SyncFast(who))).Failure!.Status);
        Assert.Equal(503, (await f.Service.PageAsync(who.Caller, PageFast(who))).Failure!.Status);
        Assert.Equal(503, (await f.Service.OverviewAsync()).Failure!.Status);
        Assert.Equal(503, (await f.Service.PurgeAsync(new RelayMessenger.Shared.Services.AdminPurgeBody(Everything: true))).Failure!.Status);
        f.Connect(HistoryFixture.Epoch + 25); // a relay reconnect meanwhile does not throw either

        f.Flaky.Down = false;
        await f.FeedChannelAsync(HistoryFixture.Fast, 1, 3, HistoryFixture.Epoch + 30);
        Assert.Equal([HistoryFixture.Epoch + 30, HistoryFixture.Epoch + 10], (await f.AllAsync(who, HistoryFixture.Fast)).Select(p => p.RelayTimeMs));
        Assert.Equal(HistoryFixture.Epoch, (await f.Service.SyncAsync(who.Caller, SyncFast(who))).Value!.EpochMs);
    }

    [Fact]
    public async Task ServicesRestarts_TheStoreKeepsItsPacketsAndItsEpoch()
    {
        using var before = new HistoryFixture();
        await before.KeepAsync(HistoryFixture.Fast);
        await before.FeedChannelAsync(HistoryFixture.Fast, 1, 1, HistoryFixture.Epoch + 10);

        using var after = new HistoryFixture(connected: false, repository: before.Repository);
        await after.KeepAsync(HistoryFixture.Fast);
        after.Connect(HistoryFixture.Epoch + 60_000);
        var who = Person.New();
        Assert.Equal(HistoryFixture.Epoch, (await after.Service.SyncAsync(who.Caller, SyncFast(who))).Value!.EpochMs);
        Assert.Single(await after.AllAsync(who, HistoryFixture.Fast));
    }

    [Fact]
    public async Task TheStoreRestarts_TheNextSyncSaysNothingOlderExists()
    {
        using var f = new HistoryFixture(connected: false, repository: new MemoryHistoryRepository(10));
        f.Relay.Connected(new Common.Relay.RelayConnected(HistoryFixture.Epoch, Common.Relay.Moment.Now(f.Time))); // the store came up empty after History connected
        f.Time.Advance(TimeSpan.FromMinutes(10));
        var who = Person.New();
        var sync = (await f.Service.SyncAsync(who.Caller, SyncFast(who))).Value!;
        Assert.Equal(HistoryFixture.Epoch + 600_000 - HistoryRelayState.AliveMarginMs, sync.EpochMs);
    }

    [Fact]
    public async Task AnUnkeepTheStoreMissed_StillStands_AndItsPacketsGoWhenItAnswers()
    {
        using var f = new HistoryFixture();
        await f.KeepAsync(HistoryFixture.Fast);
        await f.KeepAsync(HistoryFixture.Hiking);
        await f.FeedChannelAsync(HistoryFixture.Fast, 1, 1, HistoryFixture.Epoch + 10);
        await f.FeedChannelAsync(HistoryFixture.Hiking, 1, 2, HistoryFixture.Epoch + 20);
        await f.Service.TidyAsync();
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total); // what is kept is left alone

        f.Flaky.Down = true;
        Assert.True((await f.Service.UnkeepAsync(HistoryFixture.Admin.Caller, HistoryFixture.Fast.ToString())).IsOk);
        await f.Service.TidyAsync();                         // still down: tried again later
        f.Flaky.Down = false;
        Assert.Equal(2, (await f.Repository.GetUsageAsync()).Total);
        await f.Service.TidyAsync();
        Assert.Equal(HistoryFixture.Hiking.Bucket, Assert.Single((await f.Repository.GetUsageAsync()).Buckets).Bucket);
    }

    [Theory]
    [InlineData(null, typeof(MemoryHistoryRepository), false)]
    [InlineData("", typeof(MemoryHistoryRepository), false)]
    [InlineData("http://192.168.1.13:5200", typeof(RemoteHistoryRepository), true)]
    public void StoreUrl_DecidesWhereThePacketsLive(string? url, Type repository, bool tidies)
    {
        var services = Module(url, "secret");
        Assert.Equal(tidies, services.Any(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(HistoryTidy)));
        using var sp = services.BuildServiceProvider();
        Assert.IsType(repository, sp.GetRequiredService<IHistoryRepository>());
    }

    [Theory]
    [InlineData("192.168.1.13:5200", "")]
    [InlineData("ws://192.168.1.13:5200", "")]
    [InlineData("http://192.168.1.13:5200/history", "")]
    [InlineData("http://192.168.1.13:5200", "two words")]
    public void ABadStoreSetting_FailsValidation(string url, string key)
    {
        using var sp = Module(url, key).BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<StoreOptions>>().Value);
    }

    private static ServiceCollection Module(string? url, string key)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHistoryModule(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Url"] = url, ["Store:Key"] = key }).Build());
        return services;
    }
}
