using System.Reflection;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Controllers;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Server.Services.Common.Trust;

namespace RelayMessenger.Server.Services.Access;

/// <summary>
/// The Access module's one registration entry point (docs/relay-services-plan.md §2): its services, storage, options (section
/// <see cref="Section"/>) and controllers. Always on. Registers <see cref="ITrustedUsers"/> (the admins of the settings) and
/// <see cref="IApprovals"/> (what an admin has approved) for the other modules and Common's policy. The approvals' routes are there only with an
/// admin who can answer (<c>Access:AdminKeys</c>). It opens the connection on which the relay asks whether a web
/// app may broadcast.
/// </summary>
public static class AccessModule
{
    public const string Section = AccessOptions.Section;

    /// <summary>The relay connection's name in logs and in <c>/health/ready</c>.</summary>
    public const string RelayModule = "admin";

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
        services.AddRelayQuestions<ApprovalBook>(RelayModule);

        services.AddModuleControllers(typeof(AccessModule).Assembly)
            .AddControllers().ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new WithoutControllers(off)));
        return services;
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
