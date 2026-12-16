using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;


/// <summary>How a relay call ended. Failures are results so the UI can show the reason (<see cref="Error"/>).</summary>
/// <param name="Error">A <see cref="RelayErrors"/> value, <c>timeout</c>, <c>not-connected</c> or <c>no-conversation</c>; null when Ok.</param>
public sealed record RelayResult(bool Ok, string? Error)
{
    public static readonly RelayResult Success = new(true, null);
    public static RelayResult Failed(string error) => new(false, error);
}

/// <summary>A <see cref="RelayResult"/> that also carries a value (only meaningful when Ok).</summary>
public sealed record RelayResult<T>(bool Ok, T? Value, string? Error)
{
    public static RelayResult<T> Success(T value) => new(true, value, null);
    public static RelayResult<T> Failed(string error) => new(false, default, error);

    /// <summary>The same outcome without the value.</summary>
    public RelayResult ToPlain() => new(Ok, Error);
}

/// <summary>
/// The relay's per-user side of history (docs/history-plan.md §6, docs/history-sync-plan.md §6): who this session is to the
/// relay (<see cref="Access"/>), the keeper controls (leases and access requests), the admin operations, and the per-device
/// load switch. What is stored, and the packets themselves, come from <see cref="History.HistorySync"/>: its statuses absorb
/// the status that every lease, keep and access answer carries, and the relay pushes the rest.
/// <para>
/// Nothing here touches packet contents, and nothing is ever republished (old packets must never reach a radio).
/// </para>
/// </summary>
public sealed class RelayHistoryService : IDisposable
{
    private readonly IMqttService _mqtt;
    private readonly ChannelService _channels;
    private readonly MeshIdentityService _identity;
    private readonly ILogger _logger;

    private readonly Dictionary<string, TaskCompletionSource<RelayResponse>> _pending = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _nextId;
    private bool _disposed;

    /// <param name="choices">Which conversations this device loads, and from when; one is made from the same services when null.</param>
    public RelayHistoryService(IMqttService mqtt, ChannelService channels, MeshIdentityService identity, IStorageInterop storage,
        ILogger<RelayHistoryService>? logger = null, HistoryChoiceService? choices = null)
    {
        _mqtt = mqtt ?? throw new ArgumentNullException(nameof(mqtt));
        _channels = channels ?? throw new ArgumentNullException(nameof(channels));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        ArgumentNullException.ThrowIfNull(storage);
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Choices = choices ?? new HistoryChoiceService(channels, storage, mqtt, identity);

        _mqtt.RelayResponseReceived += OnResponse;
        Choices.OnChanged += RaiseChanged;
        _mqtt.OnConnectionStatusChanged += OnConnection;
    }

    /// <summary>How long to wait for the relay's answer to one request.</summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Raised when access, or the load choices, change (views re-render).</summary>
    public event Action? OnChanged;

    private void RaiseChanged() => OnChanged?.Invoke();

    /// <summary>Which conversations this device loads, and from when (a switch on this device only).</summary>
    public HistoryChoiceService Choices { get; }

    /// <summary>Does this device load the conversation's stored history? (<see cref="HistoryChoiceService.Loads"/>)</summary>
    public bool LoadsHistory(ConversationKey key) => Choices.Loads(key);

    /// <summary>
    /// What the identity check proved: one of <see cref="RelayAccess"/>'s values. An anonymous session whose access request
    /// was answered with its own lease was approved on the spot (a relay with <c>History:AutoApproveAccessRequests</c>):
    /// it counts as approved until the next connect, whose CONNACK then says so itself.
    /// </summary>
    public string Access => _approvedOnThisConnection && _mqtt.RelayAccess == RelayAccess.Anonymous ? RelayAccess.Approved : _mqtt.RelayAccess;

    private volatile bool _approvedOnThisConnection;

    public bool IsAdmin => Access == RelayAccess.Admin;

    /// <summary>True when this identity may keep conversations itself (approved or admin); anonymous users must ask.</summary>
    public bool CanLease => Access is RelayAccess.Approved or RelayAccess.Admin;

    /// <summary>The relay's id for a conversation (channel hash from its key, or the pair of nodes), or null when it has none.</summary>
    public ConversationId? ConversationIdFor(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        try
        {
            if (key.DirectNode is { } peer)
                return _identity.Current is { } me ? ConversationId.Direct(me.NodeNum, peer) : null;
            if (key.Channel is { } name && _channels.Channels.FirstOrDefault(c => c.Name == name) is { } channel)
                return ConversationId.Channel(name, channel.Hash);
        }
        catch (ArgumentException)
        {
            // an invalid name or node number: the relay has no id for it
        }
        return null;
    }

