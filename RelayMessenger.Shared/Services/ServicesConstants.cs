namespace RelayMessenger.Shared.Services;

/// <summary>Values of <see cref="AccessMeResponse.Access"/>.</summary>
public static class ServicesAccess
{
    public const string Admin = "admin";
    public const string Anonymous = "anonymous";
}

/// <summary>Values of <c>What</c> in the approvals (docs/approvals-contract.md §4): three things, each approved on its own.</summary>
public static class ApprovalKinds
{
    /// <summary>What web apps send in the conversation passes on <c>msh/</c>.</summary>
    public const string Broadcast = "broadcast";

    /// <summary>Each member may turn notifications on for their own device.</summary>
    public const string Notifications = "notifications";

    /// <summary>The conversation's packets are stored. Only where there is a store.</summary>
    public const string History = "history";

    public static IReadOnlyList<string> All { get; } = [Broadcast, Notifications, History];

    public static bool IsKnown(string? what) => what is Broadcast or Notifications or History;
}

/// <summary>Values of <see cref="ApprovalStatus.State"/>: what is approved for the conversation, whoever asks.</summary>
public static class ApprovalStates
{
    public const string None = "none";

    /// <summary>A member has asked, and no admin has answered yet.</summary>
    public const string Pending = "pending";
    public const string Approved = "approved";

    /// <summary>An admin said no, or took an approval back. It holds until an admin changes it; anybody in the conversation may ask again.</summary>
    public const string Denied = "denied";
}

/// <summary>
/// The <c>code</c> extension of an RFC 9457 <c>ProblemDetails</c> error, so the client can tell refusals apart without
/// parsing text. Status codes as the push POC: 400, 401, 403, 404, 409, 413, 429, 503.
/// </summary>
public static class ServicesErrors
{
    /// <summary>Extension member name on <c>ProblemDetails</c>.</summary>
    public const string CodeExtension = "code";

    /// <summary>400: the request is malformed (also DataAnnotations failures).</summary>
    public const string BadRequest = "bad-request";

    /// <summary>401: no valid identity token (expired: prove again), or a failed identity proof.</summary>
    public const string NotProven = "not-proven";

    /// <summary>401: the challenge id is unknown or expired (or Services restarted); take a new challenge.</summary>
    public const string ChallengeExpired = "challenge-expired";

    /// <summary>403: the identity is no admin where one is needed (policy <c>Admin</c>), or not a member of a conversation it named.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>403 at token issue: the key's node belongs to an admin's key.</summary>
    public const string NodeBound = "node-bound";

    /// <summary>404: the caller has not said in this channel that they made such a link, as far as its stored history goes (yet).</summary>
    public const string UnknownLink = "unknown-link";

    /// <summary>409: a page names a channel without a stamp this server signed for the caller (<see cref="HistoryStamp"/>); sync gives one.</summary>
    public const string StampNeeded = "stamp-needed";

    /// <summary>409: history is approved for a channel with another key and the same <c>(name, hash)</c>, and the two could not be told apart.</summary>
    public const string NameTaken = "name-taken";

    /// <summary>
    /// 409: the channel exists here with another Broadcast side: it has one already (<see cref="SideExtension"/> names it), or its thumbprint is another
    /// (<see cref="ChannelThumbprint"/>).
    /// </summary>
    public const string SideTaken = "side-taken";

    /// <summary>409: the open request, or the earlier no, is not the one the admin was shown; load the list again.</summary>
    public const string Changed = "changed";

    /// <summary>With <see cref="SideTaken"/>, extension member on <c>ProblemDetails</c>: the conversation id of the Broadcast side there is.</summary>
    public const string SideExtension = "side";

    /// <summary>400: a member certificate that does not verify for the caller and the channel (docs/no-server-keys-plan.md §2.2).</summary>
    public const string WrongKey = "wrong-key";

    /// <summary>413: the body is over <see cref="ServicesLimits.MaxBodyBytes"/>.</summary>
    public const string TooLarge = "too-large";

    /// <summary>429: an input cap was reached (requests, endpoints, hub connections).</summary>
    public const string Busy = "busy";

    /// <summary>503: the module is not ready (History before its first CONNACK, or without its store); retry.</summary>
    public const string NotReady = "not-ready";
}

/// <summary>
/// Input caps a firewall cannot apply (docs/relay-services-plan.md, correction 6). There is no request-rate limiter: that is
/// the firewall's job.
/// </summary>
public static class ServicesLimits
{
    /// <summary>Largest request body and hub message, bytes: 200 conversations with their certificates do not fit 32 KB.</summary>
    public const int MaxBodyBytes = 64 * 1024;

    /// <summary>Most conversations in one sync, page, status, watch or push registration.</summary>
    public const int MaxConversations = 200;

    /// <summary>Most stamps in one sync or page: a few for each channel an app follows (<see cref="RelayProtocol.MaxWebChannels"/>).</summary>
    public const int MaxStamps = 400;

    /// <summary>Most packets in one history page.</summary>
    public const int MaxPageLimit = 500;

    /// <summary>Longest label (a user's name shown to the admin) kept.</summary>
    public const int MaxLabelLength = 40;

    /// <summary>Most open approval requests, and of them of one person.</summary>
    public const int MaxApprovalRequests = 100;
    public const int MaxApprovalRequestsPerKey = 10;

    /// <summary>The sides of one channel: Direct and Broadcast.</summary>
    public const int MaxSides = 2;

    /// <summary>The highest channel number: Meshtastic's eight places, 0 to 7.</summary>
    public const int MaxChannelNumber = 7;

    /// <summary>Most push endpoints (browsers) per identity key.</summary>
    public const int MaxEndpointsPerKey = 10;

    /// <summary>Most hub connections per identity key.</summary>
    public const int MaxHubConnectionsPerKey = 8;

    /// <summary>How long an identity token is valid. Short: a token in a hub URL can reach the tunnel's edge logs.</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(15);
}

/// <summary>Values of <see cref="PushAlert.Kind"/>.</summary>
public static class PushKinds
{
    /// <summary>A channel text: <see cref="PushAlert.Channel"/> is the channel id.</summary>
    public const string Text = "text";

    /// <summary>A direct message: <see cref="PushAlert.From"/> is the sender, <c>!xxxxxxxx</c>.</summary>
    public const string Direct = "dm";
}
