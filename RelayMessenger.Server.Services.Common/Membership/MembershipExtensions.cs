using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace RelayMessenger.Server.Services.Common.Membership;

/// <summary>Registers <see cref="IMembership"/> once, whoever asks first: Common's hub and each module's own registration.</summary>
public static class MembershipExtensions
{
    public static IServiceCollection AddMembership(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IMembership, Membership>();
        return services;
    }
}
