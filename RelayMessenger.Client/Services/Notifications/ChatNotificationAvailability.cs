namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// What a chat's notification row can offer (<c>NotificationRow</c>), in the order the UI checks it. The wording lives in
/// <c>Services/NotificationText</c>.
/// </summary>
public enum ChatNotificationAvailability
{
    /// <summary>No <c>RelayServices:Url</c>, no approvals there, or the browser cannot do Web Push: the row is not shown.</summary>
    Hidden,

    /// <summary>Configured but unreachable: the one "Relay Services offline" state.</summary>
    Offline,

    /// <summary>The browser's permission is denied: blocked, with how to allow it.</summary>
    Blocked,

    /// <summary>No admin has approved notifications for this chat: ask (or pending / denied, see <see cref="ChatNotificationState.Approval"/>).</summary>
    NeedsApproval,

    /// <summary>Approved for this chat: my own switch applies.</summary>
    Enabled,
}
