using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using System.Text.Json;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;


/// <summary>How a relay call ended. Failures are results so the UI can show the reason (<see cref="Error"/>).</summary>
/// <param name="Error">A <see cref="ServicesErrors"/> code (e.g. <c>name-taken</c>, <c>keyless</c>), <c>not-connected</c> (Services unreachable), <c>http-{status}</c> or <c>no-conversation</c>; null when Ok.</param>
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
/// The per-user side of history over Relay Services (docs/relay-services-plan.md §3): who this identity is
/// (<see cref="Access"/>, from <c>/access/me</c> and the hub), the keeper controls (leases and access requests), the admin
/// operations, and the per-device load switch. What is stored, and the packets themselves, come from
/// <see cref="History.HistorySync"/>; every answer that carries a status is passed to it (<see cref="StatusAnswered"/>).
/// <para>Nothing here touches packet contents, and nothing is ever republished (old packets must never reach a radio).</para>
/// </summary>
public sealed class RelayHistoryService : IDisposable
{
    /// <summary>localStorage key of the chats where the user tapped "Ask the admin" (JSON array of conversation ids).</summary>
    public const string AskedKey = "history_asked_admin";

    private readonly IRelayServicesClient _services;
    private readonly ChannelService _channels;
    private readonly MeshIdentityService _identity;
    private readonly IStorageInterop _storage;
    private readonly ILogger _logger;
    private bool _disposed;
    private bool _wasTrusted;

    // Old views know a channel by its bucket (name, hash); Services by name, hash and key id. The keyed id of every bucket
    // handed out (or listed by an admin call) is remembered here, so a view's ConversationId finds its keyed conversation.
    private readonly Dictionary<string, string> _keyedByBucket = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <param name="choices">Which conversations this device loads, and from when; one is made from the same services when null.</param>
    public RelayHistoryService(IRelayServicesClient services, IMqttService mqtt, ChannelService channels, MeshIdentityService identity,
        IStorageInterop storage, ILogger<RelayHistoryService>? logger = null, HistoryChoiceService? choices = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        ArgumentNullException.ThrowIfNull(mqtt);
        _channels = channels ?? throw new ArgumentNullException(nameof(channels));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Choices = choices ?? new HistoryChoiceService(channels, storage, mqtt, identity);

        _wasTrusted = IsTrusted;
        _services.OnChanged += OnServices;
        _services.AccessChanged += OnAccessChanged;
        _services.AdminChanged += OnAdminChanged;
        _services.Reconnected += OnReconnected;
        Choices.OnChanged += RaiseChanged;
    }

    /// <summary>Raised when access, or the load choices, change (views re-render).</summary>
    public event Action? OnChanged;

    private void RaiseChanged() => OnChanged?.Invoke();

    /// <summary>
    /// An answer carried this conversation's status (a lease, keep or access answer): <see cref="History.HistorySync"/>
    /// applies it, so the switches flip without waiting for the hub.
    /// </summary>
    public event Action<HistoryStatus>? StatusAnswered;

    /// <summary>The status of this conversation (its text id) changed and is not known here: fetch it.</summary>
    public event Action<string>? StatusStale;

    /// <summary>These asked-for chats were leased after an approval (conversation ids); the notification side adds its own leases.</summary>
    public event Action<IReadOnlyList<string>>? AskedLeasesAdded;

    /// <summary>Which conversations this device loads, and from when (a switch on this device only).</summary>
    public HistoryChoiceService Choices { get; }

    /// <summary>Does this device load the conversation's stored history? (<see cref="HistoryChoiceService.Loads"/>)</summary>
    public bool LoadsHistory(ConversationKey key) => Choices.Loads(key);

    /// <summary>What <c>/access/me</c> says: one of <see cref="ServicesAccess"/>'s values (anonymous until Services say otherwise).</summary>
    public string Access => _services.Access;

    public bool IsAdmin => Access == ServicesAccess.Admin;

    /// <summary>True when this identity may keep conversations itself (approved or admin); anonymous users must ask.</summary>
    public bool CanLease => Access is ServicesAccess.Approved or ServicesAccess.Admin;

    private bool IsTrusted => CanLease;

    /// <summary>The conversation id Services know a chat by (<see cref="KeyedConversationId"/>), or null when it has none (a keyless channel has one, but is never offered).</summary>
    public KeyedConversationId? KeyedIdFor(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        try
        {
            if (key.DirectNode is { } peer)
                return _identity.Current is { } me ? KeyedConversationId.Direct(me.NodeNum, peer) : null;
            if (key.Channel is { } name && _channels.Channels.FirstOrDefault(c => c.Name == name) is { } channel)
                return KeyedConversationId.ForChannel(name, channel.Key);
        }
        catch (ArgumentException)
        {
            // an invalid name or node number: Services have no id for it
        }
        return null;
    }

