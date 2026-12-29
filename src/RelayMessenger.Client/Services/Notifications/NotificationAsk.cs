namespace RelayMessenger.Client.Services.Notifications;

/// <summary>One <c>NotificationAsk</c> popup (docs/relay-services-plan.md §3): the chat (conversation id, text form) and its title.</summary>
public sealed record NotificationAsk(string Conversation, string Title);
