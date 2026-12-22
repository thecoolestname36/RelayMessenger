using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Server.Services.Push.Hosted;
using RelayMessenger.Server.Services.Push.Options;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Server.Services.Push.Storage;

namespace RelayMessenger.Server.Services.Push;

/// <summary>
/// The Push module's one registration entry point (docs/relay-services-plan.md §2): its services, hosted services, storage,
/// options (section <see cref="Section"/>) and controllers. Off unless <c>Push:Enabled</c> is true; off, it registers nothing and its routes are 404.
/// </summary>
public static class PushModule
{
    public const string Section = "Push";

    /// <summary>The relay account's section (<c>Username</c>, <c>Password</c>): a read-only service account.</summary>
    public const string RelaySection = "Push:Relay";

    public const string SubscriptionFile = "subscriptions.json";

    public static IServiceCollection AddPushModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!configuration.GetSection(Section).GetValue<bool>(nameof(PushOptions.Enabled))) return services;

        services.AddPushServices(configuration);
        services.AddRelayConnection<PushIngestHandler>("push", RelaySection);
        return services.AddModuleControllers(typeof(PushModule).Assembly);
    }

    /// <summary>Everything but the relay connection and the controllers: options, storage, services, sender, ingest handler.</summary>
    internal static IServiceCollection AddPushServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddPushOptions(configuration);
        services.AddPushStorage(configuration);
        services.AddMembership();

        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<PushOptions>>().Value;
            return Vapid.Load(options.Vapid.PrivateKey, options.VapidSubject, sp.GetRequiredService<TimeProvider>())
                   ?? throw new PushConfigException("Push:Vapid:PrivateKey is not a P-256 private key.");
        });
        services.AddSingleton<PushQueue>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        services.AddSingleton<Alerts>();
        services.AddSingleton<PushIngestHandler>();

        services.AddHttpClient<IWebPushClient, WebPushClient>(client => client.Timeout = TimeSpan.FromSeconds(10))
            // The dispatcher keeps its client for good, so the factory never renews the handler: the pool looks names up again itself.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            .RemoveAllLoggers(); // they write whole endpoint URLs, which name one browser each
        services.AddHostedService<PushStartup>();
        services.AddHostedService<PushDispatcher>();
        return services;
    }

    /// <summary>The subscriptions' file. Nothing is read before first use.</summary>
    private static IServiceCollection AddPushStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ServicesOptions>().Bind(configuration.GetSection(ServicesOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ISubscriptionRepository>(sp => new JsonSubscriptionRepository(StateFiles.PathOf(sp, SubscriptionFile), sp.GetRequiredService<ILogger<JsonSubscriptionRepository>>()));
        return services;
    }

    /// <summary>Options with the VAPID key generated first (a post-configure step), then validated on start.</summary>
    internal static IServiceCollection AddPushOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PushOptions>().Bind(configuration.GetSection(Section)).ValidateOnStart();
        services.AddSingleton<IPostConfigureOptions<PushOptions>, VapidKeyStartup>();
        services.AddSingleton<IValidateOptions<PushOptions>, PushOptionsValidator>();
        return services;
    }
}
