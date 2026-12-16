using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Server.Services.Common.Trust;

namespace RelayMessenger.Server.Services.Common.Auth;

internal sealed class TrustHandler(IServiceProvider services) : AuthorizationHandler<TrustRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, TrustRequirement requirement)
    {
        var key = context.User.GetIdentityKey();
        if (key is null) return;
        var trust = await services.GetRequiredService<ITrustedUsers>().GetTrustAsync(key);
        if (trust >= requirement.Minimum) context.Succeed(requirement);
    }
}
