using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>One stored packet, exactly as the relay published it: a <c>ServiceEnvelope</c> in its <c>encrypted</c> form, or a sealed message of <c>web/</c>.</summary>
/// <param name="RelayTimeMs">The relay's time when it received the packet (<c>relay-time-ms</c>, or later when the clock stepped back), unique among stored packets.</param>
/// <param name="Bucket">Where the packet is filed: one side of a channel, or a message conversation. Ingest sees no key.</param>
/// <param name="Proven">
/// Set once, on arrival: a radio sent it, or a web session whose key the relay proved. What an unproven web session sent goes first when the
/// store is full, and never keeps a proven packet with its number and id out.
/// </param>
/// <param name="SenderKey">
/// The public key (base64) of the proven web session that sent it, or null (a radio, an unproven session): its sender is never
/// waited on to delete it (docs/dm-history-cursors-plan.md §2.2).
/// </param>
public sealed record StoredPacket(string Topic, byte[] Payload, long RelayTimeMs, uint From, uint Id, ConversationId Bucket, bool Proven, string? SenderKey = null);
