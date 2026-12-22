using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.RelayServices;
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
/// Services never see keys or content. Failures (unreachable, not ready, busy) are <see cref="LastError"/>, never exceptions.
/// </para>
/// </summary>
public sealed class HistorySync : IDisposable
{
    /// <summary>localStorage key of the saved <see cref="HoleBook"/> (JSON).</summary>
    public const string StorageKey = "history_sync";

    private readonly IMqttService _mqtt;
    private readonly IRelayServicesClient _services;
    private readonly Func<string, byte[], DateTime?, Task> _handle;
    private readonly RelayHistoryService? _history;
    private readonly ChannelService _channels;
    private readonly ConversationService _conversations;
    private readonly HistoryChoiceService _choices;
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
    private long _readyAtMs;                 // relay time when the connection became ready: later packets arrive live
    private string? _lastError;
    private int _gen;
    private CancellationTokenSource? _connCts;
    private Dictionary<string, SetEntry> _set = new(StringComparer.Ordinal);
    private readonly HashSet<string> _added = new(StringComparer.Ordinal);   // DMs the relay added to the set
    private IReadOnlyDictionary<string, ConversationStatus> _statuses = new Dictionary<string, ConversationStatus>();
    private readonly Dictionary<string, long> _cursorsSent = new(StringComparer.Ordinal);   // per DM, what the server last took

    private readonly SemaphoreSlim _gate = new(1, 1);   // one send sequence at a time (connect, resync, stream switches)
    private int _saveScheduled;
    private int _resyncScheduled;
    private bool _disposed;

    /// <summary>One conversation of the sync set, with the key the app knows it by.</summary>
    private sealed record SetEntry(string Id, ConversationKey Key, bool Load, long? FromMs);

    /// <summary>The newest page size asked for.</summary>
    internal const int PageLimit = 200;

    /// <param name="setStreaming">Tells the router a stream is running (<see cref="MessageRouterService.SetStreaming"/>).</param>
    /// <param name="addPageHideFlush">Registers the save on the archive's page-hide hook (<see cref="MessageArchive.AddPageHideFlush"/>).</param>
    /// <param name="visibility">Whether the page is in front; history streams only then.</param>
    /// <param name="saveHeld">
    /// Saves the DMs the router holds for a missing key (<see cref="MessageRouterService.SaveHeldAsync"/>), before every save
    /// of the book: their holes have moved past them, so the book must never be saved without them.
    /// </param>
    /// <param name="handle">Hands one stored packet (topic, payload, relay time) to the router as replayed; completes once handled (<see cref="MessageRouterService.HandleReplayedAsync"/>).</param>
    /// <param name="history">The keeper controls: its answers carry statuses, which are applied here at once.</param>
    /// <param name="flushArchive">Writes the saved messages now (<see cref="MessageArchive.FlushAsync"/>): a cursor is sent only once what it covers is on disk.</param>
    public HistorySync(IMqttService mqtt, IRelayServicesClient services, Func<string, byte[], DateTime?, Task> handle, ChannelService channels,
        ConversationService conversations, HistoryChoiceService choices,
        MeshIdentityService identity, ConversationIds ids, IStorageInterop storage, Action<bool>? setStreaming = null,
        Action<Func<Task>>? addPageHideFlush = null, IPageVisibility? visibility = null, ILogger<HistorySync>? logger = null,
        Func<Task>? saveHeld = null, RelayHistoryService? history = null, Func<Task>? flushArchive = null)
    {
        _mqtt = mqtt ?? throw new ArgumentNullException(nameof(mqtt));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _history = history;
        _channels = channels ?? throw new ArgumentNullException(nameof(channels));
        _conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        _choices = choices ?? throw new ArgumentNullException(nameof(choices));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _ids = ids ?? throw new ArgumentNullException(nameof(ids));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _setStreaming = setStreaming ?? (_ => { });
        _visibility = visibility;
        _saveHeld = saveHeld;
        _flushArchive = flushArchive;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _hidden = visibility is { IsVisible: false };

        _mqtt.OnConnectionStatusChanged += OnConnection;
        _services.Reconnected += OnServicesBack;
        _services.StatusChanged += OnStatusChanged;
        _services.AccessChanged += OnAccessChanged;
        if (_history is not null) { _history.StatusAnswered += ApplyStatus; _history.StatusStale += OnStatusStale; }
        _channels.OnChannelsChanged += ScheduleResync;
        _choices.OnChanged += ScheduleResync;
        _conversations.OnChanged += ScheduleResync;
        _identity.OnIdentityChanged += ScheduleResync;
        if (_visibility is not null) _visibility.Changed += OnVisibility;
        addPageHideFlush?.Invoke(SaveAsync);
        if (_mqtt.IsConnected) _ = RunConnectAsync();
    }

