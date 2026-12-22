using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.History;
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
/// The History module's one registration entry point (docs/relay-services-plan.md §2): its services, hosted services, storage,
/// options (section <see cref="Section"/>) and controllers. <see cref="IKeptConversations"/> and
/// the access subscriber are always registered; with <c>History:Enabled</c> false there is no relay connection and the
/// routes are 404, as an app is told of every module that is off.
/// </summary>
public static class HistoryModule
{
    public const string Section = "History";

    /// <summary>Where the relay account is read from (<c>History:Relay</c>).</summary>
    public const string RelaySection = Section + ":Relay";

    /// <summary>The keep store's file name, under <c>Services:StateDirectory</c>.</summary>
    public const string StateFileName = "history.json";

    /// <summary>The longest one call to the store may take. It is on the LAN and answers from memory.</summary>
    private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(5);

    public static IServiceCollection AddHistoryModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<HistoryOptions>().Bind(configuration.GetSection(Section)).ValidateOnStart();
        services.AddOptions<ServicesOptions>().Bind(configuration.GetSection(ServicesOptions.Section)); // the state directory
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HistoryOptions>, HistoryOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddMembership();

        services.TryAddSingleton<IKeepStore>(sp => new JsonKeepStore(
            StateFiles.PathOf(sp, StateFileName), sp.GetRequiredService<ILogger<JsonKeepStore>>()));
        services.AddStoreOptions(configuration);
        var remote = !string.IsNullOrEmpty(configuration[$"{StoreOptions.Section}:Url"]);
        services.TryAddSingleton<IHistoryRepository>(sp =>
        {
            if (!remote) return new MemoryHistoryRepository(sp.GetRequiredService<IOptions<HistoryOptions>>().Value.MaxPackets);
            var store = sp.GetRequiredService<IOptions<StoreOptions>>().Value;
            var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }; // one client for good: look its name up again now and then
            return new RemoteHistoryRepository(new HttpClient(handler) { BaseAddress = new Uri(store.Url), Timeout = StoreTimeout }, store.Key,
                sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton<HistoryRelayState>();
        services.TryAddSingleton<KeptConversations>();
        services.TryAddSingleton<IKeptConversations>(sp => sp.GetRequiredService<KeptConversations>());
        services.TryAddSingleton<IHistoryService, HistoryService>();
        services.AddSingleton<IAccessSubscriber, HistoryAccessSubscriber>();

        if (!configuration.GetSection(Section).GetValue(nameof(HistoryOptions.Enabled), true)) return services;

        services.TryAddSingleton<HistoryIngest>();
        services.AddRelayConnection<HistoryIngest>("history", RelaySection,
            TimeSpan.FromSeconds(configuration.GetSection(Section).GetValue(nameof(HistoryOptions.PingIntervalSeconds), HistoryOptions.DefaultPingIntervalSeconds)));
        if (remote) services.AddHostedService<HistoryTidy>();
        return services.AddModuleControllers(typeof(HistoryModule).Assembly);
    }
}
