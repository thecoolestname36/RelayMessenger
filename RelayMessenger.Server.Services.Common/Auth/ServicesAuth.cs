namespace RelayMessenger.Server.Services.Common.Auth;

/// <summary>
/// The identity-token authentication scheme, its policies and its claims (docs/relay-services-plan.md §2 Common). Controllers
/// use <c>[Authorize(Policy = ServicesAuth.Proven)]</c> etc.; no controller reads a header itself.
/// </summary>
public static class ServicesAuth
{
    /// <summary>The <c>AuthenticationHandler</c>'s scheme: <c>Authorization: Bearer {token}</c>, or <c>access_token</c> on the hub.</summary>
    public const string Scheme = "RelayIdentity";

    /// <summary>Policy: a valid identity token (the caller proved its X25519 key).</summary>
    public const string Proven = "Proven";

    /// <summary>Policy: proven, and the key is approved or admin, checked against <see cref="Trust.ITrustedUsers"/> at request time.</summary>
    public const string Approved = "Approved";

    /// <summary>Policy: proven, and the key is an admin key, checked at request time.</summary>
    public const string Admin = "Admin";

    /// <summary>Claim: the proven X25519 public key, base64.</summary>
    public const string KeyClaim = "key";

    /// <summary>Claim: the key's node number (<c>crc32(key)</c>), decimal.</summary>
    public const string NodeClaim = "node";
}
