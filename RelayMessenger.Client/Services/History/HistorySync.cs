using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services.History;

/// <summary>
/// History sync (docs/history-sync-plan.md): wraps a <see cref="HoleBook"/>, the device's list of time ranges it has not
/// received yet, and talks to the relay about them. On every connect it sends the sync set (<c>history.set</c>), opens the
/// connect hole and asks for the holes newest first (<c>history.stream</c>); the packets themselves arrive through
/// <see cref="IMqttService.RawMessageReceived"/> and the router like any other packet, and are never republished.
/// <para>
/// The relay never sees keys or content. Everything it is told is in the clear on the wire anyway: conversation ids and
/// relay times. Failures (an old relay that does not know the ops, a timeout) are <see cref="LastError"/>, never exceptions.
/// </para>
/// <para>
/// One seam is still open: the hole's top may move only past packets the router has <i>handled</i>. The router calls
/// <see cref="MeshDelivery.MarkHandledAsync"/>, which the service cannot observe from outside, so whoever wires it calls
/// <see cref="OnReplayHandled"/> at that moment (see its remarks).
/// </para>
/// </summary>
public sealed class HistorySync : IDisposable
{
    /// <summary>localStorage key of the saved <see cref="HoleBook"/> (JSON).</summary>
    public const string StorageKey = "history_sync";

    private readonly IMqttService _mqtt;
    private readonly ChannelService _channels;
    private readonly ConversationService _conversations;
    private readonly HistoryChoiceService _choices;
    private readonly MeshIdentityService _identity;
    private readonly IStorageInterop _storage;
    private readonly Action<bool> _setStreaming;
    private readonly Func<Task>? _saveHeld;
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
    private string? _streamRequestId;
    private long _readyAtMs;                 // relay time when the connection became ready: later packets arrive live
    private string? _lastError;
    private int _gen;
    private CancellationTokenSource? _connCts;
    private Dictionary<string, SetEntry> _set = new(StringComparer.Ordinal);
    private readonly HashSet<string> _added = new(StringComparer.Ordinal);   // DMs the relay added to the set
    private IReadOnlyDictionary<string, ConversationStatus> _statuses = new Dictionary<string, ConversationStatus>();

    private readonly SemaphoreSlim _gate = new(1, 1);   // one send sequence at a time (connect, resync, stream switches)
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RelayResponse>> _pending = new();
    private int _nextId;
    private int _saveScheduled;
    private int _resyncScheduled;
    private bool _disposed;

    /// <summary>One conversation of the sync set, with the key the app knows it by.</summary>
    private sealed record SetEntry(string Id, ConversationKey Key, bool Load, long? FromMs);

    /// <param name="setStreaming">Tells the router a stream is running (<see cref="MessageRouterService.SetStreaming"/>).</param>
    /// <param name="addPageHideFlush">Registers the save on the archive's page-hide hook (<see cref="MessageArchive.AddPageHideFlush"/>).</param>
    /// <param name="visibility">Whether the page is in front; history streams only then.</param>
    /// <param name="saveHeld">
    /// Saves the DMs the router holds for a missing key (<see cref="MessageRouterService.SaveHeldAsync"/>), before every save
    /// of the book: their holes have moved past them, so the book must never be saved without them.
    /// </param>
    public HistorySync(IMqttService mqtt, ChannelService channels, ConversationService conversations, HistoryChoiceService choices,
        MeshIdentityService identity, IStorageInterop storage, Action<bool>? setStreaming = null,
        Action<Func<Task>>? addPageHideFlush = null, IPageVisibility? visibility = null, ILogger<HistorySync>? logger = null,
        Func<Task>? saveHeld = null)
    {
        _mqtt = mqtt ?? throw new ArgumentNullException(nameof(mqtt));
        _channels = channels ?? throw new ArgumentNullException(nameof(channels));
        _conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        _choices = choices ?? throw new ArgumentNullException(nameof(choices));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _setStreaming = setStreaming ?? (_ => { });
        _visibility = visibility;
        _saveHeld = saveHeld;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _hidden = visibility is { IsVisible: false };

        _mqtt.OnConnectionStatusChanged += OnConnection;
        _mqtt.RelayResponseReceived += OnResponse;
        _mqtt.RawMessageReceived += OnMeshPacket;
        _mqtt.ReplayHandled += OnReplayHandled; // a handled stream packet moves its hole's top
        _channels.OnChannelsChanged += ScheduleResync;
        _choices.OnChanged += ScheduleResync;
        _conversations.OnChanged += ScheduleResync;
        _identity.OnIdentityChanged += ScheduleResync;
        if (_visibility is not null) _visibility.Changed += OnVisibility;
        addPageHideFlush?.Invoke(SaveAsync);
        if (_mqtt.IsConnected) _ = RunConnectAsync();
    }

