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
/// A conversation a request names (docs/no-server-keys-plan.md §2.2): its id and, for one side of a channel, the caller's member
/// certificate for that side (<see cref="DirectChannel"/>, <see cref="ChannelSignature"/>, base64). Null for a DM, whose id already names
/// the caller's key, and for the Broadcast side of a channel with no key, where there is nothing to prove. The one shape of approvals,
/// sync, status, page, the hub's <c>Watch</c> and a push registration. An entry the caller is not a member of is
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

// ===== Approvals (docs/approvals-contract.md §4) =====

/// <summary>
/// Asks for one service (<paramref name="What"/>, <see cref="ApprovalKinds"/>) for one conversation. <paramref name="Conversations"/>: a
/// message, or every side the channel has, each with its certificate: one request and one approval, and Relay Services then knows that
/// the sides are one channel. <paramref name="Label"/>: the asker's own name, never the channel's. <paramref name="Number"/>: the
/// channel number (0 to <see cref="ServicesLimits.MaxChannelNumber"/>) the asker selected, for a channel's Broadcast and nothing else.
/// <paramref name="PeerNode"/>: for a message's Broadcast and nothing else, the other person's node number as the asker's app knows it
/// (<c>!xxxxxxxx</c>). A radio before firmware 2.8 takes its number from its hardware address, not from its key, and the relay knows the
/// recipient of a packet by nothing but that number; the admin sees it and approves it. Null: the number of their key.
/// <paramref name="Thumbprint"/>: for a channel named by its Direct side alone, what its other side is (<see cref="ChannelThumbprint"/>).
/// </summary>
public sealed record ApprovalRequestBody(
    [Required, MaxLength(16)] string What,
    [Required, MinLength(1), MaxLength(ServicesLimits.MaxSides)] ConversationProof[] Conversations,
    [MaxLength(ServicesLimits.MaxLabelLength)] string? Label = null,
    [Range(0, ServicesLimits.MaxChannelNumber)] int? Number = null,
    [MaxLength(9)] string? PeerNode = null,
    [MaxLength(ChannelThumbprint.Length)] string? Thumbprint = null);

/// <summary>
/// The two sides of one channel, each with its certificate, for a service (<paramref name="What"/>) that is approved for it: the approval was
/// given before the server knew the Broadcast side, whose thumbprint it has (<see cref="ChannelThumbprint"/>).
/// </summary>
public sealed record ApprovalSidesBody(
    [Required, MaxLength(16)] string What,
    [Required, MinLength(ServicesLimits.MaxSides), MaxLength(ServicesLimits.MaxSides)] ConversationProof[] Conversations);

/// <summary>How far is this service approved for these conversations?</summary>
public sealed record ApprovalStatusRequest(
    [Required, MaxLength(16)] string What,
    [Required, MaxLength(ServicesLimits.MaxConversations)] ConversationProof[] Conversations);

/// <summary>
/// One conversation's <paramref name="State"/> (<see cref="ApprovalStates"/>), the same for every member. <paramref name="Number"/>: the
/// channel's number, with an approved Broadcast. <paramref name="ByMe"/>: the open request is the caller's, who may take it back.
/// <paramref name="PeerNode"/>: with a message's approved Broadcast, the number of the other person that is approved beside the one of
/// their key; null when there is none. The caller may write to these two numbers and to no other.
/// </summary>
public sealed record ApprovalStatus(string Conversation, string State, int? Number = null, bool ByMe = false, string? PeerNode = null);

/// <summary>A status for each conversation asked; an entry that does not parse or whose caller is not a member is skipped.</summary>
public sealed record ApprovalStatusResponse(ApprovalStatus[] Statuses);

/// <summary>
/// One service for one conversation, named by any id it has: withdraw, end, and what an admin does. <paramref name="AtMs"/>: with an admin's
/// approve or deny, what the admin was shown: the open request's <see cref="PendingApproval.AtMs"/>, or for an approve that changes an earlier
/// no that <see cref="ApprovalDecision.AtMs"/>. Without the right one the answer is refused (<see cref="ServicesErrors.Changed"/>): who asked may have asked for something else since, and an admin approves
/// only what they have seen.
/// </summary>
public sealed record ApprovalBody(
    [Required, MaxLength(16)] string What,
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation,
    long? AtMs = null);

