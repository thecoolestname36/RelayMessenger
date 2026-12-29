using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.Settings;

/// <summary>Publish limit for web sessions: <see cref="PermitsPerSecond"/> on average, <see cref="Burst"/> back to back.</summary>
public sealed class RateLimitRule
{
    public double PermitsPerSecond { get; set; }
    public int Burst { get; set; }
}

/// <summary>Options section "RateLimit" (web sessions only). Defaults for web come from the shared <c>RelayProtocol</c>.</summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    public bool Enabled { get; set; } = true;

    public RateLimitRule Web { get; set; } = new()
    {
        PermitsPerSecond = RelayMessenger.Shared.RelayProtocol.WebClientPublishesPerSecond,
        Burst = RelayMessenger.Shared.RelayProtocol.WebClientBurst,
    };

    /// <summary>The limit for <c>web/</c> publishes (messages and Direct channels), counted apart from <see cref="Web"/>.</summary>
    public RateLimitRule WebDirect { get; set; } = new()
    {
        PermitsPerSecond = RelayMessenger.Shared.RelayProtocol.WebDirectPublishesPerSecond,
        Burst = RelayMessenger.Shared.RelayProtocol.WebDirectBurst,
    };

    // No Device or Service rule: logged-in radios are relayed exactly as they send (LoRa airtime already limits a real radio), and Relay Services never publishes.
}

public sealed class RelayDeviceAuthOptions
{
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Auth is on only when both are set.</summary>
    public bool IsConfigured => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password);
}

public sealed class RelayWebAuthOptions
{
    /// <summary>Allowed <c>Origin</c> values on <c>/msh</c>; empty allows all. <c>*.example.com</c> matches subdomains.</summary>
    public string[] AllowedOrigins { get; set; } = [];
}

/// <summary>
/// Options section "RelayServices": the Relay Services of this relay. They connect on an endpoint of their own
/// (<c>Kestrel:Endpoints:Services</c>), which a firewall can keep to their machine, and prove the private half of
/// <see cref="PublicKey"/>. The key or the endpoint registers them (docs/approvals-contract.md §2.1).
/// </summary>
public sealed class RelayServicesOptions
{
    public const string SectionName = "RelayServices";

    /// <summary>Their X25519 public key, base64 (32 bytes). Not a secret. Empty: they cannot log in.</summary>
    public string? PublicKey { get; set; }

    /// <summary>
    /// Whether the relay asks them before it passes on what a web app sends on <c>msh/</c>, and takes no answer for a no. False: they
    /// serve history and notifications only, and every web app may broadcast.
    /// </summary>
    public bool AsksForApproval { get; set; } = true;

    /// <summary>The key, or null when none is set. Throws (the relay refuses to start) on something that is no key.</summary>
    public byte[]? ReadKey()
    {
        if (string.IsNullOrWhiteSpace(PublicKey)) return null;
        var key = new byte[RelayIdentityProof.KeyLength];
        return Convert.TryFromBase64String(PublicKey.Trim(), key, out var length) && length == key.Length ? key
            : throw new InvalidOperationException("RelayServices:PublicKey is not a base64 X25519 public key (32 bytes): Relay Services writes it to its log when it starts.");
    }
}

/// <summary>Options section "RelayAuth": connection security.</summary>
public sealed class RelayAuthOptions
{
    public const string SectionName = "RelayAuth";

    public RelayDeviceAuthOptions Device { get; set; } = new();
    public RelayWebAuthOptions Web { get; set; } = new();
}
