using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>Registers a module's relay connection (docs/relay-services-plan.md §2 Common, <c>RelayConnection</c>).</summary>
public static class RelayConnectionExtensions
{
    /// <summary>
    /// A hosted MQTT 5 subscriber for <typeparamref name="THandler"/> (resolved from DI; the module registers it): the relay
    /// at <c>Services:RelayUrl</c> (<c>ws(s)://…/msh</c> or <c>mqtt://host:1883</c>), logging in with the service account
    /// in configuration section <paramref name="accountSection"/> (<see cref="RelayAccountOptions"/>), client id
    /// <c>relay-{module}-{random}</c>. Reconnects 1 → 30 s (reset after a clean close), keep-alive 30 s, logs gaps; with
    /// <paramref name="pingInterval"/> it pings and reports <see cref="IRelayPacketHandler.OnAliveAsync"/>. Counts toward
    /// <c>/health/ready</c>.
    /// </summary>
    public static IServiceCollection AddRelayConnection<THandler>(this IServiceCollection services, string module, string accountSection,
        TimeSpan? pingInterval = null)
        where THandler : class, IRelayPacketHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountSection);

        services.TryAddSingleton<RelayConnectionRegistry>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RelayAccountOptions>, RelayAccountOptionsValidator>());
        services.AddOptions<RelayAccountOptions>(module)
            .Configure<IConfiguration>((options, configuration) => configuration.GetSection(accountSection).Bind(options))
            .ValidateOnStart();
        // Not AddHostedService: it dedupes by implementation type, so every module after the first would lose its connection.
        services.AddSingleton<IHostedService>(sp =>
        {
            var servicesOptions = sp.GetRequiredService<IOptions<ServicesOptions>>().Value;
            return new RelayConnection(module, new Uri(servicesOptions.RelayUrl), sp.GetRequiredService<IOptionsMonitor<RelayAccountOptions>>().Get(module),
                sp.GetRequiredService<THandler>(), pingInterval, sp.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Services.Relay." + module),
                sp.GetRequiredService<RelayConnectionRegistry>(), sp.GetService<TimeProvider>());
        });
        return services;
    }
}