/// <summary>
/// An open request: every side named, who asked (<paramref name="Key"/>, node <c>!xxxxxxxx</c>, their own name) and when (Unix ms, another one for
/// every request, so it names the request in the admin's answer).
/// <paramref name="PublicKey"/>: the channel's key is a public one (<see cref="PublicChannelKeys"/>), known only from a Broadcast side.
/// <paramref name="PeerNode"/>: the other person's node number the asker named, when it is not the one of their key.
/// <paramref name="Thumbprint"/>: a channel's Broadcast side as the asker says it is; an admin's app that has the channel can check it.
/// </summary>
public sealed record PendingApproval(string What, string[] Conversations, string Key, string Node, string Label, long AtMs, bool PublicKey, int? Number = null,
    string? PeerNode = null, string? Thumbprint = null);

/// <summary>
/// An admin's answer that is saved: a yes, or a no that blocks (<paramref name="Approved"/>). <paramref name="By"/>: the admin's node,
/// <paramref name="AtMs"/>: when. <paramref name="Number"/> and <paramref name="PeerNodes"/> (for a message's Broadcast, the node numbers named beside
/// those of its two keys, if any): what is approved, or with a no what an admin's later yes would approve. <paramref name="Thumbprint"/>: as in a
/// <see cref="PendingApproval"/>.
/// </summary>
public sealed record ApprovalDecision(string What, string[] Conversations, bool Approved, string By, long AtMs, bool PublicKey, int? Number = null,
    string[]? PeerNodes = null, string? Thumbprint = null);

/// <summary>The admin's inbox and what was answered.</summary>
public sealed record ApprovalsOverview(PendingApproval[] Requests, ApprovalDecision[] Decisions);

/// <summary>
/// What the hub tells (<see cref="ServicesHub.ApprovalChanged"/>), for one service. It goes to every member alike, so it holds nothing that
/// depends on who reads it: for a message's Broadcast fetch the <see cref="ApprovalStatus"/>, which names the other person's number.
/// </summary>
public sealed record ApprovalNews(string What, string Conversation, string State, int? Number = null);

// ===== Access =====

/// <summary>This key's trust (<see cref="ServicesAccess"/>).</summary>
public sealed record AccessMeResponse(string Access);

/// <summary>How many things an action changed.</summary>
public sealed record CountResponse(int Count);

// ===== History =====

/// <summary>
/// A stamp the app has for a channel (<see cref="HistoryStamp"/>), which is named by its Direct side and is one channel with both its sides.
/// An app may have several, from links it opened: the earliest that the server signed counts, and any other is passed over.
/// </summary>
public sealed record ShownStamp(
    [Required, MaxLength(KeyedConversationId.MaxLength)] string Channel,
    [Required, MaxLength(HistoryStamp.TextLength)] string Stamp);

/// <summary>This device's sync set, and from when it may read the channels in it.</summary>
public sealed record HistorySyncRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] ConversationProof[] Conversations,
    [MaxLength(ServicesLimits.MaxStamps)] ShownStamp[]? Stamps = null);

/// <summary>
/// A status per conversation asked (an entry that does not parse or whose caller is not a member is skipped), plus every
/// stored DM that names the token's key. <paramref name="EpochMs"/>: "nothing older exists" in relay time. <paramref name="Stamps"/>: the caller's
/// own stamp for every channel it named by its Direct side, whether anything is stored there or not: the earliest it showed, or now for a
/// channel it showed none for. It takes the place of the one the app has.
/// </summary>
public sealed record HistorySyncResponse(HistoryStatus[] Statuses, long EpochMs, ShownStamp[] Stamps);

/// <summary>What History holds for one conversation. <paramref name="Stored"/>: its history is approved, so it is being stored.</summary>
public sealed record HistoryStatus(string Conversation, bool Stored);

