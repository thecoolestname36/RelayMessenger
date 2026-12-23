namespace RelayMessenger.Server.Services.Common.Trust;

/// <summary>What a proven key is trusted with. People are not approved, conversations are (<see cref="Approvals.IApprovals"/>).</summary>
public enum TrustLevel
{
    None,
    Admin,
}
