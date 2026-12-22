using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// Who is trusted and how a key becomes trusted (docs/relay-services-plan.md §2 Access). Admin keys come from configuration,
/// approved keys from the repository; every approval is made by an admin (there is no auto-approve). One identity has at most
/// one pending request, and only a member of its subject (<see cref="IMembership"/>) may file it; a channel's certificate is kept
/// with the request, so an admin's app can answer it with a keep. Approval grants trust only: the client adds its keep afterwards. Mutations run one at a time,
/// and one that has begun runs to its end (the modules and the hub are told) even when the admin's request is aborted.
/// </summary>
internal sealed class AccessService : IAccessService, ITrustedUsers, IAccessRequestLookup
{
    private readonly IAccessRepository _repository;
    private readonly IServiceProvider _services;
    private readonly IHubNotifier _notifier;
    private readonly IMembership _membership;
    private readonly TimeProvider _time;
    private readonly ILogger<AccessService> _log;
    private readonly HashSet<string> _admins;
    private readonly AccessRequestList _requests;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AccessService(IAccessRepository repository, IOptions<AccessOptions> options, IServiceProvider services, IHubNotifier notifier,
        IMembership membership, TimeProvider time, ILogger<AccessService> log)
    {
        _repository = repository;
        _services = services;
        _notifier = notifier;
        _membership = membership;
        _time = time;
        _log = log;
        _admins = [.. options.Value.AdminKeys.Select(Keys.Normalize).OfType<string>()];
        _requests = new AccessRequestList(options.Value.MaxAccessRequests);
    }

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    // ---- ITrustedUsers, IAccessRequestLookup ----

    public async Task<TrustLevel> GetTrustAsync(string key, CancellationToken ct = default)
    {
        if (_admins.Contains(key)) return TrustLevel.Admin;
        return await _repository.FindApprovedAsync(key, ct) is null ? TrustLevel.None : TrustLevel.Approved;
    }

    public async Task<string?> GetBoundKeyAsync(uint node, CancellationToken ct = default)
    {
        foreach (var admin in _admins)
            if (Keys.NodeOf(admin) == node) return admin;
        return (await _repository.GetApprovedAsync(ct)).FirstOrDefault(a => a.Node == node)?.Key;
    }

    public Task<AccessRequestState?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(_requests.StateOf(key));

    // ---- Everyone proven ----

    public async Task<AccessMeResponse> MeAsync(string key, CancellationToken ct = default)
    {
        var access = await GetTrustAsync(key, ct) switch
        {
            TrustLevel.Admin => ServicesAccess.Admin,
            TrustLevel.Approved => ServicesAccess.Approved,
            _ => ServicesAccess.Anonymous,
        };
        return new AccessMeResponse(access, access == ServicesAccess.Anonymous ? _requests.StateOf(key) : null);
    }

    public async Task<Outcome<AccessMeResponse>> RequestAsync(string key, uint node, AccessRequestBody body, CancellationToken ct = default)
    {
        // An approved or admin identity does not request.
        if (await GetTrustAsync(key, ct) != TrustLevel.None) return Outcome<AccessMeResponse>.Fail(StatusCodes.Status403Forbidden, ServicesErrors.Forbidden);
        if (!ServicesModules.IsKnown(body.Module) || !KeyedConversationId.TryParse(body.Subject, out var subject)
            || !_membership.IsMember(Convert.FromBase64String(key), subject, body.Proof))
            return Outcome<AccessMeResponse>.Fail(StatusCodes.Status400BadRequest, ServicesErrors.BadRequest);

        var request = new PendingRequest(key, node, AccessRequestList.CleanLabel(body.Label), body.Module, subject.ToString(), NowMs, body.Proof);
        await _gate.WaitAsync(ct);
        try
        {
            if (!_requests.Submit(request)) return Outcome<AccessMeResponse>.Fail(StatusCodes.Status429TooManyRequests, ServicesErrors.Busy);
            await _notifier.AdminChangedAsync(_requests.Count, CancellationToken.None);
        }
        finally { _gate.Release(); }
        return Outcome<AccessMeResponse>.Ok(await MeAsync(key, ct));
    }

    // ---- Admin ----