    // ---- The load switch ----

    /// <summary>
    /// Turns loading this conversation's history on or off on this device (saved at once, never sent to the relay). The
    /// sync set follows the choice (<see cref="History.HistorySync"/> re-sends it), so turning it on streams the
    /// conversation from its new starting point and turning it off stops it.
    /// </summary>
    public async Task SetLoadHistoryAsync(ConversationKey key, bool load)
    {
        ArgumentNullException.ThrowIfNull(key);
        // One change at a time: the choice is saved before it applies, so a quick off-then-on would otherwise read the old
        // value in the second call, skip it, and leave the saved choice off while the switch shows on.
        await _loadGate.WaitAsync().ConfigureAwait(false);
        try { await Choices.SetLoadAsync(key, load).ConfigureAwait(false); }
        finally { _loadGate.Release(); }
        OnChanged?.Invoke();
    }

    private readonly SemaphoreSlim _loadGate = new(1, 1);

    /// <summary>
    /// The relay says its pending access requests changed (<see cref="RelayOps.AdminChanged"/>, admins only), with the
    /// number now pending. The Admin screen reloads its list so the badge and requests update live.
    /// </summary>
    public event Action<int>? AdminRequestsChanged;

    // ---- Leases and access requests (the thread toggle; Connection → History) ----

