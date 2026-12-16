namespace RelayMessenger.Shared.Services;

/// <summary>
/// Every Relay Services route (docs/relay-services-plan.md §2). <c>RelayServices:Url</c> is the origin only
/// (<c>https://host</c>); a route here is appended to it. Controllers use these strings in their attributes (absolute
/// templates, leading <c>/</c>); the client calls them. A conversation in a route is its text form, URL-escaped
/// (<see cref="WithConversation"/>).
/// </summary>
public static class ServicesRoutes
{
    public const string Base = "/api/v1";

    // ---- Auth (Common) ----

    /// <summary>GET → <see cref="ChallengeResponse"/>. Anonymous. Stateless, valid one minute.</summary>
    public const string AuthChallenge = Base + "/auth/challenge";

    /// <summary>POST <see cref="TokenRequest"/> → <see cref="TokenResponse"/>. 401 not proven, 403 <see cref="ServicesErrors.NodeBound"/>.</summary>
    public const string AuthToken = Base + "/auth/token";

    // ---- Access ----

    /// <summary>GET (<c>Proven</c>) → <see cref="AccessMeResponse"/>.</summary>
    public const string AccessMe = Base + "/access/me";

    /// <summary>POST <see cref="AccessRequestBody"/> (<c>Proven</c>, not yet trusted) → <see cref="AccessMeResponse"/>. 429 <see cref="ServicesErrors.Busy"/> when the list is full.</summary>
    public const string AccessRequests = Base + "/access/requests";

    /// <summary>GET (<c>Admin</c>) → <see cref="AccessAdminOverview"/>.</summary>
    public const string AccessAdmin = Base + "/access/admin";

    /// <summary>POST <see cref="AdminKeyBody"/> (<c>Admin</c>) → <see cref="AccessAdminOverview"/>. 409 <see cref="ServicesErrors.NodeBound"/> for a colliding node.</summary>
    public const string AccessAdminApprove = Base + "/access/admin/approve";

    /// <summary>POST <see cref="AdminKeyBody"/> (<c>Admin</c>) → <see cref="AccessAdminOverview"/>.</summary>
    public const string AccessAdminDeny = Base + "/access/admin/deny";

    /// <summary>POST <see cref="AdminKeyBody"/> (<c>Admin</c>) → <see cref="AccessAdminOverview"/>. Notifies every <c>IAccessSubscriber</c>.</summary>
    public const string AccessAdminRevoke = Base + "/access/admin/revoke";

    /// <summary>POST, no body (<c>Admin</c>) → <see cref="CountResponse"/>.</summary>
    public const string AccessAdminClearRequests = Base + "/access/admin/clear-requests";

    // ---- History ----

    /// <summary>POST <see cref="HistorySyncRequest"/> (<c>Proven</c>) → <see cref="HistorySyncResponse"/>. 503 <see cref="ServicesErrors.NotReady"/> before History's first CONNACK.</summary>
    public const string HistorySync = Base + "/history/sync";

    /// <summary>POST <see cref="HistoryPageRequest"/> (<c>Proven</c>) → <see cref="HistoryPageResponse"/>. 503 as <see cref="HistorySync"/>.</summary>
    public const string HistoryPage = Base + "/history/page";

    /// <summary>POST <see cref="HistoryStatusRequest"/> (<c>Proven</c>) → <see cref="HistoryStatusResponse"/> (after a hub <c>StatusChanged</c>).</summary>
    public const string HistoryStatus = Base + "/history/status";

    /// <summary>
    /// GET (<c>Proven</c>) → <see cref="LeaseListResponse"/> (mine). POST <see cref="LeaseBody"/> (<c>Approved</c>) →
    /// <see cref="HistoryStatus"/>; 409 <see cref="ServicesErrors.NameTaken"/> / <see cref="ServicesErrors.Keyless"/>.
    /// DELETE (<c>Proven</c>) → <see cref="CountResponse"/>: every lease of mine.
    /// </summary>
    public const string HistoryLeases = Base + "/history/leases";

