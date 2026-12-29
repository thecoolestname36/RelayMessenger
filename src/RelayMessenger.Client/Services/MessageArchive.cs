using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>The (From, PacketId) of a message, as stored.</summary>
public sealed record MessageKey(uint From, uint Id);

/// <summary>
/// A chat message as saved on this device: what the thread needs to be rebuilt. <paramref name="Pending"/> is set on our
/// own message until the relay confirmed it (so one still waiting when the page closed comes back as failed);
/// <paramref name="Sealed"/> is then what was sealed for it, a direct message's packet or anything on <c>web/</c> (base64): sealing is random, and only the same
/// bytes let the relay drop a repeat.
/// <paramref name="RelayMs"/>: the relay time it arrived with (ours: the relay-clock stamp it was sent with), the lower
/// bound for streaming older history after a reload (docs/history-sync-plan.md §6); null when unknown.
/// <paramref name="Mode"/>: how it travelled. <paramref name="Receipt"/>: what the other person's device said about our DM; without it
/// nothing was heard. <paramref name="ReplyId"/>, <paramref name="Reaction"/>, <paramref name="Refused"/>, <paramref name="OnWeb"/> and <paramref name="LinkNote"/>: see
/// <see cref="ChatMessage"/>.
/// </summary>
public sealed record StoredMessage(uint From, uint Id, uint To, string FromName, string Text, string? Channel, bool IsMessage, bool Out, long Ts, bool Pending,
    long? RelayMs = null, string? Sealed = null, DeliveryMode Mode = DeliveryMode.Broadcast, Receipt Receipt = Receipt.None, uint ReplyId = 0, bool Reaction = false,
    BroadcastRefusal Refused = BroadcastRefusal.None, bool OnWeb = false, bool LinkNote = false)
{
    public MessageKey Key => new(From, Id);

    /// <summary>
    /// What "newest" means for the cap: the relay time (the message's own time when unknown). A sender's or gateway's clock
    /// may be off, and "stream below" asks by relay time, so everything trimmed must lie below what is kept on that clock.
    /// </summary>
    internal long TrimMs => RelayMs ?? Ts;

    public static StoredMessage Of(ChatMessage m, bool pending, long? relayMs = null, byte[]? sealedPacket = null) => new(m.From, m.PacketId, m.To, m.FromName, m.Text, m.Channel, m.IsMessage, m.IsOutgoing,
        new DateTimeOffset(DateTime.SpecifyKind(m.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), pending, relayMs ?? m.RelayMs,
        sealedPacket is null ? null : Convert.ToBase64String(sealedPacket), m.Mode, m.Receipt, m.ReplyId, m.IsReaction, m.Refused, m.OnWeb, m.IsLinkNote);

    public ChatMessage ToChat() => new(Id, From, To, FromName, Text, Channel, IsMessage, Out, DateTimeOffset.FromUnixTimeMilliseconds(Ts).UtcDateTime, RelayMs, Mode, Receipt, ReplyId, Reaction, Refused, OnWeb, LinkNote);
}

/// <summary>The saved messages (IndexedDB). Calls are few and small; nothing here is called per packet.</summary>
public interface IMessageStore
{
    Task<IReadOnlyList<StoredMessage>> GetAllAsync();
    Task WriteAsync(IReadOnlyList<StoredMessage> put, IReadOnlyList<MessageKey> remove);
    Task ClearAsync();
    /// <summary>Calls <paramref name="flush"/> when the page is hidden or closing (a last chance to save).</summary>
    Task OnPageHiddenAsync(Func<Task> flush);
}

public sealed class MessageStoreInterop(IJSRuntime js) : IMessageStore
{
    private DotNetObjectReference<MessageStoreInterop>? _self;
    private Func<Task>? _flush;

    // In pages: reading them takes most of the time, on the page's only thread, so one big read would freeze it for seconds.
    private const int PageSize = 500;

    public async Task<IReadOnlyList<StoredMessage>> GetAllAsync()
    {
        var all = new List<StoredMessage>();
        while (true)
        {
            var last = all.Count > 0 ? all[^1].Key : null;
            var page = Read(await SavedRowsInterop.ReadMessagesAsync(last, PageSize, Fields));
            all.AddRange(page);
            if (page.Count < PageSize) return all;
        }
    }

    // A StoredMessage as js/messageStore.js keeps it, and how its row is read: the same fields in the same order (SavedRows).
    internal const string Fields = """
        [["a","page",[["n","from"],["n","id"],["n","to"],["t","fromName"],["t","text"],["t","channel"],["f","isMessage"],["f","out"],["n","ts"],["f","pending"],["n","relayMs"],
          ["t","sealed"],["n","mode"],["n","receipt"],["n","replyId"],["f","reaction"],["n","refused"],["f","onWeb"],["f","linkNote"]]]]
        """;

    internal static List<StoredMessage> Read(SavedRows page) => page.Rows(static r => new StoredMessage(r.U32(), r.U32(), r.U32(), r.Text() ?? "", r.Text() ?? "", r.Text(), r.Flag(), r.Flag(),
        r.I64(), r.Flag(), r.I64OrNull(), r.Text(), (DeliveryMode)r.I32(), (Receipt)r.I32(), r.U32(), r.Flag(), (BroadcastRefusal)r.I32(), r.Flag(), r.Flag())) ?? [];

    public async Task WriteAsync(IReadOnlyList<StoredMessage> put, IReadOnlyList<MessageKey> remove)
        => await js.InvokeVoidAsync("relayMessenger.messageStore.write", put, remove);

    public async Task ClearAsync() => await js.InvokeVoidAsync("relayMessenger.messageStore.clear");

    public async Task OnPageHiddenAsync(Func<Task> flush)
    {
        _flush = flush;
        _self ??= DotNetObjectReference.Create(this);
        await js.InvokeVoidAsync("relayMessenger.messageStore.onHidden", _self);
    }

    [JSInvokable]
    public Task PageHidden() => _flush?.Invoke() ?? Task.CompletedTask;
}

/// <summary>What <see cref="MessageArchive.LoadAsync"/> found: messages to show (oldest first) and which of ours were never sent.</summary>
public sealed record ArchiveSnapshot(IReadOnlyList<ChatMessage> Messages, IReadOnlySet<MessageKey> Unsent,
    IReadOnlyDictionary<MessageKey, byte[]> Sealed)
{
    public static ArchiveSnapshot Empty { get; } = new([], new HashSet<MessageKey>(), new Dictionary<MessageKey, byte[]>());
}

/// <summary>
/// Keeps chat on this device: the messages (newest <see cref="MaxPerConversation"/> per conversation and
/// <see cref="MaxTotal"/> in all, in the <see cref="IMessageStore"/>), the read markers and the deletion records (<see cref="MessageTombstones"/>, small, in
/// localStorage). Writes are batched: a change waits <see cref="WriteDelay"/> so a burst is one interop call, and nothing
/// here ever throws or blocks the inbound pump. Messages are plain text, with the same protection as the keys.
/// </summary>
public sealed class MessageArchive
{
    /// <summary>
    /// The limits are set by start-up time, not by storage: every saved message is read before the app connects. Measured in
    /// a Release build at 6x CPU throttling (an old phone): about 0.24 ms each, so a full store adds two to three seconds.
    /// Regression 27 (start-up) guards it; measure again before raising them.
    /// </summary>
    public const int MaxPerConversation = 5_000;

    /// <summary>Across all conversations: over it, the oldest messages of the largest conversation go first.</summary>
    public const int MaxTotal = 10_000;

    private const string MetaKey = "mesh_messages_meta";

    private readonly IMessageStore _store;
    private readonly IStorageInterop _storage;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<MessageKey, StoredMessage?> _pending = new(); // null = delete
    private readonly Dictionary<string, long> _read = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writing = new(1, 1);
    // What is (or is about to be) on disk, per conversation, oldest first: the trim to MaxPerConversation works from this, so it
    // never depends on what the router keeps in memory (the router may hold far more than the archive saves).
    private readonly Dictionary<MessageKey, (string Conversation, long Ts)> _index = new();
    private readonly Dictionary<string, SortedSet<(long Ts, uint From, uint Id)>> _byConversation = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trimmed = new(StringComparer.Ordinal); // conversations that lost older messages to the limits (saved)
    private HashSet<string> _trimmedAtLoad = new(StringComparer.Ordinal);
    private readonly List<Func<Task>> _pageHide = new();
    private bool _metaDirty, _timerArmed, _hookRegistered;
    private Task<ArchiveSnapshot>? _loadTask;

    public MessageArchive(IMessageStore store, IStorageInterop storage, ILogger<MessageArchive>? logger = null)
    {
        _store = store;
        _storage = storage;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Tombstones = new MessageTombstones();
        Tombstones.Changed += () => { lock (_gate) { _metaDirty = true; } RequestFlush(immediate: true); };
    }

    public MessageTombstones Tombstones { get; }

    /// <summary>
    /// Runs <paramref name="flush"/> in the page-hide handler too, after this archive's own flush, so everything that must be
    /// saved together (the node database, the history sync state) is saved at the same moment. A failing callback is logged
    /// and skipped; it never stops the others.
    /// </summary>
    public void AddPageHideFlush(Func<Task> flush)
    {
        ArgumentNullException.ThrowIfNull(flush);
        lock (_gate) { _pageHide.Add(flush); }
    }

    /// <summary>What the store's page-hide hook calls: this archive's flush, then every registered one. Never throws.</summary>
    internal async Task PageHiddenAsync()
    {
        await FlushAsync().ConfigureAwait(false);
        Func<Task>[] callbacks;
        lock (_gate) { callbacks = _pageHide.ToArray(); }
        foreach (var callback in callbacks)
        {
            try { await callback().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "A page-hide save failed"); }
        }
    }

    /// <summary>How long a change waits before it is written (a burst becomes one write). Tests shorten it.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    public bool IsLoaded { get; private set; }

    /// <summary>Raised once the saved messages and read markers are loaded.</summary>
    public event Action? Loaded;

    /// <summary>
    /// Raised when saved messages were lost to a storage failure (a batch not written, or the saved copy wiped). They are
    /// still in memory, but the next page load lacks them (<see cref="History.HistorySync.OnSavedMessagesLost"/>).
    /// </summary>
    public event Action? DataLost;

    /// <summary>The saved read markers (conversation id → time of the newest message read), once loaded.</summary>
    public IReadOnlyDictionary<string, long> ReadMarkers { get { lock (_gate) { return new Dictionary<string, long>(_read); } } }

    /// <summary>Loads once (later calls get the same result). Never throws: a failure is an empty archive.</summary>
    public Task<ArchiveSnapshot> LoadAsync() => _loadTask ??= LoadCoreAsync();

    private async Task<ArchiveSnapshot> LoadCoreAsync()
    {
        ArchiveSnapshot snapshot = ArchiveSnapshot.Empty;
        try
        {
            await LoadMetaAsync().ConfigureAwait(false);
            var stored = await _store.GetAllAsync().ConfigureAwait(false);
            snapshot = Build(stored);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Saved messages could not be loaded");
        }
        IsLoaded = true;
        Loaded?.Invoke();
        try
        {
            if (!_hookRegistered) { _hookRegistered = true; await _store.OnPageHiddenAsync(PageHiddenAsync).ConfigureAwait(false); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "No page-hide hook for saved messages");
        }
        return snapshot;
    }

    private async Task LoadMetaAsync()
    {
        string? json = null;
        try { json = await _storage.GetItemAsync(MetaKey).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "No saved message state"); }
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            var meta = JsonSerializer.Deserialize<Meta>(json, AppJson.Plain);
            if (meta is null) return;
            Tombstones.Load(meta.Tombstones);
            lock (_gate) { foreach (var (id, ms) in meta.Read ?? new()) _read[id] = ms; _trimmed.UnionWith(meta.Trimmed ?? []); }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Saved message state was unreadable");
        }
    }

    /// <summary>Applies the deletion records and the per-conversation cap; oldest first. Cut or deleted records are removed from the store.</summary>
    internal ArchiveSnapshot Build(IReadOnlyList<StoredMessage> stored)
    {
        var drop = new List<MessageKey>();
        var groups = new Dictionary<string, List<(StoredMessage Stored, ChatMessage Chat)>>(StringComparer.Ordinal);
        foreach (var s in stored)
        {
            var chat = s.ToChat();
            // By key, not by a deletion's time: that is on the relay's clock and our stamps are not always. A delete the
            // store failed to apply cannot leave rows behind (FlushAsync then wipes the saved copy).
            if (Tombstones.IsHidden(chat, replayed: false)) { drop.Add(s.Key); continue; }
            var id = MessageTombstones.ConversationId(chat);
            if (!groups.TryGetValue(id, out var group)) groups[id] = group = new();
            group.Add((s, chat));
        }
        var limit = LimitFor(groups.Values.Select(g => g.Count));
        var messages = new List<ChatMessage>();
        var unsent = new HashSet<MessageKey>();
        var sealedPackets = new Dictionary<MessageKey, byte[]>();
        lock (_gate)
        {
            foreach (var (id, group) in groups)
            {
                group.Sort((a, b) => a.Stored.TrimMs.CompareTo(b.Stored.TrimMs));
                var cut = Math.Max(0, group.Count - limit);
                if (cut > 0 && _trimmed.Add(id)) _metaDirty = true;
                for (var i = 0; i < cut; i++) drop.Add(group[i].Stored.Key);
                for (var i = cut; i < group.Count; i++)
                {
                    var (s, chat) = group[i];
                    IndexAdd(id, s);
                    messages.Add(chat);
                    if (!s.Out || !s.Pending) continue;
                    unsent.Add(s.Key);
                    if (s.Sealed is not { } b64) continue;
                    try { sealedPackets[s.Key] = Convert.FromBase64String(b64); }
                    catch (FormatException) { } // Resend seals it again
                }
            }
            foreach (var k in drop) _pending[k] = null;
            _trimmedAtLoad = new HashSet<string>(_trimmed, StringComparer.Ordinal);
        }
        if (drop.Count > 0) RequestFlush();
        messages.Sort((a, b) => a.TimestampUtc.CompareTo(b.TimestampUtc));
        return new ArchiveSnapshot(messages, unsent, sealedPackets);
    }

    /// <summary>
    /// The most messages each conversation may keep so that all fit: <see cref="MaxPerConversation"/>, lowered for the
    /// largest ones only until the total fits <see cref="MaxTotal"/>.
    /// </summary>
    internal static int LimitFor(IEnumerable<int> counts)
    {
        var sizes = counts.Select(c => Math.Min(c, MaxPerConversation)).Order().ToList();
        var left = MaxTotal;
        for (var i = 0; i < sizes.Count; i++)
        {
            var share = left / (sizes.Count - i);
            if (sizes[i] > share) return share; // this one and every larger one get the same share of what is left
            left -= sizes[i];
        }
        return MaxPerConversation;
    }

    /// <summary>
    /// The saved copy this page load started from had lost older messages of the conversation to the limits, so the relay may
    /// hold some the device does not. What is trimmed later in this page load is still in memory and does not count.
    /// </summary>
    public bool WasTrimmed(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate) { return _trimmedAtLoad.Contains(MessageTombstones.ConversationId(key)); }
    }

    /// <summary>
    /// Saves a message (new, or changed: a sent message is no longer pending). <paramref name="relayMs"/> is the relay time it
    /// arrived with. Only the newest <see cref="MaxPerConversation"/> of its conversation stay saved, and
    /// <see cref="MaxTotal"/> in all: when this one makes it more, the oldest is removed from the store, whatever the caller
    /// still holds in memory.
    /// </summary>
    public void Save(ChatMessage m, bool pending, long? relayMs = null, byte[]? sealedPacket = null)
    {
        var stored = StoredMessage.Of(m, pending, relayMs, sealedPacket);
        lock (_gate)
        {
            _pending[stored.Key] = stored;
            var conversation = MessageTombstones.ConversationId(m);
            IndexAdd(conversation, stored);
            Evict(conversation);
        }
        RequestFlush();
    }

    public void Remove(IEnumerable<ChatMessage> messages)
    {
        lock (_gate)
        {
            foreach (var m in messages)
            {
                var key = new MessageKey(m.From, m.PacketId);
                _pending[key] = null;
                IndexRemove(key);
                // Deleted by the user, all of it: nothing is missing any more.
                var conversation = MessageTombstones.ConversationId(m);
                if (!_byConversation.ContainsKey(conversation) && _trimmed.Remove(conversation)) _metaDirty = true;
            }
        }
        RequestFlush();
    }

    // The index helpers run under _gate.
    private void IndexAdd(string conversation, StoredMessage s)
    {
        IndexRemove(s.Key); // a changed message (no longer pending) keeps one entry
        if (!_byConversation.TryGetValue(conversation, out var set)) _byConversation[conversation] = set = new();
        set.Add((s.TrimMs, s.From, s.Id));
        _index[s.Key] = (conversation, s.TrimMs);
    }

    private void IndexRemove(MessageKey key)
    {
        if (!_index.Remove(key, out var entry)) return;
        if (_byConversation.TryGetValue(entry.Conversation, out var set))
        {
            set.Remove((entry.Ts, key.From, key.Id));
            if (set.Count == 0) _byConversation.Remove(entry.Conversation);
        }
    }

    /// <summary>Removes the oldest messages beyond the limits (possibly the one just saved, when it is older).</summary>
    private void Evict(string conversation)
    {
        while (_byConversation.TryGetValue(conversation, out var set) && set.Count > MaxPerConversation) EvictOldest(conversation, set);
        while (_index.Count > MaxTotal)
        {
            var (largest, all) = _byConversation.MaxBy(p => p.Value.Count);
            EvictOldest(largest, all);
        }
    }

    private void EvictOldest(string conversation, SortedSet<(long Ts, uint From, uint Id)> set)
    {
        var oldest = set.Min;
        var key = new MessageKey(oldest.From, oldest.Id);
        _pending[key] = null;
        IndexRemove(key);
        if (_trimmed.Add(conversation)) _metaDirty = true;
    }

    public void SaveReadMarkers(IReadOnlyDictionary<string, long> markers)
    {
        lock (_gate)
        {
            if (_read.Count == markers.Count && markers.All(p => _read.TryGetValue(p.Key, out var v) && v == p.Value)) return;
            _read.Clear();
            foreach (var (id, ms) in markers) _read[id] = ms;
            _metaDirty = true;
        }
        RequestFlush();
    }

    /// <summary>Deletes every saved message (read markers go too; the deletion records stay).</summary>
    public async Task ClearAsync()
    {
        lock (_gate) { _pending.Clear(); _read.Clear(); _metaDirty = true; _index.Clear(); _byConversation.Clear(); _trimmed.Clear(); _trimmedAtLoad.Clear(); }
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            await _store.ClearAsync().ConfigureAwait(false);
            await WriteMetaAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Saved messages could not be cleared");
        }
        finally { _writing.Release(); }
    }

    private void RequestFlush(bool immediate = false)
    {
        if (immediate) { _ = FlushAsync(); return; }
        lock (_gate)
        {
            if (_timerArmed) return;
            _timerArmed = true;
        }
        _ = FlushLaterAsync();
    }

    private async Task FlushLaterAsync()
    {
        await Task.Delay(WriteDelay).ConfigureAwait(false);
        lock (_gate) { _timerArmed = false; }
        await FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Writes what is waiting now (one store call). Never throws.</summary>
    public async Task FlushAsync()
    {
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            List<StoredMessage> put;
            List<MessageKey> remove;
            lock (_gate)
            {
                put = _pending.Values.Where(v => v is not null).Select(v => v!).ToList();
                remove = _pending.Where(p => p.Value is null).Select(p => p.Key).ToList();
                _pending.Clear();
            }
            if (put.Count > 0 || remove.Count > 0)
            {
                try { await _store.WriteAsync(put, remove).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Messages could not be saved");
                    // Best effort, big hammer: what was deleted must not come back on the next load, so a failed delete
                    // wipes the saved copy (the mesh is lossy anyway; DataLost has the next page load refill it from the relay's history).
                    if (remove.Count > 0)
                    {
                        try
                        {
                            await _store.ClearAsync().ConfigureAwait(false);
                            lock (_gate) { _index.Clear(); _byConversation.Clear(); }
                        }
                        catch (Exception clearEx) when (clearEx is not OperationCanceledException) { _logger.LogWarning(clearEx, "Saved messages could not be wiped"); }
                    }
                    DataLost?.Invoke();
                }
            }
            await WriteMetaAsync().ConfigureAwait(false);
        }
        finally { _writing.Release(); }
    }

    private async Task WriteMetaAsync()
    {
        Meta meta;
        lock (_gate)
        {
            if (!_metaDirty) return;
            _metaDirty = false;
            meta = new Meta { Tombstones = Tombstones.ToDto(), Read = new Dictionary<string, long>(_read), Trimmed = _trimmed.Count > 0 ? [.. _trimmed] : null };
        }
        try { await _storage.SetItemAsync(MetaKey, JsonSerializer.Serialize(meta, AppJson.Plain)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Message state could not be saved"); }
    }

    internal sealed class Meta
    {
        public MessageTombstones.Dto? Tombstones { get; set; }
        public Dictionary<string, long>? Read { get; set; }
        public string[]? Trimmed { get; set; }
    }
}
