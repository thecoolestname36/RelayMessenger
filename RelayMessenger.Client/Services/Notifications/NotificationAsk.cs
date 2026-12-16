namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// One <c>NotificationAsk</c> popup (docs/relay-services-plan.md §3): the chat (conversation id, text form) and its title,
/// the main button, whether the calm encryption notice shows (the tap leads to the channel's key being uploaded), and a
/// reason line (e.g. trusted-only), or null.
/// </summary>
public sealed record NotificationAsk(string Conversation, string Title, NotificationAskAction Action, bool ShowsKeyNotice, string? Reason = null);
