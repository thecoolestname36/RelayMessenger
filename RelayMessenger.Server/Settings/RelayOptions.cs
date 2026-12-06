namespace RelayMessenger.Server.Settings;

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

    // No Device rule: logged-in radios are relayed exactly as they send; LoRa airtime already limits a real radio.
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
    /// <summary>Allowed <c>Origin</c> values for WebSocket upgrades on <c>/msh</c>; empty allows all. <c>*.example.com</c> matches subdomains.</summary>
    public string[] AllowedOrigins { get; set; } = [];
}

/// <summary>Options section "RelayAuth": optional connection security, off by default.</summary>
public sealed class RelayAuthOptions
{
    public const string SectionName = "RelayAuth";

    public RelayDeviceAuthOptions Device { get; set; } = new();
    public RelayWebAuthOptions Web { get; set; } = new();
}