    // ---- State for the UI ----

    /// <summary>How long to wait for the relay's answer to a request. Tests shorten it.</summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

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
    internal static bool IsTransient(string error) => error is "timeout" or "not-connected" or RelayErrors.Busy or StreamEnds.Stalled;

    /// <summary>The longest a change waits before it is saved (a burst becomes one write). Tests shorten it.</summary>
    internal TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a change to the set waits before it is sent (a burst becomes one update). Tests shorten it.</summary>
    internal TimeSpan ResyncDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Raised when <see cref="IsStreaming"/>, <see cref="LastError"/> or which conversations have a hole changed. Not
    /// raised per packet; views throttle it anyway.
    /// </summary>
    public event Action? OnChanged;

    /// <summary>Raised when <see cref="Statuses"/> changed (an answer to <c>history.set</c>, or a <c>history.status</c> push).</summary>
    public event Action? StatusesChanged;

    /// <summary>A stream of history holes is running (false while the page is hidden, before the first answer and once every hole is done).</summary>
    public bool IsStreaming { get { lock (_lock) { return _streamActive; } } }

    /// <summary>
    /// History may still be missing: the relay has not answered our set yet, or holes are left. False only once the device
    /// is known to be up to date.
    /// </summary>
    public bool IsPending { get { lock (_lock) { return !_ready || _streamActive || _scrolls.Count > 0 || _book?.IsPending == true; } } }

    /// <summary>
    /// Why history is not syncing: a <see cref="RelayErrors"/> value, <c>timeout</c>, <c>not-connected</c>,
    /// <c>no-relay-epoch</c>, or a stream end (<c>stalled</c>, <c>bad-request</c>); null when all is well.
    /// <see cref="RetryAsync"/> clears it and tries again.
    /// </summary>
    public string? LastError { get { lock (_lock) { return _lastError; } } }

    /// <summary>
    /// What the relay last said about each conversation of the set (keyed by the conversation id's text form): from the
    /// answer to <c>history.set</c>, then its <c>history.status</c> pushes.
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
    /// <paramref name="relayMs"/> first, before every other hole (a new <c>history.stream</c>; the relay switches at its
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

    /// <summary>Saves the hole book now (the archive's page-hide hook calls this). Never throws.</summary>
    public async Task SaveAsync()
    {
        string json;
        lock (_lock)
        {
            if (_book is null) return;
            json = _book.ToJson(allMissing: _savedMessagesLost);
        }
        try
        {
            // After the book was read and before it is written, so what is saved never lacks a DM the holes have passed. If
            // this fails the book is not saved either: the next load streams a little more again.
            if (_saveHeld is not null) await _saveHeld().ConfigureAwait(false);
            await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not save the history sync state");
        }
    }

    /// <summary>
    /// The router has handled a streamed packet: its hole's top moves to just below it (and the hole closes when that
    /// reaches the bottom). Call it at the moment <see cref="MeshDelivery.MarkHandledAsync"/> runs for a replayed
    /// delivery, once per delivery. Deliveries of an older stream, live ones and ones without relay time change nothing.
    /// </summary>
    public void OnReplayHandled(MeshDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        if (!delivery.Replayed || delivery.RelayTime is not { } at) return;
        PacketOutcome outcome;
        var next = false;
        lock (_lock)
        {
            if (_book is null) return;
            if (_scrollHole is not null && _scrolls.Count > 0 && _book.CurrentStreamId is { } current
                && delivery.Hole == HoleTag.Format(current, _scrollHole))
            {
                _scrolls[^1] = _scrolls[^1] with { BelowMs = Math.Min(_scrolls[^1].BelowMs, ToMs(at)) };
                return;
            }
            outcome = _book.OnPacketHandled(delivery.Hole, ToMs(at));
            if (outcome == PacketOutcome.Ignored) return;
            if (outcome == PacketOutcome.HoleClosed) { AfterBookChangeLocked(); next = NextStreamDueLocked(); }
        }
        MarkDirty();
        if (outcome != PacketOutcome.HoleClosed) return;
        ApplyRouter();
        RaiseChanged();
        if (next) _ = StreamNextAsync();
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
            _streamRequestId = null;
        }
        old?.Cancel();
        foreach (var waiting in _pending.Values) waiting.TrySetResult(new RelayResponse { Op = "", Error = "not-connected" });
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
            var me = await PrepareAsync(ct).ConfigureAwait(false);
            if (gen != _gen) return;