    public async Task<AccessAdminOverview> OverviewAsync(CancellationToken ct = default)
    {
        var requests = new List<PendingAccessRequest>();
        foreach (var r in _requests.List())
        {
            var bound = await GetBoundKeyAsync(r.Node, ct);
            requests.Add(new PendingAccessRequest(r.Key, Keys.NodeText(r.Node), r.Label, r.Module, r.Subject, r.AtMs, bound is not null && bound != r.Key, r.Proof));
        }
        var approved = (await _repository.GetApprovedAsync(ct)).Select(a => new TrustedUser(a.Key, Keys.NodeText(a.Node), a.Label, a.By, a.AtMs));
        return new AccessAdminOverview([.. requests], [.. approved]);
    }

    public async Task<Outcome<AccessAdminOverview>> ApproveAsync(uint adminNode, string key, CancellationToken ct = default)
    {
        if (Keys.Normalize(key) is not { } canonical) return BadRequest();
        await _gate.WaitAsync(ct);
        try
        {
            if (_requests.Pending(canonical) is not { } request) return BadRequest(); // no request (any more)
            // Node binding: a node that belongs to another trusted key cannot be approved (crc32 can be brute-forced).
            if (await GetBoundKeyAsync(request.Node, ct) is { } bound && bound != canonical)
                return Outcome<AccessAdminOverview>.Fail(StatusCodes.Status409Conflict, ServicesErrors.NodeBound);

            await _repository.AddApprovedAsync(new ApprovedUser(canonical, request.Label, Keys.NodeText(adminNode), NowMs), ct);
            _requests.Take(canonical);
            foreach (var subscriber in _services.GetServices<IAccessSubscriber>())
                await Guard(() => subscriber.OnApprovedAsync(canonical, request.Node, CancellationToken.None), "OnApprovedAsync");
            await _notifier.AccessChangedAsync(canonical, CancellationToken.None);
            await _notifier.AdminChangedAsync(_requests.Count, CancellationToken.None);
        }
        finally { _gate.Release(); }
        return Outcome<AccessAdminOverview>.Ok(await OverviewAsync(ct));
    }

    public async Task<Outcome<AccessAdminOverview>> DenyAsync(string key, CancellationToken ct = default)
    {
        if (Keys.Normalize(key) is not { } canonical) return BadRequest();
        await _gate.WaitAsync(ct);
        try
        {
            if (_requests.Deny(canonical) is null) return BadRequest();
            await _notifier.AccessChangedAsync(canonical, CancellationToken.None);
            await _notifier.AdminChangedAsync(_requests.Count, CancellationToken.None);
        }
        finally { _gate.Release(); }
        return Outcome<AccessAdminOverview>.Ok(await OverviewAsync(ct));
    }

    public async Task<Outcome<AccessAdminOverview>> RevokeAsync(string key, CancellationToken ct = default)
    {
        // An admin key comes from configuration: it is not revoked here.
        if (Keys.Normalize(key) is not { } canonical || _admins.Contains(canonical)) return BadRequest();
        await _gate.WaitAsync(ct);
        try
        {
            if (await _repository.FindApprovedAsync(canonical, ct) is not { } user || !await _repository.RemoveApprovedAsync(canonical, ct)) return BadRequest();
            var pendingChanged = _requests.Forget(canonical);
            foreach (var subscriber in _services.GetServices<IAccessSubscriber>())
                await Guard(() => subscriber.OnRevokedAsync(canonical, user.Node, CancellationToken.None), "OnRevokedAsync");
            await _notifier.AccessChangedAsync(canonical, CancellationToken.None);
            if (pendingChanged) await _notifier.AdminChangedAsync(_requests.Count, CancellationToken.None);
        }
        finally { _gate.Release(); }
        return Outcome<AccessAdminOverview>.Ok(await OverviewAsync(ct));
    }

    public async Task<int> ClearRequestsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var keys = _requests.ClearPending();
            foreach (var key in keys) await _notifier.AccessChangedAsync(key, CancellationToken.None); // each may ask again
            if (keys.Count > 0) await _notifier.AdminChangedAsync(0, CancellationToken.None);
            return keys.Count;
        }
        finally { _gate.Release(); }
    }

    private static Outcome<AccessAdminOverview> BadRequest() => Outcome<AccessAdminOverview>.Fail(StatusCodes.Status400BadRequest, ServicesErrors.BadRequest);

    /// <summary>One module's failing reaction must not stop the others or undo the change.</summary>
    private async Task Guard(Func<Task> call, string what)
    {
        try { await call(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "An access subscriber failed in {Call}.", what); }
    }
}
