namespace RelayMessenger.Client.Options;

/// <summary>
/// Relay Services (docs/relay-services-plan.md §3): access, history and push. The URL is the origin only; routes are
/// <c>ServicesRoutes</c>. Without a URL the app shows nothing of these features.
/// </summary>
public sealed class RelayServicesOptions
{
    public const string SectionName = "RelayServices";

    /// <summary>The services' origin (https; http only for local development), e.g. <c>https://services.example.com</c>; empty = every services feature invisible.</summary>
    public string Url { get; set; } = "";
}
