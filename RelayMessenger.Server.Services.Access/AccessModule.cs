using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Auth;
using RelayMessenger.Server.Services.Access.Controllers;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Access;

/// <summary>
/// The Access module's one registration entry point (docs/relay-services-plan.md §2): its services, storage, options (section
/// <see cref="Section"/>) and controllers. Always on. Registers <see cref="ITrustedUsers"/> (the admins of the settings) and
/// <see cref="IApprovals"/> (what an admin has approved) for the other modules and Common's policy. Two groups of routes are there only when
/// they can do something: the approvals' with an admin who can answer (<c>Access:AdminKeys</c>), the relay's question with the key it
/// must show (<c>Access:RelayKey</c>).
/// </summary>
public static class AccessModule
{
    public const string Section = AccessOptions.Section;

    /// <summary>The state file, in <c>Services:StateDirectory</c>.</summary>
    public const string StateFile = "approvals.json";

    public static IServiceCollection AddAccessModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(Section);
        services.AddOptions<AccessOptions>().Bind(section).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AccessOptions>, AccessOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddMembership();

        services.AddSingleton<ITrustedUsers, Admins>();
        services.AddSingleton<IApprovalRepository>(sp => new JsonApprovalRepository(StateFiles.PathOf(sp, StateFile),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Services.Access.Storage")));
        services.AddSingleton<ApprovalBook>();
        services.AddSingleton<IApprovals>(sp => sp.GetRequiredService<ApprovalBook>());
        services.AddSingleton<IApprovalService, ApprovalService>();

        var off = new List<Type>();
        if (!section.GetSection(nameof(AccessOptions.AdminKeys)).GetChildren().Any()) off.AddRange([typeof(ApprovalsController), typeof(ApprovalsAdminController)]);
        if (string.IsNullOrEmpty(section[nameof(AccessOptions.RelayKey)])) off.Add(typeof(BroadcastCheckController));
        else AddRelayKey(services);

        services.AddModuleControllers(typeof(AccessModule).Assembly)
            .AddControllers().ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new WithoutControllers(off)));
        return services;
    }

    /// <summary>
    /// The scheme of the question's route. The identity scheme, which reads every request first, hands that route over: it would take the
    /// relay's key for a bad token, and log so for every packet the relay asks about.
    /// </summary>
    private static void AddRelayKey(IServiceCollection services)
    {
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, RelayKeyHandler>(RelayKeyHandler.SchemeName, null);
        services.Configure<AuthenticationSchemeOptions>(ServicesAuth.Scheme, identity => identity.ForwardDefaultSelector =
            context => context.Request.Path.StartsWithSegments(BroadcastCheck.Route) ? RelayKeyHandler.SchemeName : null);
    }

    /// <summary>Takes out the controllers whose routes are not to be there. After the provider that finds them (<see cref="ModuleControllers"/>).</summary>
    private sealed class WithoutControllers(IReadOnlyList<Type> off) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var type in off) feature.Controllers.Remove(type.GetTypeInfo());
        }
    }
}
