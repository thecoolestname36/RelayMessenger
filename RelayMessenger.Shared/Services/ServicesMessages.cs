using System.ComponentModel.DataAnnotations;

namespace RelayMessenger.Shared.Services;

// The Relay Services REST contract (docs/relay-services-plan.md §2), JSON camelCase (ServicesJson). Routes and who may call
// them: ServicesRoutes. Encodings: identity keys, challenges, answers and member certificates are standard base64; a DM
// mute is the peer's public key as 64 lower-case hex; browser push keys (p256dh, auth) and the VAPID key are base64url;
// conversations are their text form (KeyedConversationId). No record carries a PSK or a private key
// (docs/no-server-keys-plan.md). A deserialized request may still hold nulls where DataAnnotations do not reach: services
// check what they use. Every error is an RFC 9457 ProblemDetails with a ServicesErrors code.

// ===== Conversations =====

/// <summary>
/// A conversation a request names (docs/no-server-keys-plan.md §2.2): its id and, for a channel, the caller's member
/// certificate (<see cref="ChannelSignature"/>, base64; null for a DM, whose id already names the caller's key). The one
/// shape of sync, status, page, the hub's <c>Watch</c> and a push registration. An entry the caller is not a member of is
/// skipped or refused (<see cref="MembershipRule"/>).
/// </summary>
public sealed record ConversationProof(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Id,
    [MaxLength(ChannelSignature.Base64Length)] string? Proof = null);

// ===== Auth (Common) =====

/// <summary>A stateless identity challenge, valid one minute: <paramref name="Id"/> (also the proof's client id) and the 64-byte <paramref name="Challenge"/> (one-time X25519 public key ‖ nonce).</summary>
public sealed record ChallengeResponse(string Id, string Challenge);

/// <summary>Proves <paramref name="Key"/> (X25519 public, base64) with <c>RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Services, identity private, challenge, ChallengeId)</c>.</summary>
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

/// <summary>
/// Ask the admin: which <paramref name="Module"/> (<see cref="ServicesModules"/>) and chat it is for, the user's name, and
/// for a channel the asker's member certificate (<paramref name="Proof"/>): the asker must be a member of
/// <paramref name="Subject"/>. The certificate goes to the admins with the request, so an admin can keep the channel.
/// </summary>
public sealed record AccessRequestBody(
    [Required, MaxLength(16)] string Module,
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Subject,
    [MaxLength(ServicesLimits.MaxLabelLength)] string? Label = null,
    [MaxLength(ChannelSignature.Base64Length)] string? Proof = null);

/// <summary>An admin action on one identity.</summary>
public sealed record AdminKeyBody([Required, MaxLength(64)] string Key);

/// <summary>
/// A pending access request: who (key, node <c>!xxxxxxxx</c>, label), for which module and chat, when (Unix ms).
/// <paramref name="NodeCollides"/>: its node belongs to another trusted key, so it cannot be approved. <paramref name="Proof"/>:
/// for a channel, the asker's member certificate, which an admin's keep sends back (<see cref="AdminKeepBody"/>).
/// </summary>
public sealed record PendingAccessRequest(string Key, string Node, string Label, string Module, string Subject, long AtMs, bool NodeCollides,
    string? Proof = null);

/// <summary>An approved identity: who approved it (admin node) and when.</summary>
public sealed record TrustedUser(string Key, string Node, string Label, string By, long AtMs);

/// <summary>The Admin section's access data.</summary>
public sealed record AccessAdminOverview(PendingAccessRequest[] Requests, TrustedUser[] Approved);

/// <summary>How many things an action changed.</summary>
public sealed record CountResponse(int Count);

// ===== History =====

/// <summary>This device's sync set.</summary>
public sealed record HistorySyncRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] ConversationProof[] Conversations);

/// <summary>
/// A status per conversation asked (an entry that does not parse or whose caller is not a member is skipped), plus every
/// stored DM that names the token's key. <paramref name="EpochMs"/>: "nothing older exists" in relay time.
/// </summary>
public sealed record HistorySyncResponse(HistoryStatus[] Statuses, long EpochMs);

/// <summary>
/// What History holds for one conversation. <paramref name="Stored"/>: kept (a lease or an admin keep), so history is being
/// stored. <paramref name="Kept"/>: an admin keeps it. <paramref name="Mine"/>: the asking key holds a lease on it.
/// <paramref name="Request"/>: the asking key's access request for it (<see cref="AccessRequestStates"/>), or null.
/// </summary>
public sealed record HistoryStatus(string Conversation, bool Stored, bool Kept, bool Mine = false, string? Request = null);

/// <summary>Statuses of these conversations (after a hub <c>StatusChanged</c>); entries as <see cref="HistorySyncRequest"/>.</summary>
public sealed record HistoryStatusRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] ConversationProof[] Conversations);

public sealed record HistoryStatusResponse(HistoryStatus[] Statuses);

/// <summary>
/// One conversation of a page: nothing older than <paramref name="FromMs"/> (relay time; null = everything stored), and for a
/// channel the caller's member certificate (<paramref name="Proof"/>). The caller must be a member of every conversation of a
/// page, or the whole page is refused.
/// </summary>
public sealed record PageConversation(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Id,
    long? FromMs = null,
    [MaxLength(ChannelSignature.Base64Length)] string? Proof = null);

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
/// <paramref name="NextBeforeMs"/>: where the next page starts, the <c>Before</c> to ask next (the oldest relay time given,
/// minus 1). Present whenever <paramref name="More"/> is; absent when nothing more is to come.
/// </summary>
public sealed record HistoryPageResponse(HistoryPacket[] Packets, bool More, long AsOfMs, long? NextBeforeMs = null);

