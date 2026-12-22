using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History;

/// <summary>
/// The History module's one registration entry point (docs/relay-services-plan.md §2): its services, hosted services, storage,
/// options (section <see cref="Section"/>) and controllers (<c>AddApplicationPart</c>). <see cref="IKeptConversations"/> and
/// the access subscriber are always registered; with <c>History:Enabled</c> false there is no relay connection and every
/// call answers 503 <c>not-ready</c>.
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
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HistoryOptions>, HistoryOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddMembership();

        services.TryAddSingleton<IKeepStore>(sp => new JsonKeepStore(
            Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, configuration[$"{ServicesOptions.Section}:StateDirectory"] ?? ".", StateFileName),
            sp.GetRequiredService<ILogger<JsonKeepStore>>()));
        services.AddStoreOptions(configuration);
        var remote = !string.IsNullOrEmpty(configuration[$"{StoreOptions.Section}:Url"]);
        services.TryAddSingleton<IHistoryRepository>(sp =>
        {
            if (!remote) return new MemoryHistoryRepository(sp.GetRequiredService<IOptions<HistoryOptions>>().Value.MaxPackets);
            var store = sp.GetRequiredService<IOptions<StoreOptions>>().Value;
            return new RemoteHistoryRepository(new HttpClient { BaseAddress = new Uri(store.Url), Timeout = StoreTimeout }, store.Key,
                sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton<HistoryRelayState>();
        services.TryAddSingleton<KeptConversations>();
        services.TryAddSingleton<IKeptConversations>(sp => sp.GetRequiredService<KeptConversations>());
        services.TryAddSingleton<IHistoryService, HistoryService>();
        services.AddSingleton<IAccessSubscriber, HistoryAccessSubscriber>();

        if (configuration.GetSection(Section).GetValue("Enabled", true))
        {
            services.TryAddSingleton<HistoryIngest>();
            services.AddRelayConnection<HistoryIngest>("history", RelaySection,
                TimeSpan.FromSeconds(configuration.GetSection(Section).GetValue("PingIntervalSeconds", HistoryOptions.DefaultPingIntervalSeconds)));
            if (remote) services.AddHostedService<HistoryTidy>();
        }

        services.AddControllers()
            .AddApplicationPart(typeof(HistoryModule).Assembly)
            .AddJsonOptions(o =>
            {
                o.JsonSerializerOptions.TypeInfoResolverChain.Insert(0, ServicesJsonContext.Default);
                o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull; // as ServicesJson.Options: nulls are left out
            });
        return services;
    }
}
