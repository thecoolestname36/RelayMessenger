using RelayMessenger.Client.Services.RelayServices;

namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// Notifications per chat and for this device (docs/relay-services-plan.md §3): what the notification row, the settings
/// pill's bell, the device switch and the <c>NotificationAsk</c> popup read and do. Implemented by the client services
/// (package F); the UI (package H) uses only this. Never throws: failures come back as a <see cref="ServicesResult"/>.
/// </summary>
public interface IChatNotifications
{
    /// <summary><c>RelayServices:Url</c> is set and the browser supports Web Push.</summary>
    bool IsAvailable { get; }

    /// <summary>The browser's notification permission: <c>default</c>, <c>granted</c> or <c>denied</c>.</summary>
    string Permission { get; }

    /// <summary>Settings → "Notifications on this device" (auto-saved). Off clears the browser subscription.</summary>
    bool DeviceEnabled { get; }

    /// <summary>Anything above or a chat's state changed.</summary>
    event Action? OnChanged;

    /// <summary>A chat's state now (from the last statuses; never waits).</summary>
    ChatNotificationState GetState(string conversation);

    /// <summary>Asks Relay Services about this chat now, so <see cref="GetState"/> is right for one just joined. False when they gave no answer.</summary>
    Task<bool> UpdateStateAsync(string conversation);

    Task SetDeviceEnabledAsync(bool enabled);

    /// <summary>Trusted: enable for this chat. A DM: adds the history lease (that enables both members). A channel: adds the history lease if nobody keeps it, then the push lease with the sealed key.</summary>
    Task<ServicesResult> EnableAsync(string conversation);

    /// <summary>Turn the chat's notifications off for everyone (a channel: <c>DELETE /push/leases/{conversation}</c>). A DM is turned off by its history switch.</summary>
    Task<ServicesResult> DisableForEveryoneAsync(string conversation);

    /// <summary>My own switch for an enabled chat (DM: mute / unmute; channel: <c>Notify</c>), then re-registers.</summary>
    Task SetMineAsync(string conversation, bool on);

    /// <summary>Untrusted: files an access request naming this chat and requests the browser permission, so approval registers with no further tap.</summary>
    Task<ServicesResult> AskAdminAsync(string conversation);

    /// <summary>Requests the browser permission (inside the user's tap), then registers.</summary>
    Task RequestPermissionAsync();

    /// <summary>
    /// The thread is on screen: the notifications shown for it are closed, so the phone does not keep (or remind about) a message
    /// that was read. Only while the page is visible; never throws.
    /// </summary>
    Task CloseShownAsync(ConversationKey thread);
}
