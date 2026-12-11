using System.Text.Json;
using System.Text.Json.Serialization;

namespace RelayMessenger.Shared;

/// <summary>
/// Operation names for relay requests on <see cref="RelayProtocol.RequestTopic"/>. The answer to a request carries the same
/// <c>op</c> and <c>id</c>; <see cref="Status"/> is a push with no id. These are relay control messages, not mesh data, and
/// never use <c>msh/</c> topics (the protobuf-only rule covers <c>msh/</c>).
/// </summary>
public static class RelayOps
{
    /// <summary>Push (no id): <see cref="RelayResponse.Status"/> of a conversation in the session's sync set changed.</summary>
    public const string Status = "history.status";

    /// <summary>
    /// Request: <see cref="RelayRequest.Sync"/>, this device's whole sync set (at most
    /// <see cref="RelayProtocol.MaxSyncConversations"/>). Answer: <see cref="RelayResponse.Statuses"/>, including the DMs the
    /// relay added for a proven identity. Afterwards the relay pushes <see cref="Status"/> when a conversation's keep,
    /// lease, request or purge state changes (never per stored packet).
    /// </summary>
    public const string SyncSet = "history.set";

    /// <summary>
    /// Request: <see cref="RelayRequest.Stream"/> (a client-chosen id) and <see cref="RelayRequest.Holes"/> in priority
    /// order (empty stops). Replaces the session's current stream at the next packet. Per hole: a marker
    /// <c>{stream, hole, asOfMs}</c>, its packets as QoS 1 newest first (tagged <see cref="RelayProtocol.HoleProperty"/>),
    /// then <c>{stream, hole, done}</c>. Any other end: <c>{stream, ended}</c> (<see cref="StreamEnds"/>). Markers come as
    /// <see cref="RelayResponse.Marker"/> with this op and no id.
    /// </summary>
    public const string Stream = "history.stream";

    /// <summary>
    /// Approved or admin only. Request: <see cref="RelayRequest.Conversation"/> (a DM must include the requester's own node).
    /// Starts keeping it for this identity. Answer: its <see cref="RelayResponse.Status"/>.
    /// </summary>
    public const string LeaseAdd = "lease.add";

    /// <summary>Request: <see cref="RelayRequest.Conversation"/>. Withdraws this identity's lease. Answer: its <see cref="RelayResponse.Status"/>.</summary>
    public const string LeaseRemove = "lease.remove";

    /// <summary>Withdraws every lease of this identity (before "Erase and reinstall"). Answer: <see cref="RelayResponse.Count"/> withdrawn.</summary>
    public const string LeaseRemoveAll = "lease.remove-all";

    /// <summary>This identity's leases. Answer: <see cref="RelayResponse.Leases"/>.</summary>
    public const string LeaseList = "lease.list";

    /// <summary>
    /// A proven but not approved identity asks the admin. Request: <see cref="RelayRequest.Conversation"/> and
    /// <see cref="RelayRequest.Label"/> (the user's name). One pending request per identity (a new one replaces it).
    /// Answer: its <see cref="RelayResponse.Status"/> (with <c>Request</c> = pending), or <see cref="RelayErrors.Busy"/> when the list is full.
    /// </summary>
    public const string AccessRequest = "access.request";

    /// <summary>Admin only. Answer: <see cref="RelayResponse.Admin"/>.</summary>
    public const string AdminList = "admin.list";

    /// <summary>Admin only. Request: <see cref="RelayRequest.Key"/> of a pending request. Approves that identity and creates the lease it asked for.</summary>
    public const string AdminApprove = "admin.approve";

    /// <summary>Admin only. Request: <see cref="RelayRequest.Key"/> of a pending request. The requester sees "not approved".</summary>
    public const string AdminDeny = "admin.deny";

    /// <summary>Admin only. Request: <see cref="RelayRequest.Key"/> of an approved identity. Removes the approval and its leases.</summary>
    public const string AdminRevoke = "admin.revoke";

    /// <summary>
    /// Admin only. Request: <see cref="RelayRequest.Conversation"/> and optionally <see cref="RelayRequest.Key"/> (one owner's
    /// lease; without it every lease on that conversation). Answer: <see cref="RelayResponse.Count"/> cleared.
    /// </summary>
    public const string AdminClearLease = "admin.clear-lease";

