namespace RelayMessenger.Shared.Services;

/// <summary>Values of <see cref="AccessMeResponse.Access"/>.</summary>
public static class ServicesAccess
{
    public const string Admin = "admin";
    public const string Approved = "approved";
    public const string Anonymous = "anonymous";
}

/// <summary>Values of <see cref="AccessRequestState.State"/> and <see cref="HistoryStatus.Request"/>.</summary>
public static class AccessRequestStates
{
    public const string Pending = "pending";
    public const string Denied = "denied";
}

/// <summary>Values of <see cref="AccessRequestBody.Module"/>: which module a request is for (shown to the admin, not acted on).</summary>
public static class ServicesModules
{
    public const string History = "history";
    public const string Push = "push";

    public static bool IsKnown(string? module) => module is History or Push;
}

/// <summary>
/// The <c>code</c> extension of an RFC 9457 <c>ProblemDetails</c> error, so the client can tell refusals apart without
/// parsing text. Status codes as the push POC: 400, 401, 403, 409, 413, 429, 503.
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

    /// <summary>403: the identity is not trusted enough (policy <c>Approved</c> or <c>Admin</c>), or a DM without the token's node.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>403 at token issue / 409 at approval: the key's node belongs to another trusted key.</summary>
    public const string NodeBound = "node-bound";

    /// <summary>409: another key already keeps this channel's <c>(name, hash)</c>; the user is asked to rename the channel.</summary>
    public const string NameTaken = "name-taken";

    /// <summary>409: a channel with no encryption cannot be kept or push-leased (docs/relay-services-plan.md §0).</summary>
    public const string Keyless = "keyless";

    /// <summary>409: a channel push lease needs the channel's history kept first.</summary>
    public const string NotKept = "not-kept";

    /// <summary>400: an uploaded PSK does not match the conversation (hash or key id), or does not open.</summary>
    public const string WrongKey = "wrong-key";

    /// <summary>413: the body is over <see cref="ServicesLimits.MaxBodyBytes"/>.</summary>
    public const string TooLarge = "too-large";

    /// <summary>429: an input cap was reached (leases, access requests, endpoints, hub connections).</summary>
    public const string Busy = "busy";

    /// <summary>503: the module is not ready (History before its first CONNACK) or disabled; retry.</summary>
    public const string NotReady = "not-ready";
}

/// <summary>
/// Input caps a firewall cannot apply (docs/relay-services-plan.md, correction 6). There is no request-rate limiter: that is
/// the firewall's job.
/// </summary>
public static class ServicesLimits
{
    /// <summary>Largest request body, bytes.</summary>
    public const int MaxBodyBytes = 32 * 1024;

    /// <summary>Most conversations in one sync, page, status, watch or push registration.</summary>
    public const int MaxConversations = 200;

    /// <summary>Most packets in one history page.</summary>
    public const int MaxPageLimit = 500;

    /// <summary>Longest label (a user's name shown to the admin) kept.</summary>
    public const int MaxLabelLength = 40;

    /// <summary>Most history leases per identity.</summary>
    public const int MaxLeasesPerIdentity = 500;

    /// <summary>Most push leases per identity.</summary>
    public const int MaxPushLeasesPerIdentity = 100;

    /// <summary>Most pending access requests (default of <c>Access:MaxAccessRequests</c>).</summary>
    public const int MaxAccessRequests = 100;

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
    /// <summary>A channel text: <see cref="PushAlert.Channel"/> is the channel name.</summary>
    public const string Text = "text";

    /// <summary>A direct message: <see cref="PushAlert.From"/> is the sender, <c>!xxxxxxxx</c>.</summary>
    public const string Direct = "dm";
}
