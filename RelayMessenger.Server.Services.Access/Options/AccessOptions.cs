using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Options;

/// <summary>The <c>Access</c> configuration section: who administers Services, and the access request cap.</summary>
public sealed class AccessOptions
{
    public const string Section = "Access";

    /// <summary>Base64 X25519 public keys (32 bytes each) of the admins. Public keys are not secret, so the list can be committed. A lost admin key is handled by editing the list and restarting.</summary>
    public string[] AdminKeys { get; set; } = [];

    /// <summary>Most pending access requests (then a new request is answered <c>busy</c>).</summary>
    public int MaxAccessRequests { get; set; } = ServicesLimits.MaxAccessRequests;
}
