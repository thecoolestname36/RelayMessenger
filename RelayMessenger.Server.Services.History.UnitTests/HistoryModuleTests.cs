using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

public sealed class HistoryModuleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "history-module-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private ServiceProvider Build(Dictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?> { ["Services:StateDirectory"] = _dir };
        foreach (var (k, v) in settings ?? []) values[k] = v;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IHostEnvironment>(e => e.ContentRootPath == Path.GetTempPath()));
        services.AddSingleton(Mock.Of<IHubNotifier>());
        services.AddSingleton(Mock.Of<IAccessRequestLookup>());
        services.AddSingleton(Mock.Of<ITrustedUsers>());
        services.AddHistoryModule(config);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Defaults_AreEnabled_50000Packets_5SecondPings()
    {
        using var sp = Build();
        var o = sp.GetRequiredService<IOptions<HistoryOptions>>().Value;
        Assert.True(o.Enabled);
        Assert.Equal(50_000, o.MaxPackets);
        Assert.Equal(5, o.PingIntervalSeconds);
        Assert.NotNull(sp.GetService<HistoryIngest>());
    }

    [Fact]
    public void IsBoundFromTheHistorySection()
    {
        using var sp = Build(new() { ["History:MaxPackets"] = "123", ["History:PingIntervalSeconds"] = "9", ["History:Relay:Username"] = "svc", ["History:Relay:Password"] = "pw" });
        var o = sp.GetRequiredService<IOptions<HistoryOptions>>().Value;
        Assert.Equal((123, 9, "svc", "pw"), (o.MaxPackets, o.PingIntervalSeconds, o.Relay.Username, o.Relay.Password));
    }

    [Fact]
    public async Task KeptConversationsAndTheAccessSubscriber_AreAlwaysRegistered_EvenWhenDisabled()
    {
        using var sp = Build(new() { ["History:Enabled"] = "false" });
        var kept = sp.GetRequiredService<IKeptConversations>();
        Assert.False(kept.IsEnabled);
        Assert.False(await kept.IsKeptAsync(HistoryFixture.Fast));
        Assert.Single(sp.GetServices<IAccessSubscriber>());
        Assert.Null(sp.GetService<HistoryIngest>());   // no relay connection is made
        var r = await sp.GetRequiredService<IHistoryService>().SyncAsync(new HistoryCaller(Person.New().Key), new HistorySyncRequest([]));
        Assert.Equal(503, r.Failure!.Status);
        Assert.False(File.Exists(Path.Combine(_dir, HistoryModule.StateFileName))); // a disabled module never touches the file
    }

    [Fact]
    public async Task IKeptConversationsIsTheServicesOwnInstance_AndSeesALease()
    {
        using var sp = Build();
        var service = sp.GetRequiredService<IHistoryService>();
        var who = Person.New();
        await service.AddLeaseAsync(who.Caller, Chans.Lease(who, HistoryFixture.Fast));
        var kept = sp.GetRequiredService<IKeptConversations>();
        Assert.True(await kept.IsKeptAsync(HistoryFixture.Fast));
        Assert.Same(sp.GetRequiredService<KeptConversations>(), kept);
    }

    [Fact]
    public void TheMembershipRuleIsRegistered_ForTheServiceToAsk()
    {
        using var sp = Build();
        var membership = sp.GetRequiredService<Common.Membership.IMembership>();
        var who = Person.New();
        Assert.True(membership.IsMember(who.PublicKey, HistoryFixture.Fast, Chans.Proof(who, HistoryFixture.Fast)));
        Assert.False(membership.IsMember(who.PublicKey, HistoryFixture.Fast, null));
    }

    [Fact]
    public async Task TheKeepStore_LivesInTheStateDirectory()
    {
        Directory.CreateDirectory(_dir);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Services:StateDirectory"] = _dir }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IHostEnvironment>(e => e.ContentRootPath == "/nowhere"));
        services.AddSingleton(Mock.Of<IHubNotifier>());
        services.AddSingleton(Mock.Of<IAccessRequestLookup>());
        services.AddSingleton(Mock.Of<ITrustedUsers>());
        services.AddHistoryModule(config);
        await using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IHistoryService>().KeepAsync(HistoryFixture.Admin.Caller, Chans.Keep(HistoryFixture.Admin, HistoryFixture.Fast));
        Assert.True(File.Exists(Path.Combine(_dir, HistoryModule.StateFileName)));
    }

    [Theory]
    [InlineData("History:MaxPackets", "0")]
    [InlineData("History:PingIntervalSeconds", "0")]
    [InlineData("History:PingIntervalSeconds", "61")]
    public void BadOptions_FailValidation(string key, string value)
    {
        using var sp = Build(new() { [key] = value });
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<HistoryOptions>>().Value);
    }

    [Fact]
    public void TheModuleHasItsControllersAsAnApplicationPart()
    {
        var types = typeof(HistoryModule).Assembly.GetTypes().Where(t => t.Name.EndsWith("Controller", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["HistoryAdminController", "HistoryController", "LeasesController"], types.Select(t => t.Name).Order());
        Assert.All(types, t => Assert.False(t.IsPublic)); // MVC would serve a public one by itself (ModuleControllers)
    }
}
