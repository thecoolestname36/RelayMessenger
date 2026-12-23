namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// Notifications per chat and for this device (docs/relay-services-plan.md §3): what the notification row, the settings
/// pill's bell, the device switch and the <c>NotificationAsk</c> popup read and do. The UI uses only this.
/// Never throws.
/// </summary>
public interface IChatNotifications
{
    /// <summary><c>RelayServices:Url</c> is set, the server sends notifications and the browser supports Web Push.</summary>
    bool IsAvailable { get; }

    /// <summary>False once the server said that it sends no notifications.</summary>
    bool IsOffered { get; }

    /// <summary>Why this device gets no notifications although it asked for them; null when all is well.</summary>
    string? Problem { get; }

    /// <summary>The browser's notification permission: <c>default</c>, <c>granted</c> or <c>denied</c>.</summary>
    string Permission { get; }

    /// <summary>Connection → Relay Services → Notifications, "Notifications on this device" (auto-saved). Off clears the browser subscription.</summary>
    bool DeviceEnabled { get; }

    /// <summary>Anything above or a chat's state changed.</summary>
    event Action? OnChanged;

    /// <summary>A chat's state now (from the last statuses; never waits).</summary>
    ChatNotificationState GetState(string conversation);

    /// <summary>Asks Relay Services how far this chat is approved now, so <see cref="GetState"/> is right for one just joined. False when they gave no answer.</summary>
    Task<bool> UpdateStateAsync(string conversation);

    Task SetDeviceEnabledAsync(bool enabled);

    /// <summary>My own switch for an approved chat (DM: mute / unmute; channel: <c>Notify</c>), then re-registers.</summary>
    Task SetMineAsync(string conversation, bool on);

    /// <summary>
    /// Asks an admin to approve notifications for the chat (an admin's own is approved at once), turns my switch on and requests
    /// the browser permission, so an approval registers with no further tap. The words for the user when it could not be asked; null when it was.
    /// </summary>
    Task<string?> AskAdminAsync(string conversation);

    /// <summary>Requests the browser permission (inside the user's tap), then registers.</summary>
    Task RequestPermissionAsync();

    /// <summary>
    /// The thread is on screen: the notifications shown for it are closed, so the phone does not keep (or remind about) a message
    /// that was read. Only while the page is visible; never throws.
    /// </summary>
    Task CloseShownAsync(ConversationKey thread);
}
