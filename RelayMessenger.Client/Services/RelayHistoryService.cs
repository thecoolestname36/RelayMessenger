using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>How a history fetch ended. Failures are results (never exceptions) so UI code can just show <see cref="Error"/>.</summary>
/// <param name="Ok">The relay answered without an error.</param>
/// <param name="Count">Packets the relay delivered for this fetch (they arrive through the normal receive path).</param>
/// <param name="More">Older matching packets remain on the relay.</param>
/// <param name="Error">A <see cref="RelayErrors"/> value, <c>timeout</c> or <c>not-connected</c>; null when Ok.</param>
public sealed record HistoryFetchResult(bool Ok, int Count, bool More, string? Error);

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
/// History on request (docs/history-plan.md §6): asks the relay what it stores per conversation (activity dots), watches
/// the open conversation, and fetches pages of stored packets when a thread or the map is opened.
/// <para>
/// The relay delivers a fetch's packets into this session on their original <c>msh/</c> topics, flagged as replay; the
/// <see cref="MessageRouterService"/> decrypts and shows them like any packet. Nothing here touches packet contents,
/// and nothing is ever republished (old packets must never reach a radio). This service only does the bookkeeping:
/// request/answer matching, seen times (saved on this device), and which range of each conversation is loaded.
/// </para>
/// </summary>
public sealed class RelayHistoryService : IDisposable
{
    /// <summary>localStorage key of the per-conversation seen times (one JSON object: conversation id to relay time in Unix ms).</summary>
    public const string SeenStorageKey = "history_seen";

    private readonly IMqttService _mqtt;
    private readonly ChannelService _channels;
    private readonly MeshIdentityService _identity;
    private readonly IStorageInterop _storage;
    private readonly Func<IEnumerable<uint>> _dmPeers;
    private readonly ILogger _logger;

    private readonly Dictionary<string, TaskCompletionSource<RelayResponse>> _pending = new();
    private readonly Dictionary<string, ConversationStatus> _statuses = new();
    private readonly Dictionary<string, (long Oldest, long Newest)> _loaded = new();
    private readonly HashSet<string> _hasMore = new();
    private readonly SemaphoreSlim _fetchGate = new(1, 1); // the relay allows one fetch in flight per session
    private readonly SemaphoreSlim _openGate = new(1, 1);  // opens and closes run one at a time, in the order asked
    private readonly CancellationTokenSource _disposeCts = new();
    private Dictionary<string, long> _seen = new();
    private Task? _seenLoad;
    private int _nextId;
    private int _fetching;
    private int _openGeneration; // bumped by every open and close: a queued older one is skipped
    private object? _owner;      // the view that opened the watched thread (see CloseAsync(owner))
    private string? _mapLoadedFor;
    private (string For, Task<HistoryFetchResult> Task)? _mapLoad;
    private ConversationKey? _open;
    private string? _live; // the open conversation, once its history is loaded on this connection: live packets extend it
    private bool _disposed;

    /// <summary>The most pages one gap fetch asks for before handing the rest to "Load earlier".</summary>
    internal const int MaxGapPages = 20;

    /// <param name="dmPeers">The nodes this client has a direct-message thread with (for the summary).</param>
    public RelayHistoryService(IMqttService mqtt, ChannelService channels, MeshIdentityService identity, IStorageInterop storage,
        Func<IEnumerable<uint>>? dmPeers = null, ILogger<RelayHistoryService>? logger = null)
    {
        _mqtt = mqtt ?? throw new ArgumentNullException(nameof(mqtt));
        _channels = channels ?? throw new ArgumentNullException(nameof(channels));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _dmPeers = dmPeers ?? (() => []);
        _logger = (ILogger?)logger ?? NullLogger.Instance;

        _mqtt.RelayResponseReceived += OnResponse;
        _mqtt.OnConnectionStatusChanged += OnConnection;
        _mqtt.RawMessageReceived += OnMeshPacket;
        if (_mqtt.IsConnected) _ = OnConnectedAsync();
    }

    /// <summary>How long to wait for the relay's answer to one request.</summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Raised when statuses, access or the fetching state change (views re-render).</summary>
    public event Action? OnChanged;

