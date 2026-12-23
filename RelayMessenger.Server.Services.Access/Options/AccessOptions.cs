using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Options;

/// <summary>The <c>Access</c> configuration section: who administers Services, and the cap on open requests.</summary>
public sealed class AccessOptions
{
    public const string Section = "Access";

    /// <summary>
    /// Base64 X25519 public keys (32 bytes each) of the admins. Public keys are not secret, so the list can be committed. A lost admin key
    /// is handled by editing the list and restarting. Empty: nobody could answer a request, so the approvals' routes are not there.
    /// </summary>
    public string[] AdminKeys { get; set; } = [];

    /// <summary>Most open approval requests (then a new one is answered <c>busy</c>).</summary>
    public int MaxApprovalRequests { get; set; } = ServicesLimits.MaxApprovalRequests;
}
