namespace RelayMessenger.Client.Services.History;

/// <summary>
/// A hole to read: relay time <paramref name="After"/> (exclusive) to <paramref name="Before"/> (inclusive; null = now,
/// fixed when the hole starts), for these conversations.
/// </summary>
public sealed record HoleSpec(string Id, long After, long? Before, string[] Conversations);

/// <summary>
/// What Relay Services hold for one conversation. <paramref name="Stored"/>: kept or leased (history is being stored).
/// <paramref name="Kept"/>: an admin keeps it. <paramref name="Mine"/>: this identity holds a lease on it.
/// <paramref name="Request"/>: this identity's access request, one of <see cref="RelayMessenger.Shared.Services.AccessRequestStates"/> (null when none).
/// </summary>
public sealed record ConversationStatus(string Conversation, bool Stored, bool Kept, bool Mine = false, string? Request = null);
