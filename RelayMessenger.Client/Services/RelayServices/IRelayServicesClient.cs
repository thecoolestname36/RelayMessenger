namespace RelayMessenger.Client.Services.RelayServices;

/// <summary>
/// The client side of Relay Services (docs/relay-services-plan.md §3): identity token, REST and the hub. Access requests and
/// approvals go to <c>/access/…</c>, history to <c>/history/…</c>, push to <c>/push/…</c>, all through
/// <see cref="SendAsync{T}"/> with the routes and records of <c>RelayMessenger.Shared.Services</c>. Never throws for a
/// network or server failure: every call returns a <see cref="ServicesResult"/>.
/// </summary>
public interface IRelayServicesClient
{
    /// <summary><c>RelayServices:Url</c> is set. False = every services feature is invisible (history, notifications, admin).</summary>
    bool IsAvailable { get; }

    /// <summary>Configured and answering (last call or the hub). Configured but unreachable is the one "Relay Services offline" state.</summary>
    bool IsReachable { get; }

    /// <summary>This identity's trust (<c>ServicesAccess</c>: admin, approved, anonymous), from <c>/access/me</c> and <see cref="AccessChanged"/>.</summary>
    string Access { get; }

    /// <summary>This identity's access request, if any (pending or denied, with its module and chat).</summary>
    RelayMessenger.Shared.Services.AccessRequestState? AccessRequest { get; }

    /// <summary>History's <c>epochMs</c> from the last <c>/history/sync</c> (relay time; nothing older exists). Null when unknown.</summary>
    long? EpochMs { get; }

    /// <summary><see cref="IsReachable"/>, <see cref="Access"/>, <see cref="AccessRequest"/> or <see cref="EpochMs"/> changed.</summary>
    event Action? OnChanged;

    /// <summary>The hub said this key's trust changed; <see cref="Access"/> is already refreshed when this is raised.</summary>
    event Action? AccessChanged;

    /// <summary>Admins: pending access requests now.</summary>
    event Action<int>? AdminChanged;

    /// <summary>A watched conversation's status changed (no body: fetch it).</summary>
    event Action<string>? StatusChanged;

    /// <summary>
    /// The hub (re)connected, or Services answered again after being unreachable: run the history connect sequence and the
    /// name re-announce again (Services can restart while the MQTT session stays up).
    /// </summary>
    event Action? Reconnected;

    /// <summary>Starts the hub and reads <c>/access/me</c>; retries while Services is unreachable. Idempotent.</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>A valid identity token, proving the key again when it expired, the key changed or Services answered 401. Null when not possible now.</summary>
    Task<string?> GetTokenAsync(CancellationToken ct = default);

    /// <summary>A fresh <c>/auth/challenge</c> (for channel proofs and sealed PSK uploads), or null when unreachable.</summary>
    Task<RelayMessenger.Shared.Services.ChallengeResponse?> GetChallengeAsync(CancellationToken ct = default);

    /// <summary>Replaces this connection's watched conversations (hub <c>Watch</c>); sent again after every reconnect.</summary>
    Task WatchAsync(IReadOnlyCollection<string> conversations, CancellationToken ct = default);

    /// <summary>
    /// One authenticated call: <paramref name="method"/> to <paramref name="route"/> (a <c>ServicesRoutes</c> value, a
    /// <c>{conversation}</c> filled with <c>ServicesRoutes.WithConversation</c>), with an optional JSON body, answered as
    /// <typeparamref name="T"/>. A 401 proves the key again and retries once.
    /// </summary>
    Task<ServicesResult<T>> SendAsync<T>(HttpMethod method, string route, object? body = null, CancellationToken ct = default) where T : class;

    /// <summary><see cref="SendAsync{T}"/> for calls whose answer has no body that matters (e.g. 204).</summary>
    Task<ServicesResult> SendAsync(HttpMethod method, string route, object? body = null, CancellationToken ct = default);
}
