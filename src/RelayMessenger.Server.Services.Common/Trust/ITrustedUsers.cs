namespace RelayMessenger.Server.Services.Common.Trust;

/// <summary>
/// Who is trusted (docs/relay-services-plan.md §2 Common). Implemented by Access from its settings; behind the
/// <c>Admin</c> policy and token issue. Keys are X25519 public keys, base64.
/// </summary>
public interface ITrustedUsers
{
    /// <summary>The key's trust: the admin keys come from the settings.</summary>
    Task<TrustLevel> GetTrustAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// The admin key bound to <paramref name="node"/>, or null. Node binding: a second key with an admin's node number is refused a
    /// token, and Push sends nothing to a subscription whose key that binding shuts out.
    /// </summary>
    Task<string?> GetBoundKeyAsync(uint node, CancellationToken ct = default);
}
