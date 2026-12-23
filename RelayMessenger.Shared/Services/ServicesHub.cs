namespace RelayMessenger.Shared.Services;

/// <summary>
/// The Relay Services SignalR hub (docs/relay-services-plan.md §2 Common): method and group names. The hub never carries
/// packets: a message is a nudge to fetch over REST, or the news of an approval.
/// </summary>
public static class ServicesHub
{
    public const string Path = ServicesRoutes.Hub;

    /// <summary>Query-string name of the identity token on the hub's connect (SignalR's convention).</summary>
    public const string AccessTokenQuery = "access_token";

    // ---- Server → client ----

    /// <summary>One <c>int</c>: open approval requests now. To <see cref="AdminsGroup"/>.</summary>
    public const string AdminChanged = "AdminChanged";

    /// <summary>
    /// One <see cref="ApprovalNews"/>. To the conversation's group (for a channel once for each side, under that side's id) and to
    /// whoever asked: the state of an approval changed.
    /// </summary>
    public const string ApprovalChanged = "ApprovalChanged";

    /// <summary>One <c>string</c>: a conversation id (text form). To that conversation's group: what is stored of it changed (deleted, or stored from now on); fetch its status.</summary>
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