    /// <summary>Admin only. Drops every pending access request. Answer: <see cref="RelayResponse.Count"/>.</summary>
    public const string AdminClearRequests = "admin.clear-requests";

    /// <summary>
    /// Push (no id) to every connected admin session when the pending access requests change (a new request, approve,
    /// deny, clear, or a keep that resolved some). <see cref="RelayResponse.Count"/> = requests now pending. Admins
    /// refresh their list from <see cref="AdminList"/>.
    /// </summary>
    public const string AdminChanged = "admin.changed";

    /// <summary>Admin only. Request: a channel <see cref="RelayRequest.Conversation"/>. Answer: its <see cref="RelayResponse.Status"/>.</summary>
    public const string AdminKeep = "admin.keep";

    /// <summary>Admin only. Request: a channel <see cref="RelayRequest.Conversation"/>. Stops keeping it (its packets are deleted when nothing keeps it).</summary>
    public const string AdminUnkeep = "admin.unkeep";

    /// <summary>Admin only. Request: <see cref="RelayRequest.Conversation"/>, or none for everything. Answer: <see cref="RelayResponse.Count"/> packets deleted.</summary>
    public const string AdminPurge = "admin.purge";
}

/// <summary>Values of <see cref="RelayResponse.Error"/>.</summary>
public static class RelayErrors
{
    public const string BadRequest = "bad-request";
    public const string Forbidden = "forbidden";
    public const string Busy = "busy";
    public const string Unknown = "unknown-op";
}

/// <summary>Values of <see cref="StreamMarker.Ended"/>.</summary>
public static class StreamEnds
{
    /// <summary>A newer <c>history.stream</c> from the same session took over.</summary>
    public const string Replaced = "replaced";
    /// <summary>No acknowledgment for <see cref="RelayProtocol.StreamStallTimeout"/>.</summary>
    public const string Stalled = "stalled";
    /// <summary>The client sent a <c>history.stream</c> with no holes.</summary>
    public const string Stopped = "stopped";
    /// <summary>The request was malformed (nothing streamed).</summary>
    public const string BadRequest = "bad-request";
}

/// <summary>Values of the CONNACK <see cref="RelayProtocol.AccessProperty"/>.</summary>
public static class RelayAccess
{
    public const string Admin = "admin";
    public const string Approved = "approved";
    public const string Anonymous = "anonymous";
}

/// <summary>A relay request (JSON). Only the fields its <see cref="Op"/> uses are set.</summary>
public sealed record RelayRequest
{
    public required string Op { get; init; }

    /// <summary>Chosen by the client; echoed in the answer.</summary>
    public string? Id { get; init; }

    /// <summary>The one conversation a lease, access or admin request is about.</summary>
    public string? Conversation { get; init; }

    /// <summary>Admin ops on a person: their public key (base64).</summary>
    public string? Key { get; init; }

    /// <summary><see cref="RelayOps.AccessRequest"/>: the requester's name as shown to the admin (at most 40 characters kept).</summary>
    public string? Label { get; init; }

    /// <summary><see cref="RelayOps.SyncSet"/>: this device's whole sync set.</summary>
    public SyncConversation[]? Sync { get; init; }

    /// <summary><see cref="RelayOps.Stream"/>: the client's id for this stream (echoed in markers and hole tags; no colon).</summary>
    public string? Stream { get; init; }

    /// <summary><see cref="RelayOps.Stream"/>: the holes to fill, in priority order; empty stops the stream.</summary>
    public HoleSpec[]? Holes { get; init; }
}

/// <summary>
/// One conversation of a sync set: its id (text form of <see cref="ConversationId"/>), whether history loads for it, and
/// the relay time (Unix ms) loading was last turned on (nothing older is streamed; null = everything stored).
/// </summary>
public sealed record SyncConversation(string Id, bool Load, long? FromMs = null);

/// <summary>
/// A hole to stream: relay time <paramref name="After"/> (exclusive) to <paramref name="Before"/> (inclusive; null = now,
/// fixed when the hole starts), for these conversations. <paramref name="Id"/> is the client's (no colon).
/// </summary>
public sealed record HoleSpec(string Id, long After, long? Before, string[] Conversations);

