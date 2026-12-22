using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>One reader's cursor on one bucket: it has everything there up to relay time <paramref name="UpToMs"/> (docs/dm-history-cursors-plan.md §2.2).</summary>
public sealed record CursorMove(ConversationId Bucket, long UpToMs);
