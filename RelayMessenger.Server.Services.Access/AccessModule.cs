using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Server.Services.Common.Trust;

namespace RelayMessenger.Server.Services.Access;

/// <summary>
/// The Access module's one registration entry point (docs/relay-services-plan.md §2): its services, hosted services, storage,
/// options (section <see cref="Section"/>) and controllers. Always on. Registers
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

        services.AddSingleton<IAccessRepository>(sp => new JsonAccessRepository(StateFiles.PathOf(sp, StateFile),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Services.Access.Storage")));
        services.AddSingleton<AccessService>();
        services.AddSingleton<IAccessService>(sp => sp.GetRequiredService<AccessService>());
        services.AddSingleton<ITrustedUsers>(sp => sp.GetRequiredService<AccessService>());
        services.AddSingleton<IAccessRequestLookup>(sp => sp.GetRequiredService<AccessService>());

        return services.AddModuleControllers(typeof(AccessModule).Assembly);
    }
}
