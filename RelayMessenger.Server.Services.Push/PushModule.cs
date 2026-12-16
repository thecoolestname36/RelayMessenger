using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Push.Controllers;
using RelayMessenger.Server.Services.Push.Hosted;
using RelayMessenger.Server.Services.Push.Options;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push;

/// <summary>
/// The Push module's one registration entry point (docs/relay-services-plan.md §2): its services, hosted services, storage,
/// options (section <see cref="Section"/>) and controllers (<c>AddApplicationPart</c>). Off unless <c>Push:Enabled</c> is true; off, it only drops
/// a revoked user's leases and keys from <see cref="LeaseFile"/>, so they are not there when it is turned on again.
/// </summary>
public static class PushModule
{
    public const string Section = "Push";

    /// <summary>The relay account's section (<c>Username</c>, <c>Password</c>): a read-only service account.</summary>
    public const string RelaySection = "Push:Relay";

    public const string LeaseFile = "push.json";
    public const string SubscriptionFile = "subscriptions.json";

    public static IServiceCollection AddPushModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!configuration.GetSection(Section).GetValue<bool>(nameof(PushOptions.Enabled))) return services.AddPushLeases(configuration);

        services.AddPushServices(configuration);
        services.AddRelayConnection<PushIngestHandler>("push", RelaySection);
        services.AddPushControllers();
        return services;
    }

    /// <summary>Everything but the relay connection and the controllers: options, storage, services, sender, ingest handler, access subscriber.</summary>
    internal static IServiceCollection AddPushServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddPushOptions(configuration);
        services.AddPushLeases(configuration);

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
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHostedService<PushStartup>();
        services.AddHostedService<PushDispatcher>();
        return services;
    }

    /// <summary>The leases, their files and the subscriber of Access that a revoke calls (History registers another). Nothing is read before first use.</summary>
    private static IServiceCollection AddPushLeases(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ServicesOptions>().Bind(configuration.GetSection(ServicesOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPushLeaseRepository>(sp => new JsonPushLeaseRepository(StatePath(sp, LeaseFile), sp.GetRequiredService<ILogger<JsonPushLeaseRepository>>()));
        services.AddSingleton<ISubscriptionRepository>(sp => new JsonSubscriptionRepository(StatePath(sp, SubscriptionFile), sp.GetRequiredService<ILogger<JsonSubscriptionRepository>>()));
        services.AddSingleton<IPushLeaseService, PushLeaseService>();
        services.AddSingleton<IAccessSubscriber, PushAccessSubscriber>();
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

    internal static IServiceCollection AddPushControllers(this IServiceCollection services)
    {
        services.AddControllers()
            .AddApplicationPart(typeof(PushModule).Assembly)
            .AddJsonOptions(o => o.JsonSerializerOptions.TypeInfoResolverChain.Insert(0, ServicesJsonContext.Default));
        return services;
    }

    private static string StatePath(IServiceProvider sp, string file)
    {
        var state = sp.GetRequiredService<IOptions<ServicesOptions>>().Value.StateDirectory;
        return Path.GetFullPath(Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, state, file));
    }
}
