namespace RelayMessenger.Client.Services.History;

/// <summary>
/// A hole to read: relay time <paramref name="After"/> (exclusive) to <paramref name="Before"/> (inclusive; null = now,
/// fixed when the hole starts), for these conversations.
/// </summary>
public sealed record HoleSpec(string Id, long After, long? Before, string[] Conversations);

/// <summary>What Relay Services hold for one conversation. <paramref name="Stored"/>: its history is approved, so it is being stored.</summary>
public sealed record ConversationStatus(string Conversation, bool Stored);
