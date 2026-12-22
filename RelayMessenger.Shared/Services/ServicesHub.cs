namespace RelayMessenger.Shared.Services;

/// <summary>
/// The Relay Services SignalR hub (docs/relay-services-plan.md §2 Common): method and group names. The hub never carries
/// packets; every message is a nudge to fetch over REST.
/// </summary>
public static class ServicesHub
{
    public const string Path = ServicesRoutes.Hub;

    /// <summary>Query-string name of the identity token on the hub's connect (SignalR's convention).</summary>
    public const string AccessTokenQuery = "access_token";

    // ---- Server → client ----

    /// <summary>No arguments. To the key's group: this key's trust changed (approved, denied, revoked); fetch <c>/access/me</c>.</summary>
    public const string AccessChanged = "AccessChanged";

    /// <summary>One <c>int</c>: pending access requests now. To <see cref="AdminsGroup"/>.</summary>
    public const string AdminChanged = "AdminChanged";

    /// <summary>One <c>string</c>: a conversation id (text form). To that conversation's group, no body (the status differs per key); fetch it.</summary>
    public const string StatusChanged = "StatusChanged";

    // ---- Client → server ----

    /// <summary>
    /// <c>Watch(ConversationProof[] conversations)</c>: replaces this connection's conversation groups (at most
    /// <see cref="ServicesLimits.MaxConversations"/>; an entry that does not parse or whose caller is not a member is
    /// skipped, <see cref="MembershipRule"/>). Sent again after every reconnect.
    /// </summary>
    public const string Watch = "Watch";

    // ---- Groups ----

    public const string AdminsGroup = "admins";

    /// <summary>Everything addressed to one user is grouped by key (base64), never by node.</summary>
    public static string KeyGroup(string key) => "key:" + key;

    public static string ConversationGroup(string conversation) => "conv:" + conversation;
}
