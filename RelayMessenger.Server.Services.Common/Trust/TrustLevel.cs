namespace RelayMessenger.Server.Services.Common.Trust;

/// <summary>What a proven key is trusted with. An admin is also approved.</summary>
public enum TrustLevel
{
    None,
    Approved,
    Admin,
}
