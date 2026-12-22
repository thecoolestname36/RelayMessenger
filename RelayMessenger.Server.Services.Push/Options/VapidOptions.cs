namespace RelayMessenger.Server.Services.Push.Options;

/// <summary>The <c>Push:Vapid</c> section: the P-256 private key, base64url (32 bytes). Generated and saved when missing.</summary>
public sealed class VapidOptions
{
    public string PrivateKey { get; set; } = "";
}