    /// <summary>
    /// Keeps this conversation on the relay for this identity (approved or admin). The answer's status (Mine) is applied
    /// right away (by <see cref="History.HistorySync"/>), so the toggle flips without waiting for the relay's push.
    /// </summary>
    public async Task<RelayResult> AddLeaseAsync(ConversationKey key)
    {
        if (ConversationIdFor(key) is not { } id) return RelayResult.Failed("no-conversation");
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = id.ToString() }).ConfigureAwait(false);
        return Answered(resp);
    }

    /// <summary>Withdraws this identity's lease on the conversation.</summary>
    public async Task<RelayResult> RemoveLeaseAsync(ConversationKey key)
    {
        if (ConversationIdFor(key) is not { } id) return RelayResult.Failed("no-conversation");
        return await RemoveLeaseCoreAsync(id.ToString()).ConfigureAwait(false);
    }

    /// <summary>Withdraws a lease by conversation id (the lease list in Settings has ids, not thread keys).</summary>
    public async Task<RelayResult> RemoveLeaseAsync(string conversation)
    {
        ArgumentException.ThrowIfNullOrEmpty(conversation);
        return await RemoveLeaseCoreAsync(conversation).ConfigureAwait(false);
    }

    private async Task<RelayResult> RemoveLeaseCoreAsync(string conversation)
    {
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.LeaseRemove, Conversation = conversation }).ConfigureAwait(false);
        return Answered(resp);
    }

    /// <summary>Withdraws every lease of this identity. The value is how many the relay withdrew.</summary>
    public async Task<RelayResult<int>> RemoveAllLeasesAsync(TimeSpan? timeout = null)
    {
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.LeaseRemoveAll }, timeout).ConfigureAwait(false);
        if (resp.Error is not null) return RelayResult<int>.Failed(resp.Error);
        // Every "Mine" flag is stale now; the relay pushes each conversation's new status (HistorySync absorbs them).
        OnChanged?.Invoke();
        return RelayResult<int>.Success(resp.Count ?? 0);
    }

    /// <summary>
    /// Saves a change that ends conversations on the relay (a channel removed, renamed or re-keyed, an invite replacing a
    /// key), then releases our keep on each of them (<see cref="ReleaseForChangeAsync"/>). The ids must be read before the
    /// change: they follow the saved name and key. Nothing is released when <paramref name="change"/> throws (the exception
    /// propagates), because the old conversation is then still in use and releasing it could purge its history.
    /// </summary>
    public async Task ChangeThenReleaseAsync(IEnumerable<ConversationId> ending, Func<Task> change)
    {
        ArgumentNullException.ThrowIfNull(ending);
        ArgumentNullException.ThrowIfNull(change);
        var ids = ending.Distinct().ToList();
        await change().ConfigureAwait(false);
        await Task.WhenAll(ids.Select(ReleaseForChangeAsync)).ConfigureAwait(false);
    }

    /// <summary>
    /// After a channel is removed, renamed or re-keyed (see <see cref="ChangeThenReleaseAsync"/>): withdraws this identity's
    /// lease on the <b>old</b> conversation, whose button can no longer be reached. Sent whenever the identity may lease and is connected, without
    /// relying on a cached status (releasing what you do not keep is harmless: the relay answers with its status). Best
    /// effort: waits at most <see cref="ReinstallTimeout"/> and never throws or fails the change that follows; if the relay
    /// does not answer, the keep stays until the user removes it in Connection → History or an admin clears it.
    /// </summary>
    public async Task ReleaseForChangeAsync(ConversationId oldId)
    {
        ArgumentNullException.ThrowIfNull(oldId);
        if (!CanLease || !_mqtt.IsConnected) return;
        try
        {
            var resp = await RequestAsync(new RelayRequest { Op = RelayOps.LeaseRemove, Conversation = oldId.ToString() }, ReinstallTimeout).ConfigureAwait(false);
            if (resp.Error is null) OnChanged?.Invoke(); // its status was absorbed by HistorySync
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Releasing the keep on {Conversation} failed", oldId);
        }
    }

    /// <summary>
    /// Before "Erase and reinstall": withdraws this identity's leases, waiting at most <see cref="ReinstallTimeout"/>.
    /// Nothing to withdraw (and nothing to say) when the relay never knew this identity as approved.
    /// </summary>
    public async Task<RelayResult> WithdrawForReinstallAsync()
    {
        if (Access == RelayAccess.Anonymous) return RelayResult.Success;
        return (await RemoveAllLeasesAsync(ReinstallTimeout).ConfigureAwait(false)).ToPlain();
    }

    /// <summary>How long "Erase and reinstall" waits for the relay to withdraw the leases.</summary>
    internal TimeSpan ReinstallTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The conversation ids this identity keeps (lease.list).</summary>
    public async Task<RelayResult<string[]>> ListLeasesAsync()
    {
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.LeaseList }).ConfigureAwait(false);
        return resp.Error is null ? RelayResult<string[]>.Success(resp.Leases ?? []) : RelayResult<string[]>.Failed(resp.Error);
    }

    /// <summary>
    /// Asks the relay admin to approve this identity and keep the conversation. Sends my long name as the label; the
    /// relay knows my key from the identity check. The status that comes back has <c>Request</c> = pending.
    /// </summary>
    public async Task<RelayResult> RequestAccessAsync(ConversationKey key)
    {
        if (ConversationIdFor(key) is not { } id) return RelayResult.Failed("no-conversation");
        var label = _identity.Current?.LongName;
        var resp = await RequestAsync(new RelayRequest
        {
            Op = RelayOps.AccessRequest, Conversation = id.ToString(), Label = string.IsNullOrWhiteSpace(label) ? null : label,
        }).ConfigureAwait(false);
        if (resp.Error is null && resp.Status is { Mine: true })
            _approvedOnThisConnection = true; // approved at once: our own lease came back, which only an approved identity holds
        return Answered(resp);
    }

    /// <summary>
    /// Turns an answer into a result and tells the views. The status it carries (Mine, Request, Kept...) is absorbed by
    /// <see cref="History.HistorySync"/> as the answer arrives, and the relay pushes the status of any other conversation
    /// the change touched (an earlier access request it replaced, a lease it withdrew).
    /// </summary>
    private RelayResult Answered(RelayResponse resp)
    {
        if (resp.Error is not null) return RelayResult.Failed(resp.Error);
        OnChanged?.Invoke();
        return RelayResult.Success;
    }

    // ---- Admin ----

    /// <summary>The Admin section's data; fails with the relay's error (not an admin) or timeout.</summary>
    public async Task<RelayResult<AdminOverview>> AdminListAsync()
    {
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.AdminList }).ConfigureAwait(false);
        if (resp.Error is not null) return RelayResult<AdminOverview>.Failed(resp.Error);
        return resp.Admin is { } admin ? RelayResult<AdminOverview>.Success(admin) : RelayResult<AdminOverview>.Failed("bad-answer");
    }

    /// <summary>Keeps a channel on the relay (admin).</summary>
    public async Task<RelayResult> KeepAsync(ConversationId channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = channel.ToString() }).ConfigureAwait(false);
        return Answered(resp);
    }

    /// <summary>Stops keeping a channel (admin).</summary>
    public async Task<RelayResult> UnkeepAsync(ConversationId channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.AdminUnkeep, Conversation = channel.ToString() }).ConfigureAwait(false);
        return Answered(resp);
    }

    /// <summary>Deletes stored packets of one conversation, or of all (null) (admin). The value is how many.</summary>
    public async Task<RelayResult<int>> PurgeAsync(ConversationId? id)
    {
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.AdminPurge, Conversation = id?.ToString() }).ConfigureAwait(false);
        return resp.Error is null ? RelayResult<int>.Success(resp.Count ?? 0) : RelayResult<int>.Failed(resp.Error);
    }

    /// <summary>Approves the identity behind a pending request (admin); the relay creates the lease it asked for.</summary>
    public Task<RelayResult> ApproveAsync(string key) => AdminKeyOpAsync(RelayOps.AdminApprove, key);

    /// <summary>Denies a pending request (admin); the requester sees "not approved".</summary>
    public Task<RelayResult> DenyAsync(string key) => AdminKeyOpAsync(RelayOps.AdminDeny, key);

    /// <summary>Revokes an approved identity (admin); the relay also clears its leases.</summary>
    public Task<RelayResult> RevokeAsync(string key) => AdminKeyOpAsync(RelayOps.AdminRevoke, key);

    private async Task<RelayResult> AdminKeyOpAsync(string op, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var resp = await RequestAsync(new RelayRequest { Op = op, Key = key }).ConfigureAwait(false);
        return resp.Error is null ? RelayResult.Success : RelayResult.Failed(resp.Error);
    }

    /// <summary>Clears one owner's lease on a conversation, or (<paramref name="ownerKey"/> null) every lease on it (admin). The value is how many.</summary>
    public async Task<RelayResult<int>> ClearLeasesAsync(string conversation, string? ownerKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(conversation);
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.AdminClearLease, Conversation = conversation, Key = ownerKey }).ConfigureAwait(false);
        return resp.Error is null ? RelayResult<int>.Success(resp.Count ?? 0) : RelayResult<int>.Failed(resp.Error);
    }

    /// <summary>Drops every pending access request (admin). The value is how many.</summary>
    public async Task<RelayResult<int>> ClearRequestsAsync()
    {
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.AdminClearRequests }).ConfigureAwait(false);
        return resp.Error is null ? RelayResult<int>.Success(resp.Count ?? 0) : RelayResult<int>.Failed(resp.Error);
    }

    // ---- Requests ----
    /// <summary>Sends a request and waits for its answer. Never throws: a failure is a response with <see cref="RelayResponse.Error"/>.</summary>
    private async Task<RelayResponse> RequestAsync(RelayRequest request, TimeSpan? timeoutOverride = null)
    {
        var id = "h" + Interlocked.Increment(ref _nextId);
        request = request with { Id = id };
        var tcs = new TaskCompletionSource<RelayResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            try
            {
                await _mqtt.SendRelayRequestAsync(request, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Relay request {Op} not sent", request.Op);
                return new RelayResponse { Op = request.Op, Id = id, Error = "not-connected" };
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            var delay = Task.Delay(timeoutOverride ?? RequestTimeout, timeout.Token);
            if (await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false) == tcs.Task)
            {
                timeout.Cancel();
                return await tcs.Task.ConfigureAwait(false);
            }
            return new RelayResponse { Op = request.Op, Id = id, Error = "timeout" };
        }
        catch (OperationCanceledException)
        {
            return new RelayResponse { Op = request.Op, Id = id, Error = "cancelled" };
        }
        finally
        {
            _pending.Remove(id);
        }
    }

    private void OnResponse(RelayResponse response)
    {
        if (response.Id is { } id)
        {
            if (_pending.TryGetValue(id, out var tcs)) tcs.TrySetResult(response);
            return;
        }
        if (response is { Op: RelayOps.AdminChanged })
        {
            // Pending access requests changed on the relay (only admins get this): the Admin screen reloads its list.
            AdminRequestsChanged?.Invoke(response.Count ?? 0);
        }
    }

    private void OnConnection(bool connected)
    {
        _approvedOnThisConnection = false; // a new connect proves again (and an approval may have been revoked)
        if (connected && _mqtt.IsConnected) { OnChanged?.Invoke(); return; } // access may have changed
        if (connected || _mqtt.IsConnected) return;
        // The relay ends this session's requests with it: their answers never come. Fail them now (as "not connected",
        // so the UI can offer a retry) instead of letting them wait out the timeout.
        foreach (var waiting in _pending.Values.ToList())
            waiting.TrySetResult(new RelayResponse { Op = "", Error = "not-connected" });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mqtt.RelayResponseReceived -= OnResponse;
        _mqtt.OnConnectionStatusChanged -= OnConnection;
        Choices.OnChanged -= RaiseChanged;
        _disposeCts.Cancel();
    }
}
