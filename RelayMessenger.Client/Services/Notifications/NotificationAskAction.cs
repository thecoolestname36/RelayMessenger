namespace RelayMessenger.Client.Services.Notifications;

/// <summary>What the <c>NotificationAsk</c> popup's main button does.</summary>
public enum NotificationAskAction
{
    /// <summary>Request the browser permission (and, for a trusted user on a chat not yet enabled, add the history lease and on a channel the push lease), then register.</summary>
    Allow,

    /// <summary>The chat needs trust this user lacks: file an access request and request the browser permission, so approval registers with no further tap.</summary>
    AskAdmin,
}