            var entries = BuildSet(me);
            var answer = await RequestAsync(SetRequest(entries), ct).ConfigureAwait(false);
            if (gen != _gen) return;
            if (answer.Error is not null) { SetError(answer.Error); return; }
            Interlocked.Exchange(ref _retryAttempt, 0);
            AbsorbStatuses(answer.Statuses);
            if (_mqtt.RelayEpochMs is not { } epoch) { SetError("no-relay-epoch"); return; }

            var loaded = entries.Where(e => e.Load).Select(e => e.Id).ToList();
            var keys = entries.ToDictionary(e => e.Id, e => e.Key, StringComparer.Ordinal);
            var added = new List<string>();
            // The relay adds every stored DM of a proven identity that we did not name: a first DM from someone new.
            foreach (var st in answer.Statuses ?? [])
            {
                if (!ConversationId.TryParse(st.Conversation, out var cid) || !cid.IsDirect || !cid.Includes(me.NodeNum)) continue;
                var id = cid.ToString();
                if (keys.ContainsKey(id)) continue;
                keys[id] = ConversationKey.ForDirect(cid.NodeA == me.NodeNum ? cid.NodeB : cid.NodeA);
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
    private async Task<MeshIdentity> PrepareAsync(CancellationToken ct)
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
        return me;
    }

    // ---- The sync set ----

    private List<SetEntry> BuildSet(MeshIdentity me)
    {
        var list = new List<SetEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(ConversationKey key, ConversationId id)
        {
            var text = id.ToString();
            if (seen.Add(text)) list.Add(new SetEntry(text, key, _choices.Loads(key), _choices.FromMs(key)));
        }

        foreach (var c in _channels.Channels)
        {
            try { Add(ConversationKey.ForChannel(c.Name), ConversationId.Channel(c.Name, c.Hash)); }
            catch (ArgumentException) { /* an invalid name: the relay has no id for it */ }
        }
        // The summaries list DM threads by most recent message.
        foreach (var s in _conversations.GetConversations())
        {
            if (s.Key.DirectNode is not { } peer) continue;
            try { Add(s.Key, ConversationId.Direct(me.NodeNum, peer)); }
            catch (ArgumentException) { /* a chat with ourselves, or not a node number */ }
        }
        return list.Take(RelayProtocol.MaxSyncConversations).ToList();
    }

    private static RelayRequest SetRequest(IEnumerable<SetEntry> entries)
        => new() { Op = RelayOps.SyncSet, Sync = entries.Select(e => new SyncConversation(e.Id, e.Load, e.FromMs)).ToArray() };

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

            var entries = BuildSet(me);
            var next = entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
            if (SameSet(old, next)) return;

