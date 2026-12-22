namespace RelayMessenger.Server.Services.Common.Trust;

/// <summary>
/// Who is trusted (docs/relay-services-plan.md §2 Common). Implemented by Access; behind the <c>Approved</c> and <c>Admin</c>
/// policies, token issue and every module's trust checks. Keys are X25519 public keys, base64.
/// </summary>
public interface ITrustedUsers
{
    /// <summary>The key's trust now (admin keys from config, approved keys from the store).</summary>
    Task<TrustLevel> GetTrustAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// The trusted key (admin or approved) bound to <paramref name="node"/>, or null. Node binding: a second key with a
    /// trusted node is refused a token and cannot be approved; Push sends nothing to a subscription whose key that binding shuts out.
    /// </summary>
    Task<string?> GetBoundKeyAsync(uint node, CancellationToken ct = default);
}
