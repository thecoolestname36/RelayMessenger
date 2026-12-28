using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>
/// History sync (docs/history-sync-plan.md, docs/relay-services-plan.md §3): wraps a <see cref="HoleBook"/>, the device's list
/// of time ranges it has not received yet, and talks to Relay Services about them over REST and the hub. On every connect
/// (MQTT, hub, Services answering again) it sends the sync set (<c>POST /history/sync</c>), opens the connect hole and reads the
/// holes newest first: one page loop per hole (<c>POST /history/page</c>), each packet handed to the router as replayed
/// (<see cref="MessageRouterService.HandleReplayedAsync"/>) and only then moving the hole's top. A packet leaves Services only
/// as an HTTPS response to this device and never goes near MQTT.
/// <para>
/// A channel is in the set by each side the server is told (<see cref="ConversationIds.SidesOf"/>), each with its own certificate and
/// its own holes. From when we are served it is in our stamp (<see cref="HistoryStamp"/>): every sync shows the server the ones we have, our own
/// and those of links, and gets our own back, which goes into the book. So nothing about us is kept there.
/// </para>
/// <para>
/// History is on or off for a whole conversation and everybody in it: what the server stores, every member's app loads. There is no
/// choice of a device's own.
/// </para>
/// <para>
/// Services never see keys or content. Failures (unreachable, not ready, busy) are <see cref="LastError"/>, never exceptions.
/// </para>
/// </summary>
public sealed class HistorySync : IDisposable
{
    /// <summary>localStorage key of the saved <see cref="HoleBook"/> (JSON).</summary>
    public const string StorageKey = "history_sync";

    private readonly IMqttService _mqtt;
    private readonly IRelayServicesClient _services;
    private readonly Func<string, byte[], DateTime?, byte[]?, Task> _handle;
    private readonly ApprovalsClient _approvals;
    private readonly ChannelService _channels;
    private readonly ConversationService _conversations;
    private readonly MeshIdentityService _identity;
    private readonly ConversationIds _ids;
    private readonly IStorageInterop _storage;
    private readonly Action<bool> _setStreaming;
    private readonly Func<Task>? _saveHeld;
    private readonly Func<Task>? _flushArchive;
    private readonly IPageVisibility? _visibility;
    private readonly ILogger _logger;

    private readonly object _lock = new();   // guards everything below up to _gate
    private HoleBook? _book;
    private string? _savedJson;
    private bool _stateLoaded;
    private bool _ready;                     // set sent, book connected: live packets count, joins and leaves apply
    private bool _hidden;
    private bool _streamActive;              // a stream with holes was sent and has not ended
    private bool _refused;                   // the relay refused the last stream for good: the router need not keep held DMs for it
    private bool? _routerStreaming;          // what the router was last told (null: nothing yet)
    private bool _savedMessagesLost;         // the archive lost messages: saved from now on as "everything is missing"
    private bool _setBroken;                 // the relay refused the last set: wait for a retry or the next connect
    /// <summary>
    /// Conversations asked below what the archive kept, newest ask last (it streams first). Each stays until its own done
    /// marker and moves down as its packets are handled, so a replaced or interrupted stream resumes it. Not saved: after a
    /// reload the thread's top asks again.
    /// </summary>
    private readonly List<ArchiveScroll> _scrolls = new();
    private string? _scrollHole;             // the archive scroll hole of the current stream (outside the book)
    private CancellationTokenSource? _streamCts;
    private string? _lastError;
    private int _gen;
    private CancellationTokenSource? _connCts;
    private Dictionary<string, SetEntry> _set = new(StringComparer.Ordinal);
    private readonly HashSet<string> _added = new(StringComparer.Ordinal);   // DMs the relay added to the set
    private readonly DmCursors _cursors = new();
    private bool _servicesBack;              // Services came back and the connect for it has not started
    private int _pageLimit = PageLimit;
    private readonly Dictionary<string, ServicesResult?> _covered = new(StringComparer.Ordinal); // by Direct side: the channels whose two sides were named on this connection, with the answer

    private readonly ConversationStatuses _statuses;
    private readonly SemaphoreSlim _gate = new(1, 1);   // one send sequence at a time (connect, resync, stream switches)
    private int _saveScheduled;
    private int _resyncScheduled;
    private int _backScheduled;
    private bool _disposed;

    /// <summary>One conversation of the sync set, with the key the app knows it by.</summary>
    private sealed record SetEntry(string Id, ConversationKey Key);

    /// <summary>The page size on a good link. Halved after a page that did not arrive, doubled again by each one that does.</summary>
    internal const int PageLimit = 200;
    internal const int MinPageLimit = 25;

    /// <param name="setStreaming">Tells the router a stream is running (<see cref="MessageRouterService.SetStreaming"/>).</param>
    /// <param name="addPageHideFlush">Registers the save on the archive's page-hide hook (<see cref="MessageArchive.AddPageHideFlush"/>).</param>
    /// <param name="visibility">Whether the page is in front; history streams only then.</param>
    /// <param name="saveHeld">
    /// Saves the DMs the router holds for a missing key (<see cref="MessageRouterService.SaveHeldAsync"/>), before every save
    /// of the book: their holes have moved past them, so the book must never be saved without them.
    /// </param>
    /// <param name="handle">Hands one stored packet (topic, payload, relay time, the sender's proven key) to the router as replayed; completes once handled (<see cref="MessageRouterService.HandleReplayedAsync"/>).</param>
    /// <param name="approvals">Watches the set on the hub, and says when to ask for a history status.</param>
    /// <param name="flushArchive">Writes the saved messages now (<see cref="MessageArchive.FlushAsync"/>): a cursor is sent only once what it covers is on disk.</param>
    public HistorySync(IMqttService mqtt, IRelayServicesClient services, Func<string, byte[], DateTime?, byte[]?, Task> handle, ChannelService channels,
        ConversationService conversations,
        MeshIdentityService identity, ConversationIds ids, IStorageInterop storage, ApprovalsClient approvals, Action<bool>? setStreaming = null,
        Action<Func<Task>>? addPageHideFlush = null, IPageVisibility? visibility = null, ILogger<HistorySync>? logger = null,
        Func<Task>? saveHeld = null, Func<Task>? flushArchive = null)
    {
        _mqtt = mqtt ?? throw new ArgumentNullException(nameof(mqtt));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _channels = channels ?? throw new ArgumentNullException(nameof(channels));
        _conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _ids = ids ?? throw new ArgumentNullException(nameof(ids));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _setStreaming = setStreaming ?? (_ => { });
        _visibility = visibility;
        _saveHeld = saveHeld;
        _flushArchive = flushArchive;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _statuses = new ConversationStatuses(_services, ProofsOf, _logger);
        _statuses.Changed += OnStatuses;
        _hidden = visibility is { IsVisible: false };

        _mqtt.OnConnectionStatusChanged += OnConnection;
        _services.Reconnected += OnServicesBack;
        _services.StatusChanged += OnStatusChanged;
        _approvals.HistoryChanged += OnHistoryApproval;
        _channels.OnChannelsChanged += ScheduleResync;
        _conversations.OnChanged += ScheduleResync;
        _identity.OnIdentityChanged += ScheduleResync;
        if (_visibility is not null) _visibility.Changed += OnVisibility;
        addPageHideFlush?.Invoke(SaveAsync);
        if (_mqtt.IsConnected) _ = RunConnectAsync();
    }

