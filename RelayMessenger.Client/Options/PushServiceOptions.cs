namespace RelayMessenger.Client.Options;

/// <summary>The push notification service (docs/push-notifications-poc-plan.md). Without a URL the app shows nothing of it.</summary>
public sealed class PushServiceOptions
{
    public const string SectionName = "PushService";

    /// <summary>The service's https address (http only for local development); empty = no notifications.</summary>
    public string Url { get; set; } = "";
}
