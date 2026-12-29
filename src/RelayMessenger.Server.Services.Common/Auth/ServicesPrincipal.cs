using System.Security.Claims;

namespace RelayMessenger.Server.Services.Common.Auth;

/// <summary>Reads the token's claim (<see cref="ServicesAuth.KeyClaim"/>).</summary>
public static class ServicesPrincipal
{
    /// <summary>The proven key (base64), or null when the caller is not authenticated.</summary>
    public static string? GetIdentityKey(this ClaimsPrincipal user) => user.FindFirst(ServicesAuth.KeyClaim)?.Value;
}