            var answer = await RequestAsync(SetRequest(entries), ct).ConfigureAwait(false);
            if (gen != _gen) return;
            if (answer.Error is not null)
            {
                lock (_lock) { _setBroken = true; }
                SetError(answer.Error);
                return;
            }
            Interlocked.Exchange(ref _retryAttempt, 0);
            AbsorbStatuses(answer.Statuses);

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
        string requestId;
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
            requestId = "s" + Interlocked.Increment(ref _nextId);
            _streamRequestId = requestId;
        }
        ApplyRouter();
        RaiseChanged();
        await SendStreamRequestAsync(requestId, request, ct).ConfigureAwait(false);
    }

    private async Task SendStreamRequestAsync(string requestId, StreamRequest request, CancellationToken ct)
    {
        try
        {
            await _mqtt.SendRelayRequestAsync(new RelayRequest
            {
                Op = RelayOps.Stream, Id = requestId, Stream = request.StreamId, Holes = request.Holes,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "history.stream not sent");
            lock (_lock) { _streamActive = false; _scrollHole = null; }
            SetError("not-connected");
        }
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
        StreamRequest? stop = null;
        string? stopId = null;
        var resume = false;
        lock (_lock)
        {
            if (_book is null || !_ready) return;
            if (_hidden)
            {
                if (!_streamActive) return;
                // The book keeps its holes; only the stream stops.
                stop = _book.Stop();
                _streamActive = false;
                _scrollHole = null;
                stopId = _streamRequestId = "s" + Interlocked.Increment(ref _nextId);
            }
            else resume = (_book.IsPending || _scrolls.Count > 0) && !_streamActive;
        }
        if (stop is not null) { RaiseChanged(); await SendStreamRequestAsync(stopId!, stop, ct).ConfigureAwait(false); return; }
        if (resume) await SendStreamAsync(ct).ConfigureAwait(false);
    }

    // ---- Inbound: markers, statuses, live packets ----

    private void OnResponse(RelayResponse response)
    {
        if (_disposed) return;
        // A conversation's status arrives as a history.status push, or in the answer to a lease, keep or access request
        // (answers to RelayHistoryService's requests: the keeper buttons flip without waiting for a push).
        if (response is { Error: null, Status: { } status }) ApplyStatus(status);
        if (response.Id is { } id)
        {
            if (_pending.TryGetValue(id, out var tcs)) { tcs.TrySetResult(response); return; }
            // The relay refused the stream request itself (an old relay answers unknown-op).
            if (response.Error is { } error)
            {
                lock (_lock)
                {
                    if (id != _streamRequestId) return;
                    _streamActive = false;
                    _scrollHole = null;
                    _refused = !IsTransient(error);
                }
                ApplyRouter();
                SetError(error);
            }
            return;
        }
        if (response is { Op: RelayOps.Stream, Marker: { } marker }) { OnMarker(marker); return; }
    }

    private void OnMarker(StreamMarker marker)
    {
        var changed = false;
        var next = false;
        string? failed = null;
        MarkerOutcome outcome;
        lock (_lock)
        {
            if (_book is null) return;
            // The archive scroll hole lives outside the book: only its end matters here.
            if (marker.Done && marker.Hole is not null && marker.Hole == _scrollHole && marker.Stream == _book.CurrentStreamId)
            {
                _scrollHole = null;
                if (_scrolls.Count > 0) _scrolls.RemoveAt(_scrolls.Count - 1); // the newest ask is the one streamed
                changed = true;
            }
            outcome = _book.OnMarker(marker);
            if (outcome == MarkerOutcome.Ignored && !changed) return;
            if (outcome == MarkerOutcome.StreamEnded)
            {
                _streamActive = false;
                _scrollHole = null;
                changed = true;
                if (marker.Ended is StreamEnds.Stalled or StreamEnds.BadRequest)
                {
                    failed = marker.Ended;
                    _refused = !IsTransient(failed);
                }
            }
            changed |= AfterBookChangeLocked();
            if (outcome == MarkerOutcome.HoleClosed) changed = true;
            next = NextStreamDueLocked();
        }
        if (outcome == MarkerOutcome.HoleClosed) Interlocked.Exchange(ref _retryAttempt, 0); // it works again: the next failure waits 5 s
        MarkDirty();
        ApplyRouter();
        if (changed) RaiseChanged();
        if (failed is not null) SetError(failed); // retried by itself when it may clear
        else if (next) _ = StreamNextAsync();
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

    /// <summary>A live packet: its relay time is the newest we have heard. Only counted once the connect hole is open.</summary>
    private void OnMeshPacket(MeshDelivery d)
    {
        if (d.Replayed || d.RelayTime is not { } at) return;
        bool moved;
        lock (_lock)
        {
            if (!_ready || _book is null) return;
            moved = _book.Heard(ToMs(at));
        }
        if (moved) MarkDirty();
    }

    private void ApplyStatus(ConversationStatus status)
    {
        lock (_lock)
        {
            var copy = new Dictionary<string, ConversationStatus>(_statuses, StringComparer.Ordinal) { [status.Conversation] = status };
            _statuses = copy;
        }
        StatusesChanged?.Invoke();
    }

    private void AbsorbStatuses(ConversationStatus[]? statuses)
    {
        if (statuses is null) return;
        lock (_lock) { _statuses = statuses.GroupBy(s => s.Conversation).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal); }
        StatusesChanged?.Invoke();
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

    /// <summary>Sends a request and waits for its answer. Never throws except when cancelled: a failure is an answer with an error.</summary>
    private async Task<RelayResponse> RequestAsync(RelayRequest request, CancellationToken ct)
    {
        var id = "s" + Interlocked.Increment(ref _nextId);
        request = request with { Id = id };
        var tcs = new TaskCompletionSource<RelayResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            try { await _mqtt.SendRelayRequestAsync(request, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Relay request {Op} not sent", request.Op);
                return new RelayResponse { Op = request.Op, Id = id, Error = "not-connected" };
            }
            try { return await tcs.Task.WaitAsync(RequestTimeout, ct).ConfigureAwait(false); }
            catch (TimeoutException) { return new RelayResponse { Op = request.Op, Id = id, Error = "timeout" }; }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mqtt.OnConnectionStatusChanged -= OnConnection;
        _mqtt.RelayResponseReceived -= OnResponse;
        _mqtt.RawMessageReceived -= OnMeshPacket;
        _mqtt.ReplayHandled -= OnReplayHandled;
        _channels.OnChannelsChanged -= ScheduleResync;
        _choices.OnChanged -= ScheduleResync;
        _conversations.OnChanged -= ScheduleResync;
        _identity.OnIdentityChanged -= ScheduleResync;
        if (_visibility is not null) _visibility.Changed -= OnVisibility;
        CancellationTokenSource? cts;
        lock (_lock) { cts = _connCts; _connCts = null; }
        cts?.Cancel();
    }
}
