using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>One bucket of a page query: its packets with relay time strictly after <paramref name="AfterMs"/>.</summary>
public sealed record PageSource(ConversationId Bucket, long AfterMs);
