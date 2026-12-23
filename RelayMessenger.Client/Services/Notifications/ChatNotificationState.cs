using RelayMessenger.Client.Services.Approvals;

namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// One chat's notifications (conversation id, text form, as <c>KeyedConversationId</c>).
/// <paramref name="Mine"/>: my own switch (a DM: not muted; a channel: <c>ChannelConfig.Notify</c>), meaningful when enabled.
/// <paramref name="Approval"/>: how far notifications are approved for the chat.
/// </summary>
public sealed record ChatNotificationState(
    ChatNotificationAvailability Availability,
    bool Mine,
    ApprovalState Approval);
