namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// One chat's notifications (conversation id, text form, as <c>KeyedConversationId</c>).
/// <paramref name="Mine"/>: my own switch (a DM: not muted; a channel: <c>ChannelConfig.Notify</c>), meaningful when enabled.
/// <paramref name="TrustedOnly"/>: a channel on a public default key (only approved users get its notifications; the row says why).
/// <paramref name="Request"/>: my access request for this chat (<c>AccessRequestStates</c>) or null.
/// <paramref name="HistoryKept"/>: History keeps it (the parent control); enabling a chat's notifications turns it on.
/// </summary>
public sealed record ChatNotificationState(
    ChatNotificationAvailability Availability,
    bool Mine,
    bool TrustedOnly,
    string? Request,
    bool HistoryKept);
