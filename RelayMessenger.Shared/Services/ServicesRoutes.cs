namespace RelayMessenger.Shared.Services;

/// <summary>
/// Every Relay Services route (docs/relay-services-plan.md §2). <c>RelayServices:Url</c> is the origin only
/// (<c>https://host</c>); a route here is appended to it. Controllers use these strings in their attributes (absolute
/// templates, leading <c>/</c>); the client calls them. No route names a conversation: they
/// go in the body.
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

    // ---- Approvals (docs/approvals-contract.md §4) ----

    /// <summary>
    /// POST <see cref="ApprovalRequestBody"/> (<c>Proven</c>, a member of every side named) → <see cref="ApprovalStatus"/> of the first.
    /// Asking again changes nothing; an admin's own request is approved at once. 400 <see cref="ServicesErrors.BadRequest"/>, 403
    /// <see cref="ServicesErrors.Forbidden"/> for a non-member, 409 <see cref="ServicesErrors.SideTaken"/> /
    /// <see cref="ServicesErrors.NameTaken"/>, 429 <see cref="ServicesErrors.Busy"/>, 503 <see cref="ServicesErrors.NotReady"/> (history without a store).
    /// </summary>
    public const string ApprovalRequests = Base + "/approvals/requests";

    /// <summary>
    /// POST <see cref="ApprovalSidesBody"/> (<c>Proven</c>, a member of both sides) → <see cref="ApprovalStatus"/> of the Broadcast side: a channel
    /// that was approved by its Direct side alone is approved whole. No request: without an approval nothing changes. The side must be the one of the
    /// approval's thumbprint (409 <see cref="ServicesErrors.SideTaken"/>). One on a public key, or on none, only an admin adds; for anybody else
    /// nothing changes. 400, 403, 409 and 503 as <see cref="ApprovalRequests"/>.
    /// </summary>
    public const string ApprovalSides = Base + "/approvals/sides";

    /// <summary>POST <see cref="ApprovalStatusRequest"/> (<c>Proven</c>) → <see cref="ApprovalStatusResponse"/>; an entry the caller is not a member of is skipped.</summary>
    public const string ApprovalStatus = Base + "/approvals/status";

    /// <summary>POST <see cref="ApprovalBody"/> (<c>Proven</c>, who asked) → <see cref="ApprovalStatus"/>: takes the request back.</summary>
    public const string ApprovalRequestsWithdraw = Base + "/approvals/requests/withdraw";

    /// <summary>
    /// POST <see cref="ApprovalBody"/> (<c>Proven</c>, one of the two people of a message conversation; <see cref="ApprovalKinds.History"/>
    /// only) → <see cref="ApprovalStatus"/>: ends the approval and deletes what was stored. No denial: either may ask again. 403
    /// <see cref="ServicesErrors.Forbidden"/> for a channel.
    /// </summary>
    public const string ApprovalEnd = Base + "/approvals/end";

    /// <summary>GET (<c>Admin</c>) → <see cref="ApprovalsOverview"/>.</summary>
    public const string ApprovalsAdmin = Base + "/approvals/admin";

    /// <summary>
    /// POST <see cref="ApprovalBody"/> (<c>Admin</c>) → <see cref="ApprovalsOverview"/>: answers an open request or changes an earlier no. 400
    /// <see cref="ServicesErrors.BadRequest"/> when nobody has asked; 409 <see cref="ServicesErrors.Changed"/> when the open request is not the
    /// one the admin saw (<see cref="ApprovalBody.AtMs"/>), as for a deny; other 409 and 503 as <see cref="ApprovalRequests"/>.
    /// </summary>
    public const string ApprovalsAdminApprove = Base + "/approvals/admin/approve";

    /// <summary>POST <see cref="ApprovalBody"/> (<c>Admin</c>) → <see cref="ApprovalsOverview"/>: answers an open request with a no, which is saved and blocks.</summary>
    public const string ApprovalsAdminDeny = Base + "/approvals/admin/deny";

    /// <summary>POST <see cref="ApprovalBody"/> (<c>Admin</c>) → <see cref="ApprovalsOverview"/>: takes an approval back, which is a no from then on.</summary>
    public const string ApprovalsAdminWithdraw = Base + "/approvals/admin/withdraw";

    /// <summary>
    /// POST <see cref="ApprovalBody"/> (<c>Admin</c>) → <see cref="ApprovalsOverview"/>: forgets a saved no, as if nobody had ever asked. It
    /// approves nothing. 409 <see cref="ServicesErrors.Changed"/> when the no is not the one the admin saw (<see cref="ApprovalBody.AtMs"/>);
    /// one that is gone already is no error.
    /// </summary>
    public const string ApprovalsAdminForget = Base + "/approvals/admin/forget";

    // ---- History ----

    /// <summary>
    /// POST <see cref="HistorySyncRequest"/> (<c>Proven</c>) → <see cref="HistorySyncResponse"/>; an entry the caller is not a member
    /// of is skipped. 503 <see cref="ServicesErrors.NotReady"/> before History's first CONNACK.
    /// </summary>
    public const string HistorySync = Base + "/history/sync";

    /// <summary>
    /// POST <see cref="HistoryPageRequest"/> (<c>Proven</c>, a member of every conversation) → <see cref="HistoryPageResponse"/>.
    /// 400 <see cref="ServicesErrors.BadRequest"/> for an entry that does not parse, 403 <see cref="ServicesErrors.Forbidden"/> for
    /// one the caller is not a member of, 409 <see cref="ServicesErrors.StampNeeded"/> for a stored channel without a stamp for the caller; 503 as
    /// <see cref="HistorySync"/>.
    /// </summary>
    public const string HistoryPage = Base + "/history/page";

    /// <summary>POST <see cref="HistoryStatusRequest"/> (<c>Proven</c>) → <see cref="HistoryStatusResponse"/> (after a hub <c>StatusChanged</c>); entries as <see cref="HistorySync"/>.</summary>
    public const string HistoryStatus = Base + "/history/status";

    /// <summary>
    /// POST <see cref="HistoryLinkRequest"/> (<c>Proven</c>, a member of the channel) → <see cref="HistoryLinkResponse"/>: the stamp for the link the
    /// caller said in the channel that they made. 400 <see cref="ServicesErrors.BadRequest"/>, 403 <see cref="ServicesErrors.Forbidden"/> for a
    /// non-member, 404 <see cref="ServicesErrors.UnknownLink"/> while the store does not have the caller's word, 503 as <see cref="HistorySync"/>.
    /// </summary>
    public const string HistoryLinks = Base + "/history/links";

    /// <summary>
    /// POST <see cref="HistoryCursorsRequest"/> (<c>Proven</c>, one of the two keys of every DM) → 204, no body: the caller has these
    /// DMs up to these relay times, and what every reader has is deleted (docs/dm-history-cursors-plan.md). 400
    /// <see cref="ServicesErrors.BadRequest"/> for an entry that does not parse or is not a DM, 403 <see cref="ServicesErrors.Forbidden"/>
    /// for one the caller is not in (nothing applied); a DM that is not stored is skipped. 503 as <see cref="HistorySync"/>.
    /// </summary>
    public const string HistoryCursors = Base + "/history/cursors";

    /// <summary>GET (<c>Admin</c>) → <see cref="HistoryAdminOverview"/>.</summary>
    public const string HistoryAdmin = Base + "/history/admin";

    /// <summary>POST <see cref="AdminPurgeBody"/> (<c>Admin</c>) → <see cref="CountResponse"/> packets deleted.</summary>
    public const string HistoryAdminPurge = Base + "/history/admin/purge";

    // ---- Push ----

    /// <summary>GET → <see cref="VapidResponse"/>. Anonymous.</summary>
    public const string PushVapid = Base + "/push/vapid";

    /// <summary>
    /// POST <see cref="PushRegistration"/> (<c>Proven</c>) → <see cref="PushStatesResponse"/>. Replaces the whole registration of
    /// this endpoint. One bad channel refuses it whole: 400 <see cref="ServicesErrors.BadRequest"/> (does not parse, or is no Direct
    /// side), 400 <see cref="ServicesErrors.WrongKey"/> (a certificate that does not verify).
    /// </summary>
    public const string PushSubscribe = Base + "/push/subscribe";

    /// <summary>POST <see cref="PushUnregisterBody"/> (<c>Proven</c>) → 204.</summary>
    public const string PushUnsubscribe = Base + "/push/unsubscribe";

    /// <summary>GET (<c>Admin</c>) → <see cref="PushAdminOverview"/>.</summary>
    public const string PushAdmin = Base + "/push/admin";

    // ---- Hub and health ----

    /// <summary>SignalR hub (<see cref="ServicesHub"/>); token in the <c>access_token</c> query string.</summary>
    public const string Hub = Base + "/hub";

    public const string HealthLive = "/health/live";

    /// <summary>Ready while every enabled module's relay connection is up.</summary>
    public const string HealthReady = "/health/ready";
}