    /// <summary>DELETE (<c>Proven</c>) → <see cref="HistoryStatus"/>: my lease on that conversation. Template; use <see cref="WithConversation"/>.</summary>
    public const string HistoryLease = Base + "/history/leases/{conversation}";

    /// <summary>GET (<c>Admin</c>) → <see cref="HistoryAdminOverview"/>.</summary>
    public const string HistoryAdmin = Base + "/history/admin";

    /// <summary>POST <see cref="AdminConversationBody"/> (<c>Admin</c>, a channel) → <see cref="HistoryStatus"/>; 409 as a lease.</summary>
    public const string HistoryAdminKeep = Base + "/history/admin/keep";

    /// <summary>POST <see cref="AdminConversationBody"/> (<c>Admin</c>, a channel) → <see cref="HistoryStatus"/>.</summary>
    public const string HistoryAdminUnkeep = Base + "/history/admin/unkeep";

    /// <summary>POST <see cref="AdminPurgeBody"/> (<c>Admin</c>; no conversation = everything) → <see cref="CountResponse"/> packets deleted.</summary>
    public const string HistoryAdminPurge = Base + "/history/admin/purge";

    /// <summary>POST <see cref="AdminClearLeaseBody"/> (<c>Admin</c>) → <see cref="CountResponse"/>.</summary>
    public const string HistoryAdminClearLease = Base + "/history/admin/clear-lease";

    // ---- Push ----

    /// <summary>GET → <see cref="VapidResponse"/>. Anonymous.</summary>
    public const string PushVapid = Base + "/push/vapid";

    /// <summary>POST <see cref="PushRegistration"/> (<c>Proven</c>) → <see cref="PushStatesResponse"/>. Replaces the whole registration of this endpoint.</summary>
    public const string PushSubscribe = Base + "/push/subscribe";

    /// <summary>POST <see cref="PushUnregisterBody"/> (<c>Proven</c>) → 204.</summary>
    public const string PushUnsubscribe = Base + "/push/unsubscribe";

    /// <summary>POST <see cref="PushCheckBody"/> (<c>Proven</c>) → <see cref="PushStatesResponse"/>.</summary>
    public const string PushCheck = Base + "/push/check";

    /// <summary>
    /// GET (<c>Proven</c>) → <see cref="LeaseListResponse"/> (mine). POST <see cref="PushLeaseBody"/> (<c>Approved</c>) →
    /// <see cref="PushLeaseStatus"/>; 409 <see cref="ServicesErrors.NotKept"/> / <see cref="ServicesErrors.Keyless"/>, 400
    /// <see cref="ServicesErrors.WrongKey"/>. DELETE (<c>Proven</c>) → <see cref="CountResponse"/>: every push lease of mine.
    /// </summary>
    public const string PushLeases = Base + "/push/leases";

    /// <summary>
    /// DELETE (<c>Approved</c>) → <see cref="PushLeaseStatus"/>: turns the channel's notifications off <b>for everyone</b>
    /// (every push lease on it, so its key is forgotten). Template; use <see cref="WithConversation"/>.
    /// </summary>
    public const string PushLease = Base + "/push/leases/{conversation}";

    /// <summary>GET (<c>Admin</c>) → <see cref="PushAdminOverview"/>.</summary>
    public const string PushAdmin = Base + "/push/admin";

    /// <summary>POST <see cref="AdminClearLeaseBody"/> (<c>Admin</c>) → <see cref="CountResponse"/>.</summary>
    public const string PushAdminClearLease = Base + "/push/admin/clear-lease";

    // ---- Hub and health ----

    /// <summary>SignalR hub (<see cref="ServicesHub"/>); token in the <c>access_token</c> query string.</summary>
    public const string Hub = Base + "/hub";

    public const string HealthLive = "/health/live";

    /// <summary>Ready while every enabled module's relay connection is up.</summary>
    public const string HealthReady = "/health/ready";

    /// <summary>A <c>{conversation}</c> template with the conversation's text form filled in, URL-escaped.</summary>
    public static string WithConversation(string template, string conversation)
        => template.Replace("{conversation}", Uri.EscapeDataString(conversation), StringComparison.Ordinal);
}