    // ---- State for the UI ----

    /// <summary>
    /// Wait before the n-th automatic retry (1-based) after a transient failure (<see cref="IsTransient"/>): 5 s, 15 s,
    /// 30 s, then every 60 s while connected. A successful set starts it over. Tests shorten it.
    /// </summary>
    internal Func<int, TimeSpan> RetryDelay { get; set; } = attempt => TimeSpan.FromSeconds(attempt switch { 1 => 5, 2 => 15, 3 => 30, _ => 60 });

    private int _retryAttempt;   // automatic retries since the last successful set
    private int _retryScheduled; // 1 while one is waiting

    /// <summary>
    /// A failure that may clear by itself (a lost or late answer, a busy or stalled relay): retried automatically.
    /// Anything else (a refused or unknown request, no relay epoch, a bug) would only fail the same way again, so it
    /// waits for the next connect or <see cref="RetryAsync"/>.
    /// </summary>
    internal static bool IsTransient(string error) => error is "not-connected" or ServicesErrors.Busy or ServicesErrors.NotReady;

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
    public event Action? StatusesChanged;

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
    public IReadOnlyDictionary<string, ConversationStatus> Statuses { get { lock (_lock) { return _statuses; } } }

    /// <summary>The relay's last word on a conversation, or null.</summary>
    public ConversationStatus? GetStatus(ConversationKey key)
        => ConversationIdFor(key)?.ToString() is { } id && Statuses.TryGetValue(id, out var s) ? s : null;

    /// <summary>True while a hole of this conversation is still to be filled (the thread shows "Loading earlier messages…").</summary>
    public bool HasHole(ConversationKey key) => ConversationIdFor(key)?.ToString() is { } id && HasHole(id);

    /// <summary>True while a hole of this conversation (its id in text form) is still to be filled.</summary>
    public bool HasHole(string conversationId)
    {
        lock (_lock) { return _book?.HasHole(conversationId) == true; }
    }

    /// <summary>
    /// The id Services know a conversation by (<see cref="KeyedConversationId"/>: a channel's name, hash and key id, or the DM's
    /// two public keys), or null when it has none: a DM whose other key is not known yet.
    /// </summary>
    public KeyedConversationId? ConversationIdFor(ConversationKey key) => _ids.For(key);

