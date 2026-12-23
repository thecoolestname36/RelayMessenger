namespace RelayMessenger.Client.Services.Notifications;

/// <summary>What the <c>NotificationAsk</c> popup's main button does.</summary>
public enum NotificationAskAction
{
    /// <summary>Request the browser permission, then register.</summary>
    Allow,

    /// <summary>Notifications are not approved for the chat: ask the admin and request the browser permission, so an approval registers with no further tap.</summary>
    AskAdmin,
}
