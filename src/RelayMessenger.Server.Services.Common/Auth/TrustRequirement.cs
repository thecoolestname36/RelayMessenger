using Microsoft.AspNetCore.Authorization;
using RelayMessenger.Server.Services.Common.Trust;

namespace RelayMessenger.Server.Services.Common.Auth;

/// <summary>Policy requirement: the proven key has at least this trust, checked against <see cref="ITrustedUsers"/> at request time.</summary>
internal sealed class TrustRequirement(TrustLevel minimum) : IAuthorizationRequirement
{
    public TrustLevel Minimum { get; } = minimum;
}
