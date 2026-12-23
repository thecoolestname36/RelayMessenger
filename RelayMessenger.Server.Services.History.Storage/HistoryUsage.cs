using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>
/// What one bucket uses: packets, of which <paramref name="Unproven"/> (<see cref="StoredPacket.Proven"/>), and the stored range (relay
/// time). No packets, and no range, for a bucket that holds only cursors or joined times.
/// </summary>
public sealed record BucketUsage(ConversationId Bucket, int Packets, int Unproven, long? OldestMs, long? NewestMs);

/// <summary>What the repository holds in all: every bucket it knows anything of.</summary>
/// <param name="MaxPackets">The most packets it keeps before one goes for each new one.</param>
public sealed record HistoryUsage(int Total, int MaxPackets, IReadOnlyList<BucketUsage> Buckets);
