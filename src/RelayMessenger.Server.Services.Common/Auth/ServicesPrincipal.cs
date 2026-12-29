using System.Globalization;
using System.Security.Claims;

namespace RelayMessenger.Server.Services.Common.Auth;

/// <summary>Reads the token's claims (<see cref="ServicesAuth.KeyClaim"/>, <see cref="ServicesAuth.NodeClaim"/>).</summary>
public static class ServicesPrincipal
{
    /// <summary>The proven key (base64), or null when the caller is not authenticated.</summary>
    public static string? GetIdentityKey(this ClaimsPrincipal user) => user.FindFirst(ServicesAuth.KeyClaim)?.Value;

    /// <summary>The proven key's node, or null when the caller is not authenticated.</summary>
    public static uint? GetNode(this ClaimsPrincipal user)
        => uint.TryParse(user.FindFirst(ServicesAuth.NodeClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var node) ? node : null;
}