    // ---- State for the UI ----

    /// <summary>
    /// Wait before the n-th automatic retry (1-based) after a transient failure (<see cref="HistoryErrors.IsTransient"/>): 5 s, 15 s,
    /// 30 s, then every 60 s while connected, each a little less at random. History that arrived starts it over. Tests shorten it.
    /// </summary>
    internal Func<int, TimeSpan> RetryDelay { get; set; } = attempt => Backoff.Spread(TimeSpan.FromSeconds(attempt switch { 1 => 5, 2 => 15, 3 => 30, _ => 60 }));

    /// <summary>
    /// How long after Services came back the connect sequence runs: it comes back as several events in a row (an answer, the
    /// hub, often MQTT too), and one sequence covers them all. Tests shorten it.
    /// </summary>
    internal TimeSpan ServicesBackDelay { get; set; } = Backoff.Spread(TimeSpan.FromSeconds(2));

    private int _retryAttempt;   // automatic retries since history last arrived
    private int _retryScheduled; // 1 while one is waiting

    /// <summary>The longest a change waits before it is saved (a burst becomes one write). Tests shorten it.</summary>
    internal TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a change to the set waits before it is sent (a burst becomes one update). Tests shorten it.</summary>
    internal TimeSpan ResyncDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Raised when <see cref="IsStreaming"/>, <see cref="LastError"/> or which conversations have a hole changed. Not
    /// raised per packet; views throttle it anyway.
    /// </summary>
    public event Action? OnChanged;

    /// <summary>Raised when <see cref="Statuses"/> changed (an answer to <c>/history/sync</c>, or a hub <c>StatusChanged</c> fetch).</summary>
    public event Action? StatusesChanged { add => _statuses.Changed += value; remove => _statuses.Changed -= value; }

    /// <summary>A stream of history holes is running (false while the page is hidden, before the first answer and once every hole is done).</summary>
    public bool IsStreaming { get { lock (_lock) { return _streamActive; } } }

    /// <summary>
    /// History may still be missing: the relay has not answered our set yet, or holes are left. False only once the device
    /// is known to be up to date.
    /// </summary>
    public bool IsPending { get { lock (_lock) { if (!_services.IsAvailable) return false; return !_ready || _streamActive || _scrolls.Count > 0 || _book?.IsPending == true; } } }

    /// <summary>
    /// Why history is not syncing: a <see cref="ServicesErrors"/> code (<c>busy</c>, <c>not-ready</c>, ...),
    /// <c>not-connected</c> (Services unreachable) or <c>http-{status}</c>; null when all is well.
    /// <see cref="RetryAsync"/> clears it and tries again.
    /// </summary>
    public string? LastError { get { lock (_lock) { return _lastError; } } }

    /// <summary>
    /// What the relay last said about each conversation of the set (keyed by the conversation id's text form): from the
    /// answer to <c>/history/sync</c>, then each <c>StatusChanged</c>.
    /// </summary>
    public IReadOnlyDictionary<string, ConversationStatus> Statuses => _statuses.All;

    /// <summary>The relay's last word on a thread, or null: stored when any side of it is.</summary>
    public ConversationStatus? GetStatus(ConversationKey key)
    {
        var known = IdsOf(key).Select(id => Statuses.GetValueOrDefault(id)).OfType<ConversationStatus>().ToArray();
        return known.FirstOrDefault(s => s.Stored) ?? known.FirstOrDefault();
    }

    /// <summary>
    /// Whether this thread's history is stored: what the server said last, else what was approved as far as this device knows. Null while neither
    /// says anything, so "not stored" is never taken from a server that has not answered.
    /// </summary>
    public bool? IsStored(ConversationKey key)
        => !_services.IsAvailable ? false
            : GetStatus(key) is { } status ? HistoryNotice.IsStored(status)
            : _approvals.Get(ApprovalKinds.History, key) is var approval && approval == ApprovalState.Unknown ? null : approval == ApprovalState.Approved;

    /// <summary>
    /// Why what radios write in this channel is not stored, though its history is; null when it is, while the app is seeing to it, and while the
    /// server has not said. A history is the whole channel's, so this is only what stands in the way (<see cref="CoverChannelsAsync"/>).
    /// </summary>
    public ServicesResult? RadiosLeftOut(ConversationKey key)
    {
        if (!LeavesOutRadios(key)) return null;
        lock (_lock) { return _covered.GetValueOrDefault(_ids.For(key)!.ToString()); }
    }

    // A channel's history is stored for what goes Direct and not for what goes over the air: it was approved before the server knew that side.
    private bool LeavesOutRadios(ConversationKey key)
        => _ids.SidesOf(key) is [var direct, var broadcast]
            && Statuses.GetValueOrDefault(direct.ToString()) is { Stored: true } && Statuses.GetValueOrDefault(broadcast.ToString()) is { Stored: false };

