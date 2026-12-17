using System.ComponentModel.DataAnnotations;

namespace RelayMessenger.Shared.Services;

// The Relay Services REST contract (docs/relay-services-plan.md §2), JSON camelCase (ServicesJson). Routes and who may call
// them: ServicesRoutes. Encodings: identity keys, challenges, answers, proofs and sealed boxes are standard base64; browser
// push keys (p256dh, auth) and the VAPID key are base64url; conversations are their text form (KeyedConversationId). A
// deserialized request may still hold nulls where DataAnnotations do not reach: services check what they use.
// Every error is an RFC 9457 ProblemDetails with a ServicesErrors code.

// ===== Auth (Common) =====

/// <summary>A stateless identity challenge, valid one minute: <paramref name="Id"/> (also the proof's client id) and the 64-byte <paramref name="Challenge"/> (one-time X25519 public key ‖ nonce).</summary>
public sealed record ChallengeResponse(string Id, string Challenge);

/// <summary>Proves <paramref name="Key"/> (X25519 public, base64) with <c>RelayIdentityProof.Answer(identity private, challenge, ChallengeId)</c>.</summary>
public sealed record TokenRequest(
    [Required, MaxLength(64)] string Key,
    [Required, MaxLength(128)] string ChallengeId,
    [Required, MaxLength(64)] string Answer);

/// <summary>A bearer token for REST and the hub, its expiry (Unix ms) and the key's node (<c>!xxxxxxxx</c>). Prove again on any 401.</summary>
public sealed record TokenResponse(string Token, long ExpiresAtMs, string Node);

// ===== Access =====

/// <summary>An access request's state for the asking key: <see cref="AccessRequestStates"/>, the module and the conversation it named.</summary>
public sealed record AccessRequestState(string State, string Module, string Subject);

/// <summary>This key's trust (<see cref="ServicesAccess"/>) and its access request, if any.</summary>
public sealed record AccessMeResponse(string Access, AccessRequestState? Request = null);

/// <summary>Ask the admin: which <paramref name="Module"/> (<see cref="ServicesModules"/>) and chat it is for, and the user's name.</summary>
public sealed record AccessRequestBody(
    [Required, MaxLength(16)] string Module,
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Subject,
    [MaxLength(ServicesLimits.MaxLabelLength)] string? Label = null);

/// <summary>An admin action on one identity.</summary>
public sealed record AdminKeyBody([Required, MaxLength(64)] string Key);

/// <summary>
/// A pending access request: who (key, node <c>!xxxxxxxx</c>, label), for which module and chat, when (Unix ms).
/// <paramref name="NodeCollides"/>: its node belongs to another trusted key, so it cannot be approved.
/// </summary>
public sealed record PendingAccessRequest(string Key, string Node, string Label, string Module, string Subject, long AtMs, bool NodeCollides);

/// <summary>An approved identity: who approved it (admin node) and when.</summary>
public sealed record TrustedUser(string Key, string Node, string Label, string By, long AtMs);

/// <summary>The Admin section's access data.</summary>
public sealed record AccessAdminOverview(PendingAccessRequest[] Requests, TrustedUser[] Approved);

/// <summary>How many things an action changed.</summary>
public sealed record CountResponse(int Count);

// ===== History =====

/// <summary>This device's sync set (conversation ids).</summary>
public sealed record HistorySyncRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] string[] Conversations);

/// <summary>
/// A status per conversation asked (unparseable ones and DMs without the token's node are skipped), plus every kept DM with
/// the token's node, for any proven identity. <paramref name="EpochMs"/>: "nothing older exists" in relay time.
/// </summary>
public sealed record HistorySyncResponse(HistoryStatus[] Statuses, long EpochMs);

/// <summary>
/// What History holds for one conversation. <paramref name="Stored"/>: kept (a lease or an admin keep), so history is being
/// stored. <paramref name="Kept"/>: an admin keeps it. <paramref name="Mine"/>: the asking key holds a lease on it.
/// <paramref name="Request"/>: the asking key's access request for it (<see cref="AccessRequestStates"/>), or null.
/// </summary>
public sealed record HistoryStatus(string Conversation, bool Stored, bool Kept, bool Mine = false, string? Request = null);

/// <summary>Statuses of these conversations (after a hub <c>StatusChanged</c>).</summary>
public sealed record HistoryStatusRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] string[] Conversations);

public sealed record HistoryStatusResponse(HistoryStatus[] Statuses);

/// <summary>One conversation of a page: nothing older than <paramref name="FromMs"/> (relay time; null = everything stored).</summary>
public sealed record PageConversation(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Id,
    long? FromMs = null);

/// <summary>
/// One page of a hole: packets with relay time in (<paramref name="After"/>, <paramref name="Before"/>] (null = now), newest
/// first across the conversations, at most <paramref name="Limit"/>. The next page is asked only after this one was handled,
/// with <c>Before</c> = <see cref="HistoryPageResponse.NextBeforeMs"/> (relay times are unique per bucket).
/// </summary>
public sealed record HistoryPageRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] PageConversation[] Conversations,
    long After,
    long? Before,
    [Range(1, ServicesLimits.MaxPageLimit)] int Limit);

/// <summary>
/// The packets, newest first; <paramref name="More"/> when the limit cut the page short. <paramref name="AsOfMs"/>: the
/// relay time History was last known to be receiving (last packet or ping); a client never closes a hole above it.
/// <paramref name="NextBeforeMs"/>: where the next page starts, the <c>Before</c> to ask next, counted over what History
/// read from the store and not over what it gave (it leaves out the packets the token may not have, so the packets given
/// alone could not say where to go on). Present whenever <paramref name="More"/> is; a page can be empty and still have
/// one. Absent when nothing more is to come.
/// </summary>
public sealed record HistoryPageResponse(HistoryPacket[] Packets, bool More, long AsOfMs, long? NextBeforeMs = null);