    /// <summary>What the identity check proved: one of <see cref="RelayAccess"/>'s values.</summary>
    public string Access => _mqtt.RelayAccess;

    public bool IsAdmin => Access == RelayAccess.Admin;

    /// <summary>True when this identity may keep conversations itself (approved or admin); anonymous users must ask.</summary>
    public bool CanLease => Access is RelayAccess.Approved or RelayAccess.Admin;

    /// <summary>True while a history fetch is running (the header shows "syncing").</summary>
    public bool IsFetching => Volatile.Read(ref _fetching) > 0;

    /// <summary>How the latest open of the open thread ended (also the automatic reopen after a reconnect); null while none finished.</summary>
    public HistoryFetchResult? OpenResult { get; private set; }

    /// <summary>The relay's last word on a conversation, or null if it has not said anything (yet).</summary>
    public ConversationStatus? GetStatus(ConversationKey key)
        => ConversationIdFor(key) is { } id && _statuses.TryGetValue(id.ToString(), out var s) ? s : null;

    /// <summary>True when the relay stored packets in this conversation that this device has not seen (an activity dot, not "unread").</summary>
    public bool HasActivity(ConversationKey key) => GetStatus(key) is { Newer: > 0 };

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

    // ---- Opening, paging, map ----

    /// <summary>
    /// Watches this conversation and loads its history: the first open of a page load fetches the newest page; later
    /// opens fetch only what is newer than what is loaded (the gap after a disconnect). Marks it seen.
    /// </summary>
    /// <param name="owner">The view opening it. Moving a thread between two views (the Conversations tab and the chat docked on the Map tab) opens it in the new one before the old one is disposed; the old one's <see cref="CloseAsync(object)"/> must not then stop the new watch.</param>
    public async Task<HistoryFetchResult> OpenAsync(ConversationKey key, object? owner = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var generation = Interlocked.Increment(ref _openGeneration);
        _owner = owner;
        _open = key; // remembered first, so a connect that comes later opens it too
        _live = null;
        OpenResult = null;
        return await OpenQueuedAsync(key, generation).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an open after the opens and closes asked before it, so the relay gets the watches in order. An open that
    /// another open or close replaced while it waited is skipped (<c>cancelled</c>, which the UI does not show).
    /// </summary>
    private async Task<HistoryFetchResult> OpenQueuedAsync(ConversationKey key, int generation)
    {
        await _openGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _openGeneration)) return Fail("cancelled");
            var result = await OpenCoreAsync(key, generation).ConfigureAwait(false);
            if (generation == Volatile.Read(ref _openGeneration))
            {
                OpenResult = result;
                OnChanged?.Invoke();
            }
            return result;
        }
        finally { _openGate.Release(); }
    }

    private async Task<HistoryFetchResult> OpenCoreAsync(ConversationKey key, int generation)
    {
        if (ConversationIdFor(key) is not { } id) return Fail("no-conversation");
        var text = id.ToString();
        await EnsureSeenLoadedAsync().ConfigureAwait(false);

        var watch = await RequestAsync(new RelayRequest { Op = RelayOps.Watch, Conversation = text }).ConfigureAwait(false);
        if (watch.Error is not null) return Fail(watch.Error);
        if (watch.Status is { } st) SetStatus(st);

        HistoryFetchResult result;
        if (watch.Status is { } known && !HistoryNotice.IsStored(known))
        {
            result = new HistoryFetchResult(true, 0, false, null); // the relay keeps nothing for this conversation: nothing to fetch
        }
        else if (_loaded.TryGetValue(text, out var range))
        {
            result = await FetchGapAsync(text, range.Newest).ConfigureAwait(false);
        }
        else
        {
            var resp = await FetchAsync(new RelayRequest
            {
                Op = RelayOps.Fetch, Conversation = text, Limit = RelayProtocol.ThreadPageSize,
            }).ConfigureAwait(false);
            result = Absorb(text, resp, newest: true, oldest: true);
            if (result.Ok) SetMore(text, result.More);
        }

        if (result.Ok && generation == Volatile.Read(ref _openGeneration) && _mqtt.IsConnected)
        {
            _live = text; // loaded up to now: from here on live packets keep the range and the seen time current
            await MarkSeenAsync(text, null).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>
    /// Fetches what is newer than <paramref name="sinceMs"/>. The relay pages newest first, so a long gap needs several
    /// pages, each before the previous page's oldest. The loaded range moves only once the whole gap is loaded: if a page
    /// fails, the next open asks for the whole gap again (packets already shown are deduplicated). A gap longer than
    /// <see cref="MaxGapPages"/> pages keeps what was loaded as the newest part of the thread, and "Load earlier"
    /// continues down through the rest of the gap.
    /// </summary>
    private async Task<HistoryFetchResult> FetchGapAsync(string text, long sinceMs)
    {
        var total = 0;
        long? before = null, newest = null, oldest = null;
        for (var page = 0; page < MaxGapPages; page++)
        {
            var resp = await FetchAsync(new RelayRequest
            {
                Op = RelayOps.Fetch, Conversation = text, SinceMs = sinceMs, BeforeMs = before, Limit = RelayProtocol.ThreadPageSize,
            }).ConfigureAwait(false);
            if (resp.Error is not null) return Fail(resp.Error);
            if (resp.Status is { } st) SetStatus(st);
            total += resp.Count ?? 0;
            if (resp.Count > 0)
            {
                newest ??= resp.NewestMs; // the first page is the newest
                oldest = resp.OldestMs;
            }
            if (resp.More != true || resp.OldestMs is not { } o)
            {
                if (newest is { } n && _loaded.TryGetValue(text, out var r)) _loaded[text] = (r.Oldest, Math.Max(r.Newest, n));
                return new HistoryFetchResult(true, total, false, null);
            }
            before = o;
        }
        _loaded[text] = (oldest!.Value, newest!.Value);
        SetMore(text, true);
        return new HistoryFetchResult(true, total, true, null);
    }

    /// <summary>Whether the relay has older stored packets than the oldest loaded for this conversation.</summary>
    public bool CanLoadEarlier(ConversationKey key)
        => ConversationIdFor(key) is { } id && _hasMore.Contains(id.ToString());

    /// <summary>Fetches the page before the oldest loaded packet of this conversation.</summary>
    public async Task<HistoryFetchResult> LoadEarlierAsync(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (ConversationIdFor(key) is not { } id) return Fail("no-conversation");
        var text = id.ToString();
        if (!_loaded.TryGetValue(text, out var range)) return await OpenAsync(key).ConfigureAwait(false);

        var resp = await FetchAsync(new RelayRequest
        {
            Op = RelayOps.Fetch, Conversation = text, BeforeMs = range.Oldest, Limit = RelayProtocol.ThreadPageSize,
        }).ConfigureAwait(false);
        var result = Absorb(text, resp, newest: false, oldest: true);
        if (result.Ok) SetMore(text, result.More);
        return result;
    }

    /// <summary>Stops the watch only if <paramref name="owner"/> still owns it: a view that has been replaced by another one showing the same thread must not close the newer view's watch.</summary>
    public Task CloseAsync(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return ReferenceEquals(Volatile.Read(ref _owner), owner) ? CloseAsync() : Task.CompletedTask;
    }

    /// <summary>Stops watching (the thread was closed). Skipped when an open asked after it replaces the watch anyway.</summary>
    public async Task CloseAsync()
    {
        var generation = Interlocked.Increment(ref _openGeneration);
        _owner = null;
        _open = null;
        _live = null;
        OpenResult = null;
        await _openGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _openGeneration) || !_mqtt.IsConnected) return;
            await RequestAsync(new RelayRequest { Op = RelayOps.Watch }).ConfigureAwait(false);
        }
        finally { _openGate.Release(); }
    }

    /// <summary>
    /// Fetches the primary channel's history for the map (up to <see cref="RelayProtocol.MaxFetchLimit"/> packets). Once a
    /// channel's history is loaded it is not asked again in this page load; call it whenever the map is shown, on every
    /// connect and when the primary channel changes: it only fetches what is missing. Not loaded yet: a failure (e.g. not
    /// connected) or a channel the relay does not store yet. The packets are handled like any history; the map only
    /// shows the primary channel.
    /// </summary>
    public Task<HistoryFetchResult> LoadMapAsync()
    {
        if (_channels.Channels.Count == 0 || ConversationIdFor(ConversationKey.ForChannel(_channels.Channels[0].Name)) is not { } id)
            return Task.FromResult(Fail("no-conversation"));
        var text = id.ToString();
        if (_mapLoadedFor == text) return Task.FromResult(new HistoryFetchResult(true, 0, false, null));
        if (_mapLoad is { } running && running.For == text && !running.Task.IsCompleted) return running.Task;
        var task = LoadMapCoreAsync(text);
        _mapLoad = (text, task);
        return task;
    }

    private async Task<HistoryFetchResult> LoadMapCoreAsync(string text)
    {
        // Asked even when the last status said "not stored": an admin may have started keeping the channel since.
        var resp = await FetchAsync(new RelayRequest
        {
            Op = RelayOps.Fetch, Conversation = text, Limit = RelayProtocol.MaxFetchLimit,
        }).ConfigureAwait(false);
        if (resp.Error is not null)
            // A channel the relay does not store has nothing to load, so a failed ask is not worth a "Retry".
            return _statuses.TryGetValue(text, out var known) && !HistoryNotice.IsStored(known)
                ? new HistoryFetchResult(true, 0, false, null)
                : Fail(resp.Error);
        if (resp.Status is { } st) SetStatus(st);
        if (resp.Count > 0 || resp.Status is { Stored: true } or { Kept: true }) _mapLoadedFor = text;
        return new HistoryFetchResult(true, resp.Count ?? 0, resp.More ?? false, null);
    }

    // ---- Summary ----

    /// <summary>Asks the relay about every channel and known DM thread (activity dots). Done on every connect.</summary>
    public async Task RefreshSummaryAsync()
    {
        await EnsureSeenLoadedAsync().ConfigureAwait(false);
        var ids = new List<string>();
        foreach (var c in _channels.Channels)
            if (ConversationIdFor(ConversationKey.ForChannel(c.Name)) is { } id) ids.Add(id.ToString());
        foreach (var peer in _dmPeers().Distinct())
            if (ConversationIdFor(ConversationKey.ForDirect(peer)) is { } id) ids.Add(id.ToString());
        ids = ids.Distinct().Take(RelayProtocol.MaxSummaryConversations).ToList();
        if (ids.Count == 0) return;

        var seen = ids.Where(_seen.ContainsKey).ToDictionary(i => i, i => _seen[i]);
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.Summary, Conversations = ids.ToArray(), SeenMs = seen }).ConfigureAwait(false);
        if (resp.Error is not null || resp.Statuses is null)
        {
            if (resp.Error is not null) _logger.LogDebug("history.summary failed: {Error}", resp.Error);
            return;
        }
        foreach (var st in resp.Statuses) SetStatus(st, fromSummary: true);
        // The relay also lists stored DMs with our node that we did not name: someone new wrote while we were away.
        // Their threads must exist for the dot (and the history) to be reachable.
        if (_identity.Current is { } me)
        {
            var known = _dmPeers().ToHashSet();
            var found = resp.Statuses
                .Select(st => ConversationId.TryParse(st.Conversation, out var cid) ? cid : null)
                .Where(cid => cid is { IsDirect: true } && cid.Includes(me.NodeNum))
                .Select(cid => cid!.NodeA == me.NodeNum ? cid.NodeB : cid.NodeA)
                .Where(peer => !known.Contains(peer))
                .Distinct()
                .ToList();
            if (found.Count > 0) DirectConversationsFound?.Invoke(found);
        }
        OnChanged?.Invoke();
    }

    /// <summary>
    /// The summary showed stored DM conversations with peers this client has no thread for (a first DM that arrived
    /// while it was away). The app adds those threads (ConversationService.EnsureThread) so their dots and history show.
    /// </summary>
    public event Action<IReadOnlyList<uint>>? DirectConversationsFound;

    /// <summary>
    /// The relay says its pending access requests changed (<see cref="RelayOps.AdminChanged"/>, admins only), with the
    /// number now pending. The Admin screen reloads its list so the badge and requests update live.
    /// </summary>
    public event Action<int>? AdminRequestsChanged;

    // ---- Leases and access requests (the thread toggle; Settings → History) ----

    /// <summary>
    /// Keeps this conversation on the relay for this identity (approved or admin). The answer's status (Mine) is applied
    /// right away, so the toggle flips without waiting for the relay's push.
    /// </summary>
    public async Task<RelayResult> AddLeaseAsync(ConversationKey key)
    {
        if (ConversationIdFor(key) is not { } id) return RelayResult.Failed("no-conversation");
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Conversation = id.ToString() }).ConfigureAwait(false);
        return ApplyAnswer(resp, id.ToString(), old => old with { Stored = true, Mine = true, Request = null });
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
        return ApplyAnswer(resp, conversation, old => old with { Mine = false, Stored = old.Kept && old.Stored });
    }

    /// <summary>Withdraws every lease of this identity. The value is how many the relay withdrew.</summary>
    public async Task<RelayResult<int>> RemoveAllLeasesAsync(TimeSpan? timeout = null)
    {
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.LeaseRemoveAll }, timeout).ConfigureAwait(false);
        if (resp.Error is not null) return RelayResult<int>.Failed(resp.Error);
        // Every "Mine" flag is stale now; the next status answer or push says whether others still keep the conversation.
        foreach (var (k, st) in _statuses.ToList())
            if (st.Mine) _statuses[k] = st with { Mine = false, Stored = st.Kept };
        OnChanged?.Invoke();
        return RelayResult<int>.Success(resp.Count ?? 0);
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
        return ApplyAnswer(resp, id.ToString(), old => old with { Request = RelayRequestStates.Pending });
    }

    /// <summary>Stores the answer's status (or the local guess when the relay sent none) and tells the views.</summary>
    private RelayResult ApplyAnswer(RelayResponse resp, string conversation, Func<ConversationStatus, ConversationStatus> fallback)
    {
        if (resp.Error is not null) return RelayResult.Failed(resp.Error);
        if (resp.Status is { } st) SetStatus(st);
        else
        {
            var old = _statuses.TryGetValue(conversation, out var o) ? o : new ConversationStatus(conversation, false, false, 0, null);
            _statuses[conversation] = fallback(old);
        }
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
        return ApplyAnswer(resp, channel.ToString(), old => old with { Stored = true, Kept = true });
    }

    /// <summary>Stops keeping a channel (admin).</summary>
    public async Task<RelayResult> UnkeepAsync(ConversationId channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var resp = await RequestAsync(new RelayRequest { Op = RelayOps.AdminUnkeep, Conversation = channel.ToString() }).ConfigureAwait(false);
        return ApplyAnswer(resp, channel.ToString(), old => old with { Kept = false });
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

    private static HistoryFetchResult Fail(string error) => new(false, 0, false, error);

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

    /// <summary>A fetch: one at a time (the relay refuses a second), and the header shows syncing while it runs.</summary>
    private async Task<RelayResponse> FetchAsync(RelayRequest request)
    {
        await _fetchGate.WaitAsync().ConfigureAwait(false);
        Interlocked.Increment(ref _fetching);
        OnChanged?.Invoke();
        try
        {
            return await RequestAsync(request).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _fetching);
            _fetchGate.Release();
            OnChanged?.Invoke();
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
            return;
        }
        if (response is { Op: RelayOps.Status, Status: { } status })
        {
            SetStatus(status); // keep, lease and request changes; storing a packet sends no push (see OnMeshPacket)
            OnChanged?.Invoke();
        }
    }

    /// <summary>
    /// A live packet (not history) in the open conversation, once its history is loaded: the user is looking at it, so
    /// it is seen, and the loaded range now reaches its relay time (the next open asks only for what came after). The
    /// conversation is read from the envelope's plain headers by the same rule the relay files it under.
    /// </summary>
    private void OnMeshPacket(string topic, byte[] payload, DateTime? relayTime, bool replayed)
    {
        if (replayed || relayTime is not { } at || _live is not { } live) return;
        if (!MeshEnvelope.TryRead(topic, payload, out var conversation, out _, out _) || conversation.ToString() != live) return;
        var ms = new DateTimeOffset(at, TimeSpan.Zero).ToUnixTimeMilliseconds();
        if (_loaded.TryGetValue(live, out var r) && ms > r.Newest) _loaded[live] = (r.Oldest, ms);
        _ = MarkSeenAsync(live, ms);
    }

    private void OnConnection(bool connected)
    {
        if (connected && _mqtt.IsConnected) { _ = OnConnectedAsync(); return; }
        if (connected || _mqtt.IsConnected) return;
        // The relay ends this session's requests and fetch with it: their answers never come. Fail them now (as
        // "not connected", so the UI can offer a retry) instead of letting them wait out the timeout and hold the fetch
        // gate the reconnect needs.
        _live = null;
        foreach (var waiting in _pending.Values.ToList())
            waiting.TrySetResult(new RelayResponse { Op = "", Error = "not-connected" });
    }

    /// <summary>On every connect: the summary for the dots, and the open thread again (the relay's watch is per session).</summary>
    private async Task OnConnectedAsync()
    {
        try
        {
            OnChanged?.Invoke(); // access may have changed
            await RefreshSummaryAsync().ConfigureAwait(false);
            if (_open is { } open) await OpenQueuedAsync(open, Volatile.Read(ref _openGeneration)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "History summary after connect failed");
        }
    }

    // ---- State ----

    /// <summary>
    /// Stores a status. Only a summary counts <c>Newer</c> against this device's seen time; every other answer or push
    /// counts it from somewhere else (all stored, or after the page), so those keep the dot the summary set.
    /// </summary>
    private void SetStatus(ConversationStatus status, bool fromSummary = false)
        => _statuses[status.Conversation] = fromSummary
            ? status
            : status with { Newer = _statuses.TryGetValue(status.Conversation, out var old) ? old.Newer : 0 };

    private void SetMore(string conversation, bool more)
    {
        if (more) _hasMore.Add(conversation); else _hasMore.Remove(conversation);
    }

    /// <summary>Turns a fetch answer into a result and widens the loaded range (newest and/or oldest end) on success.</summary>
    private HistoryFetchResult Absorb(string conversation, RelayResponse resp, bool newest, bool oldest)
    {
        if (resp.Error is not null) return Fail(resp.Error);
        if (resp.Status is { } st) SetStatus(st);
        var count = resp.Count ?? 0;
        if (count > 0 && resp.OldestMs is { } o && resp.NewestMs is { } n)
        {
            _loaded[conversation] = _loaded.TryGetValue(conversation, out var r)
                ? (oldest ? Math.Min(r.Oldest, o) : r.Oldest, newest ? Math.Max(r.Newest, n) : r.Newest)
                : (o, n);
        }
        return new HistoryFetchResult(true, count, resp.More ?? false, null);
    }

    private Task EnsureSeenLoadedAsync() => _seenLoad ??= LoadSeenAsync();

    private async Task LoadSeenAsync()
    {
        try
        {
            var json = await _storage.GetItemAsync(SeenStorageKey).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(json) && JsonSerializer.Deserialize<Dictionary<string, long>>(json) is { } map)
                _seen = map;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Saved seen times were unreadable; starting empty");
        }
    }

    /// <summary>
    /// Records that this device has seen the conversation up to <paramref name="newestMs"/> (or its newest known relay
    /// time), clears its activity dot and saves the seen times.
    /// </summary>
    private async Task MarkSeenAsync(string conversation, long? newestMs)
    {
        await EnsureSeenLoadedAsync().ConfigureAwait(false);
        _statuses.TryGetValue(conversation, out var status);
        long? t = newestMs;
        if (status?.NewestMs is { } sn && (t is null || sn > t)) t = sn;
        if (_loaded.TryGetValue(conversation, out var r) && (t is null || r.Newest > t)) t = r.Newest;
        if (status is { Newer: > 0 }) _statuses[conversation] = status with { Newer = 0 };
        if (t is { } seen && (!_seen.TryGetValue(conversation, out var old) || seen > old))
        {
            _seen[conversation] = seen;
            try
            {
                await _storage.SetItemAsync(SeenStorageKey, JsonSerializer.Serialize(_seen)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not save seen times");
            }
        }
        OnChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mqtt.RelayResponseReceived -= OnResponse;
        _mqtt.OnConnectionStatusChanged -= OnConnection;
        _mqtt.RawMessageReceived -= OnMeshPacket;
        _disposeCts.Cancel();
    }
}