/// <summary>
/// A stream marker (<see cref="RelayOps.Stream"/> push). A hole starts: <paramref name="Hole"/> + <paramref name="AsOfMs"/>
/// (its top). A hole is finished: <paramref name="Hole"/> + <paramref name="Done"/>. The stream ended another way:
/// <paramref name="Ended"/> (<see cref="StreamEnds"/>).
/// </summary>
public sealed record StreamMarker(string Stream, string? Hole = null, long? AsOfMs = null, bool Done = false, string? Ended = null);

/// <summary>A relay answer or push (JSON).</summary>
public sealed record RelayResponse
{
    public required string Op { get; init; }
    public string? Id { get; init; }

    /// <summary>Null on success; one of <see cref="RelayErrors"/> otherwise.</summary>
    public string? Error { get; init; }

    public ConversationStatus[]? Statuses { get; init; }
    public ConversationStatus? Status { get; init; }
    public int? Count { get; init; }
    public AdminOverview? Admin { get; init; }

    /// <summary><see cref="RelayOps.LeaseList"/>: this identity's leased conversations (text form).</summary>
    public string[]? Leases { get; init; }

    /// <summary><see cref="RelayOps.Stream"/> pushes: a hole started or finished, or the stream ended.</summary>
    public StreamMarker? Marker { get; init; }
}

/// <summary>
/// What the relay holds for one conversation. <paramref name="Stored"/>: kept or leased (history is being stored).
/// <paramref name="Kept"/>: an admin keeps it. <paramref name="Mine"/>: the asking identity holds a lease on it.
/// <paramref name="Request"/>: the asking identity's access request for it, <see cref="RelayRequestStates.Pending"/> or
/// <see cref="RelayRequestStates.Denied"/> (null when none).
/// </summary>
public sealed record ConversationStatus(string Conversation, bool Stored, bool Kept, bool Mine = false, string? Request = null);

/// <summary>Values of <see cref="ConversationStatus.Request"/>.</summary>
public static class RelayRequestStates
{
    public const string Pending = "pending";
    public const string Denied = "denied";
}

/// <summary>The Admin section's data.</summary>
public sealed record AdminOverview(int MaxPackets, int TotalPackets, KeptChannelInfo[] Kept, ConversationUsage[] Usage,
    AccessRequestInfo[]? Requests = null, ApprovedInfo[]? Approved = null, LeaseInfo[]? Leases = null);

/// <summary>A pending access request: who (key base64, node <c>!xxxxxxxx</c> derived from the key, label), for what, when (Unix ms).</summary>
public sealed record AccessRequestInfo(string Key, string Node, string Label, string Conversation, long AtMs);

/// <summary>An approved identity: who approved it and when, and how many leases it holds.</summary>
public sealed record ApprovedInfo(string Key, string Node, string Label, string By, long AtMs, int Leases);

/// <summary>A lease: the conversation, its owner (node and key) and when it started.</summary>
public sealed record LeaseInfo(string Conversation, string Owner, string OwnerKey, long AtMs);

/// <summary>A kept channel: who (admin node id, e.g. <c>!0a0b0c0d</c>) kept it and when (Unix ms).</summary>
public sealed record KeptChannelInfo(string Conversation, string By, long AtMs);

/// <summary>Storage used by one conversation: packets, of which untrusted, and the stored time range (Unix ms).</summary>
public sealed record ConversationUsage(string Conversation, int Packets, int Untrusted, long? OldestMs, long? NewestMs);

/// <summary>The one JSON shape for relay requests and answers (camelCase, nulls left out).</summary>
public static class RelayJson
{
    // Source-generated metadata: works in trimmed builds (the published web client) and where reflection-based
    // serialization is switched off, so these types can never lose their properties to the trimmer.
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = RelayJsonContext.Default,
    };

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>Parses JSON; null for malformed input or a missing required field (never throws).</summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(utf8, Options); }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
    }
}

/// <summary>Compile-time JSON metadata for the relay messages (see <see cref="RelayJson.Options"/>).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RelayRequest))]
[JsonSerializable(typeof(RelayResponse))]
internal sealed partial class RelayJsonContext : JsonSerializerContext;