/// <summary>
/// A stored packet: its original topic (<c>msh/</c> for a mesh packet, <c>web/</c> for a Direct message), the payload
/// (the <c>ServiceEnvelope</c> bytes, or the sealed <see cref="WebMessage"/>; base64 in JSON) and its relay time.
/// </summary>
public sealed record HistoryPacket(string Topic, byte[] Payload, long RelayTimeMs);

/// <summary>One conversation to lease (history or push).</summary>
public sealed record LeaseBody([Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation);

/// <summary>This key's leases (conversation ids).</summary>
public sealed record LeaseListResponse(string[] Conversations);

/// <summary>A kept channel: which admin (node <c>!xxxxxxxx</c>) kept it and when.</summary>
public sealed record KeptChannelEntry(string Conversation, string By, long AtMs);

/// <summary>Storage used by one bucket: packets, of which untrusted, and the stored range (relay time).</summary>
public sealed record StorageUsageEntry(string Conversation, int Packets, int Untrusted, long? OldestMs, long? NewestMs);

/// <summary>A lease (history or push): the conversation, its owner (node and key) and when it started.</summary>
public sealed record LeaseEntry(string Conversation, string Owner, string OwnerKey, long AtMs);

/// <summary>The Admin section's history data.</summary>
public sealed record HistoryAdminOverview(int MaxPackets, int TotalPackets, KeptChannelEntry[] Kept, StorageUsageEntry[] Usage, LeaseEntry[] Leases);

/// <summary>An admin action on one conversation.</summary>
public sealed record AdminConversationBody([Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation);

/// <summary>Purge one conversation, or everything when <paramref name="Conversation"/> is null.</summary>
public sealed record AdminPurgeBody([MaxLength(KeyedConversationId.MaxLength)] string? Conversation = null);

/// <summary>Clear one owner's lease (<paramref name="Key"/>) or, without it, every lease on the conversation.</summary>
public sealed record AdminClearLeaseBody(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation,
    [MaxLength(64)] string? Key = null);

// ===== Push =====

/// <summary>The VAPID public key a browser passes to <c>pushManager.subscribe</c> (base64url).</summary>
public sealed record VapidResponse(string PublicKey);

/// <summary>A channel a browser asks for: its name and <see cref="ChannelKeyProof"/> (base64) over the request's challenge and the token's key.</summary>
public sealed record PushChannelEntry(
    [Required, MaxLength(ConversationId.MaxChannelNameLength)] string Name,
    [Required, MaxLength(64)] string Proof);

/// <summary>
/// Replaces the whole registration of <paramref name="Endpoint"/> for the token's key. Every entry is stored and filtered at
/// send time, so a chat enabled later needs no re-registration. <paramref name="AllDirects"/>: every push-enabled DM with
/// this node alerts, minus <paramref name="MutedDirects"/> (peer node numbers).
/// </summary>
public sealed record PushRegistration(
    [Required, MaxLength(1024)] string Endpoint,
    [Required, MaxLength(128)] string P256dh,
    [Required, MaxLength(64)] string Auth,
    [Required, MaxLength(128)] string ChallengeId,
    [Required, MaxLength(ServicesLimits.MaxConversations)] PushChannelEntry[] Channels,
    bool AllDirects,
    [MaxLength(ServicesLimits.MaxConversations)] uint[]? MutedDirects = null);

/// <summary>Forget this endpoint (for the token's key).</summary>
public sealed record PushUnregisterBody([Required, MaxLength(1024)] string Endpoint);

/// <summary>What <c>subscribe</c> would answer, without registering.</summary>
public sealed record PushCheckBody(
    [Required, MaxLength(128)] string ChallengeId,
    [Required, MaxLength(ServicesLimits.MaxConversations)] PushChannelEntry[] Channels);

/// <summary>
/// One requested channel: the conversation its proof matched (null: no stored key matched), whether it is push-enabled for
/// this key now, and whether it is trusted-only (a public default-derived key: only approved users get its notifications).
/// </summary>
public sealed record PushChannelState(string Name, string? Conversation, bool Enabled, bool TrustedOnly);

/// <summary>Per requested channel, plus the push-enabled DMs with the token's node (conversation ids; mutes not applied).</summary>
public sealed record PushStatesResponse(PushChannelState[] Channels, string[] EnabledDirects);

/// <summary>
/// A channel push lease: the channel's PSK sealed with <see cref="SealedPsk"/> to the challenge <paramref name="ChallengeId"/>
/// (<paramref name="ClientPublicKey"/> and <paramref name="SealedPsk"/> base64).
/// </summary>
public sealed record PushLeaseBody(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation,
    [Required, MaxLength(128)] string ChallengeId,
    [Required, MaxLength(64)] string ClientPublicKey,
    [Required, MaxLength(128)] string SealedPsk);

/// <summary>A channel's push state: enabled (history kept and a push lease holds its key), my lease, trusted-only.</summary>
public sealed record PushLeaseStatus(string Conversation, bool Enabled, bool Mine, bool TrustedOnly);

/// <summary>The Admin section's push data. Keys are never returned.</summary>
public sealed record PushAdminOverview(LeaseEntry[] Leases, int Subscriptions);

/// <summary>
/// What a push carries (RFC 8291 encrypted): <see cref="PushKinds.Text"/> with the channel name, or
/// <see cref="PushKinds.Direct"/> with the sender <c>!xxxxxxxx</c>. Never text.
/// </summary>
public sealed record PushAlert(int V, string Kind, string? Channel = null, string? From = null);
