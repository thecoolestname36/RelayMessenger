namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// What a chat's notification row can offer (docs/relay-services-plan.md §3, <c>NotificationRow</c>), in the order the UI
/// checks it. The wording lives in <c>Services/NotificationText</c>.
/// </summary>
public enum ChatNotificationAvailability
{
    /// <summary>No <c>RelayServices:Url</c>, or the browser cannot do Web Push: the row is not shown.</summary>
    Hidden,

    /// <summary>Configured but unreachable: the one "Relay Services offline" state.</summary>
    Offline,

    /// <summary>A channel with no encryption: both switches disabled, with the §0 reason.</summary>
    Unencrypted,

    /// <summary>The browser's permission is denied: blocked, with how to allow it.</summary>
    Blocked,

    /// <summary>Not enabled for this chat, and this user may not enable it (untrusted, or a trusted-only channel): Ask the admin (or pending / denied, see <see cref="ChatNotificationState.Request"/>).</summary>
    NeedsTrust,

    /// <summary>Not enabled for this chat; this user is trusted and can enable it (channel: uploads the key and keeps history; DM: keeps history).</summary>
    CanEnable,

    /// <summary>Enabled for this chat (history kept, and on a channel a push lease holds its key): my own switch applies.</summary>
    Enabled,
}