    /// <summary>The packet-storage bucket of a chat (<c>(name, hash)</c> or the DM pair), or null; remembers its keyed id for the calls below.</summary>
    public ConversationId? ConversationIdFor(ConversationKey key)
    {
        if (KeyedIdFor(key) is not { } keyed) return null;
        Remember(keyed);
        return keyed.Bucket;
    }

    private void Remember(KeyedConversationId keyed)
    {
        if (keyed.IsDirect) return;
        lock (_gate) { _keyedByBucket[keyed.Bucket.ToString()] = keyed.ToString(); }
    }

    // A conversation text from a view: a keyed id as it is, a bucket id through what was remembered.
    private string? KeyedText(string conversation)
    {
        if (KeyedConversationId.TryParse(conversation, out var k)) return k.ToString();
        if (!ConversationId.TryParse(conversation, out var bucket)) return null;
        if (bucket.IsDirect) return bucket.ToString();
        lock (_gate) { return _keyedByBucket.GetValueOrDefault(bucket.ToString()); }
    }

    // What an admin list shows: the bucket text old views parse; the keyed id is remembered.
    private string Legacy(string keyedText)
    {
        if (!KeyedConversationId.TryParse(keyedText, out var k)) return keyedText;
        Remember(k);
        return k.Bucket.ToString();
    }

    // ---- The load switch ----

