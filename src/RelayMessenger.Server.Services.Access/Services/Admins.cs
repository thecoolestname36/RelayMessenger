using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Trust;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>The admins of the settings, the only people who are trusted with anything. Only their node numbers are bound to a key.</summary>
internal sealed class Admins(IOptions<AccessOptions> options) : ITrustedUsers
{
    private readonly HashSet<string> _keys = [.. options.Value.AdminKeys.Select(IdentityKeys.Normalize).OfType<string>()];

    public Task<TrustLevel> GetTrustAsync(string key, CancellationToken ct = default)
        => Task.FromResult(_keys.Contains(key) ? TrustLevel.Admin : TrustLevel.None);

    public Task<string?> GetBoundKeyAsync(uint node, CancellationToken ct = default)
        => Task.FromResult(_keys.FirstOrDefault(key => IdentityKeys.NodeOf(key) == node));
}
