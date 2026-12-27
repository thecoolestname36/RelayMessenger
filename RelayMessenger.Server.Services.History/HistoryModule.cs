using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;

namespace RelayMessenger.Server.Services.History;

/// <summary>
/// The History module's one registration entry point (docs/relay-services-plan.md §2): its services, hosted services, the store's
/// caller, options (section <see cref="Section"/>) and controllers. History is on only with a store (<c>Store:Url</c>): this host holds
/// no stored packet. Without one, or with <c>History:Enabled</c> false, there is no relay connection and the routes are 404, as an app is
/// told of every module that is off. What is always there is History's say in the approvals (<see cref="HistoryApprovalRule"/>): then a no.
/// </summary>
public static class HistoryModule
{
    public const string Section = "History";

    /// <summary>The longest one call to the store may take. It is on the LAN and answers from memory.</summary>
    private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(5);

    public static IServiceCollection AddHistoryModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<HistoryOptions>().Bind(configuration.GetSection(Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HistoryOptions>, HistoryOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddStoreOptions(configuration);

        var enabled = configuration.GetSection(Section).GetValue(nameof(HistoryOptions.Enabled), true);
        var hasStore = !string.IsNullOrEmpty(configuration[$"{StoreOptions.Section}:Url"]);
        services.AddSingleton<IApprovalRule>(sp => new HistoryApprovalRule(enabled && hasStore, sp.GetService<HistoryCleanup>(), sp.GetService<ChannelMembers>(),
            sp.GetRequiredService<IHubNotifier>(), sp.GetRequiredService<ILogger<HistoryApprovalRule>>()));
        if (!hasStore)
        {
            if (enabled) services.AddHostedService<NoStoreNotice>();
            return services;
        }

        // Also while History is switched off: an approval that is taken back then still deletes what the store has of it.
        services.TryAddSingleton<IHistoryRepository>(sp =>
        {
            var store = sp.GetRequiredService<IOptions<StoreOptions>>().Value;
            var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }; // one client for good: look its name up again now and then
            return new RemoteHistoryRepository(new HttpClient(handler) { BaseAddress = new Uri(store.Url), Timeout = StoreTimeout }, store.Key,
                sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton(sp => new ChannelMembers(StateFiles.PathOf(sp, ChannelMembers.FileName), sp.GetRequiredService<ILogger<ChannelMembers>>()));
        services.TryAddSingleton<HistoryCleanup>();
        if (!enabled) return services;

        services.AddMembership();
        services.TryAddSingleton<ApprovedHistory>();
        services.TryAddSingleton<HistoryRelayState>();
        services.TryAddSingleton<IHistoryService, HistoryService>();
        services.TryAddSingleton<HistoryIngest>();
        services.AddRelayConnection<HistoryIngest>("history",
            TimeSpan.FromSeconds(configuration.GetSection(Section).GetValue(nameof(HistoryOptions.PingIntervalSeconds), HistoryOptions.DefaultPingIntervalSeconds)));
        services.AddHostedService<HistoryTidy>();
        return services.AddModuleControllers(typeof(HistoryModule).Assembly);
    }
}
