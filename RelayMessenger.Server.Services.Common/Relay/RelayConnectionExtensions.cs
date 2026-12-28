using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>Registers a module's relay connection: one that listens (docs/relay-services-plan.md §2 Common, <c>RelayConnection</c>) or the one that answers.</summary>
public static class RelayConnectionExtensions
{
    /// <summary>
    /// A hosted MQTT 5 subscriber for <typeparamref name="THandler"/> (resolved from DI; the module registers it): the relay
    /// at <c>Services:RelayUrl</c> (<c>ws(s)://…/msh</c>), logging in with the key of Relay Services (<see cref="RelayKey"/>), client id
    /// <c>relay-{module}-{random}</c>. Reconnects 1 → 30 s (reset after a clean close), keep-alive 30 s, logs gaps; with
    /// <paramref name="pingInterval"/> it pings and reports <see cref="IRelayPacketHandler.OnAliveAsync"/>. Counts toward
    /// <c>/health/ready</c>.
    /// </summary>
    public static IServiceCollection AddRelayConnection<THandler>(this IServiceCollection services, string module,
        TimeSpan? pingInterval = null)
        where THandler : class, IRelayPacketHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);

        AddRelayKey(services);
        // Not AddHostedService: it dedupes by implementation type, so every module after the first would lose its connection.
        services.AddSingleton<IHostedService>(sp =>
        {
            var servicesOptions = sp.GetRequiredService<IOptions<ServicesOptions>>().Value;
            return new RelayConnection(module, new Uri(servicesOptions.RelayUrl), sp.GetRequiredService<RelayKey>(),
                sp.GetRequiredService<THandler>(), pingInterval, sp.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Services.Relay." + module),
                sp.GetRequiredService<RelayConnectionRegistry>(), sp.GetService<TimeProvider>());
        });
        return services;
    }

    /// <summary>
    /// A hosted WebSocket to the relay on which it asks and <typeparamref name="TAnswers"/> (resolved from DI; the module registers it)
    /// answers: at <see cref="BroadcastCheck.Route"/> beside <c>Services:RelayUrl</c>, with the same key.
    /// Reconnects like the others and counts toward <c>/health/ready</c>.
    /// </summary>
    public static IServiceCollection AddRelayQuestions<TAnswers>(this IServiceCollection services, string module)
        where TAnswers : class, IBroadcastAnswers
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);

        AddRelayKey(services);
        services.AddSingleton<IHostedService>(sp =>
        {
            var relay = new Uri(sp.GetRequiredService<IOptions<ServicesOptions>>().Value.RelayUrl);
            return new RelayQuestions(module, relay, sp.GetRequiredService<RelayKey>(),
                sp.GetRequiredService<TAnswers>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Services.Relay." + module),
                sp.GetRequiredService<RelayConnectionRegistry>());
        });
        return services;
    }

    private static void AddRelayKey(IServiceCollection services)
    {
        services.TryAddSingleton<RelayConnectionRegistry>();
        services.TryAddSingleton(sp => RelayKey.Load(sp.GetRequiredService<IOptions<ServicesOptions>>().Value.PrivateKey, StateFiles.PathOf(sp, RelayKey.FileName),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Services.Relay")));
        services.TryAddSingleton<IServerSecrets, ServerSecrets>();
    }
}
