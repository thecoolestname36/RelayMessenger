using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>One stored packet: the raw, still-encrypted <c>ServiceEnvelope</c> exactly as the relay published it.</summary>
/// <param name="RelayTimeMs">The relay's time when it received the packet (<c>relay-time-ms</c>, or later when the clock stepped back), unique among stored packets.</param>
/// <param name="Bucket">Where packets are filed: a channel's <c>(name, hash)</c>, or the DM pair. Ingest sees no key.</param>
/// <param name="Trusted">Set once, on arrival, from who delivered it; decides what goes first when the store is full.</param>
/// <param name="SenderKey">
/// The public key (base64) of the proven web session that sent it, or null (a radio, an unproven session): its sender is never
/// waited on to delete it (docs/dm-history-cursors-plan.md §2.2).
/// </param>
public sealed record StoredPacket(string Topic, byte[] Payload, long RelayTimeMs, uint From, uint Id, ConversationId Bucket, bool Trusted, string? SenderKey = null);