/// <summary>Statuses of these conversations (after a hub <c>StatusChanged</c>); entries as <see cref="HistorySyncRequest"/>.</summary>
public sealed record HistoryStatusRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] ConversationProof[] Conversations);

public sealed record HistoryStatusResponse(HistoryStatus[] Statuses);

/// <summary>
/// The caller said in the channel <paramref name="Channel"/> (its Direct side) that they made a link (<see cref="WebTopic.Share"/>), with the message id
/// <paramref name="Share"/>, and asks for the stamp that goes into it.
/// </summary>
public sealed record HistoryLinkRequest(
    [Required] ConversationProof Channel,
    uint Share);

/// <summary>The stamp for a link (<see cref="HistoryStamp.ForAnyone"/>): from the member's word in the channel on.</summary>
public sealed record HistoryLinkResponse(string Stamp);

/// <summary>
/// One page of a hole: packets with relay time in (<paramref name="After"/>, <paramref name="Before"/>] (null = now), newest
/// first across the conversations, at most <paramref name="Limit"/>. The next page is asked only after this one was handled,
/// with <c>Before</c> = <see cref="HistoryPageResponse.NextBeforeMs"/> (relay times are unique per bucket).
/// <paramref name="After"/> is the app's own business and nobody checks it. A channel is served from its stamp on, whatever it says:
/// <paramref name="Stamps"/> has one for every channel that a side is named of.
/// </summary>
public sealed record HistoryPageRequest(
    [Required, MaxLength(ServicesLimits.MaxConversations)] ConversationProof[] Conversations,
    long After,
    long? Before,
    [Range(1, ServicesLimits.MaxPageLimit)] int Limit,
    [MaxLength(ServicesLimits.MaxStamps)] ShownStamp[]? Stamps = null);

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

/// <summary>Storage used by one bucket: packets, of which from web sessions whose key is not proven, and the stored range (relay time).</summary>
public sealed record StorageUsageEntry(string Conversation, int Packets, int Unproven, long? OldestMs, long? NewestMs);

/// <summary>The Admin section's history data.</summary>
public sealed record HistoryAdminOverview(int MaxPackets, int TotalPackets, StorageUsageEntry[] Usage);

/// <summary>
/// What an admin deletes: one bucket, as <see cref="StorageUsageEntry"/> names it, or everything. Everything has to be said, so
/// that a body that arrives without its bucket deletes nothing.
/// </summary>
public sealed record AdminPurgeBody([MaxLength(ConversationId.MaxLength)] string? Bucket = null, bool Everything = false);

// ===== Push =====

/// <summary>The VAPID public key a browser passes to <c>pushManager.subscribe</c> (base64url).</summary>
public sealed record VapidResponse(string PublicKey);

/// <summary>
/// Replaces the whole registration of <paramref name="Endpoint"/> for the token's key. <paramref name="Channels"/>: each
/// channel by its Direct side (<c>dc:</c>) with the caller's member certificate; one entry that does not parse, is no Direct side or
/// whose certificate does not verify refuses the whole request. An entry is stored and filtered at send time (approved for
/// notifications or not), so a chat approved later needs no re-registration. <paramref name="AllDirects"/>: every message conversation
/// approved for notifications that names this key alerts, minus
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
/// One requested channel: its conversation id and whether it notifies now (it is approved for notifications).
/// </summary>
public sealed record PushChannelState(string Conversation, bool Enabled);

/// <summary>Per requested channel, plus the message conversations approved for notifications that name the token's key (conversation ids; mutes not applied).</summary>
public sealed record PushStatesResponse(PushChannelState[] Channels, string[] EnabledDirects);

/// <summary>The Admin section's push data: how many browser subscriptions are registered.</summary>
public sealed record PushAdminOverview(int Subscriptions);

/// <summary>
/// What a push carries (RFC 8291 encrypted): <see cref="PushKinds.Text"/> with the channel id (<see cref="DirectChannel"/>) and nothing
/// else, or <see cref="PushKinds.Direct"/> with the sender <c>!xxxxxxxx</c>. Never text; the device knows the names.
/// </summary>
public sealed record PushAlert(int V, string Kind, string? Channel = null, string? From = null);
