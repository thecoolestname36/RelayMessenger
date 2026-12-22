using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Controllers;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Trust;

namespace RelayMessenger.Server.Services.Access;

/// <summary>
/// The Access module's one registration entry point (docs/relay-services-plan.md §2): its services, hosted services, storage,
/// options (section <see cref="Section"/>) and controllers (<c>AddApplicationPart</c>). Always on. Registers
/// <see cref="ITrustedUsers"/> and <see cref="IAccessRequestLookup"/> for the other modules and Common's policies.
/// </summary>
public static class AccessModule
{
    public const string Section = AccessOptions.Section;

    /// <summary>The state file, in <c>Services:StateDirectory</c>.</summary>
    public const string StateFile = "access.json";

    public static IServiceCollection AddAccessModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<AccessOptions>().Bind(configuration.GetSection(Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AccessOptions>, AccessOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddMembership();

        services.AddSingleton<IAccessRepository>(sp =>
        {
            var directory = sp.GetRequiredService<IOptions<ServicesOptions>>().Value.StateDirectory;
            var path = Path.Combine(Path.IsPathRooted(directory) ? directory : Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, directory), StateFile);
            return new JsonAccessRepository(path, sp.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Services.Access.Storage"));
        });
        services.AddSingleton<AccessService>();
        services.AddSingleton<IAccessService>(sp => sp.GetRequiredService<AccessService>());
        services.AddSingleton<ITrustedUsers>(sp => sp.GetRequiredService<AccessService>());
        services.AddSingleton<IAccessRequestLookup>(sp => sp.GetRequiredService<AccessService>());

        services.AddControllers().ConfigureApplicationPartManager(manager =>
        {
            if (!manager.ApplicationParts.OfType<AssemblyPart>().Any(p => p.Assembly == typeof(AccessModule).Assembly))
                    manager.ApplicationParts.Add(new AssemblyPart(typeof(AccessModule).Assembly));
            manager.FeatureProviders.Add(new InternalControllers());
        });
        return services;
    }
}