    /// <summary>
    /// Turns loading this conversation's history on or off on this device (saved at once, never sent to Services). The
    /// sync set follows the choice (<see cref="History.HistorySync"/> re-sends it).
    /// </summary>
    public async Task SetLoadHistoryAsync(ConversationKey key, bool load)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _loadGate.WaitAsync().ConfigureAwait(false);
        try { await Choices.SetLoadAsync(key, load).ConfigureAwait(false); }
        finally { _loadGate.Release(); }
        OnChanged?.Invoke();
    }

    private readonly SemaphoreSlim _loadGate = new(1, 1);

    /// <summary>Pending access requests changed (<see cref="ServicesHub.AdminChanged"/>, admins only), with the number now pending.</summary>
    public event Action<int>? AdminRequestsChanged;

    private void OnAdminChanged(int count) => AdminRequestsChanged?.Invoke(count);

    // ---- Leases and access requests ----

    /// <summary>Keeps this conversation on Services for this identity (approved or admin). The answer's status is applied at once.</summary>
    public async Task<RelayResult> AddLeaseAsync(ConversationKey key)
    {
        if (KeyedIdFor(key) is not { } id) return RelayResult.Failed("no-conversation");
        Remember(id);
        return await AddLeaseCoreAsync(id.ToString()).ConfigureAwait(false);
    }

    /// <summary>Keeps a conversation by its id (text form), for the notification side.</summary>
    public Task<RelayResult> AddLeaseAsync(string conversation)
        => KeyedConversationId.TryParse(conversation, out var id) ? AddLeaseCoreAsync(id.ToString()) : Task.FromResult(RelayResult.Failed("no-conversation"));

    private async Task<RelayResult> AddLeaseCoreAsync(string conversation)
    {
        var r = await _services.SendAsync<HistoryStatus>(HttpMethod.Post, ServicesRoutes.HistoryLeases, new LeaseBody(conversation)).ConfigureAwait(false);
        return Answered(r.Status, r.Code, r.Value);
    }

    /// <summary>Withdraws this identity's lease on the conversation.</summary>
    public async Task<RelayResult> RemoveLeaseAsync(ConversationKey key)
    {
        if (KeyedIdFor(key) is not { } id) return RelayResult.Failed("no-conversation");
        return await RemoveLeaseCoreAsync(id.ToString()).ConfigureAwait(false);
    }

    /// <summary>Withdraws a lease by conversation id (the lease list in Settings has ids, not thread keys).</summary>
    public async Task<RelayResult> RemoveLeaseAsync(string conversation)
    {
        ArgumentException.ThrowIfNullOrEmpty(conversation);
        if (KeyedText(conversation) is not { } id) return RelayResult.Failed("no-conversation");
        return await RemoveLeaseCoreAsync(id).ConfigureAwait(false);
    }

    private async Task<RelayResult> RemoveLeaseCoreAsync(string conversation)
    {
        var r = await _services.SendAsync<HistoryStatus>(HttpMethod.Delete, ServicesRoutes.WithConversation(ServicesRoutes.HistoryLease, conversation)).ConfigureAwait(false);
        return Answered(r.Status, r.Code, r.Value);
    }

    /// <summary>Withdraws every lease of this identity. The value is how many Services withdrew.</summary>
    public async Task<RelayResult<int>> RemoveAllLeasesAsync(TimeSpan? timeout = null)
    {
        using var cts = timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
        var r = await _services.SendAsync<CountResponse>(HttpMethod.Delete, ServicesRoutes.HistoryLeases, ct: cts.Token).ConfigureAwait(false);
        if (!r.Ok) return RelayResult<int>.Failed(ErrorOf(r.Status, r.Code));
        OnChanged?.Invoke();
        return RelayResult<int>.Success(r.Value?.Count ?? 0);
    }

    /// <summary>
    /// Saves a change that ends conversations (a channel removed, renamed or re-keyed, an invite replacing a key), then
    /// releases our keep on each of them. The ids must be read before the change (<see cref="ConversationIdFor"/>): they
    /// follow the saved name and key. Nothing is released when <paramref name="change"/> throws.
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
    /// After a channel is removed, renamed or re-keyed: withdraws this identity's lease on the <b>old</b> conversation. Best
    /// effort: waits at most <see cref="ReinstallTimeout"/> and never throws.
    /// </summary>
    public async Task ReleaseForChangeAsync(ConversationId oldId)
    {
        ArgumentNullException.ThrowIfNull(oldId);
        if (!CanLease || !_services.IsAvailable || KeyedText(oldId.ToString()) is not { } id) return;
        try
        {
            using var cts = new CancellationTokenSource(ReinstallTimeout);
            var r = await _services.SendAsync<HistoryStatus>(HttpMethod.Delete, ServicesRoutes.WithConversation(ServicesRoutes.HistoryLease, id), ct: cts.Token).ConfigureAwait(false);
            if (r.Ok) Answered(r.Status, r.Code, r.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Releasing the keep on {Conversation} failed", oldId);
        }
    }

    /// <summary>Before "Erase and reinstall": withdraws this identity's leases, waiting at most <see cref="ReinstallTimeout"/>.</summary>
    public async Task<RelayResult> WithdrawForReinstallAsync()
    {
        if (Access == ServicesAccess.Anonymous || !_services.IsAvailable) return RelayResult.Success;
        return (await RemoveAllLeasesAsync(ReinstallTimeout).ConfigureAwait(false)).ToPlain();
    }

    /// <summary>How long "Erase and reinstall" waits for Services to withdraw the leases.</summary>
    internal TimeSpan ReinstallTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The conversation ids this identity keeps (as bucket ids the views parse).</summary>
    public async Task<RelayResult<string[]>> ListLeasesAsync()
    {
        var r = await _services.SendAsync<LeaseListResponse>(HttpMethod.Get, ServicesRoutes.HistoryLeases).ConfigureAwait(false);
        return r.Value is { } list ? RelayResult<string[]>.Success(list.Conversations.Select(Legacy).ToArray())
            : RelayResult<string[]>.Failed(ErrorOf(r.Status, r.Code));
    }

    /// <summary>
    /// Asks the admin to approve this identity and keep the conversation. Sends my long name as the label. The chat is
    /// remembered, so the lease is added once approved (also when the app was closed at approval).
    /// </summary>
    public async Task<RelayResult> RequestAccessAsync(ConversationKey key)
    {
        if (KeyedIdFor(key) is not { } id) return RelayResult.Failed("no-conversation");
        Remember(id);
        var label = _identity.Current?.LongName;
        var r = await _services.SendAsync<AccessMeResponse>(HttpMethod.Post, ServicesRoutes.AccessRequests,
            new AccessRequestBody(ServicesModules.History, id.ToString(), string.IsNullOrWhiteSpace(label) ? null : Truncate(label))).ConfigureAwait(false);
        if (!r.Ok) return RelayResult.Failed(ErrorOf(r.Status, r.Code));
        await RememberAskedAsync(id.ToString()).ConfigureAwait(false);
        StatusStale?.Invoke(id.ToString());
        OnChanged?.Invoke();
        return RelayResult.Success;
    }

    private static string Truncate(string s) => s.Length <= ServicesLimits.MaxLabelLength ? s : s[..ServicesLimits.MaxLabelLength];

    private RelayResult Answered(int status, string? code, HistoryStatus? value)
    {
        if (status is < 200 or >= 300) return RelayResult.Failed(ErrorOf(status, code));
        if (value is not null) StatusAnswered?.Invoke(value);
        OnChanged?.Invoke();
        return RelayResult.Success;
    }

    internal static string ErrorOf(int status, string? code) => code ?? (status == 0 ? "not-connected" : $"http-{status}");

    // ---- Remembered "Ask the admin" chats ----

    private readonly SemaphoreSlim _askedGate = new(1, 1);

    private async Task<List<string>> ReadAskedAsync()
    {
        try
        {
            if (await _storage.GetItemAsync(AskedKey).ConfigureAwait(false) is { Length: > 0 } json)
                return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or Microsoft.JSInterop.JSException) { _logger.LogDebug(ex, "Could not read the asked chats"); }
        return [];
    }

    private async Task RememberAskedAsync(string conversation)
    {
        await _askedGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var list = await ReadAskedAsync().ConfigureAwait(false);
            if (list.Contains(conversation)) return;
            list.Add(conversation);
            await _storage.SetItemAsync(AskedKey, JsonSerializer.Serialize(list.TakeLast(ServicesLimits.MaxConversations))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException) { _logger.LogDebug(ex, "Could not save the asked chats"); }
        finally { _askedGate.Release(); }
    }

    private void OnServices()
    {
        var trusted = IsTrusted;
        var first = trusted && !_wasTrusted;
        _wasTrusted = trusted;
        if (first) _ = AddAskedLeasesAsync(); // /access/me first shows approved (also when the app was closed at approval)
        RaiseChanged();
    }

    private void OnAccessChanged()
    {
        // The status of every watched chat may differ now (Request, Mine): HistorySync fetches them.
        StatusStale?.Invoke("*");
        if (IsTrusted) _ = AddAskedLeasesAsync();
        RaiseChanged();
    }

    // An approval may have come just as the connection went: what could not be added then is added now.
    private void OnReconnected() { if (IsTrusted) _ = AddAskedLeasesAsync(); }

    /// <summary>Adds the leases of every chat where the user tapped "Ask the admin", then forgets them.</summary>
    internal async Task AddAskedLeasesAsync()
    {
        if (_disposed) return;
        List<string> added = [];
        await _askedGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var list = await ReadAskedAsync().ConfigureAwait(false);
            foreach (var conversation in list)
            {
                var r = await AddLeaseCoreAsync(conversation).ConfigureAwait(false);
                if (r.Ok) added.Add(conversation);
                else if (r.Error is "not-connected") return; // tried again at the next change or reconnect
                // Anything else (a name taken, a channel dropped since) will not work later either: forget it.
            }
            if (list.Count > 0) await _storage.SetItemAsync(AskedKey, "[]").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Adding the asked leases failed"); }
        finally { _askedGate.Release(); }
        if (added.Count > 0) AskedLeasesAdded?.Invoke(added);
    }

    // ---- Admin ----

    /// <summary>The Admin section's data (the old shape the views read); fails with Services' error (not an admin) or not-connected.</summary>
    public async Task<RelayResult<AdminOverview>> AdminListAsync()
    {
        var access = await _services.SendAsync<AccessAdminOverview>(HttpMethod.Get, ServicesRoutes.AccessAdmin).ConfigureAwait(false);
        if (access.Value is not { } a) return RelayResult<AdminOverview>.Failed(ErrorOf(access.Status, access.Code));
        var history = await _services.SendAsync<HistoryAdminOverview>(HttpMethod.Get, ServicesRoutes.HistoryAdmin).ConfigureAwait(false);
        if (history.Value is not { } h) return RelayResult<AdminOverview>.Failed(ErrorOf(history.Status, history.Code));
        var owned = h.Leases.GroupBy(l => l.OwnerKey).ToDictionary(g => g.Key, g => g.Count());
        var overview = new AdminOverview(h.MaxPackets, h.TotalPackets,
            h.Kept.Select(k => new KeptChannelInfo(Legacy(k.Conversation), k.By, k.AtMs)).ToArray(),
            h.Usage.Select(u => new ConversationUsage(Legacy(u.Conversation), u.Packets, u.Untrusted, u.OldestMs, u.NewestMs)).ToArray(),
            a.Requests.Select(q => new AccessRequestInfo(q.Key, q.Node, q.Label, Legacy(q.Subject), q.AtMs)).ToArray(),
            a.Approved.Select(u => new ApprovedInfo(u.Key, u.Node, u.Label, u.By, u.AtMs, owned.GetValueOrDefault(u.Key))).ToArray(),
            h.Leases.Select(l => new LeaseInfo(Legacy(l.Conversation), l.Owner, l.OwnerKey, l.AtMs)).ToArray());
        return RelayResult<AdminOverview>.Success(overview);
    }

    /// <summary>Keeps a channel (admin).</summary>
    public async Task<RelayResult> KeepAsync(ConversationId channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (KeyedText(channel.ToString()) is not { } id) return RelayResult.Failed("no-conversation");
        var r = await _services.SendAsync<HistoryStatus>(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, new AdminConversationBody(id)).ConfigureAwait(false);
        return Answered(r.Status, r.Code, r.Value);
    }

    /// <summary>Stops keeping a channel (admin).</summary>
    public async Task<RelayResult> UnkeepAsync(ConversationId channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (KeyedText(channel.ToString()) is not { } id) return RelayResult.Failed("no-conversation");
        var r = await _services.SendAsync<HistoryStatus>(HttpMethod.Post, ServicesRoutes.HistoryAdminUnkeep, new AdminConversationBody(id)).ConfigureAwait(false);
        return Answered(r.Status, r.Code, r.Value);
    }

    /// <summary>Deletes stored packets of one conversation, or of all (null) (admin). The value is how many.</summary>
    public async Task<RelayResult<int>> PurgeAsync(ConversationId? id)
    {
        string? text = null;
        if (id is not null && (text = KeyedText(id.ToString())) is null) return RelayResult<int>.Failed("no-conversation");
        var r = await _services.SendAsync<CountResponse>(HttpMethod.Post, ServicesRoutes.HistoryAdminPurge, new AdminPurgeBody(text)).ConfigureAwait(false);
        return r.Value is { } c ? RelayResult<int>.Success(c.Count) : RelayResult<int>.Failed(ErrorOf(r.Status, r.Code));
    }

    /// <summary>Approves the identity behind a pending request (admin). The user's own client then adds the leases it asked for.</summary>
    public Task<RelayResult> ApproveAsync(string key) => AdminKeyOpAsync(ServicesRoutes.AccessAdminApprove, key);

    /// <summary>Denies a pending request (admin); the requester sees "not approved".</summary>
    public Task<RelayResult> DenyAsync(string key) => AdminKeyOpAsync(ServicesRoutes.AccessAdminDeny, key);

    /// <summary>Revokes an approved identity (admin); Services also clear its leases.</summary>
    public Task<RelayResult> RevokeAsync(string key) => AdminKeyOpAsync(ServicesRoutes.AccessAdminRevoke, key);

    private async Task<RelayResult> AdminKeyOpAsync(string route, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var r = await _services.SendAsync<AccessAdminOverview>(HttpMethod.Post, route, new AdminKeyBody(key)).ConfigureAwait(false);
        return r.Ok ? RelayResult.Success : RelayResult.Failed(ErrorOf(r.Status, r.Code));
    }

    /// <summary>Clears one owner's lease on a conversation, or (<paramref name="ownerKey"/> null) every lease on it (admin). The value is how many.</summary>
    public async Task<RelayResult<int>> ClearLeasesAsync(string conversation, string? ownerKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(conversation);
        if (KeyedText(conversation) is not { } id) return RelayResult<int>.Failed("no-conversation");
        var r = await _services.SendAsync<CountResponse>(HttpMethod.Post, ServicesRoutes.HistoryAdminClearLease, new AdminClearLeaseBody(id, ownerKey)).ConfigureAwait(false);
        return r.Value is { } c ? RelayResult<int>.Success(c.Count) : RelayResult<int>.Failed(ErrorOf(r.Status, r.Code));
    }

    /// <summary>Drops every pending access request (admin). The value is how many.</summary>
    public async Task<RelayResult<int>> ClearRequestsAsync()
    {
        var r = await _services.SendAsync<CountResponse>(HttpMethod.Post, ServicesRoutes.AccessAdminClearRequests).ConfigureAwait(false);
        return r.Value is { } c ? RelayResult<int>.Success(c.Count) : RelayResult<int>.Failed(ErrorOf(r.Status, r.Code));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.OnChanged -= OnServices;
        _services.AccessChanged -= OnAccessChanged;
        _services.AdminChanged -= OnAdminChanged;
        _services.Reconnected -= OnReconnected;
        Choices.OnChanged -= RaiseChanged;
    }
}
