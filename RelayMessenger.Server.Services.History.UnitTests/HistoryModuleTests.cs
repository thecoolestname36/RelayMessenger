using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
        var r = await sp.GetRequiredService<IHistoryService>().SyncAsync(new HistoryCaller("k", 1), new HistorySyncRequest([]));
        Assert.Equal(503, r.Failure!.Status);
        Assert.False(File.Exists(Path.Combine(_dir, HistoryModule.StateFileName))); // a disabled module never touches the file
    }

    [Fact]
    public async Task IKeptConversationsIsTheServicesOwnInstance_SoItsUnkeptEventReachesPush()
    {
        using var sp = Build();
        var raised = new List<KeyedConversationId>();
        sp.GetRequiredService<IKeptConversations>().Unkept += raised.Add;
        var service = sp.GetRequiredService<IHistoryService>();
        var who = new HistoryCaller(Person.New().Key, 0x1234);
        await service.AddLeaseAsync(who, HistoryFixture.Fast.ToString());
        await service.RemoveLeaseAsync(who, HistoryFixture.Fast.ToString());
        Assert.Equal([HistoryFixture.Fast], raised);
        Assert.Same(sp.GetRequiredService<KeptConversations>(), sp.GetRequiredService<IKeptConversations>());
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
        await sp.GetRequiredService<IHistoryService>().KeepAsync(new HistoryCaller("a", 1), HistoryFixture.Fast.ToString());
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
        var types = typeof(HistoryModule).Assembly.GetTypes().Where(t => t.Namespace == "RelayMessenger.Server.Services.History.Controllers" && t.IsPublic && !t.IsAbstract).Select(t => t.Name);
        Assert.Equal(["HistoryAdminController", "HistoryController", "LeasesController"], types.Order());
    }
}