/// <summary>
/// A stored packet: its original topic (<c>msh/</c> for a mesh packet, <c>web/</c> for a Direct message), the payload
/// (the <c>ServiceEnvelope</c> bytes, or the sealed <see cref="WebMessage"/>; base64 in JSON) and its relay time.
/// <paramref name="Sender"/>: for a mesh packet from a web session, the public key (base64) the relay proved, as live packets
/// carry it (<see cref="RelayProperties.Key"/>); null when the relay proved none. A Direct message's topic names it.
/// </summary>
public sealed record HistoryPacket(string Topic, byte[] Payload, long RelayTimeMs, string? Sender = null);

/// <summary>
/// The caller's device has everything of the DM <paramref name="Conversation"/> up to relay time <paramref name="UpToMs"/>: it
/// was handled and saved there (docs/dm-history-cursors-plan.md).
/// </summary>
public sealed record HistoryCursor(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation,
    [Range(0, long.MaxValue)] long UpToMs);

/// <summary>The caller's cursors, one per DM.</summary>
public sealed record HistoryCursorsRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] HistoryCursor[] Cursors);

/// <summary>One conversation to keep with a history lease, and for a channel the caller's member certificate.</summary>
public sealed record LeaseBody(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation,
    [MaxLength(ChannelSignature.Base64Length)] string? Proof = null);

/// <summary>This key's leases (conversation ids).</summary>
public sealed record LeaseListResponse(string[] Conversations);

/// <summary>A kept channel: which admin (node <c>!xxxxxxxx</c>) kept it and when.</summary>
public sealed record KeptChannelEntry(string Conversation, string By, long AtMs);

/// <summary>Storage used by one bucket: packets, of which untrusted, and the stored range (relay time).</summary>
public sealed record StorageUsageEntry(string Conversation, int Packets, int Untrusted, long? OldestMs, long? NewestMs);

/// <summary>A history lease: the conversation, its owner (node and key) and when it started.</summary>
public sealed record LeaseEntry(string Conversation, string Owner, string OwnerKey, long AtMs);

/// <summary>The Admin section's history data.</summary>
public sealed record HistoryAdminOverview(int MaxPackets, int TotalPackets, KeptChannelEntry[] Kept, StorageUsageEntry[] Usage, LeaseEntry[] Leases);

/// <summary>An admin action on one conversation.</summary>
public sealed record AdminConversationBody([Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation);

/// <summary>
/// An admin keeps a channel: <paramref name="Proof"/> must be the member certificate of <paramref name="MemberKey"/> (base64):
/// the admin's own key and certificate, or those of a member's request the admin is answering (<see cref="PendingAccessRequest"/>).
/// An admin cannot keep a channel nobody in it asked for.
/// </summary>
public sealed record AdminKeepBody(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation,
    [Required, MaxLength(64)] string MemberKey,
    [Required, MaxLength(ChannelSignature.Base64Length)] string Proof);

/// <summary>
/// What an admin deletes: one bucket, as <see cref="StorageUsageEntry"/> names it, or everything. Everything has to be said, so
/// that a body that arrives without its bucket deletes nothing.
/// </summary>
public sealed record AdminPurgeBody([MaxLength(ConversationId.MaxLength)] string? Bucket = null, bool Everything = false);

/// <summary>Clear one owner's lease (<paramref name="Key"/>) or, without it, every lease on the conversation.</summary>
public sealed record AdminClearLeaseBody(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation,
    [MaxLength(64)] string? Key = null);

// ===== Push =====

/// <summary>The VAPID public key a browser passes to <c>pushManager.subscribe</c> (base64url).</summary>
public sealed record VapidResponse(string PublicKey);

/// <summary>
/// Replaces the whole registration of <paramref name="Endpoint"/> for the token's key. <paramref name="Channels"/>: each
/// channel with the caller's member certificate; one entry that does not parse, is keyless or whose certificate does not
/// verify refuses the whole request. An entry is stored and filtered at send time (kept or not), so a chat kept later needs
/// no re-registration. <paramref name="AllDirects"/>: every kept DM that names this key alerts, minus
/// <paramref name="MutedDirects"/> (the peers' public keys, 64 lower-case hex).
/// </summary>
public sealed record PushRegistration(
    [Required, MaxLength(1024)] string Endpoint,
    [Required, MaxLength(128)] string P256dh,
    [Required, MaxLength(64)] string Auth,
    [Required, MaxLength(ServicesLimits.MaxConversations)] ConversationProof[] Channels,
    bool AllDirects,
    [MaxLength(ServicesLimits.MaxConversations)] string[]? MutedDirects = null);

/// <summary>Forget this endpoint (for the token's key).</summary>
public sealed record PushUnregisterBody([Required, MaxLength(1024)] string Endpoint);

/// <summary>
/// One requested channel: its conversation id, whether it notifies now (History keeps it), and whether it is trusted-only
/// (its key is a public one, <see cref="PublicChannelKeys"/>: only approved users' texts alert, and only approved subscribers).
/// </summary>
public sealed record PushChannelState(string Conversation, bool Enabled, bool TrustedOnly);

/// <summary>Per requested channel, plus the kept DMs that name the token's key (conversation ids; mutes not applied).</summary>
public sealed record PushStatesResponse(PushChannelState[] Channels, string[] EnabledDirects);

/// <summary>The Admin section's push data: how many browser subscriptions are registered.</summary>
public sealed record PushAdminOverview(int Subscriptions);

/// <summary>
/// What a push carries (RFC 8291 encrypted): <see cref="PushKinds.Text"/> with the channel name, or
/// <see cref="PushKinds.Direct"/> with the sender <c>!xxxxxxxx</c>. Never text.
/// </summary>
public sealed record PushAlert(int V, string Kind, string? Channel = null, string? From = null);