    /// <summary>
    /// A channel's history was approved before anything of it was on the air, so the server knew only its Direct side. Now that it may know the other
    /// one (<see cref="ConversationIds.TellsBothSides"/>), the app names it, and the approval covers what radios write as well. Nobody asks or
    /// is asked. Once for each channel and connection; a server that is not ready is told again at the next status.
    /// </summary>
    private async Task CoverChannelsAsync()
    {
        foreach (var key in _channels.Configs.Select(c => ConversationKey.ForChannel(c.Name)).Where(LeavesOutRadios).ToArray())
        {
            if (_ids.For(key)?.ToString() is not { } channel) continue;
            lock (_lock) { if (_disposed || !_covered.TryAdd(channel, null)) continue; }
            var result = await _approvals.NameSidesAsync(ApprovalKinds.History, key).ConfigureAwait(false);
            if (result.Ok) await FetchStatusesAsync(_ids.SidesOf(key).Select(id => id.ToString()).ToArray()).ConfigureAwait(false);
            lock (_lock)
            {
                if (!result.Ok && HistoryErrors.IsTransient(HistoryErrors.Of(result.Status, result.Code))) _covered.Remove(channel);
                else _covered[channel] = result;
            }
            RaiseChanged();
        }
    }

    private void OnStatuses() => _ = Guarded(CoverChannelsAsync);