    // ---- Commands ----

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
            try { if (gen == _gen) await SendStreamAsync(ct).ConfigureAwait(false); }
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
        var id = ConversationIdFor(conversation)?.ToString();
        if (id is null) return false;
        try
        {
            var (ct, gen) = Token();
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (gen != _gen) return false;
                lock (_lock)
                {
                    if (!_ready || !_set.TryGetValue(id, out var e) || !e.Load) return false;
                    _scrolls.RemoveAll(s => s.Conversation == id);
                    _scrolls.Add(new ArchiveScroll(id, relayMs));
                }
                await SendStreamAsync(ct).ConfigureAwait(false);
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
        (string Conversation, long UpToMs)[] cursors;
        lock (_lock)
        {
            if (_book is null) return;
            json = _book.ToJson(allMissing: _savedMessagesLost);
            cursors = CursorsDueLocked();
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
    /// What the book says this device has of each stored DM, for the DMs whose value is known and above what the server last
    /// took. Channels never get one. Call under the lock.
    /// </summary>
    private (string Conversation, long UpToMs)[] CursorsDueLocked()
    {
        var book = _book!;
        return _statuses.Values
            .Where(s => s.Stored && KeyedConversationId.TryParse(s.Conversation, out var id) && id.IsDirect)
            .Select(s => (s.Conversation, UpToMs: book.HaveUpTo(s.Conversation)))
            .Where(c => c.UpToMs is { } up && (!_cursorsSent.TryGetValue(c.Conversation, out var sent) || up > sent))
            .Select(c => (c.Conversation, c.UpToMs!.Value))
            .ToArray();
    }

    /// <summary>
    /// Posts the cursors, <see cref="ServicesLimits.MaxConversations"/> to a call. Not after the archive lost messages in this
    /// page load. A failed call is not retried: the next save sends it again.
    /// </summary>
    private async Task SendCursorsAsync((string Conversation, long UpToMs)[] cursors)
    {
        foreach (var part in cursors.Chunk(ServicesLimits.MaxConversations))
        {
            lock (_lock) { if (_savedMessagesLost) return; }
            try
            {
                var r = await _services.SendAsync(HttpMethod.Post, ServicesRoutes.HistoryCursors,
                    new HistoryCursorsRequest(part.Select(c => new HistoryCursor(c.Conversation, c.UpToMs)).ToArray())).ConfigureAwait(false);
                if (!r.Ok) continue;
                lock (_lock) { foreach (var c in part) _cursorsSent[c.Conversation] = c.UpToMs; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not send the history cursors");
            }
        }
    }

    // ---- Connection ----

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
            _lastError = null;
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
            Interlocked.Exchange(ref _retryAttempt, 0);
            AbsorbStatuses(answer.Statuses);
            var epoch = answer.EpochMs;

            var loaded = entries.Where(e => e.Load).Select(e => e.Id).ToList();
            var keys = entries.ToDictionary(e => e.Id, e => e.Key, StringComparer.Ordinal);
            var added = new List<string>();
            // The relay adds every stored DM of a proven identity that we did not name: a first DM from someone new.
            foreach (var st in answer.Statuses ?? [])
            {
                if (!KeyedConversationId.TryParse(st.Conversation, out var cid) || _ids.PeerNodeOf(cid) is not { } peerNode) continue;
                var id = cid.ToString();
                if (keys.ContainsKey(id)) continue;
                keys[id] = ConversationKey.ForDirect(peerNode);
                if (!_choices.Loads(keys[id])) continue; // its switch was turned off here (its thread was deleted since)
                loaded.Add(id);
                added.Add(id);
            }

            ConnectResult result;
            var now = RelayNowMs();
            bool wasStreaming;
            lock (_lock)
            {
                wasStreaming = _streamActive; // only when this connection was set up again (Retry): the relay still streams
                result = _book!.Connect(epoch, loaded, now, id => _choices.FromMs(keys[id]));
                _set = entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
                _added.Clear();
                foreach (var a in added) _added.Add(a);
                _ready = true;
                _readyAtMs = now;
                AfterBookChangeLocked();
            }
            // What joins now (everything on a first run) gets its older history already read. Not a DM the relay named on a
            // later connect: that is a first message from someone new, and unread.
            if (result.ReadMarkerMs is { } marker)
                foreach (var id in result.Joined)
                    if ((result.FirstRun || !added.Contains(id)) && keys.TryGetValue(id, out var key)) SetReadMarker(key, marker);
            MarkDirty();
            ApplyRouter();
            RaiseChanged();
            await SendStreamAsync(ct, stopRunning: wasStreaming).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        ScheduleResync(); // anything that changed while the set was in flight
    }

    /// <summary>Loads what the first connect needs (channels, switches, our identity, the saved state) and makes the book.</summary>
    private async Task PrepareAsync(CancellationToken ct)
    {
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        await _choices.EnsureLoadedAsync().ConfigureAwait(false);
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
            if (seen.Add(text)) list.Add(new SetEntry(text, key, _choices.Loads(key), _choices.FromMs(key)));
        }

        foreach (var c in _channels.Channels)
        {
            // a channel with no encryption never goes to History; an invalid name has no id
            if (_ids.Channel(c) is { IsKeyless: false } id) Add(ConversationKey.ForChannel(c.Name), id);
        }
        // The summaries list DM threads by most recent message. A DM whose other key is not known has no id: nothing is asked for it.
        foreach (var s in _conversations.GetConversations())
        {
            if (s.Key.DirectNode is { } peer && _ids.Direct(peer) is { } id) Add(s.Key, id);
        }
        return list.Take(ServicesLimits.MaxConversations).ToList();
    }

    /// <summary>The answer of <c>/history/sync</c>, or its failure as an <see cref="SyncAnswer.Error"/>.</summary>
    private sealed record SyncAnswer(string? Error, HistoryStatus[]? Statuses = null, long EpochMs = 0);

    private async Task<SyncAnswer> SyncAsync(IEnumerable<SetEntry> entries, CancellationToken ct)
    {
        var ids = entries.Select(e => e.Id).ToArray();
        var r = await _services.SendAsync<HistorySyncResponse>(HttpMethod.Post, ServicesRoutes.HistorySync, new HistorySyncRequest(ProofsOf(ids)), ct).ConfigureAwait(false);
        if (r.Value is not { } v) return new SyncAnswer(RelayHistoryService.ErrorOf(r.Status, r.Code));
        // The hub tells which of these change: sent again after every reconnect by the client.
        var watched = ids.Concat(v.Statuses.Select(s => s.Conversation)).Distinct(StringComparer.Ordinal).ToArray();
        _ = _services.WatchAsync(ProofsOf(watched), CancellationToken.None);
        return new SyncAnswer(null, v.Statuses, v.EpochMs);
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
    /// A channel or DM was added, removed or re-keyed, or its switch changed: sends the new set, then joins and leaves in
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
            if (SameSet(old, next)) return;

            var answer = await SyncAsync(entries, ct).ConfigureAwait(false);
            if (gen != _gen) return;
            if (answer.Error is not null)
            {
                lock (_lock) { _setBroken = true; }
                SetError(answer.Error);
                return;
            }
            Interlocked.Exchange(ref _retryAttempt, 0);
            AbsorbStatuses(answer.Statuses);
            // Services started over (a new epoch): everything is connected again from the book's point of view.
            if (_book is { } known && known.EpochMs is { } before && before != answer.EpochMs) { _ = RunConnectAsync(); return; }

            var joined = new List<(SetEntry Entry, long ReadMarkerMs)>();
            var holesChanged = false;
            bool wasStreaming;
            lock (_lock)
            {
                wasStreaming = _streamActive; // the relay streams on whatever the set says, until told otherwise
                var book = _book!;
                var now = RelayNowMs();
                foreach (var (id, o) in old)
                {
                    var stays = next.TryGetValue(id, out var n) && n.Load;
                    if (o.Load && !stays && book.Leave(id)) holesChanged = true;
                }
                foreach (var (id, n) in next)
                {
                    old.TryGetValue(id, out var o);
                    if (!n.Load) { if (_added.Remove(id) && book.Leave(id)) holesChanged = true; continue; }
                    if (o is { Load: true }) continue;
                    if (_added.Remove(id)) continue; // the relay had added it already: its hole is there
                    // A start that falls after we were already connected needs no hole: everything after it arrives live.
                    var join = book.Join(id, n.FromMs, n.FromMs is { } f && f >= _readyAtMs ? f : now);
                    if (join.HoleId is not null) holesChanged = true;
                    joined.Add((n, join.ReadMarkerMs));
                }
                _set = next;
                // Scrolling further back in a conversation that left ends with it.
                if (_scrolls.RemoveAll(s => !next.TryGetValue(s.Conversation, out var e) || !e.Load) > 0) { _scrollHole = null; holesChanged = true; }
                AfterBookChangeLocked();
            }
            foreach (var (entry, marker) in joined) SetReadMarker(entry.Key, marker);
            MarkDirty();
            RaiseChanged();
            ApplyRouter();
            if (holesChanged) await SendStreamAsync(ct, stopRunning: wasStreaming).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static bool SameSet(Dictionary<string, SetEntry> a, Dictionary<string, SetEntry> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var o) && o.Load == p.Value.Load && o.FromMs == p.Value.FromMs);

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
    /// Asks the relay for the book's holes in priority order, replacing any stream running (call under the gate). An
    /// empty list is sent only to stop a stream that is running (<paramref name="stopRunning"/>: one that the caller's own
    /// change has already ended here). Nothing is sent while the page is hidden.
    /// </summary>
    private async Task SendStreamAsync(CancellationToken ct, bool stopRunning = false)
    {
        StreamRequest request;
        lock (_lock)
        {
            if (_book is null || !_ready) return;
            if (_hidden) return;
            _scrolls.RemoveAll(s => s.BelowMs <= 1 || !_set.TryGetValue(s.Conversation, out var e) || !e.Load);
            _book.CloseStaleTops(RelayNowMs());
            var scroll = _scrolls.Count > 0 ? _scrolls[^1] : null;
            request = _book.BuildStream(scroll);
            if (request.Holes.Length == 0 && !_streamActive && !stopRunning) { AfterBookChangeLocked(); return; }
            _streamActive = request.Holes.Length > 0;
            if (_streamActive) { _lastError = null; _refused = false; } // whatever failed before, it is being tried again
            _scrollHole = scroll is not null && request.Holes.Length > 0 && _book.Holes.All(h => h.Id != request.Holes[0].Id) ? request.Holes[0].Id : null;
        }
        ApplyRouter();
        RaiseChanged();
        StartStream(request, ct);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    // Replaces the stream running (its loop is cancelled) with one that reads these holes, in order.
    private void StartStream(StreamRequest request, CancellationToken connectionToken)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cts;
        lock (_lock)
        {
            previous = _streamCts;
            cts = _streamCts = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        }
        previous?.Cancel();
        if (request.Holes.Length == 0) return;
        _ = Task.Run(() => RunStreamAsync(request, cts));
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
                if (!await ReadHoleAsync(request.StreamId, spec, ct).ConfigureAwait(false)) { finished = false; break; }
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
    /// One hole: pages of <see cref="PageLimit"/>, the next one asked only after the last was handled, with
    /// <c>Before</c> = the page's <c>NextBeforeMs</c>: where History says the next page starts (the oldest relay time it gave, minus 1).
    /// After each page the hole's
    /// top moves there, so a closed page resumes below it. False when it stopped on a failure (set as <see cref="LastError"/>).
    /// </summary>
    private async Task<bool> ReadHoleAsync(string stream, HoleSpec spec, CancellationToken ct)
    {
        var tag = HoleTag.Format(stream, spec.Id);
        var before = spec.Before;
        var started = false;
        long asOf = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_hidden) return false;
            PageConversation[] conversations;
            lock (_lock)
            {
                conversations = spec.Conversations
                    .Select(c => new PageConversation(c, _set.TryGetValue(c, out var e) ? e.FromMs : null, _ids.ProofOf(c)?.Proof))
                    .ToArray();
            }
            var r = await _services.SendAsync<HistoryPageResponse>(HttpMethod.Post, ServicesRoutes.HistoryPage,
                new HistoryPageRequest(conversations, spec.After, before, PageLimit), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (r.Value is not { } page)
            {
                var error = RelayHistoryService.ErrorOf(r.Status, r.Code);
                lock (_lock) { _streamActive = false; _scrollHole = null; _refused = !IsTransient(error); }
                ApplyRouter();
                SetError(error);
                return false;
            }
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
                try { await _handle(packet.Topic, packet.Payload, at).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "A stored packet could not be handled"); }
                if (PacketHandled(tag, spec.Id, packet.RelayTimeMs)) return true; // the hole closed on its own
            }
            if (!page.More)
            {
                CloseHole(stream, spec.Id, asOf);
                return true;
            }
            // The loop always ends: a start that does not go down (or none, from a Services that does not say) would ask the same page again.
            if (page.NextBeforeMs is not { } next || next >= (before ?? long.MaxValue)) return true;
            if (PacketHandled(tag, spec.Id, next + 1)) return true; // the hole's top is (From, next], so it closed on its own
            before = next;
            if (before <= spec.After) { CloseHole(stream, spec.Id, asOf); return true; }
        }
    }

    // The first page tells History's clock: it fixes an open top. False when the hole turned out empty.
    private bool StartHole(string stream, HoleSpec spec, long asOfMs)
    {
        lock (_lock)
        {
            if (_book is null) return false;
            if (_scrollHole == spec.Id) return true; // the archive scroll lives outside the book
            _book.OnMarker(new StreamMarker(stream, spec.Id, asOfMs));
            return _book.Holes.Any(h => h.Id == spec.Id);
        }
    }

    /// <summary>A stored packet was handled: its hole's top moves below it. True when the hole is closed now.</summary>
    private bool PacketHandled(string tag, string holeId, long relayMs)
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
            outcome = _book.OnPacketHandled(tag, relayMs);
            if (outcome == PacketOutcome.Ignored) return false;
            if (outcome == PacketOutcome.HoleClosed) AfterBookChangeLocked();
        }
        MarkDirty();
        if (outcome != PacketOutcome.HoleClosed) return false;
        Interlocked.Exchange(ref _retryAttempt, 0);
        ApplyRouter();
        RaiseChanged();
        return true;
    }

    // The hole was read to its end. Never closes a hole above what History knows (asOfMs): that part may be incomplete.
    private void CloseHole(string stream, string holeId, long asOfMs)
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
                else closed = _book.OnMarker(new StreamMarker(stream, holeId, Done: true)) == MarkerOutcome.HoleClosed;
            }
            if (closed) AfterBookChangeLocked();
        }
        if (closed) Interlocked.Exchange(ref _retryAttempt, 0);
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
                try { if (gen == _gen) await ApplyVisibilityAsync(ct).ConfigureAwait(false); }
                finally { _gate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Fail(ex); }
        });
    }

    private async Task ApplyVisibilityAsync(CancellationToken ct)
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
        if (resume) await SendStreamAsync(ct).ConfigureAwait(false);
    }

    // ---- Inbound: markers, statuses, live packets ----

    private void OnServicesBack()
    {
        if (_disposed || !_services.IsAvailable || !_mqtt.IsConnected) return;
        _ = RunConnectAsync(); // Services restarted or came back while MQTT stayed up
    }

    // A watched conversation's status changed (no body): fetch it.
    private void OnStatusChanged(string conversation) => _ = FetchStatusesAsync([conversation]);

    private void OnStatusStale(string conversation)
    {
        if (conversation != "*") { _ = FetchStatusesAsync([conversation]); return; }
        OnAccessChanged();
    }

    // Trust changed: a status's Request and Mine are per key, so every watched status is fetched again.
    private void OnAccessChanged() => _ = RefreshStatusesAsync();

    /// <summary>Fetches every known status again, and <paramref name="first"/>'s even when it is not in the set yet. False when Services gave no answer.</summary>
    public Task<bool> RefreshStatusesAsync(string? first = null)
    {
        string[] ids;
        lock (_lock) { ids = (first is null ? [] : new[] { first }).Concat(_set.Keys).Concat(_statuses.Keys).Distinct(StringComparer.Ordinal).Take(ServicesLimits.MaxConversations).ToArray(); }
        return ids.Length > 0 ? FetchStatusesAsync(ids) : Task.FromResult(true);
    }

    private async Task<bool> FetchStatusesAsync(string[] conversations)
    {
        if (_disposed) return false;
        try
        {
            var r = await _services.SendAsync<HistoryStatusResponse>(HttpMethod.Post, ServicesRoutes.HistoryStatus, new HistoryStatusRequest(ProofsOf(conversations))).ConfigureAwait(false);
            if (r.Value is not { } v) return false;
            foreach (var st in v.Statuses) ApplyStatus(st);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Fetching statuses failed"); return false; }
    }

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
                if (due) await SendStreamAsync(ct).ConfigureAwait(false);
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
    public void OnLiveHandled(DateTime relayTime)
    {
        bool moved;
        lock (_lock)
        {
            if (!_ready || _book is null) return;
            moved = _book.Heard(ToMs(relayTime));
        }
        if (moved) MarkDirty();
    }

    private void ApplyStatus(HistoryStatus status)
    {
        var converted = ToStatus(status);
        lock (_lock)
        {
            var copy = new Dictionary<string, ConversationStatus>(_statuses, StringComparer.Ordinal) { [converted.Conversation] = converted };
            _statuses = copy;
        }
        StatusesChanged?.Invoke();
    }

    private void AbsorbStatuses(HistoryStatus[]? statuses)
    {
        if (statuses is null) return;
        lock (_lock)
        {
            _cursorsSent.Clear(); // a sync answered: the store may have started over, so every cursor goes again
            _statuses = statuses.Select(ToStatus).GroupBy(s => s.Conversation).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        }
        StatusesChanged?.Invoke();
    }

    private static ConversationStatus ToStatus(HistoryStatus s) => new(s.Conversation, s.Stored, s.Kept, s.Mine, s.Request);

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
        if (IsTransient(error)) ScheduleRetry();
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
                lock (_lock) { still = gen == _gen && _lastError is not null; }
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
        _services.AccessChanged -= OnAccessChanged;
        if (_history is not null) { _history.StatusAnswered -= ApplyStatus; _history.StatusStale -= OnStatusStale; }
        _channels.OnChannelsChanged -= ScheduleResync;
        _choices.OnChanged -= ScheduleResync;
        _conversations.OnChanged -= ScheduleResync;
        _identity.OnIdentityChanged -= ScheduleResync;
        if (_visibility is not null) _visibility.Changed -= OnVisibility;
        CancellationTokenSource? cts, stream;
        lock (_lock) { cts = _connCts; _connCts = null; stream = _streamCts; _streamCts = null; }
        cts?.Cancel();
        stream?.Cancel();
    }
}
