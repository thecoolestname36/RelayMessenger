namespace RelayMessenger.Server.Relay.Settings;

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

    // No Device or Service rule: logged-in radios are relayed exactly as they send (LoRa airtime already limits a real radio), and service accounts never publish.
}

public sealed class RelayDeviceAuthOptions
{
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Auth is on only when both are set.</summary>
    public bool IsConfigured => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password);
}

/// <summary>A read-only service account (<c>RelayAuth:Services</c>): logs in on either listener, subscribes to <c>msh/</c> and the <c>web/</c> service filters, never publishes.</summary>
public sealed class ServiceAccountOptions
{
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>An account is usable only when both are set.</summary>
    public bool IsConfigured => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password);
}

public sealed class RelayWebAuthOptions
{
    /// <summary>Allowed <c>Origin</c> values on <c>/msh</c>; empty allows all. <c>*.example.com</c> matches subdomains.</summary>
    public string[] AllowedOrigins { get; set; } = [];
}

/// <summary>
/// Options section "Approval": registers Relay Services with this relay (docs/approvals-contract.md §2.1). From then on nothing a web app
/// sends on <c>msh/</c> passes unless Relay Services says that an admin has approved it, whether it is up or not.
/// </summary>
public sealed class ApprovalOptions
{
    public const string SectionName = "Approval";

    /// <summary>The origin of Relay Services, e.g. <c>http://127.0.0.1:5100</c>. Null or empty: a relay alone.</summary>
    public string? Url { get; set; }

    /// <summary>The key both servers share for the question. A secret.</summary>
    public string? Key { get; set; }

    /// <summary>
    /// Anything in <see cref="Url"/> counts, also what cannot be an address. A mistake must never turn this relay into a relay alone:
    /// only its operator does, by emptying the setting.
    /// </summary>
    public bool IsRegistered => !string.IsNullOrEmpty(Url);
}

/// <summary>Options section "RelayAuth": connection security.</summary>
public sealed class RelayAuthOptions
{
    public const string SectionName = "RelayAuth";

    public RelayDeviceAuthOptions Device { get; set; } = new();
    public RelayWebAuthOptions Web { get; set; } = new();

    /// <summary>Read-only service accounts. The relay refuses to start when one has the device login's username.</summary>
    public ServiceAccountOptions[] Services { get; set; } = [];

    /// <summary>
    /// Throws (the relay refuses to start) when a service account has the device login's username: both logins would then
    /// claim the same name and a publishing radio could be mistaken for a read-only service, or the reverse. Incomplete
    /// and duplicate service entries are reported through <paramref name="logger"/> and skipped.
    /// </summary>
    public IReadOnlyList<ServiceAccountOptions> ValidateServices(ILogger logger)
    {
        var accounts = new List<ServiceAccountOptions>();
        foreach (var account in Services ?? [])
        {
            if (account is null || !account.IsConfigured)
            {
                logger.LogWarning("Ignoring a RelayAuth:Services entry without both Username and Password.");
                continue;
            }
            if (Device.IsConfigured && string.Equals(account.Username, Device.Username, StringComparison.Ordinal))
            {
                var message = $"RelayAuth:Services has an account named '{account.Username}', the device login's username. " +
                              "Service accounts are read-only and radios publish: give the service its own username.";
                logger.LogCritical("{Message}", message);
                throw new InvalidOperationException(message);
            }
            if (accounts.Any(a => string.Equals(a.Username, account.Username, StringComparison.Ordinal)))
            {
                logger.LogWarning("Ignoring a second RelayAuth:Services entry named '{User}'.", account.Username);
                continue;
            }
            accounts.Add(account);
        }
        return accounts;
    }
}
