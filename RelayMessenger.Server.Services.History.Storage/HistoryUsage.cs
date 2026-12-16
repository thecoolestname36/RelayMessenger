using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>What one bucket uses: packets, of which untrusted, and the stored range (relay time).</summary>
public sealed record BucketUsage(ConversationId Bucket, int Packets, int Untrusted, long? OldestMs, long? NewestMs);

/// <summary>What the repository holds in all.</summary>
/// <param name="MaxPackets">The most packets it keeps before one goes for each new one.</param>
public sealed record HistoryUsage(int Total, int MaxPackets, IReadOnlyList<BucketUsage> Buckets);