    private async Task Guarded(Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "History work failed"); }
    }

    /// <summary>True while a hole of this thread is still to be filled (it shows "Loading earlier messages…").</summary>
    public bool HasHole(ConversationKey key) => IdsOf(key).Any(HasHole);

    /// <summary>True while a hole of this conversation (its id in text form) is still to be filled.</summary>
    public bool HasHole(string conversationId)
    {
        lock (_lock) { return _book?.HasHole(conversationId) == true; }
    }

    // Every id a thread can be held under, to look up what was said about it; none for a DM whose other key is not known yet. It
    // says nothing to Services: what they are told comes from ConversationIds.SidesOf.
    private IEnumerable<string> IdsOf(ConversationKey key)
    {
        if (_ids.For(key) is not { } first) yield break;
        yield return first.ToString();
        if (_channels.Find(key.Channel) is { } channel && _ids.Channel(channel) is { } broadcast) yield return broadcast.ToString();
    }

    // ---- Commands ----

    /// <summary>
    /// Clears <see cref="LastError"/> and tries again: the stream again when the set is in place, the whole connect
    /// sequence otherwise. Does nothing while disconnected. Never throws.
    /// </summary>
    public async Task RetryAsync()
    {
        if (_disposed) return;
        bool ready;
        lock (_lock)
        {
            _lastError = null;
            ready = _ready && !_setBroken;
        }
        RaiseChanged();
        if (!_mqtt.IsConnected) return;
        if (!ready) { await RunConnectAsync().ConfigureAwait(false); return; }
        try
        {
            var (ct, gen) = Token();
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try { if (gen == _gen) StartStream(ct); }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
    }

    /// <summary>
    /// Scrolling past the oldest message the archive kept: streams <paramref name="conversation"/> below relay time
    /// <paramref name="relayMs"/> first, before every other hole (a new stream; the running one ends at its
    /// next packet). Does nothing for a conversation this device does not load, while disconnected, or before the set is sent.
    /// </summary>
    public async Task<bool> StreamBelowAsync(ConversationKey conversation, long relayMs)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (_disposed) return false;
        var ids = IdsOf(conversation).ToArray();
        if (ids.Length == 0) return false;
        try
        {
            var (ct, gen) = Token();
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (gen != _gen) return false;
                lock (_lock)
                {
                    var loaded = ids.Where(_set.ContainsKey).ToArray();
                    if (!_ready || loaded.Length == 0) return false;
                    foreach (var id in loaded)
                    {
                        _scrolls.RemoveAll(s => s.Conversation == id);
                        _scrolls.Add(new ArchiveScroll(id, relayMs));
                    }
                }
                StartStream(ct);
                return true; // remembered: if this stream is stopped or interrupted, the next one resumes it
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
        return false;
    }

    /// <summary>
    /// The archive lost messages it had (<see cref="MessageArchive.DataLost"/>). They are still in memory, so nothing streams
    /// now; the saved state says from here on that everything is missing, and the next page load gets it from the relay again.
    /// </summary>
    public void OnSavedMessagesLost()
    {
        lock (_lock) { _savedMessagesLost = true; }
        MarkDirty();
    }

    /// <summary>
    /// Saves the hole book now (the archive's page-hide hook calls this), then tells the server what this device has of each
    /// stored DM. Never throws. The order is the rule: the archive and the held DMs are written first, the book after, the
    /// cursors last, so a cursor never covers a message that is not saved here.
    /// </summary>
    public async Task SaveAsync()
    {
        string json;
        HistoryCursor[] cursors;
        lock (_lock)
        {
            if (_book is null) return;
            json = _book.ToJson(allMissing: _savedMessagesLost);
            cursors = _cursors.Due(_statuses.All.Values, _book.HaveUpTo);
        }
        try
        {
            // After the book was read and before it is written, so what is saved never lacks a DM the holes have passed. If
            // this fails the book is not saved either: the next load streams a little more again.
            if (_flushArchive is not null) await _flushArchive().ConfigureAwait(false);
            if (_saveHeld is not null) await _saveHeld().ConfigureAwait(false);
            await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not save the history sync state");
            return;
        }
        await SendCursorsAsync(cursors).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts the cursors, <see cref="ServicesLimits.MaxConversations"/> to a call. Not after the archive lost messages in this
    /// page load. A failed call is not retried: the next save sends it again.
    /// </summary>
    private async Task SendCursorsAsync(HistoryCursor[] cursors)
    {
        foreach (var part in cursors.Chunk(ServicesLimits.MaxConversations))
        {
            lock (_lock) { if (_savedMessagesLost) return; }
            try
            {
                var r = await _services.SendAsync(HttpMethod.Post, ServicesRoutes.HistoryCursors, new HistoryCursorsRequest(part)).ConfigureAwait(false);
                if (!r.Ok) continue;
                lock (_lock) { _cursors.Taken(part); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not send the history cursors");
            }
        }
    }

    // A handled packet of one of our DMs: the server may still hold it for us.
    private void NoteDmPacket(string topic, ReadOnlySpan<byte> payload, long relayTimeMs)
    {
        if (_identity.Current is not { } me) return;
        uint from, to;
        if (WebTopic.TryParse(topic, out var web))
        {
            if (!web.IsMessage) return;
            (from, to) = (web.FromNode, web.ToNode);
        }
        else if (MeshEnvelope.TryReadHeader(topic, payload, out var header) && header.Conversation.IsMessage) (from, to) = (header.From, header.To);
        else return;
        if (from != me.NodeNum && to != me.NodeNum) return;
        if (_ids.Direct(from == me.NodeNum ? to : from)?.ToString() is not { } dm) return;
        lock (_lock) { _cursors.PacketHandled(dm, relayTimeMs); }
    }

    // ---- Connection ----

    private void OnConnection(bool connected)
    {
        if (_disposed) return;
        if (connected)
        {
            if (_mqtt.IsConnected) _ = RunConnectAsync();
            return;
        }
        CancellationTokenSource? old;
        lock (_lock)
        {
            _gen++;
            old = _connCts;
            _connCts = null;
            _ready = false;
            _streamActive = false;
            _scrollHole = null;
        }
        old?.Cancel();
        MarkDirty();
        RaiseChanged();
    }

    private (CancellationToken Ct, int Gen) Token()
    {
        lock (_lock)
        {
            _connCts ??= new CancellationTokenSource();
            return (_connCts.Token, _gen);
        }
    }

    /// <summary>A new connection: replaces any sequence still running for the previous one.</summary>
    private async Task RunConnectAsync()
    {
        if (!_services.IsAvailable) return; // Relay Services are not configured: no history, nothing pending
        CancellationToken ct;
        int gen;
        CancellationTokenSource? old;
        lock (_lock)
        {
            gen = ++_gen;
            old = _connCts;
            _connCts = new CancellationTokenSource();
            ct = _connCts.Token;
            _ready = false;
            _setBroken = false;
            _refused = false;
            _servicesBack = false; // this sequence is the one for it
            _lastError = null;
            _covered.Clear();
        }
        old?.Cancel();
        RaiseChanged();
        try { await ConnectSequenceAsync(gen, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
    }

    private async Task ConnectSequenceAsync(int gen, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (gen != _gen) return;
            await PrepareAsync(ct).ConfigureAwait(false);
            if (gen != _gen) return;

            var entries = BuildSet();
            var answer = await SyncAsync(entries, ct).ConfigureAwait(false);
            if (gen != _gen) return;
            if (answer.Error is not null) { SetError(answer.Error); return; }
            Absorb(answer);
            var epoch = answer.EpochMs;

            var loaded = entries.Select(e => e.Id).ToList();
            var keys = entries.ToDictionary(e => e.Id, e => e.Key, StringComparer.Ordinal);
            var added = new List<string>();
            // The relay adds every stored DM of a proven identity that we did not name: a first DM from someone new.
            foreach (var st in answer.Statuses)
            {
                if (!KeyedConversationId.TryParse(st.Conversation, out var cid) || _ids.PeerNodeOf(cid) is not { } peerNode) continue;
                var id = cid.ToString();
                if (keys.ContainsKey(id)) continue;
                keys[id] = ConversationKey.ForDirect(peerNode);
                loaded.Add(id);
                added.Add(id);
            }

            ConnectResult result;
            var now = RelayNowMs();
            bool stamped;
            lock (_lock)
            {
                result = _book!.Connect(epoch, loaded, now);
                _set = entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
                _added.Clear();
                foreach (var a in added) _added.Add(a);
                (stamped, var earlier) = TakeStampsLocked(answer.Stamps);
                foreach (var id in earlier.Except(result.Joined)) JoinAnewLocked(id, now);
                _ready = true;
                AfterBookChangeLocked();
            }
            if (stamped || LinksWait()) await SettleStampsAsync(answer.Stamps, ct).ConfigureAwait(false);
            // What joins now (everything on a first run) gets its older history already read. Not a DM the relay named on a
            // later connect: that is a first message from someone new, and unread. Nor a channel this device follows already, whose other
            // side joins: what was written while it was away is unread.
            if (result.ReadMarkerMs is { } marker)
            {
                var followed = loaded.Except(result.Joined).Select(id => keys[id]).ToHashSet();
                foreach (var id in result.Joined)
                    if ((result.FirstRun || !added.Contains(id)) && !followed.Contains(keys[id])) SetReadMarker(keys[id], marker);
            }
            MarkDirty();
            ApplyRouter();
            RaiseChanged();
            StartStream(ct);
        }
        finally { _gate.Release(); }
        ScheduleResync(); // anything that changed while the set was in flight
    }

    /// <summary>Loads what the first connect needs (channels, switches, our identity, the saved state) and makes the book.</summary>
    private async Task PrepareAsync(CancellationToken ct)
    {
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        if (_visibility is not null)
        {
            try
            {
                await _visibility.StartAsync().ConfigureAwait(false);
                lock (_lock) { _hidden = !_visibility.IsVisible; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Page visibility is unknown; assuming visible");
            }
        }
        if (!_stateLoaded)
        {
            string? json = null;
            try { json = await _storage.GetItemAsync(StorageKey).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "The saved history sync state could not be read; starting fresh");
            }
            lock (_lock) { _savedJson = json; _stateLoaded = true; }
        }
        lock (_lock)
        {
            // A new identity (or another relay) starts a fresh book; RestoreJson refuses a mismatching saved one.
            if (_book is null || _book.Node != me.UserId || _book.Relay != _mqtt.BrokerUrl)
                _book = HoleBook.RestoreJson(_savedJson, _mqtt.BrokerUrl, me.UserId);
        }
    }

    // ---- The sync set ----

    private List<SetEntry> BuildSet()
    {
        var list = new List<SetEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(ConversationKey key, KeyedConversationId id)
        {
            var text = id.ToString();
            if (seen.Add(text)) list.Add(new SetEntry(text, key));
        }

        foreach (var c in _channels.Configs)
        {
            var key = ConversationKey.ForChannel(c.Name);
            foreach (var side in _ids.SidesOf(key)) Add(key, side);
        }
        // The summaries list DM threads by most recent message. A DM whose other key is not known has no id: nothing is asked for it.
        foreach (var s in _conversations.GetConversations())
        {
            if (s.Key.IsMessage) foreach (var id in _ids.SidesOf(s.Key)) Add(s.Key, id);
        }
        return list.Take(ServicesLimits.MaxConversations).ToList();
    }

    /// <summary>The answer of <c>/history/sync</c>, or its failure as an <see cref="SyncAnswer.Error"/>.</summary>
    private sealed record SyncAnswer(string? Error, HistoryStatus[] Statuses, long EpochMs, ShownStamp[] Stamps, long Asked);

    private void Absorb(SyncAnswer answer)
    {
        lock (_lock) { _cursors.Reset(); } // the store may have started over
        _statuses.Replace(answer.Statuses, answer.Asked);
    }

    private async Task<SyncAnswer> SyncAsync(IEnumerable<SetEntry> entries, CancellationToken ct)
    {
        var ids = entries.Select(e => e.Id).ToArray();
        // The hub tells which of these change. It is told first, so that no change falls between the answer and the watch.
        _approvals.Follow(ids);
        var asked = _statuses.Ask();
        var r = await _services.SendAsync<HistorySyncResponse>(HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest(ProofsOf(ids), StampsFor(entries)), ct).ConfigureAwait(false);
        if (r.Value is not { } v) return new SyncAnswer(HistoryErrors.Of(r.Status, r.Code), [], 0, [], asked);
        var more = v.Statuses.Select(s => s.Conversation).Except(ids, StringComparer.Ordinal).ToArray(); // stored DMs we did not name
        if (more.Length > 0) _approvals.Follow(more);
        return new SyncAnswer(null, v.Statuses, v.EpochMs, v.Stamps ?? [], asked);
    }

    // The conversations with what proves we are in them (a channel's certificate); one that is not ours cannot be proved and is left out.
    private ConversationProof[] ProofsOf(IEnumerable<string> conversations)
        => conversations.Select(_ids.ProofOf).OfType<ConversationProof>().Take(ServicesLimits.MaxConversations).ToArray();

    private void ScheduleResync()
    {
        if (_disposed) return;
        lock (_lock) { if (!_ready || _setBroken) return; }
        if (Interlocked.Exchange(ref _resyncScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ResyncDelay).ConfigureAwait(false);
                Interlocked.Exchange(ref _resyncScheduled, 0);
                await ResyncAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Fail(ex); }
        });
    }

    /// <summary>
    /// A channel or DM was added, removed or re-keyed, or a channel's other side came up: sends the new set, then joins and leaves in
    /// the book and puts the new holes first in a new stream.
    /// </summary>
    private async Task ResyncAsync()
    {
        if (_disposed) return;
        var (ct, gen) = Token();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (gen != _gen) return;
            Dictionary<string, SetEntry> old;
            lock (_lock)
            {
                if (!_ready || _setBroken) return;
                old = _set;
            }
            var me = _identity.Current;
            if (me is null || _book is null || _book.Node != me.UserId) return; // a new identity: the reconnect starts afresh

            var entries = BuildSet();
            var next = entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
            if (SameSet(old, next) && !LinksWait()) return;

            var answer = await SyncAsync(entries, ct).ConfigureAwait(false);
            if (gen != _gen) return;
            if (answer.Error is not null)
            {
                lock (_lock) { _setBroken = true; }
                SetError(answer.Error);
                return;
            }
            Absorb(answer);
            // Services started over (a new epoch): everything is connected again from the book's point of view.
            if (_book is { } known && known.EpochMs is { } before && before != answer.EpochMs) { _ = RunConnectAsync(); return; }

            var joined = new List<SetEntry>();
            var now = RelayNowMs();
            var holesChanged = false;
            bool stamped;
            lock (_lock)
            {
                var book = _book!;
                foreach (var id in old.Keys)
                {
                    if (!next.ContainsKey(id) && book.Leave(id)) holesChanged = true;
                }
                foreach (var (id, n) in next)
                {
                    if (old.ContainsKey(id)) continue;
                    if (_added.Remove(id)) continue; // the relay had added it already: its hole is there
                    book.Join(id, now);
                    holesChanged = true;
                    if (!old.Values.Any(o => o.Key == n.Key)) joined.Add(n); // (not the other side of a channel that is followed already)
                }
                _set = next;
                (stamped, var earlier) = TakeStampsLocked(answer.Stamps);
                foreach (var id in earlier.Where(old.ContainsKey))
                {
                    JoinAnewLocked(id, now);
                    holesChanged = true;
                }
                // Scrolling further back in a conversation that left ends with it.
                if (_scrolls.RemoveAll(s => !next.ContainsKey(s.Conversation)) > 0) { _scrollHole = null; holesChanged = true; }
                AfterBookChangeLocked();
            }
            if (stamped || LinksWait()) await SettleStampsAsync(answer.Stamps, ct).ConfigureAwait(false);
            foreach (var entry in joined) SetReadMarker(entry.Key, now);
            MarkDirty();
            RaiseChanged();
            ApplyRouter();
            if (holesChanged) StartStream(ct);
        }
        finally { _gate.Release(); }
    }

    // A channel this device follows already, whose history now begins earlier: all of it is asked for again, and what is here is dropped as a repeat.
    private void JoinAnewLocked(string id, long now)
    {
        _book!.Leave(id);
        _book.Join(id, now);
    }

    // ---- From when we are served a channel (docs/history-link-plan.md) ----

    /// <summary>What we have to show for the channels of this set: our own stamp for each, and those of the links it was opened with.</summary>
    private ShownStamp[] StampsFor(IEnumerable<SetEntry> entries)
    {
        var shown = new List<ShownStamp>();
        foreach (var entry in entries.Where(e => e.Key.Channel is not null && _ids.For(e.Key)?.ToString() == e.Id))
        {
            HistoryStamp? own;
            lock (_lock) { own = _book?.StampOf(entry.Id); }
            if (own is not null) shown.Add(new ShownStamp(entry.Id, own.Text));
            shown.AddRange(LinkStamps.Read(_channels.Find(entry.Key.Channel)?.LinkStamps).Select(l => new ShownStamp(entry.Id, l.Text)));
        }
        return [.. shown.Take(ServicesLimits.MaxStamps)];
    }

    /// <summary>Our own stamps for the channels that these sides are of.</summary>
    private ShownStamp[] StampsLocked(IEnumerable<string> sides)
        => [.. sides.Select(ChannelOfLocked).OfType<string>().Distinct(StringComparer.Ordinal)
            .Select(c => _book?.StampOf(c) is { } own ? new ShownStamp(c, own.Text) : null).OfType<ShownStamp>()];

    // The channel's Direct side, for either side of one that is in the set.
    private string? ChannelOfLocked(string side) => _set.GetValueOrDefault(side)?.Key is { Channel: not null } key ? _ids.For(key)?.ToString() : null;

    /// <summary>A link was opened that may give a channel more than we have: the server is to be asked, though the set is the same.</summary>
    private bool LinksWait()
        => _channels.Configs.Any(c =>
        {
            if (c.LinkStamps is null || _ids.DirectSide(c)?.ToString() is not { } id) return false;
            lock (_lock) { return LinkStamps.Wait(c.LinkStamps, _book?.StampOf(id)); }
        });

    /// <summary>
    /// Takes our own stamps into the book. <c>Changed</c>: one is another than before. <c>Earlier</c>: the sides, of those in the set, of every channel
    /// whose history begins earlier for us than what was read of it. The book knows that by itself, so a call that failed after a link was
    /// taken loses nothing: the next one says the same.
    /// </summary>
    private (bool Changed, List<string> Earlier) TakeStampsLocked(ShownStamp[] stamps)
    {
        var (changed, earlier) = (false, new List<string>());
        foreach (var given in stamps)
        {
            if (given is null || !HistoryStamp.TryParse(given.Stamp, out var stamp) || stamp.ForAnyone || _book!.StampOf(given.Channel) == stamp) continue;
            changed = true;
            if (_book.SetStamp(given.Channel, stamp)) earlier.AddRange(_set.Keys.Where(side => ChannelOfLocked(side) == given.Channel));
        }
        return (changed, earlier);
    }

    /// <summary>
    /// Saves new stamps at once, with the holes that go with them. Only then are the links let go that the server has passed over. Also when our own
    /// stamps are as before: a link that begins earlier and gave nothing was refused, and would have us ask again at every change.
    /// </summary>
    private async Task SettleStampsAsync(ShownStamp[] stamps, CancellationToken ct)
    {
        await SaveAsync().ConfigureAwait(false);
        foreach (var given in stamps)
            if (HistoryStamp.TryParse(given.Stamp, out var own) && KeyedConversationId.TryParse(given.Channel, out var id) && _ids.KeyOf(id)?.Channel is { } name)
                await _channels.SettleLinksAsync(name, own, ct).ConfigureAwait(false);
    }

    private static bool SameSet(Dictionary<string, SetEntry> a, Dictionary<string, SetEntry> b)
        => a.Count == b.Count && a.Keys.All(b.ContainsKey);

    /// <summary>
    /// A conversation that joins gets its read marker at the join time, so its older history arrives read and only what
    /// came after counts as unread; never past what is already in its thread (a DM thread opened by a live message).
    /// </summary>
    private void SetReadMarker(ConversationKey key, long joinMs)
    {
        try
        {
            var earliest = _conversations.GetMessages(key).Where(m => !m.IsOutgoing).Select(m => ToMs(m.TimestampUtc)).DefaultIfEmpty(long.MaxValue).Min();
            _conversations.SetReadMarker(key, earliest == long.MaxValue ? joinMs : Math.Min(joinMs, earliest - 1));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not set the read marker of a joined conversation");
        }
    }

    // ---- Streams ----

    /// <summary>
    /// Reads the book's holes in priority order, replacing any stream running (call under the gate). Nothing is read while
    /// the page is hidden.
    /// </summary>
    private void StartStream(CancellationToken connectionToken)
    {
        StreamRequest request;
        lock (_lock)
        {
            if (_book is null || !_ready) return;
            if (_hidden) return;
            _scrolls.RemoveAll(s => s.BelowMs <= 1 || !_set.ContainsKey(s.Conversation));
            _book.CloseStaleTops(RelayNowMs());
            var scroll = _scrolls.Count > 0 ? _scrolls[^1] : null;
            request = _book.BuildStream(scroll);
            _streamActive = request.Holes.Length > 0;
            if (_streamActive) { _lastError = null; _refused = false; } // whatever failed before, it is being tried again
            _scrollHole = scroll is not null && request.Holes.Length > 0 && _book.Holes.All(h => h.Id != request.Holes[0].Id) ? request.Holes[0].Id : null;
        }
        CancellationTokenSource? previous;
        CancellationTokenSource cts;
        lock (_lock)
        {
            previous = _streamCts;
            cts = _streamCts = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        }
        previous?.Cancel();
        ApplyRouter();
        RaiseChanged();
        if (request.Holes.Length > 0) _ = Task.Run(() => RunStreamAsync(request, cts));
    }

    /// <summary>Reads the holes of one stream one after the other, each as a loop of pages, newest first. Never throws.</summary>
    private async Task RunStreamAsync(StreamRequest request, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var next = false;
        try
        {
            var finished = true;
            foreach (var spec in request.Holes)
            {
                if (!await ReadHoleAsync(request.Stream, spec, ct).ConfigureAwait(false)) { finished = false; break; }
            }
            if (ct.IsCancellationRequested) return;
            lock (_lock)
            {
                if (!ReferenceEquals(_streamCts, cts)) return; // a newer stream took over
                _scrollHole = null;
                if (finished) { AfterBookChangeLocked(); next = NextStreamDueLocked(); }
                if (!next) _streamActive = false;
            }
            MarkDirty();
            ApplyRouter();
            RaiseChanged();
            if (next) await StreamNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
    }

    /// <summary>
    /// One hole: pages of at most <see cref="PageLimit"/>, the next one asked only after the last was handled, with
    /// <c>Before</c> = the page's <c>NextBeforeMs</c>: where History says the next page starts (the oldest relay time it gave, minus 1).
    /// After each page the hole's
    /// top moves there, so a closed page resumes below it. False when it stopped on a failure (set as <see cref="LastError"/>).
    /// </summary>
    private async Task<bool> ReadHoleAsync(int stream, HoleSpec spec, CancellationToken ct)
    {
        var before = spec.Before;
        var started = false;
        long asOf = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_hidden) return false;
            ConversationProof[] conversations;
            ShownStamp[] stamps;
            int limit;
            lock (_lock)
            {
                limit = _pageLimit;
                conversations = spec.Conversations
                    .Select(c => new ConversationProof(c, _ids.ProofOf(c)?.Proof))
                    .ToArray();
                stamps = StampsLocked(spec.Conversations);
            }
            var r = await _services.SendAsync<HistoryPageResponse>(HttpMethod.Post, ServicesRoutes.HistoryPage,
                new HistoryPageRequest(conversations, spec.After, before, limit, stamps), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (r.Value is not { } page)
            {
                var error = HistoryErrors.Of(r.Status, r.Code);
                lock (_lock)
                {
                    _streamActive = false;
                    _scrollHole = null;
                    _refused = !HistoryErrors.IsTransient(error);
                    if (error == ServicesErrors.StampNeeded) _setBroken = true; // the server signs with another key now: the next sync gives new ones
                    if (r.Unreachable) _pageLimit = Math.Max(MinPageLimit, limit / 2); // a bad link: less to lose at a time
                }
                ApplyRouter();
                SetError(error);
                return false;
            }
            lock (_lock) { _pageLimit = Math.Min(PageLimit, limit * 2); }
            Interlocked.Exchange(ref _retryAttempt, 0); // history arrives
            asOf = page.AsOfMs;
            if (!started)
            {
                started = true;
                if (!StartHole(stream, spec, asOf)) return true; // empty or gone: nothing to read
            }
            // The page is below the hole's (fixed) top: whatever is above arrived live.
            foreach (var packet in page.Packets)
            {
                ct.ThrowIfCancellationRequested();
                var at = DateTimeOffset.FromUnixTimeMilliseconds(packet.RelayTimeMs).UtcDateTime;
                try { await _handle(packet.Topic, packet.Payload, at, KeyOf(packet.Sender)).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "A stored packet could not be handled"); }
                NoteDmPacket(packet.Topic, packet.Payload, packet.RelayTimeMs);
                if (PacketHandled(stream, spec.Id, packet.RelayTimeMs)) return true; // the hole closed on its own
            }
            if (!page.More)
            {
                CloseHole(stream, spec.Id, asOf);
                return true;
            }
            // The loop always ends: a start that does not go down (or none, from a Services that does not say) would ask the same page again.
            if (page.NextBeforeMs is not { } next || next >= (before ?? long.MaxValue)) return true;
            if (PacketHandled(stream, spec.Id, next + 1)) return true; // the hole's top is (From, next], so it closed on its own
            before = next;
            if (before <= spec.After) { CloseHole(stream, spec.Id, asOf); return true; }
        }
    }

    private static byte[]? KeyOf(string? sender)
    {
        var key = new byte[RelayIdentityProof.KeyLength];
        return sender is not null && Convert.TryFromBase64String(sender, key, out var length) && length == key.Length ? key : null;
    }

    // The first page tells History's clock: it fixes an open top. False when the hole turned out empty.
    private bool StartHole(int stream, HoleSpec spec, long asOfMs)
    {
        lock (_lock)
        {
            if (_book is null) return false;
            if (_scrollHole == spec.Id) return true; // the archive scroll lives outside the book
            _book.StartHole(stream, spec.Id, asOfMs);
            return _book.Holes.Any(h => h.Id == spec.Id);
        }
    }

    /// <summary>A stored packet was handled: its hole's top moves below it. True when the hole is closed now.</summary>
    private bool PacketHandled(int stream, string holeId, long relayMs)
    {
        PacketOutcome outcome;
        lock (_lock)
        {
            if (_book is null) return true;
            if (_scrollHole == holeId && _scrolls.Count > 0)
            {
                _scrolls[^1] = _scrolls[^1] with { BelowMs = Math.Min(_scrolls[^1].BelowMs, relayMs) };
                return false;
            }
            outcome = _book.OnPacketHandled(stream, holeId, relayMs);
            if (outcome == PacketOutcome.Ignored) return false;
            if (outcome == PacketOutcome.HoleClosed) AfterBookChangeLocked();
        }
        MarkDirty();
        if (outcome != PacketOutcome.HoleClosed) return false;
        ApplyRouter();
        RaiseChanged();
        return true;
    }

    // The hole was read to its end. Never closes a hole above what History knows (asOfMs): that part may be incomplete.
    private void CloseHole(int stream, string holeId, long asOfMs)
    {
        bool closed = false, above = false;
        lock (_lock)
        {
            if (_book is null) return;
            if (_scrollHole == holeId)
            {
                _scrollHole = null;
                if (_scrolls.Count > 0) _scrolls.RemoveAt(_scrolls.Count - 1); // the newest ask is the one streamed
                closed = true;
            }
            else if (_book.Holes.FirstOrDefault(h => h.Id == holeId) is { } hole)
            {
                if ((hole.ToMs ?? long.MaxValue) > asOfMs) above = true;
                else closed = _book.CloseHole(stream, holeId);
            }
            if (closed) AfterBookChangeLocked();
        }
        MarkDirty();
        ApplyRouter();
        RaiseChanged();
        if (above) SetError(ServicesErrors.NotReady); // History is behind this hole's top: asked again soon
    }

    /// <summary>The page was hidden or shown: stops the stream, or starts what is still pending.</summary>
    private void OnVisibility(bool visible)
    {
        lock (_lock) { _hidden = !visible; }
        _ = Task.Run(async () =>
        {
            try
            {
                var (ct, gen) = Token();
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try { if (gen == _gen) ApplyVisibility(ct); }
                finally { _gate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Fail(ex); }
        });
    }

    private void ApplyVisibility(CancellationToken ct)
    {
        var resume = false;
        CancellationTokenSource? stopped = null;
        lock (_lock)
        {
            if (_book is null || !_ready) return;
            if (_hidden)
            {
                if (!_streamActive) return;
                // The book keeps its holes; only the stream stops (any older stream is stale from now on).
                _book.Stop();
                _streamActive = false;
                _scrollHole = null;
                stopped = _streamCts;
                _streamCts = null;
            }
            else resume = (_book.IsPending || _scrolls.Count > 0) && !_streamActive;
        }
        if (stopped is not null) { stopped.Cancel(); RaiseChanged(); return; }
        if (resume) StartStream(ct);
    }

    // ---- Inbound: Services back, statuses, live packets ----

    /// <summary>
    /// Services restarted or came back while MQTT stayed up. When history itself failed before, its retry is waiting: that one
    /// connects again, so a server that comes and goes is not asked more often than the backoff allows.
    /// </summary>
    private void OnServicesBack()
    {
        if (_disposed || !_services.IsAvailable || !_mqtt.IsConnected) return;
        lock (_lock)
        {
            if (Volatile.Read(ref _retryScheduled) != 0) { _setBroken = true; return; }
            _servicesBack = true;
        }
        if (Interlocked.Exchange(ref _backScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(ServicesBackDelay).ConfigureAwait(false);
            Interlocked.Exchange(ref _backScheduled, 0);
            bool due;
            lock (_lock) { due = _servicesBack && !_disposed; } // MQTT may have connected meanwhile, and that ran it
            if (due && _mqtt.IsConnected) await RunConnectAsync().ConfigureAwait(false);
        });
    }

    // A watched conversation's status changed (no body): fetch it.
    private void OnStatusChanged(string conversation) => _ = FetchStatusesAsync([conversation]);

    // What is approved for these changed: every side of their threads is asked for, which is also how a member joins it.
    private void OnHistoryApproval(IReadOnlyList<string> conversations)
    {
        var all = conversations.SelectMany(c => KeyedConversationId.TryParse(c, out var id) && _ids.KeyOf(id) is { } key ? _ids.SidesOf(key).Select(s => s.ToString()).Prepend(c) : [c]);
        _ = FetchStatusesAsync(all.ToArray());
    }

    private Task<bool> FetchStatusesAsync(string[] conversations)
        => _disposed ? Task.FromResult(false) : _statuses.FetchAsync(conversations);

    /// <summary>
    /// The stream has done what it was asked, but there is more to ask for: another thread scrolled below its archive, or
    /// holes that did not fit in the request. Call under the lock.
    /// </summary>
    private bool NextStreamDueLocked()
        => _ready && !_hidden && _streamActive && _scrollHole is null && _book is not null && (_scrolls.Count > 0 || (_book.IsPending && _book.StreamFinished));

    private async Task StreamNextAsync()
    {
        try
        {
            var (ct, gen) = Token();
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool due;
                lock (_lock) { due = gen == _gen && NextStreamDueLocked(); } // another sequence may have sent it meanwhile
                if (due) StartStream(ct);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
    }

    /// <summary>
    /// The router finished handling a live packet (<see cref="MessageRouterService.LiveHandled"/>): its relay time is the newest
    /// this device has. Only counted once the connect hole is open.
    /// </summary>
    public void OnLiveHandled(MeshDelivery live)
    {
        ArgumentNullException.ThrowIfNull(live);
        if (live.RelayTime is not { } relayTime) return;
        var at = ToMs(relayTime);
        bool moved;
        lock (_lock)
        {
            if (!_ready || _book is null) return;
            moved = _book.Heard(at);
        }
        NoteDmPacket(live.Topic, live.Payload, at);
        if (moved) MarkDirty();
    }

    // ---- Bookkeeping ----

    /// <summary>After the book changed: ends the stream when nothing is left to stream. Call under the lock; true if something changed.</summary>
    private bool AfterBookChangeLocked()
    {
        if (_book is null) return false;
        if (_book.IsPending || _scrolls.Count > 0 || !_streamActive) return false;
        _streamActive = false;
        return true;
    }

    /// <summary>
    /// Tells the router whether history is still to come (it keeps every held DM while it is; the cap applies again after).
    /// Also while the stream is interrupted (stalled, the page hidden): the holes have moved past the held DMs, so one
    /// dropped now would never be sent again.
    /// </summary>
    private void ApplyRouter()
    {
        bool want;
        lock (_lock)
        {
            want = !_refused && _book?.IsPending == true;
            if (_routerStreaming == want) return;
            _routerStreaming = want;
        }
        try { _setStreaming(want); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not tell the router about the stream"); }
    }

    /// <summary>Saves the book soon: at most once per <see cref="SaveDelay"/>, never per packet.</summary>
    private void MarkDirty()
    {
        if (_disposed || Interlocked.Exchange(ref _saveScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(SaveDelay).ConfigureAwait(false); }
            finally { Interlocked.Exchange(ref _saveScheduled, 0); }
            await SaveAsync().ConfigureAwait(false);
        });
    }

    private void SetError(string error)
    {
        bool changed;
        lock (_lock) { changed = _lastError != error; _lastError = error; }
        _logger.LogDebug("History sync: {Error}", error);
        if (changed) RaiseChanged();
        if (HistoryErrors.IsTransient(error)) ScheduleRetry();
    }

    /// <summary>One automatic retry at a time, for this connection only (a reconnect starts over anyway).</summary>
    private void ScheduleRetry()
    {
        if (_disposed || !_mqtt.IsConnected || Interlocked.Exchange(ref _retryScheduled, 1) != 0) return;
        var (ct, gen) = Token();
        var delay = RetryDelay(Interlocked.Increment(ref _retryAttempt));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                Interlocked.Exchange(ref _retryScheduled, 0);
                bool still;
                lock (_lock) { still = gen == _gen && (_lastError is not null || _setBroken); }
                if (still && _mqtt.IsConnected) await RetryAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { Interlocked.Exchange(ref _retryScheduled, 0); }
            catch (Exception ex) { Interlocked.Exchange(ref _retryScheduled, 0); Fail(ex); }
        });
    }

    private void Fail(Exception ex)
    {
        _logger.LogWarning(ex, "History sync failed");
        SetError(ex.GetType().Name);
    }

    private void RaiseChanged()
    {
        try { OnChanged?.Invoke(); }
        catch (Exception ex) { _logger.LogWarning(ex, "A history sync listener failed"); }
    }

    private long RelayNowMs() => DateTimeOffset.UtcNow.Add(_mqtt.RelayClockOffset).ToUnixTimeMilliseconds();

    private static long ToMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mqtt.OnConnectionStatusChanged -= OnConnection;
        _services.Reconnected -= OnServicesBack;
        _services.StatusChanged -= OnStatusChanged;
        _approvals.HistoryChanged -= OnHistoryApproval;
        _channels.OnChannelsChanged -= ScheduleResync;
        _conversations.OnChanged -= ScheduleResync;
        _identity.OnIdentityChanged -= ScheduleResync;
        if (_visibility is not null) _visibility.Changed -= OnVisibility;
        CancellationTokenSource? cts, stream;
        lock (_lock) { cts = _connCts; _connCts = null; stream = _streamCts; _streamCts = null; }
        cts?.Cancel();
        stream?.Cancel();
    }
}
