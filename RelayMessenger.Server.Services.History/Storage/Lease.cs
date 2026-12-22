using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>An approved user's "keep history" on one conversation, owned by a key (<see cref="OwnerKey"/>, base64).</summary>
public sealed record Lease(KeyedConversationId Conversation, string OwnerKey, long AtMs);
