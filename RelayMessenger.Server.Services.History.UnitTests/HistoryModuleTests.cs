using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

public sealed class HistoryModuleTests
{
    private static ServiceCollection Module(params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IHubNotifier>());
        services.AddSingleton<IApprovals>(new FakeApprovals());
        services.AddSingleton(Mock.Of<IHostEnvironment>(e => e.ContentRootPath == Path.Combine(Path.GetTempPath(), "no-such-folder"))); // where the state files would be
        services.AddHistoryModule(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());
        return services;
    }

    private static readonly (string, string?) Store = ("Store:Url", "http://192.168.1.13:5200");

    [Fact]
    public void WithAStore_ItIsOn_AndThePacketsAreThere()
    {
        var services = Module(Store);
        Assert.Contains(services, s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(HistoryTidy));
        Assert.Contains(services, s => s.ServiceType == typeof(IHostedService) && s.ImplementationFactory is not null); // the relay connection
        using var sp = services.BuildServiceProvider();
        var o = sp.GetRequiredService<IOptions<HistoryOptions>>().Value;
        Assert.Equal((true, 5), (o.Enabled, o.PingIntervalSeconds));
        Assert.IsType<RemoteHistoryRepository>(sp.GetRequiredService<IHistoryRepository>());
        Assert.NotNull(sp.GetService<IHistoryService>());
        Assert.NotNull(sp.GetService<HistoryIngest>());
    }

    [Fact]
    public void IsBoundFromTheHistorySection()
    {
        using var sp = Module(Store, ("History:PingIntervalSeconds", "9")).BuildServiceProvider();
        Assert.Equal(9, sp.GetRequiredService<IOptions<HistoryOptions>>().Value.PingIntervalSeconds);
    }

    [Theory]
    [InlineData(null, "true")]
    [InlineData("", "true")]
    [InlineData("", "false")]
    [InlineData("http://192.168.1.13:5200", "false")]
    public async Task WithoutAStore_OrSwitchedOff_OnlyItsSayIsThere_AndThatIsNo(string? url, string enabled)
    {
        var services = Module(("Store:Url", url), ("History:Enabled", enabled));
        // no relay connection, nothing that runs but the notice, no controller, no service behind one
        Assert.All(services.Where(s => s.ServiceType == typeof(IHostedService)), s => Assert.Equal(typeof(NoStoreNotice), s.ImplementationType));
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(IHistoryService) || s.ServiceType == typeof(HistoryIngest)
            || s.ServiceType == typeof(Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPartManager));
        await using var sp = services.BuildServiceProvider();
        var rule = Assert.Single(sp.GetServices<IApprovalRule>());
        Assert.Equal(ServicesErrors.NotReady, await rule.CheckAsync(ApprovalKinds.History, [HistoryFixture.Fast], []));
        Assert.Null(await rule.CheckAsync(ApprovalKinds.Broadcast, [HistoryFixture.Fast], []));
        Assert.Null(await rule.CheckAsync(ApprovalKinds.Notifications, [HistoryFixture.Fast], []));
        if (string.IsNullOrEmpty(url)) await rule.OnGoneAsync(ApprovalKinds.History, [HistoryFixture.Fast], []); // nothing to delete, and nothing to ask
    }

    [Fact]
    public async Task SwitchedOff_AnApprovalThatIsTakenBack_StillDeletesWhatTheStoreHas()
    {
        using var f = new HistoryFixture();
        await f.ApproveAsync(HistoryFixture.Fast);
        await f.FeedChannelAsync(HistoryFixture.Fast, 1, 1, at: 10);

        var services = Module(Store, ("History:Enabled", "false"));
        services.AddSingleton(f.Repository);
        await using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IApprovalRule>().OnGoneAsync(ApprovalKinds.History, [HistoryFixture.Fast], []);
        Assert.Equal(0, (await f.Repository.GetUsageAsync()).Total);
    }

    [Theory]
    [InlineData("true", 1)]
    [InlineData("false", 0)]
    public async Task WithoutAStore_OneLineInTheLogSaysSo_AndNoError(string enabled, int lines)
    {
        var log = new List<(LogLevel Level, string Text)>();
        var services = Module(("History:Enabled", enabled));
        services.AddSingleton<ILoggerFactory>(new ListLoggers(log));
        await using var sp = services.BuildServiceProvider();
        foreach (var hosted in sp.GetServices<IHostedService>()) await hosted.StartAsync(CancellationToken.None);
        Assert.Equal(lines, log.Count);
        Assert.All(log, l => { Assert.Equal(LogLevel.Information, l.Level); Assert.Contains("Store:Url", l.Text); });
    }

    [Fact]
    public void TheMembershipRuleIsRegistered_ForTheServiceToAsk()
    {
        using var sp = Module(Store).BuildServiceProvider();
        var membership = sp.GetRequiredService<Common.Membership.IMembership>();
        var who = Person.New();
        Assert.True(membership.IsMember(who.PublicKey, HistoryFixture.Fast, Chans.Proof(who, HistoryFixture.Fast)));
        Assert.False(membership.IsMember(who.PublicKey, HistoryFixture.Fast, null));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("61")]
    public void ABadPingInterval_FailsValidation(string seconds)
    {
        using var sp = Module(Store, ("History:PingIntervalSeconds", seconds)).BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<HistoryOptions>>().Value);
    }

    [Fact]
    public void TheModuleHasItsControllersAsAnApplicationPart()
    {
        var types = typeof(HistoryModule).Assembly.GetTypes().Where(t => t.Name.EndsWith("Controller", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["HistoryAdminController", "HistoryController"], types.Select(t => t.Name).Order());
        Assert.All(types, t => Assert.False(t.IsPublic)); // MVC would serve a public one by itself (ModuleControllers)
    }

    private sealed class ListLoggers(List<(LogLevel, string)> log) : ILoggerFactory, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => log.Add((logLevel, formatter(state, exception)));
    }
}
