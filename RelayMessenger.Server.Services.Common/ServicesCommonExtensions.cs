using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Challenges;
using RelayMessenger.Server.Services.Common.Controllers;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Server.Services.Common.Health;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Origin;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common;

/// <summary>
/// Common's registration (docs/relay-services-plan.md §2): options, identity challenges and tokens, the authentication
/// handler and policies, ProblemDetails and the exception handler, CORS plus the origin middleware, controllers, the hub,
/// health and (Development) OpenAPI. Modules register themselves with their own <c>Add{Module}Module</c>.
/// </summary>
public static class ServicesCommonExtensions
{
    private const string CorsPolicy = "ServicesWebApp";

    public static IServiceCollection AddServicesCommon(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<ServicesOptions>().Bind(configuration.GetSection(ServicesOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ServicesOptions>, ServicesOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<RelayConnectionRegistry>();
        services.TryAddSingleton<IIdentityChallenges, IdentityChallenges>();
        services.TryAddSingleton<IdentityToken>();
        services.TryAddSingleton<HubConnectionLimiter>();
        services.TryAddSingleton<IHubNotifier, HubNotifier>();
        services.AddMembership(); // the hub asks it; each module that asks it registers it too

        // Authentication (identity token) and the three policies; Approved and Admin are checked against ITrustedUsers at request time.
        services.AddAuthentication(ServicesAuth.Scheme).AddScheme<AuthenticationSchemeOptions, IdentityTokenHandler>(ServicesAuth.Scheme, null);
        services.AddSingleton<IAuthorizationHandler, TrustHandler>();
        services.AddAuthorizationBuilder()
            .AddPolicy(ServicesAuth.Proven, p => p.AddAuthenticationSchemes(ServicesAuth.Scheme).RequireAuthenticatedUser())
            .AddPolicy(ServicesAuth.Approved, p => p.AddAuthenticationSchemes(ServicesAuth.Scheme).RequireAuthenticatedUser().AddRequirements(new TrustRequirement(TrustLevel.Approved)))
            .AddPolicy(ServicesAuth.Admin, p => p.AddAuthenticationSchemes(ServicesAuth.Scheme).RequireAuthenticatedUser().AddRequirements(new TrustRequirement(TrustLevel.Admin)));

        // Errors: every one an RFC 9457 ProblemDetails with a ServicesErrors code, through one exception handler.
        services.AddProblemDetails(o => o.CustomizeProblemDetails = context =>
        {
            var details = context.ProblemDetails;
            if (!details.Extensions.ContainsKey(ServicesErrors.CodeExtension) && ServicesProblems.CodeFor(details.Status) is { } code)
                details.Extensions[ServicesErrors.CodeExtension] = code;
        });
        services.AddExceptionHandler<ServicesExceptionHandler>();

        // CORS from Services:AllowedOrigins (the origin middleware is what refuses; CORS answers the preflight).
        services.AddCors();
        services.AddOptions<CorsOptions>().Configure<IOptions<ServicesOptions>>((cors, options) => cors.AddPolicy(CorsPolicy, policy => policy
            .SetIsOriginAllowed(origin => OriginRule.IsAllowed(origin, options.Value.AllowedOrigins))
            .AllowAnyHeader()
            .WithMethods("GET", "POST", "DELETE", "OPTIONS")
            .SetPreflightMaxAge(TimeSpan.FromHours(2)))); // the longest Chromium keeps one; without it nearly every request is asked for twice

        services.AddSignalR(o => o.MaximumReceiveMessageSize = ServicesLimits.MaxBodyBytes);
        return services.AddModuleControllers(typeof(ServicesCommonExtensions).Assembly);
    }

    /// <summary>The middleware order and endpoints: exception handler, origin check, CORS, body limit, auth, controllers, hub, health.</summary>
    public static WebApplication UseServicesCommon(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseMiddleware<OriginCheckMiddleware>();
        app.UseCors(CorsPolicy);
        app.UseMiddleware<BodyLimitMiddleware>();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHub<RelayServicesHub>(ServicesHub.Path);
        HealthEndpoints.Map(app);
        return app;
    }
}
