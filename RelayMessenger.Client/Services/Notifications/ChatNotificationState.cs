namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// One chat's notifications (conversation id, text form, as <c>KeyedConversationId</c>).
/// <paramref name="Mine"/>: my own switch (a DM: not muted; a channel: <c>ChannelConfig.Notify</c>), meaningful when enabled.
/// <paramref name="TrustedOnly"/>: a channel on a public default key (only approved users get its notifications; the row says why).
/// <paramref name="Request"/>: my access request for this chat (<c>AccessRequestStates</c>) or null.
/// <paramref name="HistoryKept"/>: History keeps it (the parent control); enabling a channel's notifications turns it on.
/// <paramref name="ShowsKeyNotice"/>: the calm "no longer end-to-end encrypted" line shows (an encrypted, non-public channel, before enabling and while enabled).
/// <paramref name="CanStopForEveryone"/>: this user may turn the chat's notifications off for everyone (approved or admin; the server asks the same).
/// </summary>
public sealed record ChatNotificationState(
    ChatNotificationAvailability Availability,
    bool Mine,
    bool TrustedOnly,
    string? Request,
    bool HistoryKept,
    bool ShowsKeyNotice,
    bool CanStopForEveryone = false);
