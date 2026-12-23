namespace RelayMessenger.Server.Services.History.Storage.Remote;

// History's part of the store's HTTP contract (docs/store-plan.md): JSON between Relay Services and the store on the LAN,
// one call per IHistoryRepository method. Buckets travel in ConversationId's text form. This is not mesh traffic, so the
// protobuf-only rule of msh/ does not apply; payloads stay the bytes the relay published.

/// <summary>History's routes in the store. Another kind of data gets its own prefix.</summary>
public static class StoreHistoryRoutes
{
    public const string Packets = "/history/packets";
    public const string Page = "/history/page";
    public const string Purge = "/history/purge";
    public const string Forget = "/history/forget";
    public const string Cursors = "/history/cursors";
    public const string Joined = "/history/joined";
    public const string Usage = "/history/usage";
    public const string Newest = "/history/newest";
    public const string Epoch = "/history/epoch";
}

public sealed record StorePacket(string Topic, byte[] Payload, long RelayTimeMs, uint From, uint Id, string Bucket, bool Proven, string? SenderKey = null)
{
    public static StorePacket Of(StoredPacket p) => new(p.Topic, p.Payload, p.RelayTimeMs, p.From, p.Id, p.Bucket.ToString(), p.Proven, p.SenderKey);
}

/// <summary>A packet to store, and the public keys (base64) that become readers of its bucket.</summary>
public sealed record StoreAddRequest(StorePacket Packet, string[]? Readers);

public sealed record StoreAddResponse(bool Added);

public sealed record StoreCursorMove(string Bucket, long UpToMs);

/// <summary>One reader's cursor moves; the answer is a <see cref="StoreCountResponse"/> (packets deleted).</summary>
public sealed record StoreCursorsRequest(string Key, StoreCursorMove[] Moves);

/// <summary>One member (<paramref name="Key"/>, base64) shows up in these buckets at relay time <paramref name="NowMs"/>.</summary>
public sealed record StoreJoinRequest(string Key, string[] Buckets, long NowMs);

/// <summary>When the member joined each bucket, in the order of the request (relay time).</summary>
public sealed record StoreJoinResponse(long[] JoinedMs);

public sealed record StorePageSource(string Bucket, long AfterMs);

public sealed record StorePageRequest(StorePageSource[] Sources, long? BeforeMs, int Limit);

public sealed record StorePageResponse(StorePacket[] Packets, bool More);

/// <param name="Everything">True deletes every bucket's packets; false only <paramref name="Bucket"/>'s, which must then be given.</param>
public sealed record StorePurgeRequest(string? Bucket, bool Everything);

/// <summary>Deletes everything of one bucket, the joined times too; the answer is a <see cref="StoreCountResponse"/>, as a purge's.</summary>
public sealed record StoreForgetRequest(string Bucket);

public sealed record StoreCountResponse(int Count);

public sealed record StoreBucketUsage(string Bucket, int Packets, int Unproven, long? OldestMs, long? NewestMs);

public sealed record StoreUsageResponse(int Total, int MaxPackets, StoreBucketUsage[] Buckets);

public sealed record StoreNewestResponse(long? NewestMs);

public sealed record StoreEpochRequest(long CandidateMs);

public sealed record StoreEpochResponse(long EpochMs);
