using RelayMessenger.Client.Services.Approvals;

namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// One chat's notifications (conversation id, text form, as <c>KeyedConversationId</c>).
/// <paramref name="Mine"/>: my own switch (a DM: not muted; a channel: <c>ChannelConfig.Notify</c>), meaningful when enabled.
/// <paramref name="Approval"/>: how far notifications are approved for the chat.
/// <paramref name="NeedsPermission"/>: my switch is on, but this browser was never asked, so nothing arrives here yet.
/// </summary>
public sealed record ChatNotificationState(
    ChatNotificationAvailability Availability,
    bool Mine,
    ApprovalState Approval,
    bool NeedsPermission = false);
